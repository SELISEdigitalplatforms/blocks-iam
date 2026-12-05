using System.Collections.Concurrent;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Services;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace Authentication.DomainService.Shared.Services
{
    /// <summary>
    /// Which social providers find accounts by a verified, linked identity instead of by email. Microsoft only today:
    /// its email (Graph <c>mail</c>) is a free-text field any directory admin can set, so it cannot name an account.
    /// Adding a provider here turns linking on for it, once its sign-in sets <see cref="IExternalUserData.ExternalIssuer"/>
    /// from a validated token.
    /// </summary>
    public static class ExternalIdentityLinkPolicy
    {
        private static readonly HashSet<string> LinkedProviders = new(StringComparer.OrdinalIgnoreCase)
        {
            SocialProviderEndpoints.Microsoft
        };

        public static bool UsesLinkedIdentity(string? provider) =>
            !string.IsNullOrWhiteSpace(provider) && LinkedProviders.Contains(provider.Trim());

        /// <summary>The link a verified sign-in names, or null when the identity is not verified.</summary>
        public static ExternalIdentity? IdentityOf(IExternalUserData externalUser, string provider)
        {
            if (string.IsNullOrWhiteSpace(externalUser.ExternalIssuer) || string.IsNullOrWhiteSpace(externalUser.ExternalProviderUserId))
            {
                return null;
            }

            return new ExternalIdentity
            {
                Provider = provider.Trim().ToLowerInvariant(),
                Issuer = externalUser.ExternalIssuer,
                ProviderUserId = externalUser.ExternalProviderUserId,
                LinkedAtUtc = DateTime.UtcNow
            };
        }

        /// <summary>
        /// Rule (b): an account today's SSO sign-up created from this very Microsoft identity may be linked without
        /// asking. The object id it saved (<c>Attributes.ExternalProviderUserId</c>) is the proof. Legacy
        /// <c>ExternalIdentities</c> entries (Issuer = the provider name) are not: older paths accepted caller ids.
        /// </summary>
        public static bool WasCreatedFromThisIdentity(User user, string provider, string providerUserId)
        {
            if (!string.Equals(user.Platform, provider, StringComparison.OrdinalIgnoreCase)
                || user.ProvisioningSource != UserProvisioningSource.Social
                || string.IsNullOrWhiteSpace(providerUserId)
                || user.Attributes == null
                || !user.Attributes.TryGetValue("ExternalProviderUserId", out var saved))
            {
                return false;
            }

            return string.Equals(saved?.ToString(), providerUserId, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Reads and writes <c>User.ExternalIdentities</c>, the Genesis field that holds the links.</summary>
    public interface IExternalIdentityLinkRepository
    {
        /// <summary>The account linked to this identity, or null.</summary>
        Task<User?> FindUserAsync(string provider, string issuer, string providerUserId);

        /// <summary>
        /// Adds the link to the account with one atomic <c>$push</c> that skips an account already holding it. True when
        /// the account holds the link afterwards. Never rewrites the rest of the account.
        /// </summary>
        Task<bool> AddAsync(string userId, ExternalIdentity identity);
    }

    public sealed class ExternalIdentityLinkRepository : IExternalIdentityLinkRepository
    {
        private const string IndexName = "ix_external_identity";

        // Tenants whose Users index was requested by this process. Creating an existing index is a no-op, so a second
        // process or a retry after a failure costs nothing.
        private static readonly ConcurrentDictionary<string, byte> IndexedTenants = new(StringComparer.Ordinal);

        private readonly IIdentityAccessManagementRepository _repository;
        private readonly IIamDataAccess _dataAccess;
        private readonly ILogger<ExternalIdentityLinkRepository> _logger;

        public ExternalIdentityLinkRepository(
            IIdentityAccessManagementRepository repository,
            IIamDataAccess dataAccess,
            ILogger<ExternalIdentityLinkRepository> logger)
        {
            _repository = repository;
            _dataAccess = dataAccess;
            _logger = logger;
        }

        public static FilterDefinition<User> Matching(string provider, string issuer, string providerUserId) =>
            Builders<User>.Filter.ElemMatch(
                u => u.ExternalIdentities,
                Builders<ExternalIdentity>.Filter.Eq(e => e.ProviderUserId, providerUserId)
                & Builders<ExternalIdentity>.Filter.Eq(e => e.Issuer, issuer)
                & Builders<ExternalIdentity>.Filter.Eq(e => e.Provider, provider.Trim().ToLowerInvariant()));

        public async Task<User?> FindUserAsync(string provider, string issuer, string providerUserId)
        {
            var collection = _repository.GetCollection<User>();
            EnsureIndex(collection);
            return await _dataAccess.FindFirstAsync(
                collection,
                IamSchemas.User,
                Matching(provider, issuer, providerUserId),
                "ExternalIdentityLinkRepository.FindUserAsync");
        }

        public async Task<bool> AddAsync(string userId, ExternalIdentity identity)
        {
            var collection = _repository.GetCollection<User>();
            EnsureIndex(collection);

            var filter = Builders<User>.Filter.Eq(u => u.ItemId, userId)
                         & Builders<User>.Filter.Not(Matching(identity.Provider, identity.Issuer ?? string.Empty, identity.ProviderUserId));
            var update = Builders<User>.Update
                .Push(u => u.ExternalIdentities, identity)
                .Set(u => u.LastUpdatedDate, DateTime.UtcNow);

            var result = await _dataAccess.UpdateOneAsync(collection, IamSchemas.User, filter, update, "ExternalIdentityLinkRepository.AddAsync");
            if (result is { ModifiedCount: > 0 })
            {
                return true;
            }

            // Nothing written: either the account already holds this link, or the account is gone.
            var linked = await FindUserAsync(identity.Provider, identity.Issuer ?? string.Empty, identity.ProviderUserId);
            return linked != null && string.Equals(linked.ItemId, userId, StringComparison.Ordinal);
        }

        private void EnsureIndex(IMongoCollection<User> collection)
        {
            var tenantKey = BlocksContext.GetContext()?.TenantId ?? collection.Database.DatabaseNamespace.DatabaseName;
            if (!IndexedTenants.TryAdd(tenantKey, 0))
            {
                return;
            }

            // Not awaited: a sign-in never waits for an index build. The lookup is right without it, only slower.
            _ = Task.Run(async () =>
            {
                try
                {
                    var keys = Builders<User>.IndexKeys
                        .Ascending("ExternalIdentities.ProviderUserId")
                        .Ascending("ExternalIdentities.Issuer")
                        .Ascending("ExternalIdentities.Provider");
                    await collection.Indexes.CreateOneAsync(new CreateIndexModel<User>(keys, new CreateIndexOptions { Name = IndexName }));
                }
                catch (Exception ex)
                {
                    IndexedTenants.TryRemove(tenantKey, out _);
                    _logger.LogWarning(ex, "Creating the external identity index on Users failed; it is retried on the next lookup.");
                }
            });
        }
    }
}
