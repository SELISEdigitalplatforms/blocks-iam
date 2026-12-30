using Idp.DomainService.Oidc.Contracts;
using Authentication.DomainService.Dtos;
using Authentication.DomainService.Utilities;
using System.Text.Json;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Iam.DomainService.Dtos;
using Iam.DomainService.Services;
using Iam.DomainService.Utilities;
using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Oidc.Services
{
    /// <summary>
    /// IdP Session Service
    /// Implements OIDC multi-account SSO (single sign-on)
    /// Allows users to be logged in to multiple accounts under one session
    /// SOLID: Single Responsibility - session management only
    /// </summary>
    public interface IIdpSessionService
    {
        Task<string> CreateSessionAsync(string userId, string tenantId, string ipAddress);
        Task<IdpSessionModel> GetSessionAsync(string sessionId);
        Task<bool> AddAccountAsync(string sessionId, string userId, string tenantId, string displayName);
        Task<bool> SelectAccountAsync(string sessionId, string userId);
        Task<bool> RemoveAccountAsync(string sessionId, string userId, string? tenantId = null);
        Task<IEnumerable<IdpSessionAccount>> GetAccountsAsync(string sessionId);
        Task<bool> UpdateActivityAsync(string sessionId);
        Task<string?> RotateSessionAsync(string sessionId, string reason);
        Task<bool> RevokeSessionAsync(string sessionId, string reason);
        Task<bool> IsSessionActiveAsync(string sessionId);
        Task<IEnumerable<IdpSessionModel>> GetUserSessionsAsync(string userId, string tenantId);
        Task<string> ResolveOrCreateAsync(HttpContext? httpContext, string userId, string tenantId, string? ipAddress);
    }

    public sealed class IdpSessionService : IIdpSessionService
    {
        private readonly IIdpSessionRepository _sessionRepo;
        private readonly IAuthenticationDomainService _authenticationDomainService;
        private readonly IRefreshTokenRepository _refreshTokenRepo;
        private readonly ICacheClient _cacheClient;
        private readonly IUserActivityDispatcher _userActivityDispatcher;
        private readonly ITenants _tenants;
        private readonly ILogger<IdpSessionService> _logger;

        public IdpSessionService(
            IIdpSessionRepository sessionRepo,
            IAuthenticationDomainService authenticationDomainService,
            IRefreshTokenRepository refreshTokenRepo,
            ICacheClient cacheClient,
            IUserActivityDispatcher userActivityDispatcher,
            ITenants tenants,
            ILogger<IdpSessionService> logger)
        {
            _sessionRepo = sessionRepo;
            _authenticationDomainService = authenticationDomainService;
            _refreshTokenRepo = refreshTokenRepo;
            _cacheClient = cacheClient;
            _userActivityDispatcher = userActivityDispatcher;
            _tenants = tenants;
            _logger = logger;
        }

        /// <summary>
        /// Create new IdP session for user
        /// </summary>
        public async Task<string> CreateSessionAsync(string userId, string tenantId, string ipAddress)
        {
            try
            {
                var session = new IdpSessionModel
                {
                    SessionId = GenerateSessionId(),
                    TenantId = tenantId,
                    Accounts = new List<IdpSessionAccount>
                    {
                        new IdpSessionAccount
                        {
                            UserId = userId,
                            TenantId = tenantId,
                            LoginAt = DateTime.UtcNow
                        }
                    },
                    IpAddress = ipAddress,
                    CreatedAt = DateTime.UtcNow,
                    LastActivityAt = DateTime.UtcNow,
                    IdleExpiry = DateTime.UtcNow.Add(GetIdpSessionIdleTimeout()),
                    AbsoluteExpiry = DateTime.UtcNow.Add(GetIdpSessionAbsoluteTimeout())
                };

                await _sessionRepo.CreateAsync(session);
                _logger.LogInformation("IdP session created: {SessionFingerprint}, user: {UserId}", SecretLogMask.Fingerprint(session.SessionId), userId);
                await LogSessionEvent(SessionAuditEvents.SessionCreated, userId, session.SessionId);

                return session.SessionId;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error creating IdP session");
                throw;
            }
        }

        /// <summary>
        /// Get session details
        /// </summary>
        public async Task<IdpSessionModel> GetSessionAsync(string sessionId)
        {
            try
            {
                return await _sessionRepo.GetBySessionIdAsync(sessionId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting session: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                throw;
            }
        }

        /// <summary>
        /// Add new account to existing session (multi-account SSO)
        /// User can log in with different account and it gets added to same session
        /// </summary>
        public async Task<bool> AddAccountAsync(string sessionId, string userId, string tenantId, string displayName)
        {
            try
            {
                var session = await _sessionRepo.GetBySessionIdAsync(sessionId);
                if (session == null || session.RevokedAt.HasValue)
                {
                    _logger.LogWarning("Cannot add account to invalid/revoked session: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                    return false;
                }

                // Check if account already exists
                if (session.Accounts.Any(a => a.UserId == userId && a.TenantId == tenantId))
                {
                    _logger.LogInformation("Account already exists in session: {UserId}", userId);
                    return true;
                }

                var newAccount = new IdpSessionAccount
                {
                    UserId = userId,
                    TenantId = tenantId,
                    LoginAt = DateTime.UtcNow,
                    DisplayName = displayName ?? userId
                };

                var success = await _sessionRepo.AddAccountAsync(sessionId, newAccount);
                if (success)
                {
                    _logger.LogInformation("Account added to session: {SessionFingerprint}, user: {UserId}", SecretLogMask.Fingerprint(sessionId), userId);
                    await LogSessionEvent(SessionAuditEvents.AccountAdded, userId, sessionId);
                }

                return success;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error adding account to session: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                throw;
            }
        }

        /// <summary>
        /// Select which account to use in this session
        /// (For display purposes - determines which user's context to use)
        /// </summary>
        public async Task<bool> SelectAccountAsync(string sessionId, string userId)
        {
            try
            {
                var session = await _sessionRepo.GetBySessionIdAsync(sessionId);
                if (session == null)
                {
                    return false;
                }

                // Check account exists in session
                if (!session.Accounts.Any(a => a.UserId == userId))
                {
                    _logger.LogWarning("Account not found in session: {UserId}", LogText.Clean(userId));
                    return false;
                }

                // Update activity to set selected account
                var success = await _sessionRepo.UpdateActivityAsync(sessionId);
                if (success)
                {
                    _logger.LogInformation("Account selected in session: {SessionFingerprint}, user: {UserId}", SecretLogMask.Fingerprint(sessionId), LogText.Clean(userId));
                    await LogSessionEvent(SessionAuditEvents.AccountSelected, userId, sessionId);
                }

                return success;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error selecting account: {UserId}", LogText.Clean(userId));
                throw;
            }
        }

        /// <summary>
        /// Remove account from session
        /// </summary>
        public async Task<bool> RemoveAccountAsync(string sessionId, string userId, string? tenantId = null)
        {
            try
            {
                var session = await _sessionRepo.GetBySessionIdAsync(sessionId);
                if (session == null)
                {
                    return false;
                }

                var accountToRemove = session.Accounts.FirstOrDefault(a =>
                    string.Equals(a.UserId, userId, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(tenantId)
                        || string.Equals(a.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)));
                if (accountToRemove == null)
                {
                    return false;
                }

                // Remove just the requested account; delete session if that was the last account.
                bool success;
                if (session.Accounts.Count == 1)
                {
                    success = await _sessionRepo.DeleteAsync(sessionId);
                }
                else
                {
                    success = await _sessionRepo.RemoveAccountAsync(sessionId, accountToRemove.UserId, accountToRemove.TenantId);
                }

                if (success)
                {
                    _logger.LogInformation("Account removed from session: {SessionFingerprint}, user: {UserId}, tenant: {TenantId}", SecretLogMask.Fingerprint(sessionId), LogText.Clean(userId), accountToRemove.TenantId);
                    await LogSessionEvent(SessionAuditEvents.AccountRemoved, userId, sessionId);
                }

                return success;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error removing account from session: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                throw;
            }
        }

        /// <summary>
        /// Get all accounts in session
        /// </summary>
        public async Task<IEnumerable<IdpSessionAccount>> GetAccountsAsync(string sessionId)
        {
            try
            {
                var session = await _sessionRepo.GetBySessionIdAsync(sessionId);
                return session?.Accounts ?? new List<IdpSessionAccount>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting session accounts: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                throw;
            }
        }

        /// <summary>
        /// Update session activity (refresh idle timer)
        /// </summary>
        public async Task<bool> UpdateActivityAsync(string sessionId)
        {
            try
            {
                var session = await _sessionRepo.GetBySessionIdAsync(sessionId);
                if (session == null || session.RevokedAt.HasValue)
                {
                    return false;
                }

                if (session.IsExpired())
                {
                    _logger.LogInformation("Session expired, cannot update activity: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                    return false;
                }

                return await _sessionRepo.UpdateActivityAsync(sessionId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating session activity: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                throw;
            }
        }

        /// <summary>
        /// Re-points the refresh tokens of a rotated session at its new id, in MongoDB and in the
        /// refresh-token cache. Without this, every token minted before the rotation kept naming the
        /// soft-deleted row, so a logout driven by the token revoked a dead session and left the live
        /// one untouched. Cache updates are best-effort: MongoDB is the source of truth and readers
        /// fall back to it on a miss.
        /// </summary>
        private async Task MigrateRefreshTokensAsync(string fromSessionId, string toSessionId)
        {
            var activeTokens = await _refreshTokenRepo.GetActiveTokensBySessionIdAsync(fromSessionId)
                ?? Array.Empty<RefreshTokenModel>();

            await _refreshTokenRepo.ReassignSessionAsync(fromSessionId, toSessionId);

            foreach (var tokenId in activeTokens.Select(token => token.TokenId))
            {
                if (string.IsNullOrWhiteSpace(tokenId))
                {
                    continue;
                }

                try
                {
                    var cached = await _cacheClient.GetStringValueAsync(tokenId);
                    if (string.IsNullOrWhiteSpace(cached))
                    {
                        continue;
                    }

                    var entry = JsonSerializer.Deserialize<RefreshTokenCache>(cached);
                    if (entry == null)
                    {
                        continue;
                    }

                    entry.SessionId = toSessionId;

                    // Same rule as the mint: the sliding window, never past the lineage's absolute cap.
                    // An entry whose remaining lifetime cannot be established is evicted instead of
                    // rewritten with a guessed TTL; readers fall back to MongoDB on a miss.
                    var ttlSeconds = RemainingCacheTtlSeconds(entry, DateTime.UtcNow);
                    if (ttlSeconds <= 0)
                    {
                        await _cacheClient.RemoveKeyAsync(tokenId);
                        continue;
                    }

                    await _cacheClient.AddStringValueAsync(tokenId, JsonSerializer.Serialize(entry), ttlSeconds);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not re-point cached refresh token {TokenFingerprint} from session {FromSessionFingerprint} to {ToSessionFingerprint}", SecretLogMask.Fingerprint(tokenId), SecretLogMask.Fingerprint(fromSessionId), SecretLogMask.Fingerprint(toSessionId));
                }
            }
        }

        private static int RemainingCacheTtlSeconds(RefreshTokenCache entry, DateTime now)
        {
            var deadlines = new[] { entry.ExpiresUtc, entry.AbsoluteExpiresUtc }
                .Where(d => d != default)
                .ToList();

            if (deadlines.Count == 0)
            {
                return 0;
            }

            var remaining = (deadlines.Min() - now).TotalSeconds;
            return remaining <= 0 ? 0 : (int)Math.Max(1, Math.Ceiling(remaining));
        }

        /// <summary>
        /// Rotate session ID while preserving accounts and expiration windows.
        /// </summary>
        public async Task<string?> RotateSessionAsync(string sessionId, string reason)
        {
            try
            {
                var session = await _sessionRepo.GetBySessionIdAsync(sessionId);
                if (session == null || session.RevokedAt.HasValue || session.IsExpired())
                {
                    return null;
                }

                var rotated = new IdpSessionModel
                {
                    SessionId = GenerateSessionId(),
                    TenantId = session.TenantId,
                    Accounts = session.Accounts,
                    IpAddress = session.IpAddress,
                    CreatedAt = session.CreatedAt,
                    LastActivityAt = DateTime.UtcNow,
                    IdleExpiry = DateTime.UtcNow.Add(GetIdpSessionIdleTimeout()),
                    AbsoluteExpiry = session.AbsoluteExpiry
                };

                await _sessionRepo.CreateAsync(rotated);
                await MigrateRefreshTokensAsync(sessionId, rotated.SessionId);
                await _sessionRepo.DeleteAsync(sessionId);

                foreach (var account in rotated.Accounts)
                {
                    await LogSessionEvent(SessionAuditEvents.SessionRotated, account.UserId, rotated.SessionId, reason);
                }

                return rotated.SessionId;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error rotating session: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                throw;
            }
        }

        /// <summary>
        /// Revoke session (logout from all accounts)
        /// Cascade-revokes all refresh tokens under this IdP session.
        /// </summary>
        public async Task<bool> RevokeSessionAsync(string sessionId, string reason)
        {
            try
            {
                var session = await _sessionRepo.GetBySessionIdAsync(sessionId);
                if (session == null)
                {
                    return false;
                }

                var activeTokens = await _refreshTokenRepo.GetActiveTokensBySessionIdAsync(sessionId);
                var tokenIds = activeTokens
                    .Select(t => t.TokenId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                await _refreshTokenRepo.RevokeAllBySessionIdAsync(sessionId, $"session_revoked:{reason}");

                foreach (var tokenId in tokenIds)
                {
                    await _cacheClient.RemoveKeyAsync(tokenId);
                }

                var success = await _sessionRepo.DeleteAsync(sessionId);
                if (success)
                {
                    _logger.LogInformation("Session revoked: {SessionFingerprint}, reason: {Reason}", SecretLogMask.Fingerprint(sessionId), LogText.Clean(reason));

                    // Log for each account in session
                    foreach (var account in session.Accounts)
                    {
                        await LogSessionEvent(SessionAuditEvents.SessionRevoked, account.UserId, sessionId, reason);
                    }
                }

                return success;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error revoking session: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                throw;
            }
        }

        /// <summary>
        /// Resolve the current IdP session id from the request cookie, or create a new session
        /// (and write the cookie). Single entry point used by both OIDC and OAuth token flows.
        /// </summary>
        public async Task<string> ResolveOrCreateAsync(HttpContext? httpContext, string userId, string tenantId, string? ipAddress)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(tenantId))
            {
                throw new ArgumentException("userId and tenantId are required to resolve an IdP session.");
            }

            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(tenantId);
            var fromCookie = httpContext?.Request?.Cookies[cookieKey];
            if (!string.IsNullOrWhiteSpace(fromCookie))
            {
                var existing = await _sessionRepo.GetBySessionIdAsync(fromCookie);
                if (existing != null && !existing.RevokedAt.HasValue && !existing.IsExpired())
                {
                    var accountExists = existing.Accounts.Any(a =>
                        string.Equals(a.UserId, userId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(a.TenantId, tenantId, StringComparison.OrdinalIgnoreCase));

                    if (!accountExists)
                    {
                        await _sessionRepo.AddAccountAsync(fromCookie, new IdpSessionAccount
                        {
                            UserId = userId,
                            TenantId = tenantId,
                            LoginAt = DateTime.UtcNow
                        });
                    }
                    else
                    {
                        await _sessionRepo.UpdateActivityAsync(fromCookie);
                    }

                    return fromCookie;
                }
            }

            var session = new IdpSessionModel
            {
                SessionId = Guid.NewGuid().ToString("n"),
                TenantId = tenantId,
                Accounts = new List<IdpSessionAccount>
                {
                    new IdpSessionAccount
                    {
                        UserId = userId,
                        TenantId = tenantId,
                        LoginAt = DateTime.UtcNow
                    }
                },
                IpAddress = ipAddress,
                CreatedAt = DateTime.UtcNow,
                LastActivityAt = DateTime.UtcNow,
                IdleExpiry = DateTime.UtcNow.Add(GetIdpSessionIdleTimeout()),
                AbsoluteExpiry = DateTime.UtcNow.AddDays(IdpConstants.IdpSessionCookieTtlDays)
            };

            var newId = await _sessionRepo.CreateAsync(session);
            _logger.LogInformation("IdP session created via ResolveOrCreate: {SessionFingerprint}, user: {UserId}", SecretLogMask.Fingerprint(newId), userId);
            await LogSessionEvent(SessionAuditEvents.SessionCreated, userId, newId);

            if (httpContext?.Response != null)
            {
                IdpSessionCookie.Append(
                    httpContext.Request,
                    httpContext.Response,
                    _tenants.GetTenantByID(tenantId),
                    tenantId,
                    newId,
                    DateTime.UtcNow.AddDays(IdpConstants.IdpSessionCookieTtlDays));
            }

            return newId;
        }

        /// <summary>
        /// Check if session is still active
        /// </summary>
        public async Task<bool> IsSessionActiveAsync(string sessionId)
        {
            try
            {
                var session = await _sessionRepo.GetBySessionIdAsync(sessionId);
                if (session == null || session.RevokedAt.HasValue)
                {
                    return false;
                }

                return !session.IsExpired();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking session activity: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                throw;
            }
        }

        /// <summary>
        /// Get all active sessions for a user
        /// </summary>
        public async Task<IEnumerable<IdpSessionModel>> GetUserSessionsAsync(string userId, string tenantId)
        {
            try
            {
                return await _sessionRepo.GetByUserAsync(userId, tenantId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error getting user sessions: {userId}");
                throw;
            }
        }

        // Helper methods
        private string GenerateSessionId()
        {
            byte[] buffer = new byte[32];
            System.Security.Cryptography.RandomNumberGenerator.Fill(buffer);
            return Convert.ToBase64String(buffer).Replace("/", "_").Replace("+", "-");
        }

        private async Task LogSessionEvent(string eventType, string userId, string sessionId, string details = null)
        {
            try
            {
                var category = eventType switch
                {
                    SessionAuditEvents.SessionCreated => UserActivityCategory.Auth,
                    SessionAuditEvents.SessionRevoked => UserActivityCategory.Auth,
                    SessionAuditEvents.SessionRotated => UserActivityCategory.Auth,
                    _ => UserActivityCategory.Audit
                };

                await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
                {
                    UserId = userId,
                    Category = category,
                    Event = eventType == SessionAuditEvents.SessionCreated ? "IDP_SESSION_STARTED"
                        : eventType == SessionAuditEvents.SessionRevoked ? "IDP_SESSION_ENDED"
                        : eventType == SessionAuditEvents.SessionRotated ? "IDP_SESSION_ROTATED"
                        : eventType,
                    Source = "auth-idp-session",
                    Severity = eventType == SessionAuditEvents.SessionRevoked ? "medium" : "info",
                    Outcome = IdpConstants.StatusSuccess,
                    ReasonCode = details,
                    SessionId = sessionId
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error logging session event: {eventType}");
            }
        }

        private static TimeSpan GetIdpSessionIdleTimeout()
        {
            return SessionTimeoutConfig.GetIdleTimeout();
        }

        private static TimeSpan GetIdpSessionAbsoluteTimeout()
        {
            return SessionTimeoutConfig.GetAbsoluteTimeoutDays();
        }
    }
}

