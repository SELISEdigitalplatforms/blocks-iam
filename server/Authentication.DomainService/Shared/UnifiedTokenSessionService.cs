using System.Text.Json;
using Authentication.DomainService.Services;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.Entities;
using Authentication.DomainService.Oidc.Services;
using Iam.DomainService.Utilities;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Authentication.DomainService.Dtos;

using Iam.DomainService.Entities;
using Iam.DomainService.Dtos;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Shared.Services;
using Authentication.DomainService.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Shared
{
    /// <summary>The refresh token a rotation replaces, with its cached session when one was found. <see cref="None"/> for a first sign-in.</summary>
    public readonly record struct RefreshTokenPredecessor(string? Token, RefreshTokenCache? Cache)
    {
        public static RefreshTokenPredecessor None => default;
    }

    public sealed class UnifiedTokenSessionService
    {
        internal const string SupersededByRotationReason = "superseded_by_rotation";
        internal const string SupersededByImpersonationReason = "superseded_by_impersonation";
        internal const string SupersededByLoginReason = "superseded_by_login";

        /// <summary>
        /// Why a rotation replaced its predecessor. Impersonation start, stop and switch move the lineage
        /// to another tenant or organization, so they are recorded apart from a plain refresh: a refresh
        /// replaying the predecessor must not be handed the moved session (see RefreshSessionResolver).
        /// </summary>
        private static string SupersededReasonFor(TokenRequest tokenRequest)
            => string.Equals(tokenRequest.GrantType, GrantTypes.ImpersonationCloud, StringComparison.Ordinal)
                ? SupersededByImpersonationReason
                : SupersededByRotationReason;

        /// <summary>A lost claim can arrive before the winner has stored its successor: up to ~200 ms of short waits.</summary>
        private const int LostClaimSuccessorChecks = 5;
        private static readonly TimeSpan LostClaimSuccessorDelay = TimeSpan.FromMilliseconds(50);

        private static readonly Action<ILogger, string, string, string, string, Exception?> LogClientMismatch =
            LoggerMessage.Define<string, string, string, string>(
                LogLevel.Warning,
                new EventId(6240, "RefreshTokenClientMismatch"),
                "Refresh token rotation kept the lineage client instead of the requested one. reason=client_mismatch refreshTokenSessionId={RefreshTokenSessionId} tokenFingerprint={TokenFingerprint} lineageClientId={LineageClientId} requestedClientId={RequestedClientId}");

        private readonly ICacheClient _cacheClient;
        private readonly IAuthenticationDomainService _authenticationDomainService;
        private readonly IRefreshTokenRepository _refreshTokenRepository;
        private readonly IUserActivityDispatcher _userActivityDispatcher;
        private readonly IIdpSessionService _idpSessionService;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IUserRepository _userRepository;
        private readonly ILogger<UnifiedTokenSessionService> _logger;
        private readonly IOidcClientTokenLifetimeService? _clientTokenLifetimes;
        private readonly IRefreshSessionResolver? _refreshSessionResolver;

        public UnifiedTokenSessionService(
            ICacheClient cacheClient,
            IAuthenticationDomainService authenticationDomainService,
            IRefreshTokenRepository refreshTokenRepository,
            IUserActivityDispatcher userActivityDispatcher,
            IIdpSessionService idpSessionService,
            IHttpContextAccessor httpContextAccessor,
            IUserRepository userRepository,
            ILogger<UnifiedTokenSessionService> logger,
            IOidcClientTokenLifetimeService? clientTokenLifetimes = null,
            IRefreshSessionResolver? refreshSessionResolver = null)
        {
            _clientTokenLifetimes = clientTokenLifetimes;
            _refreshSessionResolver = refreshSessionResolver;
            _cacheClient = cacheClient;
            _authenticationDomainService = authenticationDomainService;
            _refreshTokenRepository = refreshTokenRepository;
            _userActivityDispatcher = userActivityDispatcher;
            _idpSessionService = idpSessionService;
            _httpContextAccessor = httpContextAccessor;
            _userRepository = userRepository;
            _logger = logger;
        }

        public async Task<(string RefreshToken, DateTime SlidingExpiry, DateTime AbsoluteExpiry, string RefreshTokenSessionId)> CreateOrRotateRefreshToken(
            RefreshTokenPredecessor previousToken,
            TokenRequest tokenRequest,
            IdentityConfiguration authenticationConfiguration,
            Tenant tenant,
            User user,
            IEnumerable<string> visitorsIpAddresses,
            bool impersoanted)
        {
            var oldRefreshToken = previousToken.Token;
            var oldRefreshTokenCache = previousToken.Cache;
            var now = DateTime.UtcNow;
            string refreshTokenId = Guid.NewGuid().ToString("N");
            DateTime? inheritedAbsoluteExpiry = null;

            var isRotation = !string.IsNullOrWhiteSpace(oldRefreshToken);
            string refreshTokenSessionId = refreshTokenId;
            string? successorClientId = tokenRequest.ClientId;

            PreserveLinkAuthenticationOnRotation(isRotation, oldRefreshTokenCache, tokenRequest);

            if (isRotation)
            {
                // Rotation inherits the lineage and its cap. A rotation that cannot find its predecessor
                // must fail rather than silently start a new lineage — starting one re-anchors the
                // absolute cap, which is the defect this enforcement exists to close.
                var predecessor = await ResolvePredecessorAsync(oldRefreshToken!, oldRefreshTokenCache);
                if (predecessor == null)
                {
                    _logger.LogWarning(
                        "Refresh token rotation aborted: predecessor {TokenFingerprint} is present in neither the cache nor the store. reason=predecessor_unresolvable",
                        Fingerprint(oldRefreshToken!));
                    return (string.Empty, default, default, string.Empty);
                }

                refreshTokenSessionId = predecessor.Value.RefreshTokenSessionId;
                inheritedAbsoluteExpiry = predecessor.Value.AbsoluteExpiry;
                successorClientId = ResolveSuccessorClientId(
                    predecessor.Value.ClientId,
                    tokenRequest.ClientId,
                    refreshTokenSessionId,
                    oldRefreshToken!);
            }

            // The lineage's client decides the lifetimes when it has its own set; otherwise the project
            // configuration instance is used unchanged. A rotation never re-anchors the absolute cap.
            var effectiveConfiguration = _clientTokenLifetimes == null
                ? authenticationConfiguration
                : await _clientTokenLifetimes.ApplyAsync(authenticationConfiguration, successorClientId);
            var (refreshTokenLifetime, absoluteLifetime) =
                RefreshTokenLifetimeResolver.Resolve(effectiveConfiguration, _logger);

            DateTime refreshTokenExpireOn = now.AddMinutes(refreshTokenLifetime);
            DateTime absoluteRefreshTokenExpireOn = inheritedAbsoluteExpiry ?? now.AddMinutes(absoluteLifetime);

            var httpContext = _httpContextAccessor.HttpContext;
            var userAgent = !string.IsNullOrWhiteSpace(tokenRequest.SignInUserAgent)
                ? tokenRequest.SignInUserAgent
                : tokenRequest.Request?.Headers != null && tokenRequest.Request.Headers.ContainsKey("User-Agent")
                    ? tokenRequest.Request.Headers["User-Agent"].ToString()
                    : string.Empty;
            var deviceInformation = _authenticationDomainService.GetDeviceInfo(userAgent);
            var ipAddress = string.Join(",", visitorsIpAddresses);

            // Resolve/create IdP session. The cookie is written by the helper when a new id is minted.
            var explicitSessionId = !string.IsNullOrWhiteSpace(tokenRequest.IdpSessionId) ? tokenRequest.IdpSessionId : null;
            string sessionId;
            if (!string.IsNullOrWhiteSpace(explicitSessionId))
            {
                sessionId = explicitSessionId!;
            }
            else
            {
                sessionId = await _idpSessionService.ResolveOrCreateAsync(
                    httpContext,
                    user.ItemId ?? string.Empty,
                    tenant.TenantId,
                    httpContext?.Connection?.RemoteIpAddress?.ToString());
            }

            var refreshTokenCache = new RefreshTokenCache
            {
                RefreshToken = refreshTokenId,
                TenantId = tenant.TenantId,
                OrganizationId = tokenRequest.OrganizationId,
                ClientId = successorClientId,
                SessionId = sessionId,
                RefreshTokenSessionId = refreshTokenSessionId,
                IssuedUtc = now,
                ExpiresUtc = refreshTokenExpireOn,
                AbsoluteExpiresUtc = absoluteRefreshTokenExpireOn,
                IpAddresses = ipAddress,
                UserId = user.ItemId ?? string.Empty,
                RememberMe = tokenRequest.RememberMe,
                TokenVersion = user.TokenVersion,
                RememberMeIssuedUtc = tokenRequest.RememberMe ? now : null,
                RememberMeExpiresUtc = tokenRequest.RememberMe ? absoluteRefreshTokenExpireOn : null,
                Scope = tokenRequest.Scope,
                Impersonated = impersoanted,
                ImpersonationId = tokenRequest.ImpersonationSessionId,
                IsLinkAuthentication = tokenRequest.IsLinkAuthentication,
                RestrictedRoles = tokenRequest.RestrictedRoles?.ToList() ?? [],
                RestrictedPermissions = tokenRequest.RestrictedPermissions?.ToList() ?? [],
                Amr = tokenRequest.Amr?.ToList() ?? [],
                Audience = tokenRequest.Audience
            };

            var refreshTokenModel = new Blocks.Genesis.Entities.Iam.RefreshTokenModel
            {
                TokenId = refreshTokenCache.RefreshToken!,
                UserId = refreshTokenCache.UserId!,
                TenantId = refreshTokenCache.TenantId!,
                OrganizationId = refreshTokenCache.OrganizationId,
                ClientId = refreshTokenCache.ClientId!,
                SessionId = refreshTokenCache.SessionId,
                RefreshTokenSessionId = refreshTokenSessionId,
                Scope = refreshTokenCache.Scope,
                GrantType = tokenRequest.GrantType,
                DeviceInformation = deviceInformation,
                SlidingExpiry = refreshTokenCache.ExpiresUtc,
                AbsoluteExpiry = refreshTokenCache.AbsoluteExpiresUtc,
                IssuedUtc = refreshTokenCache.IssuedUtc,
                IpAddress = refreshTokenCache.IpAddresses,
                IsRevoked = false,
                Impersonated = impersoanted,
                ImpersonationId = tokenRequest.ImpersonationSessionId,
                UserAgent = userAgent,
                IsLinkAuthentication = tokenRequest.IsLinkAuthentication,
                RestrictedRoles = tokenRequest.RestrictedRoles?.ToList() ?? [],
                RestrictedPermissions = tokenRequest.RestrictedPermissions?.ToList() ?? [],
                Amr = tokenRequest.Amr?.ToList() ?? [],
                Audience = tokenRequest.Audience
            };

            // One atomic claim decides which concurrent rotation may mint, so the lineage cannot fork.
            if (isRotation && !await _refreshTokenRepository.TryClaimForRotationAsync(oldRefreshToken!, refreshTokenId, SupersededReasonFor(tokenRequest)))
            {
                return await ResolveLostRotationClaimAsync(oldRefreshToken!, tokenRequest, authenticationConfiguration);
            }

            // Persist to MongoDB. Validation in CreateAsync rejects empty TokenId/UserId/TenantId/ClientId/SessionId.
            await PersistSuccessorAsync(refreshTokenModel, isRotation ? oldRefreshToken : null);

            // Persist to Redis cache. The TTL never reaches past the lineage's cap, so no cached entry
            // can outlive the session it belongs to.
            var cacheTtlSeconds = RefreshTokenLifetimeResolver.ResolveCacheTtlSeconds(
                refreshTokenLifetime,
                absoluteRefreshTokenExpireOn,
                now);
            await _cacheClient.AddStringValueAsync(refreshTokenCache.RefreshToken!, JsonSerializer.Serialize(refreshTokenCache), cacheTtlSeconds);

            // First-issue user-login counters update (replaces the old RefreshTokenWorkerService async path).
            // Rotation — including impersonate start/stop and switch-organization — never runs this.
            if (!isRotation)
            {
                await UpdateUserByLoginInfoAsync(user.ItemId ?? string.Empty, deviceInformation);

                // Logging in again overwrites the single refresh cookie, so the previous lineage would
                // otherwise stay usable while held by no browser. Superseding runs after the new token is
                // persisted, so a failure here can never leave the user without a session.
                await SupersedePreviousLoginLineagesAsync(refreshTokenModel, refreshTokenSessionId);
            }

            await SendTokenActivityEventAsync(
                newRefreshToken: refreshTokenCache,
                oldRefreshTokenId: oldRefreshToken,
                tokenRequest: tokenRequest,
                tenant: tenant,
                user: user,
                impersoanted: impersoanted);

            if (isRotation)
            {
                await _cacheClient.RemoveKeyAsync(oldRefreshToken!);
                if (oldRefreshTokenCache != null)
                {
                    await SendSupersededTokenActivityEventAsync(oldRefreshTokenCache, tokenRequest, impersoanted);
                }
            }

            return (refreshTokenId, refreshTokenExpireOn, absoluteRefreshTokenExpireOn, refreshTokenSessionId);
        }

        /// <summary>A failed store releases the claim, so the presented token keeps working.</summary>
        private async Task PersistSuccessorAsync(Blocks.Genesis.Entities.Iam.RefreshTokenModel successor, string? claimedPredecessor)
        {
            try
            {
                await _refreshTokenRepository.CreateAsync(successor);
            }
            catch (Exception) when (!string.IsNullOrWhiteSpace(claimedPredecessor))
            {
                await _refreshTokenRepository.ReleaseRotationClaimAsync(claimedPredecessor!, successor.TokenId);
                throw;
            }
        }

        /// <summary>
        /// Another rotation won: mint nothing and resolve the token again like a grace-window replay (outside
        /// grace that is reuse). Only a plain refresh takes the successor; other grants change context, so they fail.
        /// </summary>
        private async Task<(string RefreshToken, DateTime SlidingExpiry, DateTime AbsoluteExpiry, string RefreshTokenSessionId)> ResolveLostRotationClaimAsync(
            string presentedToken,
            TokenRequest tokenRequest,
            IdentityConfiguration configuration)
        {
            // Revoked now, so its cache entry must not answer for it again.
            await _cacheClient.RemoveKeyAsync(presentedToken);

            var resolution = await ResolveAfterLostClaimAsync(presentedToken, configuration);
            var successor = resolution.Session;
            var isRefreshGrant = string.Equals(tokenRequest.GrantType, GrantTypes.RefreshToken, StringComparison.Ordinal);
            var handBack = successor != null
                           && !string.IsNullOrWhiteSpace(successor.RefreshToken)
                           && !string.Equals(successor.RefreshToken, presentedToken, StringComparison.Ordinal)
                           && isRefreshGrant;

            // A refresh that lost to an impersonation change: the winner moved the session, so there is
            // nothing in this caller's tenant to hand back. Reported as such rather than as an invalid token,
            // so the client can look at its cookie before signing the user out.
            tokenRequest.SessionChanged = resolution.SessionChanged;

            _logger.LogInformation(
                "Refresh token rotation lost the claim on its predecessor. reason=rotation_claim_lost tokenFingerprint={TokenFingerprint} refreshGrant={RefreshGrant} successorReturned={SuccessorReturned}",
                Fingerprint(presentedToken),
                isRefreshGrant,
                handBack);

            if (!handBack)
            {
                return (string.Empty, default, default, string.Empty);
            }

            return (successor!.RefreshToken!, successor.ExpiresUtc, successor.AbsoluteExpiresUtc, successor.RefreshTokenSessionId ?? string.Empty);
        }

        private async Task<RefreshSessionResolution> ResolveAfterLostClaimAsync(string presentedToken, IdentityConfiguration configuration)
        {
            if (_refreshSessionResolver == null)
            {
                return RefreshSessionResolution.None;
            }

            await WaitForWinningSuccessorAsync(presentedToken);
            return await _refreshSessionResolver.ResolveRefreshSessionAsync(presentedToken, configuration, followImpersonationTransitions: false);
        }

        /// <summary>Waits for the winner's successor so the grace chain reaches it and reuse handling revokes it too.</summary>
        private async Task WaitForWinningSuccessorAsync(string presentedToken)
        {
            var predecessor = await _refreshTokenRepository.GetByTokenIdAsync(presentedToken);
            var successorId = predecessor?.SupersededByTokenId;
            if (string.IsNullOrWhiteSpace(successorId))
            {
                return;
            }

            for (var attempt = 0; attempt < LostClaimSuccessorChecks; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(LostClaimSuccessorDelay);
                }

                if (await _refreshTokenRepository.GetByTokenIdAsync(successorId!) != null)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Resolves the lineage id, absolute expiry and OIDC client a rotation must inherit. Redis answers
        /// when it can; MongoDB is the system of record and decides when it cannot. A predecessor written
        /// before lineage tracking shipped is read as a lineage of one keyed by its own token id.
        /// </summary>
        private async Task<(string RefreshTokenSessionId, DateTime AbsoluteExpiry, string? ClientId)?> ResolvePredecessorAsync(
            string oldRefreshToken,
            RefreshTokenCache? oldRefreshTokenCache)
        {
            if (oldRefreshTokenCache != null && oldRefreshTokenCache.AbsoluteExpiresUtc != default)
            {
                var lineageFromCache = string.IsNullOrWhiteSpace(oldRefreshTokenCache.RefreshTokenSessionId)
                    ? (oldRefreshTokenCache.RefreshToken ?? oldRefreshToken)
                    : oldRefreshTokenCache.RefreshTokenSessionId!;
                return (lineageFromCache, oldRefreshTokenCache.AbsoluteExpiresUtc, oldRefreshTokenCache.ClientId);
            }

            var persisted = await _refreshTokenRepository.GetByTokenIdAsync(oldRefreshToken);
            if (persisted == null)
            {
                return null;
            }

            return (persisted.EffectiveRefreshTokenSessionId, persisted.AbsoluteExpiry, persisted.ClientId);
        }

        /// <summary>
        /// A lineage belongs to one OIDC client for its whole life. Rotation grants that do not speak for a
        /// client (switch-organization, /auth/refresh) used to store an empty client on the successor, after
        /// which /oidc/token refused the lineage as invalid_client and the browser was signed out. The
        /// predecessor's client therefore wins; the request's client is used only for a lineage that never
        /// had one, which is today's behaviour and does not repair a lineage already stored empty.
        /// </summary>
        private string? ResolveSuccessorClientId(
            string? lineageClientId,
            string? requestedClientId,
            string refreshTokenSessionId,
            string oldRefreshToken)
        {
            if (string.IsNullOrWhiteSpace(lineageClientId))
            {
                return requestedClientId;
            }

            if (!string.IsNullOrWhiteSpace(requestedClientId)
                && !string.Equals(lineageClientId, requestedClientId, StringComparison.Ordinal))
            {
                LogClientMismatch(
                    _logger,
                    refreshTokenSessionId,
                    TokenPrefix(oldRefreshToken),
                    lineageClientId,
                    requestedClientId!,
                    null);
            }

            return lineageClientId;
        }

        /// <summary>At most the first 8 characters of a token id: enough to correlate, never the token.</summary>
        private static string TokenPrefix(string token)
        {
            const int visibleLength = 8;
            return token.Length <= visibleLength ? token : token[..visibleLength];
        }

        /// <summary>
        /// Ends the lineages a previous login in this same browser and application left behind. Scoped to
        /// SessionId + UserId + ClientId so a second account, another Blocks application and another
        /// device are all untouched. Bookkeeping only: a failure is logged and swallowed, because failing
        /// an otherwise valid login is the worse outcome.
        /// </summary>
        private async Task SupersedePreviousLoginLineagesAsync(
            Blocks.Genesis.Entities.Iam.RefreshTokenModel newToken,
            string refreshTokenSessionId)
        {
            try
            {
                var revokedCount = await _refreshTokenRepository.RevokeSupersededLoginLineagesAsync(
                    newToken.SessionId ?? string.Empty,
                    newToken.UserId,
                    newToken.ClientId ?? string.Empty,
                    refreshTokenSessionId,
                    SupersededByLoginReason);

                _logger.LogInformation(
                    "Refresh token lineages superseded by login. reason={Reason} sessionFingerprint={SessionFingerprint} userId={UserId} clientId={ClientId} newRefreshTokenSessionId={NewRefreshTokenSessionId} revokedCount={RevokedCount}",
                    SupersededByLoginReason,
                    SecretLogMask.Fingerprint(newToken.SessionId),
                    LogText.Clean(newToken.UserId),
                    LogText.Clean(newToken.ClientId),
                    LogText.Clean(refreshTokenSessionId),
                    revokedCount);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to supersede previous refresh-token lineages for user {UserId}, session {SessionFingerprint}. The login itself succeeded.",
                    newToken.UserId,
                    SecretLogMask.Fingerprint(newToken.SessionId));
            }
        }

        private static string Fingerprint(string token)
        {
            const int visibleLength = 8;
            return token.Length <= visibleLength ? LogText.Clean(token)! : LogText.Clean(token[..visibleLength]) + "...";
        }

        private async Task UpdateUserByLoginInfoAsync(string userId, DeviceInformation deviceInformation)
        {
            try
            {
                // One atomic $inc rather than read-increment-replace. The old shape lost a login
                // whenever two writes to the same user overlapped, and a whole-document replace also
                // reverted whatever another request had changed in between.
                var recorded = await _userRepository.RecordSuccessfulLoginAsync(
                    userId,
                    JsonSerializer.Serialize(deviceInformation),
                    DateTime.UtcNow);

                if (!recorded)
                {
                    _logger.LogError("User not found by this user id: {Id}", userId);
                    return;
                }

                _logger.LogInformation("User login info updated for {UserId}", userId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update user login info for {UserId}", userId);
            }
        }

        private async Task SendTokenActivityEventAsync(
            RefreshTokenCache newRefreshToken,
            string? oldRefreshTokenId,
            TokenRequest tokenRequest,
            Tenant tenant,
            User user,
            bool impersoanted)
        {
            try
            {
                var isRotation = !string.IsNullOrWhiteSpace(oldRefreshTokenId);
                var eventType = isRotation
                    ? LoginAuditEvents.RefreshTokenRotated
                    : LoginAuditEvents.RefreshTokenIssued;

                var userAgent = tokenRequest.Request?.Headers != null && tokenRequest.Request.Headers.ContainsKey("User-Agent")
                    ? tokenRequest.Request.Headers["User-Agent"].ToString()
                    : string.Empty;

                await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
                {
                    UserId = user.ItemId ?? string.Empty,
                    TenantId = tenant.TenantId,
                    ClientId = tokenRequest.ClientId,
                    Category = UserActivityCategory.Auth,
                    Event = eventType,
                    Source = "auth-refresh-token",
                    Severity = "low",
                    Outcome = IdpConstants.StatusSuccess,
                    SessionId = newRefreshToken.SessionId,
                    Context = new ActivityContext
                    {
                        IpAddress = newRefreshToken.IpAddresses,
                        UserAgent = userAgent,
                        DeviceInformation = _authenticationDomainService.GetDeviceInfo(userAgent)
                    },
                    Metadata = new Dictionary<string, string>
                    {
                        { "grantType", tokenRequest.GrantType ?? string.Empty },
                        { "tokenId", newRefreshToken.RefreshToken ?? string.Empty },
                        { "expiresUtc", newRefreshToken.ExpiresUtc.ToString("o") },
                        { "impersonated", impersoanted ? "true" : "false" },
                        { "supersededTokenId", oldRefreshTokenId ?? string.Empty },
                        { "reason", isRotation ? "rotation" : "initial_issue" }
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to publish refresh-token UserActivity event for user {UserId}", user.ItemId);
            }
        }

        private async Task SendSupersededTokenActivityEventAsync(
            RefreshTokenCache oldRefreshTokenCache,
            TokenRequest tokenRequest,
            bool impersoanted)
        {
            try
            {
                var userAgent = tokenRequest.Request?.Headers != null && tokenRequest.Request.Headers.ContainsKey("User-Agent")
                    ? tokenRequest.Request.Headers["User-Agent"].ToString()
                    : string.Empty;

                await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
                {
                    UserId = oldRefreshTokenCache.UserId ?? string.Empty,
                    TenantId = oldRefreshTokenCache.TenantId,
                    ClientId = oldRefreshTokenCache.ClientId,
                    Category = UserActivityCategory.Auth,
                    Event = LoginAuditEvents.RefreshTokenSuperseded,
                    Source = "auth-refresh-token",
                    Severity = "low",
                    Outcome = IdpConstants.StatusSuccess,
                    SessionId = oldRefreshTokenCache.SessionId,
                    Context = new ActivityContext
                    {
                        IpAddress = oldRefreshTokenCache.IpAddresses,
                        UserAgent = userAgent,
                        DeviceInformation = _authenticationDomainService.GetDeviceInfo(userAgent)
                    },
                    Metadata = new Dictionary<string, string>
                    {
                        { "grantType", tokenRequest.GrantType ?? string.Empty },
                        { "tokenId", oldRefreshTokenCache.RefreshToken ?? string.Empty },
                        { "impersonated", impersoanted ? "true" : "false" },
                        { "reason", SupersededReasonFor(tokenRequest) }
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to publish refresh-token superseded UserActivity event for user {UserId}", oldRefreshTokenCache.UserId);
            }
        }

        public async Task RevokeRefreshToken(string refreshToken)
        {
            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                return;
            }

            await _cacheClient.RemoveKeyAsync(refreshToken);
            await _refreshTokenRepository.DeleteAsync(refreshToken);
        }

        private static void PreserveLinkAuthenticationOnRotation(
            bool isRotation,
            RefreshTokenCache? oldRefreshTokenCache,
            TokenRequest tokenRequest)
        {
            if (!isRotation || oldRefreshTokenCache is not { IsLinkAuthentication: true })
            {
                return;
            }

            tokenRequest.IsLinkAuthentication = true;
            tokenRequest.RestrictedRoles = oldRefreshTokenCache.RestrictedRoles?.ToList() ?? [];
            tokenRequest.RestrictedPermissions = oldRefreshTokenCache.RestrictedPermissions?.ToList() ?? [];
            tokenRequest.Amr = oldRefreshTokenCache.Amr?.ToList() ?? ["link"];

            // Audience is deliberately not restored. It now comes from the tenant on every
            // mint, and a refresh token stored before that change still holds the old
            // client-narrowed value -- carrying it forward would re-narrow the rotated token
            // and break the session the rotation was meant to keep alive.
        }
    }
}
