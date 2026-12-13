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
        /// The identity (object id) this provider's SSO sign-up created the account from. Sign-up saves it once, in
        /// <c>Attributes.ExternalProviderUserId</c> (since 2026-05), and nothing overwrites it. Null when the account was
        /// not made by this provider's sign-up: a password or invited account, or one created through another provider,
        /// whose saved id belongs to that provider and cannot be compared. Legacy <c>ExternalIdentities</c> entries
        /// (Issuer = the provider name) are never read here: older paths accepted caller ids.
        /// </summary>
        public static string? SignUpIdentityOf(User user, string provider)
        {
            if (!string.Equals(user.Platform, provider, StringComparison.OrdinalIgnoreCase)
                || user.ProvisioningSource != UserProvisioningSource.Social
                || user.Attributes == null
                || !user.Attributes.TryGetValue("ExternalProviderUserId", out var saved))
            {
                return null;
            }

            var id = saved?.ToString()?.Trim();
            return string.IsNullOrEmpty(id) ? null : id;
        }

        /// <summary>
        /// Rule (b): an account this provider's SSO sign-up created from this very identity may be linked without asking.
        /// The object id it saved (<see cref="SignUpIdentityOf"/>) is the proof.
        /// </summary>
        public static bool WasCreatedFromThisIdentity(User user, string provider, string providerUserId)
        {
            var signUpIdentity = SignUpIdentityOf(user, provider);
            return signUpIdentity != null
                && !string.IsNullOrWhiteSpace(providerUserId)
                && string.Equals(signUpIdentity, providerUserId.Trim(), StringComparison.OrdinalIgnoreCase);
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

        /// <summary>
        /// Whether the account, or any other account with its email (any case: duplicate records), already holds a
        /// verified link for this provider. That link is the account's pin; legacy entries (issuer = the provider name)
        /// are not pins.
        /// </summary>
        Task<bool> HasVerifiedLinkAsync(string userId, string? email, string provider);

        /// <summary>
        /// "Replace": the identity becomes the account's only verified link for its provider. Every other verified link
        /// for that provider is removed from the account and from every other account with its email, then the identity
        /// is added (as <see cref="AddAsync"/>). Legacy entries stay. <c>Linked</c>: the account holds the link afterwards;
        /// <c>AccountsChanged</c>: how many accounts lost a link.
        /// </summary>
        Task<(bool Linked, long AccountsChanged)> ReplaceAsync(string userId, string? email, ExternalIdentity identity);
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

        public async Task<bool> HasVerifiedLinkAsync(string userId, string? email, string provider)
        {
            var collection = _repository.GetCollection<User>();
            var ids = await FindIdsAsync(
                collection,
                AccountOrEmail(userId, email) & HoldingVerified(provider),
                "ExternalIdentityLinkRepository.HasVerifiedLinkAsync");
            return ids.Count > 0;
        }

        public async Task<(bool Linked, long AccountsChanged)> ReplaceAsync(string userId, string? email, ExternalIdentity identity)
        {
            const string callSite = "ExternalIdentityLinkRepository.ReplaceAsync";
            var collection = _repository.GetCollection<User>();
            EnsureIndex(collection);

            long changed = 0;
            var ids = await FindIdsAsync(collection, AccountOrEmail(userId, email) & HoldingVerified(identity.Provider), callSite);
            if (ids.Count > 0)
            {
                var result = await _dataAccess.UpdateManyAsync(
                    collection, IamSchemas.User, Builders<User>.Filter.In(u => u.ItemId, ids), RemoveOtherVerified(identity, DateTime.UtcNow), callSite);
                changed = result?.ModifiedCount ?? 0;
            }

            return (await AddAsync(userId, identity), changed);
        }

        /// <summary>Removes every verified link of the identity's provider except the identity itself.</summary>
        public static UpdateDefinition<User> RemoveOtherVerified(ExternalIdentity identity, DateTime nowUtc)
        {
            var keep = Builders<ExternalIdentity>.Filter.Eq(e => e.ProviderUserId, identity.ProviderUserId)
                       & Builders<ExternalIdentity>.Filter.Eq(e => e.Issuer, identity.Issuer);
            return Builders<User>.Update
                .PullFilter(u => u.ExternalIdentities, VerifiedFor(identity.Provider) & !keep)
                .Set(u => u.LastUpdatedDate, nowUtc);
        }

        /// <summary>A verified link for the provider: its issuer is a real token issuer, not empty or the provider name.</summary>
        public static FilterDefinition<ExternalIdentity> VerifiedFor(string provider)
        {
            var name = provider.Trim().ToLowerInvariant();
            var legacyMarker = new MongoDB.Bson.BsonRegularExpression($"^\\s*{System.Text.RegularExpressions.Regex.Escape(name)}\\s*$", "i");
            return Builders<ExternalIdentity>.Filter.Eq(e => e.Provider, name)
                   & Builders<ExternalIdentity>.Filter.Nin(e => e.Issuer, new string?[] { null, string.Empty })
                   & Builders<ExternalIdentity>.Filter.Not(Builders<ExternalIdentity>.Filter.Regex(e => e.Issuer, legacyMarker));
        }

        public static FilterDefinition<User> HoldingVerified(string provider) =>
            Builders<User>.Filter.ElemMatch(u => u.ExternalIdentities, VerifiedFor(provider));

        public static FilterDefinition<User> AccountOrEmail(string userId, string? email)
        {
            var byId = Builders<User>.Filter.Eq(u => u.ItemId, userId);
            return string.IsNullOrWhiteSpace(email)
                ? byId
                : byId | Builders<User>.Filter.Eq(u => u.Email, email.Trim());
        }

        /// <summary>Ids of the matching accounts, with email compared in any case (as the email lookup does).</summary>
        private async Task<List<string>> FindIdsAsync(IMongoCollection<User> collection, FilterDefinition<User> filter, string callSite)
        {
            var scope = await _dataAccess.ReadAsync(IamSchemas.User, filter, callSite, useProjection: false);
            if (!scope.Granted)
            {
                return [];
            }

            return await collection
                .Find(scope.Filter, new FindOptions { Collation = EmailCollation })
                .Project(u => u.ItemId)
                .ToListAsync();
        }

        private static readonly Collation EmailCollation = new("en", strength: CollationStrength.Secondary);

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
