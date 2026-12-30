using Iam.DomainService.Utilities;
using MongoDB.Driver;
using Blocks.Genesis;
using Iam.DomainService.Services;
using Authentication.DomainService.Entities;
using Authentication.DomainService.Services;
using Idp.DomainService.Oidc.Contracts;
using Microsoft.Extensions.Logging;
using Authentication.DomainService.Utilities;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Oidc.Repositories
{
    public sealed class RefreshTokenRepository : IRefreshTokenRepository
    {
        private readonly IDbContextProvider _dbContextProvider;
        private readonly ICacheClient _cacheClient;
        private readonly ILogger<RefreshTokenRepository> _logger;
        private readonly IIamDataAccess _dataAccess;

        public RefreshTokenRepository(
            IDbContextProvider dbContextProvider,
            ICacheClient cacheClient,
            ILogger<RefreshTokenRepository> logger,
            IIamDataAccess dataAccess)
        {
            _dbContextProvider = dbContextProvider;
            _cacheClient = cacheClient;
            _logger = logger;
            _dataAccess = dataAccess;
        }

        private IMongoDatabase GetDatabase() =>
            _dbContextProvider.GetDatabase()
            ?? throw new InvalidOperationException("No active MongoDB database is available in current Genesis context.");

        public async Task<string> CreateAsync(RefreshTokenModel token)
        {
            if (token == null)
            {
                throw new ArgumentNullException(nameof(token));
            }
            if (string.IsNullOrWhiteSpace(token.TokenId))
            {
                throw new ArgumentException("RefreshTokenModel.TokenId is required.", nameof(token));
            }
            if (string.IsNullOrWhiteSpace(token.UserId))
            {
                throw new ArgumentException("RefreshTokenModel.UserId is required.", nameof(token));
            }
            if (string.IsNullOrWhiteSpace(token.TenantId))
            {
                throw new ArgumentException("RefreshTokenModel.TenantId is required.", nameof(token));
            }

            if (string.IsNullOrWhiteSpace(token.SessionId))
            {
                throw new ArgumentException("RefreshTokenModel.SessionId is required.", nameof(token));
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            await _dataAccess.InsertOneAsync(collection, IamSchemas.RefreshTokenModel, token, "RefreshTokenRepository.CreateAsync");
            _logger.LogInformation("Refresh token created for user {UserId}, client {ClientId}, session {SessionFingerprint}", LogText.Clean(token.UserId), LogText.Clean(token.ClientId), SecretLogMask.Fingerprint(token.SessionId));
            return token.TokenId;
        }

        public async Task<RefreshTokenModel> GetByTokenIdAsync(string tokenId)
        {
            if (string.IsNullOrWhiteSpace(tokenId))
            {
                return null;
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.Eq(t => t.TokenId, tokenId);
            return await _dataAccess.FindFirstAsync(collection, IamSchemas.RefreshTokenModel, filter, "RefreshTokenRepository.GetByTokenIdAsync");
        }

        public async Task<IReadOnlyList<RefreshTokenModel>> GetBySessionIdAsync(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return Array.Empty<RefreshTokenModel>();
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.Eq(t => t.SessionId, sessionId);
            return await _dataAccess.FindListAsync(collection, IamSchemas.RefreshTokenModel, filter, "RefreshTokenRepository.GetBySessionIdAsync");
        }

        public async Task<IReadOnlyList<RefreshTokenModel>> GetActiveTokensBySessionIdAsync(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return Array.Empty<RefreshTokenModel>();
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var now = DateTime.UtcNow;
            var filter = Builders<RefreshTokenModel>.Filter.And(
                Builders<RefreshTokenModel>.Filter.Eq(t => t.SessionId, sessionId),
                Builders<RefreshTokenModel>.Filter.Eq(t => t.IsRevoked, false),
                Builders<RefreshTokenModel>.Filter.Gt(t => t.AbsoluteExpiry, now),
                Builders<RefreshTokenModel>.Filter.Gt(t => t.SlidingExpiry, now)
            );
            var scope = await _dataAccess.ReadAsync(IamSchemas.RefreshTokenModel, filter, "RefreshTokenRepository.GetActiveTokensBySessionIdAsync", useProjection: false);
            if (!scope.Granted) return Array.Empty<RefreshTokenModel>();
            return await scope.Apply(collection)
                .SortByDescending(t => t.IssuedUtc)
                .ToListAsync();
        }

        public async Task<IReadOnlyList<RefreshTokenModel>> GetActiveTokensByUserAsync(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Array.Empty<RefreshTokenModel>();
            }

            var now = DateTime.UtcNow;
            var b = Builders<RefreshTokenModel>.Filter;
            var filter = b.And(
                b.Eq(t => t.UserId, userId),
                b.Eq(t => t.IsRevoked, false),
                b.Gt(t => t.AbsoluteExpiry, now),
                b.Gt(t => t.SlidingExpiry, now)
            );

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            return await _dataAccess.FindListAsync(collection, IamSchemas.RefreshTokenModel, filter, "RefreshTokenRepository.GetActiveTokensByUserAsync");
        }

        public async Task<IEnumerable<RefreshTokenModel>> GetRotationHistoryAsync(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return [];
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.Eq(t => t.SessionId, sessionId);
            var scope = await _dataAccess.ReadAsync(IamSchemas.RefreshTokenModel, filter, "RefreshTokenRepository.GetRotationHistoryAsync", useProjection: false);
            if (!scope.Granted) return [];
            return await scope.Apply(collection)
                .SortBy(t => t.AbsoluteExpiry)
                .ToListAsync();
        }

        public async Task<IEnumerable<RefreshTokenModel>> GetByUserAsync(string userId, string tenantId)
        {
            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.And(
                Builders<RefreshTokenModel>.Filter.Eq(t => t.UserId, userId),
                Builders<RefreshTokenModel>.Filter.Eq(t => t.TenantId, tenantId)
            );
            return await _dataAccess.FindListAsync(collection, IamSchemas.RefreshTokenModel, filter, "RefreshTokenRepository.GetByUserAsync");
        }

        public async Task<bool> RevokeByTokenIdAsync(string tokenId, string reason, string? supersededByTokenId = null)
        {
            if (string.IsNullOrWhiteSpace(tokenId))
            {
                return false;
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.Eq(t => t.TokenId, tokenId);
            var update = Builders<RefreshTokenModel>.Update
                .Set(t => t.IsRevoked, true)
                .Set(t => t.RevokeReason, reason)
                .Set(t => t.RevokedAt, DateTime.UtcNow);

            // The successor pointer is what makes the rotation replayable inside the grace window, so it
            // has to land in the same update that marks the predecessor revoked.
            if (!string.IsNullOrWhiteSpace(supersededByTokenId))
            {
                update = update.Set(t => t.SupersededByTokenId, supersededByTokenId);
            }

            var result = await _dataAccess.UpdateOneAsync(collection, IamSchemas.RefreshTokenModel, filter, update, "RefreshTokenRepository.RevokeByTokenIdAsync");
            return result?.ModifiedCount > 0;
        }

        public async Task<bool> TryClaimForRotationAsync(string tokenId, string successorTokenId, string reason)
        {
            if (string.IsNullOrWhiteSpace(tokenId) || string.IsNullOrWhiteSpace(successorTokenId))
            {
                return false;
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var b = Builders<RefreshTokenModel>.Filter;
            var filter = b.And(
                b.Eq(t => t.TokenId, tokenId),
                b.Eq(t => t.IsRevoked, false));
            var update = Builders<RefreshTokenModel>.Update
                .Set(t => t.IsRevoked, true)
                .Set(t => t.RevokeReason, reason)
                .Set(t => t.RevokedAt, DateTime.UtcNow)
                .Set(t => t.SupersededByTokenId, successorTokenId);

            var result = await _dataAccess.UpdateOneAsync(collection, IamSchemas.RefreshTokenModel, filter, update, "RefreshTokenRepository.TryClaimForRotationAsync");
            return result?.ModifiedCount == 1;
        }

        public async Task<bool> ReleaseRotationClaimAsync(string tokenId, string successorTokenId)
        {
            if (string.IsNullOrWhiteSpace(tokenId) || string.IsNullOrWhiteSpace(successorTokenId))
            {
                return false;
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var b = Builders<RefreshTokenModel>.Filter;
            var filter = b.And(
                b.Eq(t => t.TokenId, tokenId),
                b.Eq(t => t.IsRevoked, true),
                b.Eq(t => t.SupersededByTokenId, successorTokenId));
            var update = Builders<RefreshTokenModel>.Update
                .Set(t => t.IsRevoked, false)
                .Set(t => t.RevokeReason, null)
                .Set(t => t.RevokedAt, null)
                .Set(t => t.SupersededByTokenId, null);

            var result = await _dataAccess.UpdateOneAsync(collection, IamSchemas.RefreshTokenModel, filter, update, "RefreshTokenRepository.ReleaseRotationClaimAsync");
            return result?.ModifiedCount == 1;
        }

        public async Task<int> RevokeAllByRefreshTokenSessionIdAsync(string refreshTokenSessionId, string reason)
        {
            if (string.IsNullOrWhiteSpace(refreshTokenSessionId))
            {
                return 0;
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var b = Builders<RefreshTokenModel>.Filter;

            // A pre-lineage document is a lineage of one keyed by its own TokenId, so a lineage id that
            // matches a token id must revoke that token too.
            var filter = b.And(
                b.Or(
                    b.Eq(t => t.RefreshTokenSessionId, refreshTokenSessionId),
                    b.And(
                        b.Eq(t => t.TokenId, refreshTokenSessionId),
                        b.Or(
                            b.Eq(t => t.RefreshTokenSessionId, null),
                            b.Exists(t => t.RefreshTokenSessionId, false)))),
                b.Eq(t => t.IsRevoked, false));

            var update = Builders<RefreshTokenModel>.Update
                .Set(t => t.IsRevoked, true)
                .Set(t => t.RevokeReason, reason)
                .Set(t => t.RevokedAt, DateTime.UtcNow);

            var result = await _dataAccess.UpdateManyAsync(collection, IamSchemas.RefreshTokenModel, filter, update, "RefreshTokenRepository.RevokeAllByRefreshTokenSessionIdAsync");
            return (int)(result?.ModifiedCount ?? 0);
        }

        public async Task<int> RevokeLineageAndEvictAsync(string refreshTokenSessionId, string reason)
        {
            if (string.IsNullOrWhiteSpace(refreshTokenSessionId))
            {
                return 0;
            }

            var revoked = await RevokeAllByRefreshTokenSessionIdAsync(refreshTokenSessionId, reason);

            // Every refresh token is cached from the moment it is made, and a cache hit is not checked
            // against IsRevoked, so the revoke only stops the lineage once its keys are gone. All tokens
            // of the lineage, revoked or not: that covers a token rotated since the mint.
            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var b = Builders<RefreshTokenModel>.Filter;
            var lineage = b.Or(
                b.Eq(t => t.RefreshTokenSessionId, refreshTokenSessionId),
                b.And(
                    b.Eq(t => t.TokenId, refreshTokenSessionId),
                    b.Or(
                        b.Eq(t => t.RefreshTokenSessionId, null),
                        b.Exists(t => t.RefreshTokenSessionId, false))));
            // Own projection (t.TokenId): only the row filter is applied, not the resolver projection.
            var lineageScope = await _dataAccess.ReadAsync(IamSchemas.RefreshTokenModel, lineage, "RefreshTokenRepository.RevokeLineageAndEvictAsync", useProjection: false);
            var tokenIds = lineageScope.Granted
                ? await collection.Find(lineageScope.Filter).Project(t => t.TokenId).ToListAsync()
                : [];

            foreach (var tokenId in tokenIds.Where(id => !string.IsNullOrWhiteSpace(id)))
            {
                await _cacheClient.RemoveKeyAsync(tokenId);
            }

            return revoked;
        }

        public async Task<int> RevokeSupersededLoginLineagesAsync(
            string sessionId,
            string userId,
            string clientId,
            string exceptRefreshTokenSessionId,
            string reason)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(clientId))
            {
                return 0;
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var b = Builders<RefreshTokenModel>.Filter;
            var now = DateTime.UtcNow;

            // Pinning SessionId + UserId + ClientId is what keeps a second account, another application
            // and another device out of the blast radius. Both clocks are required so an already-dead
            // lineage is not rewritten and its original RevokeReason preserved.
            var filter = b.And(
                b.Eq(t => t.SessionId, sessionId),
                b.Eq(t => t.UserId, userId),
                b.Eq(t => t.ClientId, clientId),
                b.Eq(t => t.IsRevoked, false),
                b.Gt(t => t.AbsoluteExpiry, now),
                b.Gt(t => t.SlidingExpiry, now),
                b.Ne(t => t.RefreshTokenSessionId, exceptRefreshTokenSessionId),
                b.Ne(t => t.TokenId, exceptRefreshTokenSessionId));

            var candidates = await _dataAccess.FindListAsync(collection, IamSchemas.RefreshTokenModel, filter, "RefreshTokenRepository.RevokeSupersededLoginLineagesAsync");
            if (candidates.Count == 0)
            {
                return 0;
            }

            var tokenIds = candidates
                .Select(t => t.TokenId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToList();

            foreach (var tokenId in tokenIds)
            {
                await _cacheClient.RemoveKeyAsync(tokenId);
            }

            var update = Builders<RefreshTokenModel>.Update
                .Set(t => t.IsRevoked, true)
                .Set(t => t.RevokeReason, reason)
                .Set(t => t.RevokedAt, DateTime.UtcNow);

            var result = await _dataAccess.UpdateManyAsync(
                collection,
                IamSchemas.RefreshTokenModel,
                Builders<RefreshTokenModel>.Filter.In(t => t.TokenId, tokenIds),
                update,
                "RefreshTokenRepository.RevokeSupersededLoginLineagesAsync.Revoke");

            return (int)(result?.ModifiedCount ?? 0);
        }

        public async Task<int> RevokeAllByTokenIdsAsync(IEnumerable<string> tokenIds, string reason)
        {
            var ids = tokenIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
            if (ids == null || ids.Count == 0)
            {
                return 0;
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.In(t => t.TokenId, ids);
            var update = Builders<RefreshTokenModel>.Update
                .Set(t => t.IsRevoked, true)
                .Set(t => t.RevokeReason, reason)
                .Set(t => t.RevokedAt, DateTime.UtcNow);

            var result = await _dataAccess.UpdateManyAsync(collection, IamSchemas.RefreshTokenModel, filter, update, "RefreshTokenRepository.RevokeAllByTokenIdsAsync");
            return (int)(result?.ModifiedCount ?? 0);
        }

        public async Task<int> RevokeAllBySessionIdAsync(string sessionId, string reason)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return 0;
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.And(
                Builders<RefreshTokenModel>.Filter.Eq(t => t.SessionId, sessionId),
                Builders<RefreshTokenModel>.Filter.Eq(t => t.IsRevoked, false)
            );
            var update = Builders<RefreshTokenModel>.Update
                .Set(t => t.IsRevoked, true)
                .Set(t => t.RevokeReason, reason)
                .Set(t => t.RevokedAt, DateTime.UtcNow);

            var result = await _dataAccess.UpdateManyAsync(collection, IamSchemas.RefreshTokenModel, filter, update, "RefreshTokenRepository.RevokeAllBySessionIdAsync");
            return (int)(result?.ModifiedCount ?? 0);
        }

        public async Task<int> ReassignSessionAsync(string fromSessionId, string toSessionId)
        {
            if (string.IsNullOrWhiteSpace(fromSessionId)
                || string.IsNullOrWhiteSpace(toSessionId)
                || string.Equals(fromSessionId, toSessionId, StringComparison.Ordinal))
            {
                return 0;
            }

            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.And(
                Builders<RefreshTokenModel>.Filter.Eq(t => t.SessionId, fromSessionId),
                Builders<RefreshTokenModel>.Filter.Eq(t => t.IsRevoked, false)
            );
            var update = Builders<RefreshTokenModel>.Update.Set(t => t.SessionId, toSessionId);

            var result = await _dataAccess.UpdateManyAsync(collection, IamSchemas.RefreshTokenModel, filter, update, "RefreshTokenRepository.ReassignSessionAsync");
            return (int)(result?.ModifiedCount ?? 0);
        }

        public async Task<bool> DeleteAsync(string tokenId)
        {
            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.Eq(t => t.TokenId, tokenId);
            var update = Builders<RefreshTokenModel>.Update
                .Set(t => t.IsRevoked, true)
                .Set(t => t.RevokedAt, DateTime.UtcNow);

            var result = await _dataAccess.UpdateOneAsync(collection, IamSchemas.RefreshTokenModel, filter, update, "RefreshTokenRepository.DeleteAsync");
            return result?.ModifiedCount > 0;
        }

        public async Task<IEnumerable<RefreshTokenModel>> GetExpiredAsync()
        {
            var collection = GetDatabase().GetCollection<RefreshTokenModel>("IdpRefreshTokens");
            var filter = Builders<RefreshTokenModel>.Filter.Lt(t => t.AbsoluteExpiry, DateTime.UtcNow);
            return await _dataAccess.FindListAsync(collection, IamSchemas.RefreshTokenModel, filter, "RefreshTokenRepository.GetExpiredAsync");
        }
    }
}
