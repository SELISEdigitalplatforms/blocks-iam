using Authentication.DomainService.Dtos;
using Authentication.DomainService.Authentication.EmailDomainRouting;
using Authentication.DomainService.Authentication.RequestModel;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.Utilities;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.Dtos;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.ResponseModel;
using Iam.DomainService.Dtos;
using Iam.DomainService.Services;
using Iam.DomainService.Utilities;
using Idp.DomainService.Oidc.Contracts;
using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Bson;
using MongoDB.Driver;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Authentication
{
    public sealed class AuthenticationService : IAuthenticationService
    {
        private readonly ILogger<AuthenticationService> _logger;
        private readonly ICacheClient _cacheClient;
        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly IAuthenticationDomainService _authenticationDomainService;
        private readonly IAuthSessionFacade _authSession;
        private readonly ITenants _tenants;
        private readonly IUserActivityDispatcher _userActivityDispatcher;
        private readonly IRefreshTokenRepository _refreshTokenRepository;
        private readonly ILoginPolicyService _loginPolicy;
        private readonly IHttpClientFactory _httpClientFactory;

        private const string PublicCertCachePrefix = "tetocertpublic::";

        public AuthenticationService(
            ILogger<AuthenticationService> logger,
            ICacheClient cacheClient,
            IAuthenticationRepository authenticationRepository,
            IAuthenticationDomainService authenticationDomainService,
            IAuthSessionFacade authSession,
            ITenants tenants,
            IUserActivityDispatcher userActivityDispatcher,
            IRefreshTokenRepository refreshTokenRepository,
            ILoginPolicyService loginPolicy,
            IHttpClientFactory httpClientFactory
        )
        {
            _logger = logger;
            _cacheClient = cacheClient;
            _authenticationRepository = authenticationRepository;
            _authenticationDomainService = authenticationDomainService;
            _authSession = authSession;
            _tenants = tenants;
            _userActivityDispatcher = userActivityDispatcher;
            _refreshTokenRepository = refreshTokenRepository;
            _loginPolicy = loginPolicy;
            _httpClientFactory = httpClientFactory;
        }

        public async Task<IActionResult> BuildFlowResultAsync(AuthenticationFlowResult result, HttpContext httpContext)
        {
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                return new ObjectResult(new
                {
                    error = result.Error,
                    error_description = result.ErrorDescription,
                    captcha_required = result.CaptchaRequired || string.Equals(result.Error, OAuthError.CaptchaEnabled, StringComparison.OrdinalIgnoreCase),
                    captcha_site_key = result.CaptchaSiteKey
                })
                {
                    StatusCode = result.StatusCode
                };
            }

            if (result.TokenResponse == null)
            {
                return new ObjectResult(new
                {
                    error = "server_error",
                    error_description = "Authentication flow returned no response"
                })
                {
                    StatusCode = StatusCodes.Status500InternalServerError
                };
            }

            return await BuildTokenResponseAsync(result.TokenResponse, httpContext);
        }

        public Task<bool> UpdateIdpSessionForLogoutAsync(HttpContext httpContext, ClaimsPrincipal user, bool isGlobalLogout)
        {
            return UpdateIdpSessionForLogoutAsync(httpContext, user, isGlobalLogout, null);
        }

        public async Task<bool> UpdateIdpSessionForLogoutAsync(HttpContext httpContext, ClaimsPrincipal user, bool isGlobalLogout, IEnumerable<string>? fallbackSessionIds)
        {
            var bc = BlocksContext.GetContext();
            var tenantId = bc!.TenantId;
            var cookieSessionId = httpContext.Request.Cookies[IdpConstants.BuildIdpSessionCookieKey(tenantId)];

            var userId = user.FindFirst(BlocksContext.USER_ID_CLAIM)?.Value
                ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? bc?.UserId;

            // Logout covers every session it can identify: the fallback ids the caller resolved
            // (from the refresh token) plus the one named by the cookie. Both pointers are kept
            // accurate elsewhere: the login flow reuses the session the token mint recorded, and
            // rotation re-points the tokens at the new id.
            //
            // A global logout additionally revokes every live session holding this user for the
            // tenant. That sweep is deliberately NOT applied to a normal logout: those sessions
            // include the user's other browsers and devices, and signing out on one device must
            // not sign the user out everywhere.
            var candidateIds = (fallbackSessionIds ?? []).ToList();

            if (!string.IsNullOrWhiteSpace(cookieSessionId))
            {
                candidateIds.Add(cookieSessionId);
            }

            if (isGlobalLogout && !string.IsNullOrWhiteSpace(userId))
            {
                var userSessions = await _authSession.GetUserSessionsAsync(userId, tenantId) ?? [];
                candidateIds.AddRange(userSessions
                    .Where(s => s != null && !s.RevokedAt.HasValue && !s.IsExpired())
                    .Select(s => s.SessionId));
            }

            // Blanks dropped and comparison made ordinal: a caller-supplied list can carry an empty
            // entry, and revoking "" would be a wasted call against a session that cannot exist.
            var sessionIds = candidateIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (sessionIds.Count == 0)
            {
                return true;
            }

            if (isGlobalLogout)
            {
                foreach (var id in sessionIds)
                {
                    await _authSession.RevokeSessionAsync(id, "logout_all");
                }

                return true;
            }

            if (string.IsNullOrWhiteSpace(userId))
            {
                return false;
            }

            foreach (var id in sessionIds)
            {
                await LogoutAccountFromSessionAsync(id, userId, tenantId);
            }

            // The cookie is cleared unless the session it names is still live for another user's
            // account (multi-account SSO). With no cookie there is nothing to preserve.
            if (string.IsNullOrWhiteSpace(cookieSessionId))
            {
                return true;
            }

            var cookieSession = await _authSession.GetSessionAsync(cookieSessionId);
            return cookieSession == null
                || cookieSession.RevokedAt.HasValue
                || cookieSession.IsExpired()
                || !cookieSession.Accounts.Any(a => !IsUser(a, userId));
        }

        /// <summary>
        /// Signs <paramref name="userId"/> out of one IdP session. Accounts are matched by user across
        /// tenants: an impersonating admin holds accounts under both the root and the target tenant,
        /// and the logout request arrives with the context reset to the root tenant, so a tenant-scoped
        /// match would leave the target-tenant account behind.
        ///
        /// When no other user's account remains, the whole session is revoked, which also
        /// cascade-revokes its refresh tokens. RemoveAccountAsync's delete-if-last path only
        /// soft-deletes the row and leaves the tokens live.
        /// </summary>
        private async Task LogoutAccountFromSessionAsync(string sessionId, string userId, string tenantId)
        {
            var session = await _authSession.GetSessionAsync(sessionId);

            if (session == null || session.RevokedAt.HasValue)
            {
                // Unknown or already-revoked row: nothing to revoke, but keep the account removal so a
                // stale pointer still gets its best-effort cleanup and a failure is visible in the log.
                await RemoveAccountLoggedAsync(sessionId, userId, tenantId);
                return;
            }

            var ownAccounts = session.Accounts.Where(a => IsUser(a, userId)).ToList();
            var otherUsersRemain = session.Accounts.Any(a => !IsUser(a, userId));

            if (!otherUsersRemain)
            {
                var revoked = await _authSession.RevokeSessionAsync(sessionId, "logout");
                if (!revoked)
                {
                    _logger.LogWarning("IdP session revoke returned false during logout: {SessionFingerprint}", SecretLogMask.Fingerprint(sessionId));
                }

                return;
            }

            if (ownAccounts.Count == 0)
            {
                _logger.LogWarning("IdP session {SessionFingerprint} holds no account for user {UserId}; nothing removed during logout", SecretLogMask.Fingerprint(sessionId), userId);
                return;
            }

            foreach (var account in ownAccounts)
            {
                await RemoveAccountLoggedAsync(sessionId, userId, account.TenantId ?? tenantId);
            }
        }

        private async Task RemoveAccountLoggedAsync(string sessionId, string userId, string tenantId)
        {
            var removed = await _authSession.RemoveAccountAsync(sessionId, userId, tenantId);
            if (!removed)
            {
                _logger.LogWarning("IdP session account removal returned false during logout: session {SessionFingerprint}, user {UserId}, tenant {TenantId}", SecretLogMask.Fingerprint(sessionId), userId, tenantId);
            }
        }

        private static bool IsUser(IdpSessionAccount account, string userId) =>
            string.Equals(account.UserId, userId, StringComparison.OrdinalIgnoreCase);

        public void ClearIdpSessionCookie(HttpResponse response)
        {
            var bc = BlocksContext.GetContext();
            var tenant = _tenants.GetTenantByID(bc!.TenantId);
            IdpSessionCookie.Clear(response.HttpContext.Request, response, tenant, bc.TenantId);
        }

        public async Task<LogoutResponse> LogoutUser(string refreshToken, HttpRequest httpRequest)
        {
            _logger.LogInformation("Logout process start");

            var refreshTokenSession = await ReadRefreshTokenCacheAsync(refreshToken);
            var result = await ProcessLogout(refreshToken, httpRequest, refreshTokenSession);

            await ProcessTimeline(httpRequest, false);

            var idpSessionId = refreshTokenSession?.SessionId;
            return new LogoutResponse
            {
                IsSuccess = result,
                IdpSessionIds = string.IsNullOrWhiteSpace(idpSessionId) ? [] : [idpSessionId]
            };

        }

        /// <summary>
        /// Revokes every refresh token the request identifies: all <c>rt_*</c> cookies, plus
        /// <paramref name="presentedRefreshToken"/>, the only one a caller without cookies (API, SDK, CLI) has.
        /// Success with nothing revoked is reserved for a request that identified no token at all.
        /// </summary>
        public async Task<LogoutResponse> LogoutUserFromAllSites(HttpRequest httpRequest, string? presentedRefreshToken = null)
        {
            _logger.LogInformation("Logout from all sites process start");

            var refreshTokenCookiePrefix = $"{IdpConstants.RefreshTokenCookieName}_";
            var idpSessionIds = new List<string>();
            var processedTokens = new HashSet<string>(StringComparer.Ordinal);
            var anySuccess = false;

            foreach (var cookie in httpRequest.Cookies)
            {
                if (string.IsNullOrWhiteSpace(cookie.Key) ||
                    !cookie.Key.StartsWith(refreshTokenCookiePrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var refreshToken = cookie.Value;
                if (string.IsNullOrWhiteSpace(refreshToken))
                {
                    continue;
                }

                var result = await RevokeOneAsync(refreshToken);

                _logger.LogInformation(
                    "Logout from all sites processed cookie {CookieKey} (success={Success})",
                    LogText.Clean(cookie.Key),
                    result);
            }

            if (!string.IsNullOrWhiteSpace(presentedRefreshToken) && !processedTokens.Contains(presentedRefreshToken))
            {
                var result = await RevokeOneAsync(presentedRefreshToken);

                _logger.LogInformation("Logout from all sites processed the presented refresh token (success={Success})", result);
            }

            await ProcessTimeline(httpRequest, false);

            return new LogoutResponse
            {
                IsSuccess = anySuccess || processedTokens.Count == 0,
                IdpSessionIds = idpSessionIds,
            };

            async Task<bool> RevokeOneAsync(string refreshToken)
            {
                processedTokens.Add(refreshToken);

                var refreshTokenSession = await ReadRefreshTokenCacheAsync(refreshToken);
                var result = await ProcessLogout(refreshToken, httpRequest, refreshTokenSession);

                if (result && !string.IsNullOrWhiteSpace(refreshTokenSession?.SessionId) && !idpSessionIds.Contains(refreshTokenSession.SessionId))
                {
                    idpSessionIds.Add(refreshTokenSession.SessionId);
                }

                anySuccess |= result;
                return result;
            }
        }

        public async Task<LogoutFlowResult> ExecuteLogoutAsync(LogoutRequest request, HttpContext httpContext)
        {
            _logger.LogInformation("Logout flow start");

            DomainResolver.ResetToOriginalBlocksContextForImpersonation();
            var bodyToken = string.IsNullOrWhiteSpace(request?.RefreshToken) ? request?.OAuthRefreshToken : request.RefreshToken;
            var refreshToken = string.IsNullOrWhiteSpace(bodyToken) ? CookieToken(httpContext.Request) : bodyToken;

            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                return new LogoutFlowResult
                {
                    StatusCode = StatusCodes.Status400BadRequest,
                    Error = "invalid_request",
                    ErrorDescription = "Refresh token is required for logout"
                };
            }

            var tenant = _tenants.GetTenantByID(BlocksContext.GetContext()?.TenantId ?? "");
            var logoutResult = tenant.IsRootTenant?
                               await LogoutUserFromAllSites(httpContext.Request, refreshToken):
                               await LogoutUser(refreshToken, httpContext.Request);

            if (!logoutResult.IsSuccess)
            {
                return new LogoutFlowResult
                {
                    StatusCode = StatusCodes.Status400BadRequest,
                    LogoutResponse = logoutResult
                };
            }

            if (tenant.IsRootTenant)
            {
                DeleteAllCookies(httpContext.Request);
            }
            else
            {
                DeleteCookie(httpContext.Request);
            }

            var shouldClearIdpSessionCookie = await UpdateIdpSessionForLogoutAsync(httpContext, httpContext.User, isGlobalLogout: false, logoutResult.IdpSessionIds );

            if (shouldClearIdpSessionCookie)
            {
                ClearIdpSessionCookie(httpContext.Response);
            }

            return new LogoutFlowResult
            {
                StatusCode = StatusCodes.Status200OK,
                LogoutResponse = logoutResult
            };
        }

        public async Task<bool> ProcessLogout(string refreshToken, HttpRequest httpRequest)
        {
            return await ProcessLogout(refreshToken, httpRequest, await ReadRefreshTokenCacheAsync(refreshToken));
        }

        private async Task<bool> ProcessLogout(string refreshToken, HttpRequest httpRequest, RefreshTokenCache? refreshTokenSession)
        {
            var bc = BlocksContext.GetContext();

            if (refreshTokenSession == null)
            {
                _logger.LogWarning("No active session found for refresh token during logout");
                return false;
            }

            // Revoke the refresh token (marks IsRevoked in IdpRefreshTokens and syncs identity session status).
            var revokeResult = await _authSession.RevokeTokenAsync(refreshToken, GrantTypes.RefreshToken, refreshTokenSession?.ClientId);
            if (!revokeResult.Success)
            {
                _logger.LogWarning("Refresh-token revocation failed during logout: {Error}", revokeResult.Error ?? "unknown_error");
            }

            await _cacheClient.RemoveKeyAsync(refreshToken);

            await _refreshTokenRepository.RevokeByTokenIdAsync(refreshToken, "logout");

            return true;
        }

        private async Task<RefreshTokenCache?> ReadRefreshTokenCacheAsync(string refreshToken)
        {
            var refreshTokenCache = await _cacheClient.GetStringValueAsync(refreshToken);
            if (string.IsNullOrWhiteSpace(refreshTokenCache))
            {
                var persistedToken = await _refreshTokenRepository.GetByTokenIdAsync(refreshToken);
                return persistedToken == null
                    ? null
                    : new RefreshTokenCache
                    {
                        RefreshToken = persistedToken.TokenId,
                        TenantId = persistedToken.TenantId,
                        OrganizationId = persistedToken.OrganizationId,
                        ClientId = persistedToken.ClientId,
                        SessionId = persistedToken.SessionId ?? string.Empty,
                        IssuedUtc = persistedToken.IssuedUtc,
                        ExpiresUtc = persistedToken.SlidingExpiry,
                        AbsoluteExpiresUtc = persistedToken.AbsoluteExpiry,
                        UserId = persistedToken.UserId,
                        IpAddresses = persistedToken.IpAddress,
                        Scope = persistedToken.Scope,
                        Impersonated = persistedToken.Impersonated,
                        ImpersonationId = persistedToken.ImpersonationId
                    };
            }

            try
            {
                return JsonSerializer.Deserialize<RefreshTokenCache>(refreshTokenCache);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception during refresh-token cache read");
                return null;
            }
        }

        public async Task<LogoutResponse> LogoutAll(HttpRequest httpRequest)
        {
            var bc = BlocksContext.GetContext();
            var userId = bc?.UserId ?? string.Empty;

            var activeTokens = await _refreshTokenRepository.GetActiveTokensByUserAsync(userId);
            var refreshTokens = activeTokens.Select(t => t.TokenId).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
            var sessionIds = activeTokens
                .Select(t => t.SessionId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .Select(id => id!)
                .ToList();

            var revokeTasks = refreshTokens.Select(async token =>
            {
                var result = await _authSession.RevokeTokenAsync(token, GrantTypes.RefreshToken, string.Empty);
                if (!result.Success)
                {
                    _logger.LogWarning("Refresh-token revocation failed during logout-all: {Error}", result.Error ?? "unknown_error");
                }
                await _cacheClient.RemoveKeyAsync(token);
            });
            await Task.WhenAll(revokeTasks);

            await _refreshTokenRepository.RevokeAllByTokenIdsAsync(refreshTokens, "logout_all");

            await ProcessTimeline(httpRequest, true);
            return new LogoutResponse
            {
                IsSuccess = true,
                IdpSessionIds = sessionIds,
            };
        }

        public async Task<bool> ProcessTimeline(HttpRequest httpRequest, bool isFromAll)
        {
            var bc = BlocksContext.GetContext();
            var deviceInfo = _authenticationDomainService.GetDeviceInfo(httpRequest?.Headers?.UserAgent ?? string.Empty);
            var ipAddresses = string.Join(",", _authenticationDomainService.GetVisitorsIpAddresses(httpRequest?.HttpContext));

            await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
            {
                UserId = bc?.UserId ?? "",
                Category = UserActivityCategory.Auth,
                Event = isFromAll ? "LOGOUT_ALL" : "LOGOUT",
                Source = "auth-logout",
                Context = new ActivityContext
                {
                    IpAddress = ipAddresses,
                    DeviceInformation = deviceInfo
                },
                Metadata = new Dictionary<string, string>
                {
                    { "actionBy", isFromAll ? "call_api_to_logout_all" : "call_api_to_logout" }
                }
            });
            return true;
        }

        public async Task<OidcClientRegistration> GetClientCredentialAsync(string clientId)
        {
            return await _authenticationRepository.GetOidcClientRegistrationAsync(clientId);
        }

        public string CookieToken(HttpRequest request)
        {
            var bc = BlocksContext.GetContext();
            var tenant = _tenants.GetTenantByID(bc?.TenantId ?? "default");
            var (domain, _, isResolved) = DomainResolver.ResolveDomain(tenant, request);
            if (!isResolved || string.IsNullOrWhiteSpace(domain))
            {
                return string.Empty;
            }

            var cookieKey = $"{IdpConstants.RefreshTokenCookieName}_{domain}";
            var refreshToken = request.HttpContext.Request.Cookies[cookieKey];
            refreshToken = string.IsNullOrEmpty(refreshToken) ? request.HttpContext.Request.Headers[cookieKey] : refreshToken;

            return refreshToken;
        }

        public bool DeleteCookie(HttpRequest request)
        {
            var bc = BlocksContext.GetContext();
            var tenantId = bc?.TenantId ?? "default";
            var tenant = _tenants.GetTenantByID(tenantId);
            var (domain, cookieDomain, _) = DomainResolver.ResolveDomain(tenant, request);
            var cookieOptions = CreateCookieOptions(cookieDomain, DateTime.UtcNow.AddDays(-1));

            request.HttpContext.Response.Cookies.Delete($"{IdpConstants.RefreshTokenCookieName}_{domain}", cookieOptions);
            request.HttpContext.Response.Cookies.Delete($"{domain}", cookieOptions);
            // request.HttpContext.Response.Cookies.Delete(IdpConstants.ImpersonationIdCookieName, cookieOptions);
            return true;
        }

        public bool DeleteAllCookies(HttpRequest request)
        {
            var bc = BlocksContext.GetContext();
            var tenantId = bc?.TenantId ?? "default";
            var tenant = _tenants.GetTenantByID(tenantId);
            var (_, cookieDomain, isResolved) = DomainResolver.ResolveDomain(tenant, request);
            var cookieOptions = isResolved
                ? CreateCookieOptions(cookieDomain, DateTime.UtcNow.AddDays(-1))
                : null;

            var cookies = request.HttpContext.Request.Cookies;

            if (cookies.Count == 0)
            {
                return true;
            }

            foreach (var key in cookies.Keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (cookieOptions is not null)
                {
                    request.HttpContext.Response.Cookies.Delete(key, cookieOptions);
                }
                else
                {
                    request.HttpContext.Response.Cookies.Delete(key);
                }
            }

            _logger.LogInformation("Deleted {Count} cookie(s) from request during logout for tenant {TenantId}", cookies.Count, tenantId);
            return true;
        }

        public async Task AppendSessionCookies(HttpContext httpContext, string? accessToken, string? refreshToken, DateTime? accessExpiresUtc = null, DateTime? refreshExpiresUtc = null)
        {
            var bc = BlocksContext.GetContext();
            var tenantId = bc?.TenantId ?? "default";
            var tenant = _tenants.GetTenantByID(tenantId);
            var (domain, cookieDomain, isResolved) = DomainResolver.ResolveDomain(tenant, httpContext.Request);
            if (!isResolved || string.IsNullOrWhiteSpace(domain))
            {
                return;
            }
            var authConfiguration = await _authenticationRepository.GetAuthenticationConfigurationAsync();
            var accessLifetimeMinutes = Math.Max(authConfiguration?.AccessTokenValidForNumberMinutes ?? IdentityConfiguration.DefaultAccessTokenValidForNumberMinutes, 1);
            var refreshLifetimeMinutes = Math.Max(authConfiguration?.AbsoluteRefreshTokenValidForNumberMinutes ?? IdentityConfiguration.DefaultRememberMeRefreshTokenValidForNumberMinutes, 1);

            var accessCookieOptions = CreateCookieOptions(cookieDomain, accessExpiresUtc ?? DateTime.UtcNow.AddMinutes(accessLifetimeMinutes));
            var refreshCookieOptions = CreateCookieOptions(cookieDomain, refreshExpiresUtc ?? DateTime.UtcNow.AddMinutes(refreshLifetimeMinutes));

            if (!string.IsNullOrWhiteSpace(accessToken))
            {
                httpContext.Response.Cookies.Append($"{domain}", accessToken, accessCookieOptions);
            }

            if (!string.IsNullOrWhiteSpace(refreshToken))
            {
                httpContext.Response.Cookies.Append($"{IdpConstants.RefreshTokenCookieName}_{domain}", refreshToken, refreshCookieOptions);
            }
        }

        /// <summary>
        /// What a login page may offer. With an OIDC client id (client_id), the IAM login page's options
        /// for that client; without one, the embedded login's. An app's own login form may name its OIDC
        /// client (oidcClientId) to be narrowed by that client too; leaving it out changes nothing.
        /// Follows the tenant login policy.
        /// </summary>
        public async Task<IActionResult> GetLoginOptionsAsync(string? oidcClientId = null, string? appClientId = null)
        {
            var target = await ResolveLoginOptionsTargetAsync(oidcClientId, appClientId);
            if (target.Refusal != null)
                return target.Refusal;

            var byPlace = await _loginPolicy.GetOptionsByPlaceAsync(target.Client);
            var options = byPlace.For(target.Channel);
            var socialProviders = options.Providers;

            // Return only metadata, NOT authorization URLs
            var ssoInfo = socialProviders.Any()
                          ? socialProviders.Select(SsoInfoItem.From).ToList()
                          : null;


            var gts = new List<string> {
                GrantTypes.AuthCode,
                GrantTypes.ClientCredential,
                GrantTypes.RefreshToken
            };
            if (options.Password)
                gts.Add(GrantTypes.Password);
            if (options.Social)
                gts.Add(GrantTypes.Social);

            return new OkObjectResult(new
            {
                // Unchanged for existing callers: these two describe the place that was asked about.
                AllowedGrantTypes = gts,
                SsoInfo = ssoInfo,
                // Added for apps that run their own login page: what works in both places for this app,
                // so one call decides its form, its provider buttons and whether the IAM login page has
                // anything to offer. Provider details stay in ssoInfo (the place that was asked about).
                SignIn = new
                {
                    Embedded = new { byPlace.Embedded.Password, byPlace.Embedded.Social },
                    Oidc = new { byPlace.Oidc.Password, byPlace.Oidc.Social, EmailFirst = await IsEmailFirstAsync(byPlace.Oidc) }
                }
            });
        }

        /// <summary>
        /// One item of <c>ssoInfo</c>: metadata only, never an authorization URL. Shared by <c>login-options</c>
        /// and the email lookup, so both list a provider entry exactly the same way.
        /// </summary>
        private sealed record SsoInfoItem(
            [property: System.Text.Json.Serialization.JsonPropertyName("provider")] string Provider,
            [property: System.Text.Json.Serialization.JsonPropertyName("displayName")] string? DisplayName,
            [property: System.Text.Json.Serialization.JsonPropertyName("icon")] string Icon,
            [property: System.Text.Json.Serialization.JsonPropertyName("clientId")] string ClientId)
        {
            public static SsoInfoItem From(IdentityProvider provider) =>
                new(provider.Provider, provider.DisplayName, provider.Provider /* Can be URL or icon name */, provider.ClientId);
        }

        /// <summary>
        /// Whether the IAM login page asks for the email first (<c>signIn.oidc.emailFirst</c>): (a) the project's
        /// switch and its OIDC switch are both on, (c) the page offers more than one way to sign in, counting
        /// provider entries, not kinds, and (b) at least one of its entries has a domain. (b) is asked last,
        /// so a project with the switch off costs one configuration read and no domains query.
        /// </summary>
        private async Task<bool> IsEmailFirstAsync(LoginOptions oidc)
        {
            var state = await _authenticationRepository.GetEmailFirstSignInStateAsync();
            if (state is not { EmailFirstSignIn: true, IsOidcEnabled: true })
                return false;

            var entries = oidc.Providers.Count;
            var moreThanOneWay = (oidc.Password && entries >= 1) || entries >= 2;
            if (!moreThanOneWay)
                return false;

            return await _authenticationRepository.AnyIdentityProviderHasDomainsAsync(oidc.Providers.Select(p => p.ItemId).ToList());
        }

        private const string LookupInvalidRequestMessage =
            "Send exactly one of email or domain with a valid domain, and at most one of client_id or oidcClientId.";

        /// <summary>
        /// <c>POST auth/login-options/by-email</c>: the provider entries the place and client allow (as
        /// <c>login-options</c> lists them in <c>ssoInfo</c>, oldest first) whose domains contain the email's
        /// domain exactly. Never reads accounts, so the answer is the same whether an account exists or not;
        /// never returns a domain list; not cached; not governed by the email-first switch or OIDC switch.
        /// </summary>
        public async Task<IActionResult> GetLoginOptionsByEmailAsync(LoginOptionsByEmailRequest? request)
        {
            if (request == null || !TryReadLookupDomain(request, out var domain))
                return new BadRequestObjectResult(new { error = LoginHintRules.InvalidRequest, error_description = LookupInvalidRequestMessage });

            var target = await ResolveLookupTargetAsync(request.ClientId, request.OidcClientId);
            if (target.Refusal != null)
                return target.Refusal;

            var allowed = (await _loginPolicy.GetOptionsByPlaceAsync(target.Client)).For(target.Channel).Providers;
            var matching = allowed.Count == 0
                ? []
                : await _authenticationRepository.GetIdentityProviderIdsWithDomainAsync(allowed.Select(p => p.ItemId).ToList(), domain)
                  ?? [];
            var providers = allowed.Where(p => matching.Contains(p.ItemId)).Select(SsoInfoItem.From).ToList();

            _logger.LogDebug("Login options by email for domain {Domain}: {MatchCount} match(es)", LogText.Clean(domain), providers.Count);

            return new OkObjectResult(new { method = providers.Count > 0 ? "provider" : "password", providers });
        }

        /// <summary>
        /// Exactly one of email or domain, at most one client id, and a valid domain: the part after the
        /// last '@' of the email, or the domain as given, normalised. The local part is never used.
        /// </summary>
        private static bool TryReadLookupDomain(LoginOptionsByEmailRequest request, out string domain)
        {
            domain = string.Empty;
            var hasEmail = !string.IsNullOrWhiteSpace(request.Email);
            var hasDomain = !string.IsNullOrWhiteSpace(request.Domain);
            if (hasEmail == hasDomain)
                return false;

            if (!string.IsNullOrWhiteSpace(request.ClientId) && !string.IsNullOrWhiteSpace(request.OidcClientId))
                return false;

            string raw;
            if (hasEmail)
            {
                var at = request.Email!.LastIndexOf('@');
                if (at < 0)
                    return false;
                raw = request.Email[(at + 1)..];
            }
            else
            {
                raw = request.Domain!;
            }

            return EmailDomainNormalizer.TryNormalize(raw, out domain);
        }

        /// <summary>
        /// client_id: the IAM login page's options for that client, which must exist and be active (stricter
        /// than <c>login-options</c>, so a wrong project fails instead of answering with its providers).
        /// oidcClientId: an app's own form, narrowed by that client. Neither: the embedded options.
        /// </summary>
        private async Task<LoginOptionsTarget> ResolveLookupTargetAsync(string? oidcClientId, string? appClientId)
        {
            if (!string.IsNullOrWhiteSpace(oidcClientId))
            {
                var client = await _authenticationRepository.GetOidcClientRegistrationAsync(oidcClientId);
                return client is { IsActive: true }
                    ? new LoginOptionsTarget(LoginChannel.Oidc, client, null)
                    : new LoginOptionsTarget(LoginChannel.Oidc, null, UnknownAppClient());
            }

            var (appClient, refused) = await ResolveAppClientAsync(appClientId);
            return new LoginOptionsTarget(LoginChannel.Embedded, appClient, refused ? UnknownAppClient() : null);
        }

        /// <summary>
        /// Initialize social provider authorization - generates state, stores in cache, returns authorization URL
        /// Standard OAuth 2.0 Authorization Code flow initialization. An app that names its OIDC client
        /// (appClientId) is held to that client's sign-in rules as well; naming none changes nothing.
        /// </summary>
        public Task<IActionResult> GetSocialAuthorizationUrlAsync(string clientId, string redirectUri, string? appClientId = null) =>
            StartSocialAuthorizationAsync(clientId, redirectUri, appClientId, loginHint: null, prompt: null);

        /// <summary>
        /// <c>POST auth/social/initiate</c>: the GET's checks, errors and response, plus an optional login hint
        /// and <c>prompt=select_account</c>, both validated before anything is read or cached, and appended for
        /// Google and Microsoft only. The cached state never holds the hint.
        /// </summary>
        public Task<IActionResult> InitiateSocialAuthenticationAsync(InitiateSocialAuthenticationRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!LoginHintRules.IsValidHint(request.LoginHint))
                return Task.FromResult<IActionResult>(HintInvalidRequest(LoginHintRules.InvalidLoginHintMessage));

            if (!LoginHintRules.IsValidPrompt(request.Prompt))
                return Task.FromResult<IActionResult>(HintInvalidRequest(LoginHintRules.InvalidPromptMessage));

            return StartSocialAuthorizationAsync(request.ClientId, request.RedirectUri, request.OidcClientId, request.LoginHint, request.Prompt);
        }

        private static BadRequestObjectResult HintInvalidRequest(string description) =>
            new(new { error = LoginHintRules.InvalidRequest, error_description = description });

        private async Task<IActionResult> StartSocialAuthorizationAsync(string clientId, string redirectUri, string? appClientId, string? loginHint, string? prompt)
        {
            if (string.IsNullOrWhiteSpace(clientId))
                return new BadRequestObjectResult(new { error = "client_id_required", error_description = "Client ID is required" });

            try
            {
                // Get provider configuration
                var identityProvider = await _authenticationRepository.GetIdentityProviderByClientIdAsync(clientId);
                if (identityProvider == null)
                    return new NotFoundObjectResult(new { error = "provider_not_found", error_description = $"Provider '{clientId}' not configured" });

                if (!identityProvider.IsActive)
                    return new BadRequestObjectResult(new { error = "provider_inactive", error_description = $"Provider '{clientId}' is not active" });

                if (identityProvider.ProviderType != "social")
                    return new BadRequestObjectResult(new { error = "invalid_provider_type", error_description = $"Provider '{clientId}' is not a social provider" });

                var (appClient, appClientRefused) = await ResolveAppClientAsync(appClientId);
                if (appClientRefused)
                    return UnknownAppClient();

                var policy = await _loginPolicy.CheckAsync(LoginChannel.Embedded, LoginMethods.Social, appClient, identityProvider);
                if (!policy.IsAllowed)
                    return LoginNotAllowed(policy);

                var checkedRedirectUri = ResolveProviderRedirectUri(identityProvider, redirectUri);
                if (checkedRedirectUri == null)
                    return InvalidProviderRedirectUri();

                // Generate state for CSRF protection
                var state = Guid.NewGuid().ToString("n");
                var stateValue = JsonSerializer.Serialize(new StateInfo
                {
                    ClientId = clientId,
                    Provider = identityProvider.Provider,
                    State = state,
                    RedirectUri = checkedRedirectUri,
                    Audience = clientId,
                });
                await _cacheClient.AddStringValueAsync(state, stateValue, IdpConstants.OidcStateCacheTtlSeconds); // 5 minutes in seconds

                // Build authorization URL
                var scope = identityProvider.Scope ?? IdpConstants.OpenIdProfileEmailScope;
                var authorizationUrl = BuildAuthorizationUrl(identityProvider, state, checkedRedirectUri, scope)
                    + ProviderHintParameters(identityProvider, loginHint, prompt);

                return new OkObjectResult(new
                {
                    authorizationUrl,
                    requirePkce = identityProvider.RequirePkce == true
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting social authorization URL for provider: {Provider}", LogText.Clean(clientId));
                return AuthorizationUrlFailed();
            }
        }

        /// <summary>
        /// Initialize OIDC client authorization - generates state, stores in cache, returns authorization URL
        /// For internal OIDC clients (Service-A, Service-B, etc.)
        /// </summary>
        /// <summary>
        /// Initiate OIDC social provider authentication flow
        /// Called when user selects a provider from OIDC login page
        /// Generates state for social provider and redirects to social provider
        /// </summary>
        public async Task<IActionResult> GetOidcSocialAuthorizationUrlAsync(string providerClientId, string oidcState, string providerRedirectUri)
        {
            if (string.IsNullOrWhiteSpace(providerClientId))
                return new BadRequestObjectResult(new { error = "client_id_required", error_description = "Client ID is required" });

            if (string.IsNullOrWhiteSpace(oidcState))
                return new BadRequestObjectResult(new { error = OAuthError.OidcStateRequired, error_description = "OIDC state is required" });

            try
            {
                // Retrieve OIDC context from cache
                var contextKey = $"oidc_context:{oidcState}";
                var contextJson = await _cacheClient.GetStringValueAsync(contextKey);
                if (string.IsNullOrWhiteSpace(contextJson))
                    return new BadRequestObjectResult(new { error = "invalid_oidc_state", error_description = "OIDC flow expired or invalid" });

                // Get provider configuration
                var identityProvider = await _authenticationRepository.GetIdentityProviderByClientIdAsync(providerClientId);
                if (identityProvider == null)
                    return new NotFoundObjectResult(new { error = "provider_not_found", error_description = $"Provider with client ID '{providerClientId}' not configured" });

                if (!identityProvider.IsActive)
                    return new BadRequestObjectResult(new { error = "provider_inactive", error_description = $"Provider with client ID '{providerClientId}' is not active" });

                // The OIDC request this social sign-in belongs to names the client whose policy applies.
                var oidcContext = JsonSerializer.Deserialize<OidcContext>(contextJson);
                var oidcClientId = oidcContext?.ClientId;
                var oidcClient = string.IsNullOrWhiteSpace(oidcClientId)
                    ? null
                    : await _authenticationRepository.GetOidcClientRegistrationAsync(oidcClientId);
                var policy = await _loginPolicy.CheckAsync(LoginChannel.Oidc, LoginMethods.Social, oidcClient, identityProvider);
                if (!policy.IsAllowed)
                    return LoginNotAllowed(policy);

                var checkedRedirectUri = ResolveProviderRedirectUri(identityProvider, providerRedirectUri);
                if (checkedRedirectUri == null)
                    return InvalidProviderRedirectUri();

                // Generate state for social provider (separate from OIDC state)
                var socialState = Guid.NewGuid().ToString("n");

                // Store state with reference to OIDC context
                // This links the social provider callback back to the OIDC flow
                var stateKey = $"oidc_social_state:{socialState}";
                var stateValue = JsonSerializer.Serialize(new OidcSocialStateContext
                {
                    OidcState = oidcState,
                    Provider = identityProvider.Provider,
                    ProviderRedirectUri = checkedRedirectUri,
                    CreatedAt = DateTime.UtcNow
                });
                await _cacheClient.AddStringValueAsync(stateKey, stateValue, IdpConstants.OidcSocialStateCacheTtlSeconds);

                // Build authorization URL for social provider
                // Callback should redirect to /oidc/callback with provider and state
                var scope = identityProvider.Scope ?? IdpConstants.OpenIdProfileEmailScope;
                var authorizationUrl = BuildAuthorizationUrl(identityProvider, socialState, checkedRedirectUri, scope);

                // The email the person typed on the IAM login page, for Google and Microsoft only.
                authorizationUrl += ProviderHintParameters(identityProvider, oidcContext?.LoginHint, prompt: null);

                // "Use a different account": only then does the provider get asked for its account chooser,
                // and only Google and Microsoft, which both define prompt=select_account.
                if (ShouldAskProviderToSelectAccount(oidcContext, identityProvider))
                {
                    authorizationUrl += $"&prompt={Uri.EscapeDataString(SsoSignInIntent.SelectAccountPrompt)}";
                }

                return new OkObjectResult(new
                {
                    authorizationUrl,
                    requirePkce = identityProvider.RequirePkce == true
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting OIDC social authorization URL for provider: {ClientId}", LogText.Clean(providerClientId));
                return AuthorizationUrlFailed();
            }
        }

        internal static bool ShouldAskProviderToSelectAccount(OidcContext? context, IdentityProvider provider) =>
            string.Equals(context?.ProviderPrompt, SsoSignInIntent.SelectAccountPrompt, StringComparison.Ordinal)
            && TakesLoginHintAndPrompt(provider);

        /// <summary>Google and Microsoft both define <c>login_hint</c> and <c>prompt=select_account</c>.</summary>
        private static bool TakesLoginHintAndPrompt(IdentityProvider provider) =>
            string.Equals(provider.Provider?.Trim(), SocialProviderEndpoints.Google, StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider.Provider?.Trim(), SocialProviderEndpoints.Microsoft, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// <c>&amp;login_hint=</c> (percent-encoded, so it can never add or replace a parameter) and
        /// <c>&amp;prompt=select_account</c> for Google and Microsoft; nothing for other providers or when
        /// neither is given. The hint is logged with its local part masked.
        /// </summary>
        private string ProviderHintParameters(IdentityProvider provider, string? loginHint, string? prompt)
        {
            if (!TakesLoginHintAndPrompt(provider))
                return string.Empty;

            var parameters = string.Empty;
            if (!LoginHintRules.IsAbsent(loginHint))
            {
                parameters += $"&login_hint={Uri.EscapeDataString(loginHint!)}";
                _logger.LogDebug("Social sign-in for {ClientId} carries a login hint {LoginHint}", LogText.Clean(provider.ClientId), LogText.Clean(EmailLogMask.Mask(loginHint)));
            }

            if (!LoginHintRules.IsAbsent(prompt))
                parameters += $"&prompt={Uri.EscapeDataString(LoginHintRules.SelectAccount)}";

            return parameters;
        }

        /// <summary>
        /// The redirect URI sent to a social provider. A caller-given URI is used only when it exactly
        /// matches one the provider registered; with none given, the first registered one. Null means refuse.
        /// </summary>
        internal static string? ResolveProviderRedirectUri(IdentityProvider provider, string? requested)
        {
            if (string.IsNullOrWhiteSpace(requested))
                return provider.RedirectUris.FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));

            return provider.RedirectUris.FirstOrDefault(u => string.Equals(u, requested, StringComparison.Ordinal));
        }

        private sealed record LoginOptionsTarget(LoginChannel Channel, OidcClientRegistration? Client, IActionResult? Refusal);

        /// <summary>
        /// client_id asks for the IAM login page's options; oidcClientId for an app's own form narrowed by
        /// that client. An unknown client_id narrows nothing, as before; a named app client must exist.
        /// </summary>
        private async Task<LoginOptionsTarget> ResolveLoginOptionsTargetAsync(string? oidcClientId, string? appClientId)
        {
            if (string.IsNullOrWhiteSpace(appClientId))
            {
                return string.IsNullOrWhiteSpace(oidcClientId)
                    ? new LoginOptionsTarget(LoginChannel.Embedded, null, null)
                    : new LoginOptionsTarget(LoginChannel.Oidc, await _authenticationRepository.GetOidcClientRegistrationAsync(oidcClientId), null);
            }

            if (!string.IsNullOrWhiteSpace(oidcClientId))
            {
                return new LoginOptionsTarget(LoginChannel.Embedded, null,
                    OAuthError.InvalidRequest("Send client_id or oidcClientId, not both."));
            }

            var (appClient, refused) = await ResolveAppClientAsync(appClientId);
            return new LoginOptionsTarget(LoginChannel.Embedded, appClient, refused ? UnknownAppClient() : null);
        }

        /// <summary>
        /// The OIDC client an app's own login form names, if it names one. A named client must exist and
        /// be active; naming none is not a refusal.
        /// </summary>
        private async Task<(OidcClientRegistration? Client, bool Refused)> ResolveAppClientAsync(string? appClientId)
        {
            if (string.IsNullOrWhiteSpace(appClientId))
                return (null, false);

            var client = await _authenticationRepository.GetOidcClientRegistrationAsync(appClientId);
            return client is { IsActive: true } ? (client, false) : (null, true);
        }

        private static BadRequestObjectResult UnknownAppClient() =>
            new(new { error = OAuthError.InvalidClient, error_description = "The named OIDC client is unknown or inactive." });

        private static ObjectResult LoginNotAllowed(LoginPolicyDecision decision) =>
            new(new { error = LoginPolicyRules.Error, error_description = decision.Message }) { StatusCode = StatusCodes.Status403Forbidden };

        private static BadRequestObjectResult InvalidProviderRedirectUri() =>
            new(new { error = "invalid_redirect_uri", error_description = "redirectUri is not registered for this provider" });

        private static BadRequestObjectResult AuthorizationUrlFailed() =>
            new(new { error = "authorization_url_generation_failed", error_description = "Could not start sign-in with this provider" });

        /// <summary>
        /// Build authorization URL with proper OAuth 2.0 parameters
        /// </summary>
        private string BuildAuthorizationUrl(IdentityProvider provider, string state, string redirectUri, string scope, string? codeChallenge = null)
        {
            try
            {
                // Standard OAuth 2.0 Authorization Code flow parameters
                var authUrl = provider.AuthorizationUrl;
                var separator = authUrl.Contains("?") ? "&" : "?";

                var authorizationUrl = $"{authUrl}{separator}" +
                    $"response_type=code&" +
                    $"client_id={Uri.EscapeDataString(provider.ClientId ?? "")}&" +
                    $"redirect_uri={Uri.EscapeDataString(redirectUri ?? "")}&" +
                    $"scope={Uri.EscapeDataString(scope)}&" +
                    $"state={Uri.EscapeDataString(state)}&" +
                    $"tenant_id={Uri.EscapeDataString(BlocksContext.GetContext().TenantId)}";

                // Add PKCE if required (code_challenge generated on frontend, passed from caller)
                if (provider.RequirePkce == true && !string.IsNullOrWhiteSpace(codeChallenge))
                {
                    authorizationUrl += $"&code_challenge={Uri.EscapeDataString(codeChallenge)}&code_challenge_method=S256";
                }

                return authorizationUrl;
            }
            catch
            {
                // Fallback to simple construction
                return $"{provider.AuthorizationUrl}?response_type=code&client_id={Uri.EscapeDataString(provider.ClientId ?? "")}&state={state}&redirect_uri={Uri.EscapeDataString(redirectUri)}&scope={Uri.EscapeDataString(scope)}";
            }
        }

        public async Task<bool> TriggerBackchannelLogoutAllAsync(HttpRequest httpRequest)
        {
            var bc = BlocksContext.GetContext();
            var logoutEventId = Guid.NewGuid().ToString("n");
            var clients = await _authenticationRepository.GetOIDCCredentialsByTenantAsync();
            var backchannelUris = clients
                .Select(client => client.BackChannelLogoutUri)
                .Where(uri => !string.IsNullOrWhiteSpace(uri))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (backchannelUris.Count == 0)
            {
                _logger.LogInformation("No backchannel logout URIs configured for tenant {TenantId}", bc?.TenantId);
                return true;
            }

            var requestPayload = new
            {
                logout_event_id = logoutEventId,
                user_id = bc?.UserId,
                tenant_id = bc?.TenantId,
                event_name = "logout_all",
                // Never the session id itself: it is the sign-in cookie. A receiver that holds the
                // token's sid can compute the same fingerprint (first 12 hex characters of its SHA-256).
                session_id = SecretLogMask.Fingerprint(httpRequest.Cookies[IdpConstants.BuildIdpSessionCookieKey(bc?.TenantId)]),
                occurred_at_utc = DateTime.UtcNow
            };

            using var httpClient = _httpClientFactory.CreateClient(OutboundHttpClients.BackchannelLogout);
            const int maxAttempts = 3;
            var allSucceeded = true;
            foreach (var uri in backchannelUris)
            {
                var delivered = false;
                for (var attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    await PersistBackchannelDeliveryAuditAsync(logoutEventId, uri!, "pending", attempt, null, "dispatching_backchannel_logout");

                    try
                    {
                        using var response = await httpClient.PostAsJsonAsync(uri!, requestPayload);
                        if (response.IsSuccessStatusCode)
                        {
                            delivered = true;
                            await PersistBackchannelDeliveryAuditAsync(logoutEventId, uri!, IdpConstants.StatusSent, attempt, (int)response.StatusCode, BackchannelAuditEvents.Delivered);
                            await PublishSecurityEventAsync(httpRequest, BackchannelAuditEvents.Succeeded, BackchannelAuditEvents.Dispatch, IdpConstants.StatusSuccess, null, logoutEventId, uri);
                            _logger.LogInformation(
                                "SecurityEvent backchannel_logout_succeeded event={LogoutEventId} tenant={TenantId} uri={Uri} attempt={Attempt}",
                                logoutEventId,
                                bc?.TenantId,
                                uri,
                                attempt);
                            break;
                        }

                            await PersistBackchannelDeliveryAuditAsync(logoutEventId, uri!, IdpConstants.StatusFailure, attempt, (int)response.StatusCode, BackchannelAuditEvents.DeliveryFailed);
                            await PublishSecurityEventAsync(httpRequest, BackchannelAuditEvents.Failed, BackchannelAuditEvents.Dispatch, IdpConstants.StatusFailure, $"status_{(int)response.StatusCode}", logoutEventId, uri);
                        _logger.LogWarning(
                            "SecurityEvent backchannel_logout_failed event={LogoutEventId} tenant={TenantId} uri={Uri} status={StatusCode} attempt={Attempt}",
                            logoutEventId,
                            bc?.TenantId,
                            uri,
                            (int)response.StatusCode,
                            attempt);
                    }

                    catch (Exception ex)
                    {
                        await PersistBackchannelDeliveryAuditAsync(logoutEventId, uri!, "failed_exception", attempt, null, ex.GetType().Name);
                        await PublishSecurityEventAsync(httpRequest, BackchannelAuditEvents.Exception, BackchannelAuditEvents.Dispatch, IdpConstants.StatusFailure, ex.GetType().Name, logoutEventId, uri);
                        _logger.LogWarning(
                            ex,
                            "SecurityEvent backchannel_logout_exception event={LogoutEventId} tenant={TenantId} uri={Uri} attempt={Attempt}",
                            logoutEventId,
                            bc?.TenantId,
                            uri,
                            attempt);
                    }

                    if (attempt < maxAttempts)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(IdpConstants.BackchannelRetryBackoffMilliseconds * attempt));
                    }
                }

                if (!delivered)
                {
                    allSucceeded = false;
                }
            }

            return allSucceeded;
        }

        private async Task PersistBackchannelDeliveryAuditAsync(string logoutEventId, string uri, string status, int attempt, int? statusCode, string details)
        {
            var bc = BlocksContext.GetContext();

            await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
            {
                UserId = bc?.UserId ?? string.Empty,
                TenantId = bc?.TenantId,
                Category = UserActivityCategory.Audit,
                Event = BackchannelAuditEvents.Delivery,
                Source = "auth-backchannel",
                Severity = status.StartsWith("failed", StringComparison.OrdinalIgnoreCase) ? "warn" : "info",
                Outcome = status,
                ReasonCode = details,
                Metadata = new Dictionary<string, string>
                {
                    { "logoutEventId", logoutEventId },
                    { "attempt", attempt.ToString() },
                    { "uri", uri },
                    { "statusCode", statusCode?.ToString() ?? "n/a" },
                    { "message", $"backchannel logout {status}" }
                }
            });
        }

        private async Task PublishSecurityEventAsync(HttpRequest request, string eventName, string actionBy, string outcome, string? reasonCode, string correlationId, string? targetUri = null)
        {
            var bc = BlocksContext.GetContext();

            await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
            {
                UserId = bc?.UserId ?? string.Empty,
                TenantId = bc?.TenantId,
                Category = UserActivityCategory.Audit,
                Event = eventName,
                Source = "auth-security",
                Severity = "low",
                Outcome = outcome,
                ReasonCode = reasonCode,
                CorrelationId = correlationId,
                SessionId = request?.Cookies[IdpConstants.BuildIdpSessionCookieKey(bc?.TenantId)],
                ClientId = targetUri,
                Context = new ActivityContext
                {
                    IpAddress = string.Join(",", _authenticationDomainService.GetVisitorsIpAddresses(request?.HttpContext)),
                    DeviceInformation = _authenticationDomainService.GetDeviceInfo(request?.Headers?.UserAgent.ToString() ?? string.Empty)
                },
                Metadata = new Dictionary<string, string> { { "actionBy", actionBy } }
            });
        }

        public async Task<ClaimsPrincipal?> GetPrincipalFromTokenAsync(HttpRequest request, string tenantId, bool IsUserInfoGetRequest = false)
        {
            try
            {
                var (token, _) = TokenHelper.GetToken(request, _tenants);
                var tenant = _tenants.GetTenantByID(tenantId);
                if (tenant == null)
                {
                    return null;
                }

                if (!string.IsNullOrEmpty(token))
                {
                    var tokenHandler = new JwtSecurityTokenHandler();
                    string cacheKey = $"{PublicCertCachePrefix}{tenant.TenantId}";
                    var certificateData = await _cacheClient.CacheDatabase().StringGetAsync(cacheKey);
                    var validationParams = tenant.JwtTokenParameters;
                    var publicCert = X509CertificateLoader.LoadPkcs12(certificateData, validationParams.PublicCertificatePassword);
                    var tokenValidationParameters = !IsUserInfoGetRequest ? new TokenValidationParameters { ValidateLifetime = true, ClockSkew = TimeSpan.Zero, IssuerSigningKey = new X509SecurityKey(publicCert), ValidateIssuerSigningKey = true, ValidateIssuer = true, ValidIssuer = validationParams?.Issuer, ValidAudience = DomainResolver.GetAudience(tenant), ValidateAudience = true, SaveSigninToken = true } :
                                                                          new TokenValidationParameters { ValidateLifetime = true, ClockSkew = TimeSpan.Zero, IssuerSigningKey = new X509SecurityKey(publicCert), ValidateIssuerSigningKey = true, ValidateIssuer = false, ValidateAudience = false, SaveSigninToken = true };
                    return tokenHandler.ValidateToken(token, tokenValidationParameters, out _);
                }
            }

            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while validating JWT token. TenantId: {TenantId}", tenantId);
                
            }

            return null;
        }

        public async Task<(bool IsValid, Dictionary<string, object> UserInfo)> BuildOidcUserInfoAsync(ClaimsPrincipal principal)
        {
            var sub = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                ?? principal.FindFirst(BlocksContext.USER_ID_CLAIM)?.Value;

            if (string.IsNullOrWhiteSpace(sub))
            {
                return (false, new Dictionary<string, object>());
            }

            var userInfo = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = sub
            };

            var grantedScopes = GetGrantedScopes(principal);
            var user = IsEnvironmentGone() ? null : await _authenticationRepository.GetUserByIdAsync(sub);

            if (HasScope(grantedScopes, "profile"))
            {
                var fullName = string.Join(' ', new[] { user?.FirstName, user?.LastName }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrWhiteSpace(fullName))
                {
                    userInfo["name"] = fullName;
                }
                if (!string.IsNullOrWhiteSpace(user?.UserName))
                {
                    userInfo["preferred_username"] = user.UserName;
                }
            }

            if (HasScope(grantedScopes, "email") && !string.IsNullOrWhiteSpace(user?.Email))
            {
                userInfo["email"] = user.Email;
            }

            if (HasScope(grantedScopes, "phone"))
            {
                AddSingleClaimIfPresent(principal, userInfo, "phone_number", BlocksContext.PHONE_NUMBER_CLAIM);
            }

            AddSingleClaimIfPresent(principal, userInfo, BlocksContext.TENANT_ID_CLAIM, BlocksContext.TENANT_ID_CLAIM);
            AddSingleClaimIfPresent(principal, userInfo, BlocksContext.ORGANIZATION_ID_CLAIM, BlocksContext.ORGANIZATION_ID_CLAIM);
            // Present only on the all-disabled "no-org" token (spec #668 H5), like org_id: echoed from the token.
            AddSingleClaimIfPresent(principal, userInfo, OAuth.JwtAccessTokenProvider.OrganizationStatusClaim, OAuth.JwtAccessTokenProvider.OrganizationStatusClaim);

            AddArrayClaimIfPresent(principal, userInfo, BlocksContext.ROLES_CLAIM, BlocksContext.ROLES_CLAIM);
            AddArrayClaimIfPresent(principal, userInfo, BlocksContext.PERMISSION_CLAIM, BlocksContext.PERMISSION_CLAIM);

            return (true, userInfo);
        }

        /// <summary>
        /// The caller is inside an environment that was deleted: there is no user store left to read. The console still
        /// has to learn who is signed in, or it cannot offer to leave the environment.
        /// </summary>
        private bool IsEnvironmentGone() =>
            BlocksContext.GetContext() is { Impersonated: true } context && _tenants.GetTenantByID(context.TenantId) is null;

        public async Task<Dictionary<string, object>?> BuildStandardOidcUserInfoAsync(ClaimsPrincipal principal)
        {
            ArgumentNullException.ThrowIfNull(principal);

            var sub = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                ?? principal.FindFirst(BlocksContext.USER_ID_CLAIM)?.Value;

            if (string.IsNullOrWhiteSpace(sub))
            {
                return null;
            }

            // A token whose sub is not a user (a client-credentials token, a deleted user) has no
            // UserInfo to give.
            var user = await _authenticationRepository.GetUserByIdAsync(sub);
            if (user == null)
            {
                return null;
            }

            var grantedScopes = GetGrantedScopes(principal);
            return OidcStandardUserInfo.Build(
                user,
                sub,
                grantedScopes.Count == 0 ? OidcStandardUserInfo.DefaultScopes : grantedScopes);
        }

        private static HashSet<string> GetGrantedScopes(ClaimsPrincipal principal)
        {
            var scopeValues = principal.FindAll("scope")
                .Concat(principal.FindAll("scp"))
                .Select(claim => claim.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value));

            return scopeValues
                .SelectMany(value => value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private static bool HasScope(HashSet<string> grantedScopes, string scope)
        {
            return grantedScopes.Count == 0 || grantedScopes.Contains(scope);
        }

        private static void AddSingleClaimIfPresent(ClaimsPrincipal principal, Dictionary<string, object> userInfo, string outputClaimName, string sourceClaimType)
        {
            var value = principal.FindFirst(sourceClaimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                userInfo[outputClaimName] = value;
            }
        }

        private static void AddArrayClaimIfPresent(ClaimsPrincipal principal, Dictionary<string, object> userInfo, string outputClaimName, string sourceClaimType)
        {
            var values = principal.FindAll(sourceClaimType)
                .Select(claim => claim.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (values.Length > 0)
            {
                userInfo[outputClaimName] = values;
            }
        }

        private async Task<IActionResult> BuildTokenResponseAsync(TokenResponse response, HttpContext httpContext)
        {
            if (!string.IsNullOrWhiteSpace(response.Error))
            {
                var statusCode = response.StatusCode > 0 ? response.StatusCode : StatusCodes.Status400BadRequest;
                var errorPayload = new Dictionary<string, object?>
                {
                    ["error"] = response.Error,
                    ["error_description"] = response.ErrorDescription,
                    ["redirect_url"] = response.SsoUserRedirectUrl
                };

                // An MFA challenge travels in the `Error` slot (`mfa_enabled`, HTTP 200) but it is
                // not a failure -- it is a prompt the caller has to be able to answer. Emitting only
                // the three keys above discarded the MfaId that HandleMfaAuthenticationAsync had just
                // minted, so a client on /auth/login could never build the second leg
                // (grant_type=mfa_code needs mfa_id + mfa_code + mfa_type) and MFA was a dead end on
                // this surface. Names match /oidc/login's contract and the mfa_* request fields on
                // EmbeddedLoginRequest.
                if (response.MfaRequired)
                {
                    errorPayload["mfa_required"] = true;
                    errorPayload["mfa_type"] = (int)response.UserMfa;
                    errorPayload["mfa_methods"] = response.MfaMethods;

                    // Absent on the enrollment branch (403 mfa_enrollment_required): no challenge was
                    // issued, so there is no handle to answer with. Omitted rather than sent null so a
                    // client cannot mistake it for a completable challenge.
                    if (!string.IsNullOrWhiteSpace(response.MfaId))
                    {
                        errorPayload["mfa_id"] = response.MfaId;
                    }
                }

                return new ObjectResult(errorPayload)
                {
                    StatusCode = statusCode
                };
            }

            var clientId = TryGetClientIdFromAccessToken(response.AccessToken);
            var useTokensCookie = await ResolveUseTokensCookieAsync(clientId);

            var cookiesSet = false;
            if (useTokensCookie)
            {
                cookiesSet = AppendCookies(response, httpContext);
            }

            await EnsureIdpSessionForLoginAsync(response, httpContext);

            return new OkObjectResult(TokenResponsePayload.Build(response, cookiesSet));
        }

        private async Task<bool> ResolveUseTokensCookieAsync(string? clientId)
        {
            if (string.IsNullOrWhiteSpace(clientId))
            {
                return true;
            }

            var registration = await _authenticationRepository.GetOidcClientRegistrationAsync(clientId);
            return registration?.UseTokensCookie ?? true;
        }

        private static string? TryGetClientIdFromAccessToken(string? accessToken)
        {
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return null;
            }

            try
            {
                var jwt = new JwtSecurityTokenHandler().ReadJwtToken(accessToken);
                return jwt.Claims.FirstOrDefault(c => c.Type == "client_id")?.Value
                    ?? jwt.Claims.FirstOrDefault(c => c.Type == "azp")?.Value;
            }
            catch
            {
                return null;
            }
        }

        private bool AppendCookies(TokenResponse response, HttpContext httpContext)
        {
            // Validate response has no error indicator
            if (!string.IsNullOrWhiteSpace(response.Error))
            {
                return false; // Cannot set cookies for error responses
            }

            // Validate access token is present
            if (string.IsNullOrWhiteSpace(response.AccessToken))
            {
                return false; // Cannot set cookies without valid access token
            }

            var bc = BlocksContext.GetContext();
            var tenant = _tenants.GetTenantByID(bc?.TenantId ?? "default");
            var (domain, _, isResolved) = DomainResolver.ResolveDomain(tenant, httpContext.Request);
            if (!isResolved || string.IsNullOrWhiteSpace(domain))
            {
                return false;
            }

            var accessCookieOptions = CreateCookieOptions(response.CookieDomain, response.ExpiresUtc);
            var refreshCookieOptions = CreateCookieOptions(response.CookieDomain, response.RefreshExpiresUtc);

            httpContext.Response.Cookies.Append($"{domain}", response.AccessToken, accessCookieOptions);

            if (!string.IsNullOrWhiteSpace(response.RefreshToken))
            {
                httpContext.Response.Cookies.Append($"{IdpConstants.RefreshTokenCookieName}_{domain}", response.RefreshToken, refreshCookieOptions);
            }

            return true;
        }

        /// <summary>
        /// Conditionally append tokens to cookies or return them in a response object
        /// based on client configuration (UseTokensCookie property from OidcClientRegistration)
        /// </summary>
        public Task<object> HandleTokenResponseConditionallyAsync(
            TokenResponse response,
            HttpResponse httpResponse,
            bool useTokensCookie,
            string? clientId = null)
        {
            // If response has an error, return error response immediately
            if (!string.IsNullOrWhiteSpace(response.Error))
            {
                return Task.FromResult<object>(new
                {
                    error = response.Error,
                    error_description = response.ErrorDescription,
                    tenant_id = BlocksContext.GetContext()?.TenantId ?? "default",
                    client_id = clientId,
                    status_code = response.StatusCode
                });
            }

            var cookiesSet = false;
            if (useTokensCookie)
            {
                cookiesSet = AppendCookies(response, httpResponse.HttpContext);
            }

            if (cookiesSet)
            {
                return Task.FromResult<object>(new
                {
                    token_type = response.TokenType ?? "Bearer",
                    expires_in = (response.ExpiresUtc - DateTime.UtcNow).TotalSeconds,
                    scope = response.Scope,
                    tenant_id = BlocksContext.GetContext()?.TenantId ?? "default",
                    client_id = clientId,
                    cookie_set = true
                });
            }

            // Fallback: return tokens in response body if cookies couldn't be set
            return Task.FromResult<object>(new
            {
                access_token = response.AccessToken,
                token_type = response.TokenType ?? "Bearer",
                expires_in = (response.ExpiresUtc - DateTime.UtcNow).TotalSeconds,
                refresh_token = response.RefreshToken,
                id_token = response.IdToken,
                scope = response.Scope,
                tenant_id = BlocksContext.GetContext()?.TenantId ?? "default",
                client_id = clientId,
                cookie_set = false
            });
        }

        private static CookieOptions CreateCookieOptions(string? domain, DateTime expiresUtc)
        {
            return DomainResolver.IsLocalhost()
                ? DomainResolver.CreateLoopbackCookieOptions(domain, expiresUtc)
                : DomainResolver.CreateProductionCookieOptions(domain, expiresUtc);
        }


        private async Task EnsureIdpSessionForLoginAsync(TokenResponse tokenResponse, HttpContext httpContext)
        {
            if (string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                return;
            }

            var handler = new JwtSecurityTokenHandler();
            var jwt = handler.ReadJwtToken(tokenResponse.AccessToken);
            var userId = jwt.Claims.FirstOrDefault(c => c.Type == BlocksContext.USER_ID_CLAIM)?.Value;
            var tenantId = jwt.Claims.FirstOrDefault(c => c.Type == BlocksContext.TENANT_ID_CLAIM)?.Value;

            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(tenantId))
            {
                return;
            }
            var bc = BlocksContext.GetContext();

            // The token mint has already resolved-or-created the IdP session for this login (using the
            // same request cookie, and replacing it when it named a dead session) and recorded the id
            // on the refresh token. That id is authoritative here. The mint only wrote its cookie to
            // the response, so the request cookie is stale or absent; consulting it first created a
            // second live session that logout could never reach.
            var sessionId = await ResolveCandidateIdpSessionIdAsync(tokenResponse, httpContext, bc?.TenantId);

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = await _authSession.CreateSessionAsync(userId, tenantId, httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            }
            else
            {
                sessionId = await ContinueOrReplaceIdpSessionAsync(sessionId, userId, tenantId, httpContext);
            }

            IdpSessionCookie.Append(
                httpContext.Request,
                httpContext.Response,
                _tenants.GetTenantByID(bc?.TenantId ?? string.Empty),
                bc?.TenantId,
                sessionId,
                tokenResponse.RefreshExpiresUtc);
        }

        private async Task<string?> ResolveCandidateIdpSessionIdAsync(TokenResponse tokenResponse, HttpContext httpContext, string? contextTenantId)
        {
            string? sessionId = null;
            if (!string.IsNullOrWhiteSpace(tokenResponse.RefreshToken))
            {
                sessionId = (await ReadRefreshTokenCacheAsync(tokenResponse.RefreshToken))?.SessionId;
            }

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = httpContext.Request.Cookies[IdpConstants.BuildIdpSessionCookieKey(contextTenantId)];
            }

            return sessionId;
        }

        private async Task<string> ContinueOrReplaceIdpSessionAsync(string sessionId, string userId, string tenantId, HttpContext httpContext)
        {
            var existingSession = await _authSession.GetSessionAsync(sessionId);
            if (existingSession == null || existingSession.RevokedAt.HasValue || existingSession.IsExpired())
            {
                return await _authSession.CreateSessionAsync(userId, tenantId, httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            }

            var accountExists = existingSession.Accounts.Any(a =>
                string.Equals(a.UserId, userId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.TenantId, tenantId, StringComparison.OrdinalIgnoreCase));

            if (!accountExists)
            {
                await _authSession.AddAccountAsync(sessionId, userId, tenantId, userId);
            }
            else
            {
                await _authSession.UpdateActivityAsync(sessionId);
            }

            // Rotate session id on successful login transition to reduce fixation risk.
            // Rotation re-points the refresh tokens at the new id, so the token issued above
            // keeps resolving to the live session.
            return await _authSession.RotateSessionAsync(sessionId, LoginAuditEvents.LoginSuccess) ?? sessionId;
        }

        public async Task<bool> EnsureIdpSessionForOidcCallbackAsync(HttpContext httpContext, string userId, string tenantId)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(tenantId))
            {
                _logger.LogWarning("Cannot ensure IdP session: userId or tenantId is empty");
                return false;
            }

            try
            {
                var bc = BlocksContext.GetContext();
                var sessionId = httpContext.Request.Cookies[IdpConstants.BuildIdpSessionCookieKey(bc?.TenantId)];
                if (string.IsNullOrWhiteSpace(sessionId))
                {
                    // Create new session for this OIDC callback
                    sessionId = await _authSession.CreateSessionAsync(userId, tenantId, httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                }
                else
                {
                    // Validate and potentially update existing session
                    var existingSession = await _authSession.GetSessionAsync(sessionId);
                    if (existingSession == null || existingSession.RevokedAt.HasValue || existingSession.IsExpired())
                    {
                        // Create new session if existing one is invalid
                        sessionId = await _authSession.CreateSessionAsync(userId, tenantId, httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                    }
                    else
                    {
                        // Add account to existing session if not present
                        var accountExists = existingSession.Accounts.Any(a =>
                            string.Equals(a.UserId, userId, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(a.TenantId, tenantId, StringComparison.OrdinalIgnoreCase));

                        if (!accountExists)
                        {
                            await _authSession.AddAccountAsync(sessionId, userId, tenantId, userId);
                        }
                        else
                        {
                            await _authSession.UpdateActivityAsync(sessionId);
                        }

                        // Rotate session on callback for security
                        sessionId = await _authSession.RotateSessionAsync(sessionId, LoginAuditEvents.OidcCallback) ?? sessionId;
                    }
                }

                // Set session cookie
                IdpSessionCookie.Append(
                    httpContext.Request,
                    httpContext.Response,
                    _tenants.GetTenantByID(tenantId),
                    bc?.TenantId,
                    sessionId,
                    DateTime.UtcNow.AddDays(IdpConstants.IdpSessionCookieTtlDays));
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error ensuring IdP session for OIDC callback: userId={UserId}, tenantId={TenantId}", userId, tenantId);
                return false;
            }
        }

        public async Task<BaseResponse> CreateIdentityProviderAsync(SaveIdentityProviderRequest request)
        {
            return await _authenticationDomainService.CreateIdentityProviderAsync(request);
        }

        public async Task<IdentityProvider?> GetIdentityProviderAsync(string provider)
        {
            return await _authenticationDomainService.GetIdentityProviderAsync(provider);
        }

        public async Task<IdentityProviderResponse?> GetIdentityProviderByIdAsync(string id)
        {
            return await _authenticationDomainService.GetIdentityProviderByIdAsync(id);
        }

        public async Task<List<IdentityProviderResponse>> GetAllIdentityProvidersAsync()
        {
            return await _authenticationDomainService.GetAllIdentityProvidersAsync();
        }

        public async Task<BaseResponse> UpdateIdentityProviderAsync(string id, UpdateIdentityProviderRequest request)
        {
            return await _authenticationDomainService.UpdateIdentityProviderAsync(id, request);
        }

        public async Task<BaseResponse> DeleteIdentityProviderAsync(string id)
        {
            return await _authenticationDomainService.DeleteIdentityProviderAsync(id);
        }

        public async Task<BaseResponse> UpdateIdentityProviderStatusAsync(string id, bool isActive)
        {
            return await _authenticationDomainService.UpdateIdentityProviderStatusAsync(id, isActive);
        }

        public async Task<RotateOidcClientSecretResponse> RotateOidcClientSecretAsync(string itemId)
        {
            return await _authenticationDomainService.RotateOidcClientSecretAsync(itemId);
        }
        public async Task<bool> IsTenantSharedWithUserAsync(string userId, string targetTenantId)
        {
            try
            {
                var collection = _authenticationRepository.GetCollectionByName<BsonDocument>("ProjectPeoples");
                // A row alone is an invitation, not membership: it counts once the person accepted it or
                // owns the environment, the same rule blocks-os applies to the console's project list.
                // Only the boolean true matches, so a missing flag or any other value reads as false.
                var filter = Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("UserId", userId),
                    Builders<BsonDocument>.Filter.Eq("TenantId", targetTenantId),
                    Builders<BsonDocument>.Filter.Or(
                        Builders<BsonDocument>.Filter.Eq("IsCreator", true),
                        Builders<BsonDocument>.Filter.Eq("IsInvitationConfirmed", true))
                );

                return await collection.Find(filter).Limit(1).AnyAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to validate ProjectPeople share for user {UserId} and tenant {TenantId}", LogText.Clean(userId), LogText.Clean(targetTenantId));
                return false;
            }
        }

        private async Task<bool> HasOidcClientConfigurationAsync(string clientId)
        {
            if (string.IsNullOrWhiteSpace(clientId))
            {
                return false;
            }

            var oidcClient = await _authenticationRepository.GetOidcClientRegistrationAsync(clientId);
            return oidcClient != null;
        }

        public async Task<IActionResult> ExecuteImpersonateAsync(ImpersonateRequest request, HttpRequest httpRequest, HttpResponse httpResponse)
        {
            var bc = BlocksContext.GetContext();
            var rootTenant = _tenants.GetTenantByID(bc!.TenantId);

            var (validation, userId, user) = await ValidateImpersonationRequestAsync(request, rootTenant, httpRequest);
            if (validation != null)
            {
                return validation;
            }

            var (rootDomain, rootCookieDomain, _) = DomainResolver.ResolveDomain(rootTenant, httpRequest);
            var rootRefreshToken = string.IsNullOrWhiteSpace(request.RefreshToken)
                ? CookieToken(httpRequest)
                : request.RefreshToken;

            if (string.IsNullOrWhiteSpace(rootRefreshToken))
            {
                return new UnauthorizedObjectResult(new { error = OAuthError.SessionExpired });
            }

            var authConfiguration = await _authenticationRepository.GetAuthenticationConfigurationAsync();

            // The same validity check every refresh consumer runs, so impersonation cannot start from a
            // session the refresh endpoint would already reject.
            var rootRefreshCache = await _authSession.TryResolveRefreshSessionAsync(rootRefreshToken, authConfiguration);

            if (rootRefreshCache == null)
            {
                return new UnauthorizedObjectResult(new { error = OAuthError.SessionExpired });
            }

            // The session being rotated must be the caller's own: impersonation rotates it into a token
            // for the user, so a session of anyone else is refused. (The IdP callback has no signed-in
            // caller; it rotates the session its own code exchange has just issued.)
            if (!string.IsNullOrWhiteSpace(bc.UserId) && !IsSessionOf(rootRefreshCache.UserId, userId))
            {
                await WriteImpersonationAuditEventAsync(httpRequest, LoginAuditEvents.ImpersonationStartDenied, userId, request.TargetTenantId, IdpConstants.SeverityWarn, "refresh_session_of_another_user", rootTenant.TenantId);
                return new UnauthorizedObjectResult(new { error = OAuthError.SessionExpired });
            }

            // A grace-window replay resolves to the successor; that is the token impersonation rotates.
            rootRefreshToken = rootRefreshCache.RefreshToken ?? rootRefreshToken;
            // Check for organization switch within existing impersonation
            var existingSessionId = string.IsNullOrWhiteSpace(bc.ImpersonationSessionId) ? request.ImpersonationId : bc.ImpersonationSessionId;

            if (!string.IsNullOrWhiteSpace(existingSessionId))
            {
                var switchResult = await TrySwitchOrganizationContextAsync(
                    existingSessionId,
                    request,
                    userId,
                    user,
                    rootTenant,
                    rootRefreshCache,
                    authConfiguration,
                    httpRequest,
                    httpResponse,
                    rootDomain,
                    bc.UserId);

                if (switchResult != null)
                {
                    return switchResult;
                }
            }

            try
            {

                var clientId = !string.IsNullOrWhiteSpace(rootRefreshCache.ClientId)
                    ? rootRefreshCache.ClientId
                    : request.ClientId;
                if (string.IsNullOrWhiteSpace(clientId) || !await HasOidcClientConfigurationAsync(clientId))
                {
                    return new ObjectResult(new
                    {
                        error = "invalid_client",
                        error_description = "Client configuration not found"
                    })
                    {
                        StatusCode = StatusCodes.Status401Unauthorized
                    };
                }

                string sessionId;
                try
                {
                    sessionId = await _authSession.CreateAndBackupImpersonationSessionAsync(
                        userId,
                        rootTenant.TenantId,
                        request.TargetTenantId,
                        clientId,
                        request.OrganizationId ?? "default");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to create impersonation session record for user {UserId}", LogText.Clean(userId));
                    return new ObjectResult(new { error = OAuthError.SessionCreationFailed, error_description = "Failed to create impersonation session" })
                    {
                        StatusCode = StatusCodes.Status500InternalServerError
                    };
                }

                _logger.LogInformation("Impersonation started by user {UserId} from root tenant {RootTenantId} to target tenant {TargetTenantId}", LogText.Clean(userId), rootTenant.TenantId, LogText.Clean(request.TargetTenantId));
                await WriteImpersonationAuditEventAsync(httpRequest, LoginAuditEvents.ImpersonationStarted, userId, request.TargetTenantId, IdpConstants.SeverityInfo, IdpConstants.StatusSuccess, rootTenant.TenantId);

                var tokenRequest = new TokenRequest
                {
                    GrantType = GrantTypes.ImpersonationCloud,
                    ClientId = clientId,
                    OrganizationId = !string.IsNullOrWhiteSpace(request.OrganizationId)
                        ? request.OrganizationId
                        : (string.IsNullOrWhiteSpace(request.OrganizationId) ? "default" : request.OrganizationId),
                    IsImpersonation = true,
                    OriginalTenantId = rootTenant.TenantId,
                    TargetTenantId = request.TargetTenantId,
                    ImpersonatorUserId = userId,
                    ImpersonationSessionId = sessionId,
                    Request = httpRequest,
                    // Impersonation is a rotation of the root lineage: the cap is inherited, not reset,
                    // the predecessor is superseded by the normal rotation path, and no login is counted.
                    RefreshToken = rootRefreshToken
                };

                var tokenResponse = await _authSession.ManageTokenAsync(tokenRequest, authConfiguration, user);
                if (!string.IsNullOrWhiteSpace(tokenResponse.Error))
                {
                    return new BadRequestObjectResult(new { error = tokenResponse.Error, error_description = tokenResponse.ErrorDescription });
                }

                var cookiesSet = AppendCookies(tokenResponse, httpResponse, rootDomain);

                var impersonationPayload = TokenResponsePayload.Build(tokenResponse, cookiesSet);
                impersonationPayload["impersonation_mode"] = true;
                if (!cookiesSet)
                {
                    impersonationPayload["impersonation_session_id"] = sessionId;
                }

                return new OkObjectResult(impersonationPayload);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error during impersonation for user {UserId} to tenant {TargetTenantId}", LogText.Clean(userId), LogText.Clean(request.TargetTenantId));
                return new ObjectResult(new { error = "impersonation_failed", error_description = "An unexpected error occurred during impersonation" })
                {
                    StatusCode = StatusCodes.Status500InternalServerError
                };
            }

        }
        /// <summary>A session that names a user belongs to that user only.</summary>
        private static bool IsSessionOf(string? sessionUserId, string userId)
            => string.IsNullOrWhiteSpace(sessionUserId) || string.Equals(sessionUserId, userId, StringComparison.Ordinal);

        private static bool AppendCookies(TokenResponse response, HttpResponse httpResponse, string domain)
        {
            return CookieHelper.AppendCookies(response, httpResponse, domain);
        }

        private static void DeleteCookie(HttpResponse httpResponse, string domain, CookieOptions accessCookieOptions, CookieOptions refreshCookieOptions)
        {
            CookieHelper.DeleteAccessAndRefreshTokenCookies(httpResponse, domain, accessCookieOptions, refreshCookieOptions);
        }


        private static void ClearImpersonationCookies(HttpResponse httpResponse, string domain, string cookieDomain)
        {
            if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(cookieDomain))
            {
                return;
            }
            var options = DomainResolver.CreateCookieOptions(cookieDomain, DateTime.UtcNow.AddDays(-1));
            // httpResponse.Cookies.Delete(IdpConstants.ImpersonationIdCookieName, options);
            httpResponse.Cookies.Delete($"{IdpConstants.RefreshTokenCookieName}_{domain}", options);
            httpResponse.Cookies.Delete(domain, options);
        }

        private async Task WriteImpersonationAuditEventAsync(HttpRequest httpRequest, string eventType, string userId, string targetTenantId, string severity, string status, string rootTenantId)
        {
            try
            {
                await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
                {
                    UserId = userId,
                    TenantId = rootTenantId,
                    Category = UserActivityCategory.Audit,
                    Event = eventType,
                    Source = "auth-impersonation",
                    Severity = severity,
                    Outcome = status,
                    Context = new ActivityContext
                    {
                        IpAddress = httpRequest.HttpContext.Connection.RemoteIpAddress?.ToString(),
                        UserAgent = httpRequest.Headers.UserAgent.ToString()
                    },
                    Metadata = string.IsNullOrWhiteSpace(targetTenantId)
                        ? null
                        : new Dictionary<string, string> { { "targetTenantId", targetTenantId } }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to persist impersonation audit event {EventType}", eventType);
            }
        }


        /// <summary>The impersonation session status a successful stop records.</summary>
        private const string ImpersonationStoppedStatus = "ended_by_admin_stop";

        public async Task<IActionResult> ExecuteStopImpersonationAsync(StopImpersonationRequest request, HttpRequest httpRequest, HttpResponse httpResponse)
        {
            var bc = BlocksContext.GetContext();
            ImpersonationSession? session = null;
            var rootTenant = _tenants.GetTenantByID(bc!.OriginalTenantId);
            var (rootDomain, rootCookieDomain, _) = DomainResolver.ResolveDomain(rootTenant, httpRequest);

            var impersonationSessionId = string.IsNullOrWhiteSpace(request.ImpersonationId)
                ? bc!.ImpersonationSessionId
                : request.ImpersonationId;

            if (!string.IsNullOrWhiteSpace(impersonationSessionId))
            {
                session = await _authenticationRepository.GetImpersonationSessionByIdAsync(impersonationSessionId);
            }

            if (session == null)
            {
                await WriteImpersonationAuditEventAsync(httpRequest, LoginAuditEvents.ImpersonationStopFailed, bc!.UserId, null, IdpConstants.SeverityWarn, OAuthError.SessionNotFound, rootTenant.TenantId);
                ClearImpersonationCookies(httpResponse, rootDomain, rootCookieDomain);
                return new UnauthorizedObjectResult(new { error = OAuthError.SessionExpired });
            }

            var refreshToken = string.IsNullOrWhiteSpace(request.RefreshToken)
                ? CookieToken(httpRequest)
                : request.RefreshToken;

            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                return new UnauthorizedObjectResult(new { error = "invalid_refresh_token" });
            }

            var configuration = await _authenticationRepository.GetAuthenticationConfigurationAsync();

            var rootRefreshCache = await _authSession.TryResolveRefreshSessionAsync(refreshToken, configuration);

            // A stop whose answer never reached the client leaves it holding the impersonated token it
            // presented here, while the lineage has already moved back to root. Its retry resolves onto that
            // root successor; refusing it used to strand the client on the project's access token until
            // that expired. Issuing the root pair again finishes the stop it already asked for.
            // The lineage is the evidence: only a stop moves an impersonated lineage back to root, and the
            // caller still carries this impersonation's access token. The session record is not consulted.
            // The endpoint has already reset the context to root (Impersonated is false here); only an
            // impersonated access token carries an impersonation session id, so that id is what ties the
            // caller to this impersonation.
            var isRetryOfFinishedStop = rootRefreshCache != null
                && !rootRefreshCache.Impersonated
                && !string.Equals(rootRefreshCache.RefreshToken, refreshToken, StringComparison.Ordinal)
                && string.Equals(bc.ImpersonationSessionId, session.Id, StringComparison.Ordinal)
                && string.Equals(rootRefreshCache.UserId, bc.UserId, StringComparison.OrdinalIgnoreCase);

            if (rootRefreshCache == null || (!rootRefreshCache.Impersonated && !isRetryOfFinishedStop))
            {
                return new UnauthorizedObjectResult(new { error = "invalid_refresh_token" });
            }

            // A grace-window replay resolves to the successor; that is the token to rotate away from.
            refreshToken = rootRefreshCache.RefreshToken ?? refreshToken;

            var tokenRequest = new TokenRequest
            {
                GrantType = GrantTypes.ImpersonationCloud,
                ClientId = !string.IsNullOrWhiteSpace(session.ClientId) ? session.ClientId : rootRefreshCache.ClientId,
                OrganizationId = session.OrganizationId,
                IsImpersonation = false,
                OriginalTenantId = session.RootTenantId,
                TargetTenantId = session.TargetTenantId,
                ImpersonatorUserId = bc.UserId,
                Request = httpRequest,
                // Stopping impersonation rotates the same lineage back to the root user.
                RefreshToken = refreshToken
            };

            // Get root user
            var rootUser = !string.IsNullOrWhiteSpace(bc!.UserId) ? await _authenticationRepository.GetUserByIdAsync(bc!.UserId) : null;
            if (rootUser == null)
            {
                await WriteImpersonationAuditEventAsync(httpRequest, LoginAuditEvents.ImpersonationStopFailed, bc!.UserId, session.TargetTenantId, IdpConstants.SeverityWarn, OAuthError.RootUserNotFound, rootTenant.TenantId);
                ClearImpersonationCookies(httpResponse, rootDomain, rootCookieDomain);
                return new BadRequestObjectResult(new { error = "session_expired" });
            }

            var tokenResponse = await _authSession.ManageTokenAsync(tokenRequest, configuration, rootUser);
            if (!string.IsNullOrWhiteSpace(tokenResponse.Error))
            {
                await WriteImpersonationAuditEventAsync(httpRequest, LoginAuditEvents.ImpersonationStopFailed, bc!.UserId, session.TargetTenantId, IdpConstants.SeverityWarn, tokenResponse.Error, rootTenant.TenantId);
                ClearImpersonationCookies(httpResponse, rootDomain, rootCookieDomain);
                return new BadRequestObjectResult(new { error = tokenResponse.Error });
            }

            if (isRetryOfFinishedStop)
            {
                // Recorded and audited by the attempt whose answer was lost.
                _logger.LogInformation("Impersonation stop retried after it had already finished; root session issued again for session {SessionId}", LogText.Clean(impersonationSessionId));
            }
            else
            {
                try
                {
                    var updates = new Dictionary<string, object>
                        {
                            { "status", ImpersonationStoppedStatus },
                            { "ended_at", DateTime.UtcNow }
                        };
                    await _authenticationRepository.UpdateImpersonationSessionAsync(impersonationSessionId, updates);
                    // httpResponse.Cookies.Delete(IdpConstants.ImpersonationIdCookieName);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to cleanup impersonation session {SessionId}", LogText.Clean(impersonationSessionId));
                }

                await WriteImpersonationAuditEventAsync(httpRequest, LoginAuditEvents.ImpersonationStopped, bc!.UserId, session.TargetTenantId, IdpConstants.SeverityInfo, IdpConstants.StatusSuccess, rootTenant.TenantId);
            }

            var cookiesSet = AppendCookies(tokenResponse, httpResponse, rootDomain);
            if (!cookiesSet)
            {
                return new OkObjectResult(new
                {
                    impersonation_mode = false,
                    access_token = tokenResponse.AccessToken,
                    refresh_token = tokenResponse.RefreshToken,
                    token_type = tokenResponse.TokenType,
                    expires_in = tokenResponse.ExpiresIn,
                    scope = tokenResponse.Scope,
                    id_token = tokenResponse.IdToken,
                    cookie_set = false,
                });
            }
            _logger.LogInformation("Impersonation stopped manually and root session restored");
            return new OkObjectResult(new StopImpersonationResponse { impersonation_mode = false });
        }


        private async Task<(IActionResult? Error, string UserId, Blocks.Genesis.Entities.Iam.User User)> ValidateImpersonationRequestAsync(
            ImpersonateRequest request,
            Tenant? rootTenant,
            HttpRequest httpRequest)
        {
            if (rootTenant == null || !rootTenant.IsRootTenant)
            {
                return (new ObjectResult(new
                {
                    error = "forbidden",
                    error_description = "Only root-tenant users are allowed to start impersonation"
                })
                {
                    StatusCode = StatusCodes.Status403Forbidden
                }, string.Empty, null!);
            }

            if (string.IsNullOrWhiteSpace(request.TargetTenantId))
            {
                return (new BadRequestObjectResult(new { error = "invalid_request", error_description = "targeted_tenant_id is required" }), string.Empty, null!);
            }

            var targetTenant = _tenants.GetTenantByID(request.TargetTenantId);
            if (targetTenant == null)
            {
                return (new BadRequestObjectResult(new { error = "invalid_target_tenant", error_description = "Target tenant does not exist" }), string.Empty, null!);
            }

            var bc = BlocksContext.GetContext();
            var userId = string.IsNullOrWhiteSpace(bc!.UserId) ? request.ImpersontingUserId : bc.UserId;
            if (string.IsNullOrWhiteSpace(userId))
            {
                return (new UnauthorizedObjectResult(new { error = "invalid_user" }), string.Empty, null!);
            }

            var user = await _authenticationRepository.GetUserByIdAsync(userId);
            if (user == null)
            {
                return (new UnauthorizedObjectResult(new { error = "invalid_user" }), string.Empty, null!);
            }

            var isSharedWithUser = await IsTenantSharedWithUserAsync(userId, request.TargetTenantId);
            if (!isSharedWithUser)
            {
                await WriteImpersonationAuditEventAsync(httpRequest, LoginAuditEvents.ImpersonationStartDenied, userId, request.TargetTenantId, IdpConstants.SeverityWarn, OAuthError.NotSharedWithUser, rootTenant.TenantId);
                return (new ObjectResult(new
                {
                    error = "forbidden",
                    error_description = "Target tenant is not shared with the requesting user"
                })
                {
                    StatusCode = StatusCodes.Status403Forbidden
                }, string.Empty, user);
            }

            return (null, userId, user);
        }

        private async Task<IActionResult?> TrySwitchOrganizationContextAsync(
            string existingSessionId,
            ImpersonateRequest request,
            string userId,
            Blocks.Genesis.Entities.Iam.User user,
            Tenant rootTenant,
            RefreshTokenCache? rootRefreshCache,
            IdentityConfiguration authConfiguration,
            HttpRequest httpRequest,
            HttpResponse httpResponse,
            string? rootDomain,
            string? bcUserId)
        {
            var existingSession = await _authenticationRepository.GetImpersonationSessionByIdAsync(existingSessionId);
            if (existingSession == null
                || existingSession.Status != "active"
                || !IsSessionOf(existingSession.UserId, userId)
                || !string.Equals(existingSession.TargetTenantId, request.TargetTenantId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var switchOrgSuccess = await _authSession.SwitchOrganizationContextAsync(
                existingSessionId,
                request.OrganizationId ?? "default");

            if (!switchOrgSuccess)
            {
                return null;
            }

            try
            {
                var newTokenRequest = new TokenRequest
                {
                    GrantType = GrantTypes.ImpersonationCloud,
                    ClientId = rootRefreshCache?.ClientId,
                    OrganizationId = request.OrganizationId ?? "default",
                    IsImpersonation = true,
                    OriginalTenantId = rootTenant.TenantId,
                    TargetTenantId = request.TargetTenantId,
                    ImpersonatorUserId = userId,
                    Request = httpRequest,
                    ImpersonationSessionId = existingSessionId,
                    // Switching organization rotates the lineage rather than starting a new one, so the
                    // absolute cap carries forward untouched.
                    RefreshToken = rootRefreshCache?.RefreshToken
                };

                var newTokenResponse = await _authSession.ManageTokenAsync(newTokenRequest, authConfiguration, user);

                if (!string.IsNullOrWhiteSpace(newTokenResponse.Error))
                {
                    _logger.LogError("Token issuance failed during org switch for session {SessionId}. Error: {Error}", LogText.Clean(existingSessionId), LogText.Clean(newTokenResponse.Error));
                    return new ObjectResult(new { error = newTokenResponse.Error, error_description = "Failed to issue new tokens after organization switch" })
                    {
                        StatusCode = StatusCodes.Status500InternalServerError
                    };
                }

                await WriteImpersonationAuditEventAsync(httpRequest, "org_switched", userId, request.TargetTenantId, IdpConstants.SeverityInfo, IdpConstants.StatusSuccess, rootTenant.TenantId);

                var cookiesSet = AppendCookies(newTokenResponse, httpResponse, rootDomain);
                if (cookiesSet)
                {
                    _logger.LogInformation("Organization switched by user {UserId} in impersonation session {SessionId} to org {OrgId} with new tokens", LogText.Clean(bcUserId), LogText.Clean(existingSessionId), LogText.Clean(request.OrganizationId));
                }

                var orgSwitchPayload = TokenResponsePayload.Build(newTokenResponse, cookiesSet);
                orgSwitchPayload["impersonation_mode"] = true;
                orgSwitchPayload["org_switched"] = true;
                return new OkObjectResult(orgSwitchPayload);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error during organization switch for session {SessionId}", LogText.Clean(existingSessionId));
                return new ObjectResult(new { error = "org_switch_failed", error_description = "An unexpected error occurred during organization switch" })
                {
                    StatusCode = StatusCodes.Status500InternalServerError
                };
            }
        }


    }
}
