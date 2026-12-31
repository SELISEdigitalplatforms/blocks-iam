using XUnitTest.TestSupport;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.Dtos;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.Dtos;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using FluentAssertions;
using Idp.DomainService.Oidc.Contracts;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Dtos;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth
{
    public class AuthenticationServiceTests : IDisposable
    {
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<IAuthenticationRepository> _repo = new();
        private readonly Mock<IAuthenticationDomainService> _domain = new();
        private readonly Mock<IAuthSessionFacade> _session = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly Mock<IUserActivityDispatcher> _activity = new();
        private readonly Mock<IRefreshTokenRepository> _refresh = new();
        private readonly Mock<IHttpClientFactory> _httpFactory = new();
        private FakeLoginPolicy LoginPolicy { get; } = new();

        private const string TenantId = "tenant-1";

        public AuthenticationServiceTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TenantId, roles: null, userId: "actor-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: null, applicationDomain: "test"));
            _activity.Setup(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>())).Returns(Task.CompletedTask);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private AuthenticationService Create() =>
            new(NullLogger<AuthenticationService>.Instance, _cache.Object, _repo.Object, _domain.Object,
                _session.Object, _tenants.Object, _activity.Object, _refresh.Object, LoginPolicy, _httpFactory.Object);

        private static DefaultHttpContext HttpContextWithCookie(string? name = null, string? value = null)
        {
            var ctx = new DefaultHttpContext();
            if (name != null)
                ctx.Request.Headers["Cookie"] = $"{name}={value}";
            return ctx;
        }

        private static IdentityProvider SocialProvider(bool active = true, string type = "social") => new()
        {
            ItemId = "idp-1", Provider = "google", ProviderType = type, ClientId = "cid",
            ClientSecret = "s", TokenEndpointAuthMethod = "client_secret_post",
            DisplayName = "Google", IsActive = active, AuthorizationUrl = "https://accounts.google.com/o/oauth2/v2/auth",
            RedirectUris = new List<string> { "https://app/cb" }, Scope = "openid email"
        };

        // ---------- BuildFlowResultAsync ----------

        [Fact]
        public async Task BuildFlowResult_Error_ReturnsObjectResultWithStatus()
        {
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult
            {
                Error = "invalid_grant", ErrorDescription = "bad", StatusCode = 401
            }, new DefaultHttpContext());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(401);
        }

        [Fact]
        public async Task BuildFlowResult_NoTokenResponse_ReturnsServerError()
        {
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = null }, new DefaultHttpContext());
            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        }

        // An MFA challenge rides in the `Error` slot but is a prompt, not a failure. The
        // payload used to be trimmed to error/error_description/redirect_url, which dropped
        // the MfaId the challenge had just minted -- leaving a /auth/login client with no way
        // to build the grant_type=mfa_code second leg. These pin the handle to the response.
        [Fact]
        public async Task BuildFlowResult_MfaChallenge_CarriesMfaIdTypeAndMethods()
        {
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult
            {
                TokenResponse = new TokenResponse
                {
                    Error = OAuthError.MfaEnabled,
                    ErrorDescription = "Mfa code required",
                    MfaRequired = true,
                    MfaId = "mfa-1",
                    UserMfa = UserMfaType.Email,
                    MfaMethods = "Email",
                    StatusCode = StatusCodes.Status200OK
                }
            }, new DefaultHttpContext());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status200OK);

            var payload = obj.Value.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
            payload["error"].Should().Be(OAuthError.MfaEnabled);
            payload["mfa_required"].Should().Be(true);
            payload["mfa_id"].Should().Be("mfa-1");
            payload["mfa_type"].Should().Be((int)UserMfaType.Email);
            payload["mfa_methods"].Should().Be("Email");
        }

        [Fact]
        public async Task BuildFlowResult_MfaEnrollmentRequired_OmitsMfaId()
        {
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult
            {
                TokenResponse = new TokenResponse
                {
                    Error = OAuthError.MfaEnrollmentRequired,
                    ErrorDescription = "Mfa enrollment is required before authentication can complete",
                    MfaRequired = true,
                    MfaMethods = "Email,TOTP",
                    StatusCode = StatusCodes.Status403Forbidden
                }
            }, new DefaultHttpContext());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

            var payload = obj.Value.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
            payload["mfa_required"].Should().Be(true);
            payload["mfa_methods"].Should().Be("Email,TOTP");
            // No challenge was issued, so there is no handle to answer with. Omitted rather
            // than null so a client cannot mistake it for a completable challenge.
            payload.Should().NotContainKey("mfa_id");
        }

        [Fact]
        public async Task BuildFlowResult_NonMfaError_CarriesNoMfaKeys()
        {
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult
            {
                TokenResponse = new TokenResponse
                {
                    Error = OAuthError.InValidUseNamePassword,
                    ErrorDescription = "Invalid username or password",
                    StatusCode = StatusCodes.Status401Unauthorized
                }
            }, new DefaultHttpContext());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

            var payload = obj.Value.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
            payload.Keys.Should().BeEquivalentTo(new[] { "error", "error_description", "redirect_url" });
        }

        // ---------- UpdateIdpSessionForLogoutAsync ----------

        [Fact]
        public async Task UpdateIdpSessionForLogout_NoSessionCookie_ReturnsTrue()
        {
            var result = await Create().UpdateIdpSessionForLogoutAsync(new DefaultHttpContext(), new System.Security.Claims.ClaimsPrincipal(), false);
            result.Should().BeTrue();
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_GlobalLogout_RevokesSession()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-1");
            _session.Setup(s => s.RevokeSessionAsync("sess-1", "logout_all")).ReturnsAsync(true);

            var result = await Create().UpdateIdpSessionForLogoutAsync(ctx, new System.Security.Claims.ClaimsPrincipal(), true);

            result.Should().BeTrue();
            _session.Verify(s => s.RevokeSessionAsync("sess-1", "logout_all"), Times.Once);
        }

        /// <summary>
        /// Replaces UpdateIdpSessionForLogout_CookieWinsOverFallback, which asserted the opposite:
        /// that a fallback session must NOT be revoked when a cookie is present. The cookie's
        /// session is added to the fallbacks rather than replacing them, so a logout cannot leave a
        /// session live merely because it was not the one carrying the cookie.
        /// </summary>
        [Fact]
        public async Task UpdateIdpSessionForLogout_RevokesTheCookieSessionAndEveryFallback()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-cookie");
            _session.Setup(s => s.RevokeSessionAsync("sess-cookie", "logout_all")).ReturnsAsync(true);
            _session.Setup(s => s.RevokeSessionAsync("sess-fallback", "logout_all")).ReturnsAsync(true);

            var result = await Create().UpdateIdpSessionForLogoutAsync(
                ctx,
                new System.Security.Claims.ClaimsPrincipal(),
                true,
                new[] { "sess-fallback" });

            result.Should().BeTrue();
            _session.Verify(s => s.RevokeSessionAsync("sess-cookie", "logout_all"), Times.Once);
            _session.Verify(s => s.RevokeSessionAsync("sess-fallback", "logout_all"), Times.Once);
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_CookieAlsoListedAsFallback_IsRevokedOnce()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-shared");
            _session.Setup(s => s.RevokeSessionAsync("sess-shared", "logout_all")).ReturnsAsync(true);

            var result = await Create().UpdateIdpSessionForLogoutAsync(
                ctx,
                new System.Security.Claims.ClaimsPrincipal(),
                true,
                new[] { "sess-shared" });

            result.Should().BeTrue();
            _session.Verify(s => s.RevokeSessionAsync("sess-shared", "logout_all"), Times.Once);
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_BlankFallbackEntries_AreIgnored()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-cookie");
            _session.Setup(s => s.RevokeSessionAsync("sess-cookie", "logout_all")).ReturnsAsync(true);

            var result = await Create().UpdateIdpSessionForLogoutAsync(
                ctx,
                new System.Security.Claims.ClaimsPrincipal(),
                true,
                new[] { "", "   " });

            result.Should().BeTrue();
            _session.Verify(s => s.RevokeSessionAsync("sess-cookie", "logout_all"), Times.Once);
            _session.Verify(s => s.RevokeSessionAsync(It.Is<string>(id => string.IsNullOrWhiteSpace(id)), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_NoCookie_UsesFallbackSession()
        {
            var principal = new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity(new[]
                {
                    new System.Security.Claims.Claim("user_id", "actor-1")
                }));
            _session.Setup(s => s.RemoveAccountAsync("sess-fallback", "actor-1", TenantId)).ReturnsAsync(true);
            _session.Setup(s => s.GetSessionAsync("sess-fallback")).ReturnsAsync((IdpSessionModel)null!);

            var result = await Create().UpdateIdpSessionForLogoutAsync(
                new DefaultHttpContext(),
                principal,
                false,
                new[] { "sess-fallback" });

            result.Should().BeTrue();
            _session.Verify(s => s.RemoveAccountAsync("sess-fallback", "actor-1", TenantId), Times.Once);
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_EmptyPrincipal_UsesContextUserId()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-1");
            _session.Setup(s => s.RemoveAccountAsync("sess-1", "actor-1", TenantId)).ReturnsAsync(true);
            _session.Setup(s => s.GetSessionAsync("sess-1")).ReturnsAsync((IdpSessionModel)null!);

            var result = await Create().UpdateIdpSessionForLogoutAsync(ctx, new System.Security.Claims.ClaimsPrincipal(), false);

            result.Should().BeTrue();
            _session.Verify(s => s.RemoveAccountAsync("sess-1", "actor-1", TenantId), Times.Once);
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_MultipleFallbackSessions_RemovesAccountFromEach()
        {
            var principal = new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity(new[]
                {
                    new System.Security.Claims.Claim("user_id", "actor-1")
                }));
            _session.Setup(s => s.RemoveAccountAsync("sess-fallback-1", "actor-1", TenantId)).ReturnsAsync(true);
            _session.Setup(s => s.RemoveAccountAsync("sess-fallback-2", "actor-1", TenantId)).ReturnsAsync(true);
            _session.Setup(s => s.GetSessionAsync("sess-fallback-1")).ReturnsAsync((IdpSessionModel)null!);

            var result = await Create().UpdateIdpSessionForLogoutAsync(
                new DefaultHttpContext(),
                principal,
                false,
                new[] { "sess-fallback-1", "sess-fallback-2" });

            result.Should().BeTrue();
            _session.Verify(s => s.RemoveAccountAsync("sess-fallback-1", "actor-1", TenantId), Times.Once);
            _session.Verify(s => s.RemoveAccountAsync("sess-fallback-2", "actor-1", TenantId), Times.Once);
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_NoUserId_ReturnsFalse()
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TenantId, roles: null, userId: "", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: null, applicationDomain: "test"));

            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-1");
            var result = await Create().UpdateIdpSessionForLogoutAsync(ctx, new System.Security.Claims.ClaimsPrincipal(), false);

            result.Should().BeFalse();
        }

        private static IdpSessionModel LiveSession(string sessionId, params (string UserId, string TenantId)[] accounts) => new()
        {
            SessionId = sessionId,
            TenantId = TenantId,
            Accounts = accounts.Select(a => new IdpSessionAccount { UserId = a.UserId, TenantId = a.TenantId, LoginAt = DateTime.UtcNow }).ToList(),
            IdleExpiry = DateTime.UtcNow.AddHours(1),
            AbsoluteExpiry = DateTime.UtcNow.AddDays(1)
        };

        [Fact]
        public async Task UpdateIdpSessionForLogout_LastAccountForTenant_RevokesWholeSession()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-1");
            var revoked = LiveSession("sess-1", ("actor-1", TenantId));
            revoked.RevokedAt = DateTime.UtcNow;
            _session.SetupSequence(s => s.GetSessionAsync("sess-1"))
                .ReturnsAsync(LiveSession("sess-1", ("actor-1", TenantId)))
                .ReturnsAsync(revoked);
            _session.Setup(s => s.RevokeSessionAsync("sess-1", "logout")).ReturnsAsync(true);

            var result = await Create().UpdateIdpSessionForLogoutAsync(ctx, new System.Security.Claims.ClaimsPrincipal(), false);

            result.Should().BeTrue();
            _session.Verify(s => s.RevokeSessionAsync("sess-1", "logout"), Times.Once);
            _session.Verify(s => s.RemoveAccountAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_OtherAccountRemains_RemovesAccountAndKeepsCookie()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-1");
            _session.Setup(s => s.GetSessionAsync("sess-1"))
                .ReturnsAsync(LiveSession("sess-1", ("actor-1", TenantId), ("other-1", TenantId)));
            _session.Setup(s => s.RemoveAccountAsync("sess-1", "actor-1", TenantId)).ReturnsAsync(true);

            var result = await Create().UpdateIdpSessionForLogoutAsync(ctx, new System.Security.Claims.ClaimsPrincipal(), false);

            result.Should().BeFalse();
            _session.Verify(s => s.RemoveAccountAsync("sess-1", "actor-1", TenantId), Times.Once);
            _session.Verify(s => s.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        /// <summary>
        /// The user's other browsers and devices hold their own IdP sessions. A normal logout must
        /// leave them alone: signing out on one device is not signing out everywhere.
        /// </summary>
        [Fact]
        public async Task UpdateIdpSessionForLogout_NormalLogout_DoesNotTouchSessionsOnOtherDevices()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-laptop");
            _session.Setup(s => s.GetUserSessionsAsync("actor-1", TenantId))
                .ReturnsAsync(new[] { LiveSession("sess-laptop", ("actor-1", TenantId)), LiveSession("sess-phone", ("actor-1", TenantId)) });
            _session.Setup(s => s.GetSessionAsync("sess-laptop")).ReturnsAsync(LiveSession("sess-laptop", ("actor-1", TenantId)));
            _session.Setup(s => s.RevokeSessionAsync("sess-laptop", "logout")).ReturnsAsync(true);

            await Create().UpdateIdpSessionForLogoutAsync(ctx, new System.Security.Claims.ClaimsPrincipal(), false);

            _session.Verify(s => s.RevokeSessionAsync("sess-laptop", "logout"), Times.Once);
            _session.Verify(s => s.RevokeSessionAsync("sess-phone", It.IsAny<string>()), Times.Never);
            _session.Verify(s => s.RemoveAccountAsync("sess-phone", It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _session.Verify(s => s.GetUserSessionsAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_GlobalLogout_AlsoRevokesSessionsResolvedByUser()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-1");
            var dead = LiveSession("sess-dead", ("actor-1", TenantId));
            dead.RevokedAt = DateTime.UtcNow.AddMinutes(-5);
            _session.Setup(s => s.GetUserSessionsAsync("actor-1", TenantId))
                .ReturnsAsync(new[] { LiveSession("sess-2", ("actor-1", TenantId)), dead });
            _session.Setup(s => s.RevokeSessionAsync(It.IsAny<string>(), "logout_all")).ReturnsAsync(true);

            var result = await Create().UpdateIdpSessionForLogoutAsync(ctx, new System.Security.Claims.ClaimsPrincipal(), true);

            result.Should().BeTrue();
            _session.Verify(s => s.RevokeSessionAsync("sess-1", "logout_all"), Times.Once);
            _session.Verify(s => s.RevokeSessionAsync("sess-2", "logout_all"), Times.Once);
            _session.Verify(s => s.RevokeSessionAsync("sess-dead", It.IsAny<string>()), Times.Never);
        }

        /// <summary>
        /// An impersonating admin holds accounts under the root and the target tenant, and the logout
        /// arrives with the context reset to the root tenant. Matching by user across tenants revokes
        /// the whole session instead of leaving the target-tenant account behind.
        /// </summary>
        [Fact]
        public async Task UpdateIdpSessionForLogout_AccountsAcrossTenantsForSameUser_RevokesWholeSession()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-1");
            var revoked = LiveSession("sess-1", ("actor-1", TenantId), ("actor-1", "target-tenant"));
            revoked.RevokedAt = DateTime.UtcNow;
            _session.SetupSequence(s => s.GetSessionAsync("sess-1"))
                .ReturnsAsync(LiveSession("sess-1", ("actor-1", TenantId), ("actor-1", "target-tenant")))
                .ReturnsAsync(revoked);
            _session.Setup(s => s.RevokeSessionAsync("sess-1", "logout")).ReturnsAsync(true);

            var result = await Create().UpdateIdpSessionForLogoutAsync(ctx, new System.Security.Claims.ClaimsPrincipal(), false);

            result.Should().BeTrue();
            _session.Verify(s => s.RevokeSessionAsync("sess-1", "logout"), Times.Once);
            _session.Verify(s => s.RemoveAccountAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task UpdateIdpSessionForLogout_OtherUserRemains_RemovesEveryAccountOfThisUser()
        {
            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-1");
            _session.Setup(s => s.GetSessionAsync("sess-1"))
                .ReturnsAsync(LiveSession("sess-1", ("actor-1", TenantId), ("actor-1", "target-tenant"), ("other-1", TenantId)));
            _session.Setup(s => s.RemoveAccountAsync("sess-1", "actor-1", It.IsAny<string>())).ReturnsAsync(true);

            var result = await Create().UpdateIdpSessionForLogoutAsync(ctx, new System.Security.Claims.ClaimsPrincipal(), false);

            result.Should().BeFalse();
            _session.Verify(s => s.RemoveAccountAsync("sess-1", "actor-1", TenantId), Times.Once);
            _session.Verify(s => s.RemoveAccountAsync("sess-1", "actor-1", "target-tenant"), Times.Once);
            _session.Verify(s => s.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        // ---------- ClearIdpSessionCookie ----------

        /// <summary>
        /// A browser deletes a cookie only when name, Domain and Path match exactly. Older builds
        /// wrote the cookie under several Domain scopes, so the clear has to expire all of them.
        /// </summary>
        [Fact]
        public void ClearIdpSessionCookie_ExpiresEveryHistoricalScope()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(TenantWithApps());
            var ctx = new DefaultHttpContext();
            ctx.Request.Headers["Origin"] = AppOrigin;

            Create().ClearIdpSessionCookie(ctx.Response);

            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var setCookies = ctx.Response.Headers.SetCookie.ToArray();
            setCookies.Should().OnlyContain(c => c!.StartsWith(cookieKey + "=", StringComparison.Ordinal));
            setCookies.Should().Contain(c => !c!.Contains("domain=", StringComparison.OrdinalIgnoreCase));
            setCookies.Should().Contain(c => c!.Contains("domain=.example.com", StringComparison.OrdinalIgnoreCase));
            setCookies.Should().Contain(c => c!.Contains("domain=app.example.com", StringComparison.OrdinalIgnoreCase));
            setCookies.Should().Contain(c => c!.Contains("domain=example.com", StringComparison.OrdinalIgnoreCase));
        }

        // ---------- ProcessLogout ----------

        [Fact]
        public async Task ProcessLogout_NoCache_ReturnsFalse()
        {
            _cache.Setup(c => c.GetStringValueAsync("rt-1")).ReturnsAsync((string)null!);
            _refresh.Setup(r => r.GetByTokenIdAsync("rt-1")).ReturnsAsync((RefreshTokenModel)null!);
            var result = await Create().ProcessLogout("rt-1", new DefaultHttpContext().Request);
            result.Should().BeFalse();
        }

        [Fact]
        public async Task LogoutUser_WhenCacheMissing_UsesPersistedRefreshTokenSessionId()
        {
            _cache.Setup(c => c.GetStringValueAsync("rt-1")).ReturnsAsync((string)null!);
            _refresh.Setup(r => r.GetByTokenIdAsync("rt-1")).ReturnsAsync(new RefreshTokenModel
            {
                TokenId = "rt-1",
                UserId = "actor-1",
                TenantId = TenantId,
                ClientId = "c1",
                SessionId = "sess-from-mongo",
                IssuedUtc = DateTime.UtcNow.AddMinutes(-5),
                SlidingExpiry = DateTime.UtcNow.AddMinutes(10),
                AbsoluteExpiry = DateTime.UtcNow.AddHours(1)
            });
            _session.Setup(s => s.RevokeTokenAsync("rt-1", GrantTypes.RefreshToken, "c1"))
                .ReturnsAsync(new TokenRevocationResult { Success = true });
            _cache.Setup(c => c.RemoveKeyAsync("rt-1")).ReturnsAsync(true);
            _refresh.Setup(r => r.RevokeByTokenIdAsync("rt-1", "logout")).ReturnsAsync(true);
            _domain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "1.2.3.4" });

            var result = await Create().LogoutUser("rt-1", new DefaultHttpContext().Request);

            result.IsSuccess.Should().BeTrue();
            result.IdpSessionIds.Should().BeEquivalentTo(new[] { "sess-from-mongo" });
        }

        [Fact]
        public async Task ProcessLogout_HappyPath_RevokesAndRemoves()
        {
            var cache = JsonSerializer.Serialize(new RefreshTokenCache { ClientId = "c1", RefreshToken = "rt-1" });
            _cache.Setup(c => c.GetStringValueAsync("rt-1")).ReturnsAsync(cache);
            _session.Setup(s => s.RevokeTokenAsync("rt-1", GrantTypes.RefreshToken, "c1"))
                .ReturnsAsync(new TokenRevocationResult { Success = true });
            _cache.Setup(c => c.RemoveKeyAsync("rt-1")).ReturnsAsync(true);
            _refresh.Setup(r => r.RevokeByTokenIdAsync("rt-1", "logout")).ReturnsAsync(true);

            var result = await Create().ProcessLogout("rt-1", new DefaultHttpContext().Request);

            result.Should().BeTrue();
            _cache.Verify(c => c.RemoveKeyAsync("rt-1"), Times.Once);
            _refresh.Verify(r => r.RevokeByTokenIdAsync("rt-1", "logout"), Times.Once);
        }

        [Fact]
        public async Task LogoutUser_ReturnsRefreshTokenSessionIdForFallback()
        {
            var cache = JsonSerializer.Serialize(new RefreshTokenCache { ClientId = "c1", RefreshToken = "rt-1", SessionId = "sess-1" });
            _cache.Setup(c => c.GetStringValueAsync("rt-1")).ReturnsAsync(cache);
            _session.Setup(s => s.RevokeTokenAsync("rt-1", GrantTypes.RefreshToken, "c1"))
                .ReturnsAsync(new TokenRevocationResult { Success = true });
            _cache.Setup(c => c.RemoveKeyAsync("rt-1")).ReturnsAsync(true);
            _refresh.Setup(r => r.RevokeByTokenIdAsync("rt-1", "logout")).ReturnsAsync(true);
            _domain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "1.2.3.4" });

            var result = await Create().LogoutUser("rt-1", new DefaultHttpContext().Request);

            result.IsSuccess.Should().BeTrue();
            result.IdpSessionIds.Should().BeEquivalentTo(new[] { "sess-1" });
        }

        // ---------- LogoutAll ----------

        [Fact]
        public async Task LogoutAll_RevokesActiveTokens_DispatchesTimeline()
        {
            _refresh.Setup(r => r.GetActiveTokensByUserAsync("actor-1"))
                .ReturnsAsync(new List<RefreshTokenModel> { new() { TokenId = "rt-1", SessionId = "sess-1" }, new() { TokenId = "rt-2", SessionId = "sess-2" } });
            _session.Setup(s => s.RevokeTokenAsync(It.IsAny<string>(), GrantTypes.RefreshToken, It.IsAny<string>()))
                .ReturnsAsync(new TokenRevocationResult { Success = true });
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);
            _refresh.Setup(r => r.RevokeAllByTokenIdsAsync(It.IsAny<IEnumerable<string>>(), "logout_all")).ReturnsAsync(2);
            _domain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "1.2.3.4" });

            var result = await Create().LogoutAll(new DefaultHttpContext().Request);

            result.IsSuccess.Should().BeTrue();
            result.IdpSessionIds.Should().BeEquivalentTo(new[] { "sess-1", "sess-2" });
            _refresh.Verify(r => r.RevokeAllByTokenIdsAsync(It.IsAny<IEnumerable<string>>(), "logout_all"), Times.Once);
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Once);
        }

        // ---------- GetClientCredentialAsync ----------

        [Fact]
        public async Task GetClientCredential_PassThrough()
        {
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("c1")).ReturnsAsync(new OidcClientRegistration { ItemId = "c1", ClientId = "c1" });
            var result = await Create().GetClientCredentialAsync("c1");
            result.ClientId.Should().Be("c1");
        }

        // ---------- GetLoginOptionsAsync ----------

        [Fact]
        public async Task GetLoginOptions_FiltersActiveSocialProviders()
        {
            _repo.Setup(r => r.GetIdentityProvidersAsync()).ReturnsAsync(new List<IdentityProvider>
            {
                SocialProvider(active: true),
                SocialProvider(active: false),
                SocialProvider(active: true, type: "enterprise")
            });

            var result = await Create().GetLoginOptionsAsync();
            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task GetLoginOptions_NoSocialProviders_SsoInfoNull()
        {
            _repo.Setup(r => r.GetIdentityProvidersAsync()).ReturnsAsync(new List<IdentityProvider>());
            var result = await Create().GetLoginOptionsAsync();
            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task GetLoginOptions_ReturnsClientId_ButNoRedirectUris()
        {
            LoginPolicy.Options = new LoginOptions(true, true, [SocialProvider()]);

            var result = await Create().GetLoginOptionsAsync();

            var json = JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value);
            json.Should().Contain("\"clientId\":\"cid\"");
            json.Should().NotContain("redirectUris");
            json.Should().NotContain("https://app/cb");
        }

        // ---------- GetSocialAuthorizationUrlAsync ----------

        [Fact]
        public async Task GetSocialAuthUrl_EmptyClientId_BadRequest()
        {
            var result = await Create().GetSocialAuthorizationUrlAsync("", "https://app/cb");
            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task GetSocialAuthUrl_ProviderNotFound_NotFound()
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync((IdentityProvider)null!);
            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "https://app/cb");
            result.Should().BeOfType<NotFoundObjectResult>();
        }

        [Fact]
        public async Task GetSocialAuthUrl_InactiveProvider_BadRequest()
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider(active: false));
            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "https://app/cb");
            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task GetSocialAuthUrl_NonSocialProvider_BadRequest()
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider(type: "enterprise"));
            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "https://app/cb");
            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task GetSocialAuthUrl_RefusedByLoginPolicy_Returns403_AndCachesNothing()
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());
            LoginPolicy.Decide = (_, _, _, _) => LoginPolicyDecision.Denied("Social sign-in is turned off for this project.");

            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "https://app/cb");

            var refused = result.Should().BeOfType<ObjectResult>().Subject;
            refused.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            JsonSerializer.Serialize(refused.Value).Should().Contain(LoginPolicyRules.Error);
            LoginPolicy.Checks.Should().Equal((LoginChannel.Embedded, LoginMethods.Social));
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
        }

        [Fact]
        public async Task GetOidcSocialAuthUrl_ChecksThePolicyOfTheOidcRequestsClient()
        {
            var context = JsonSerializer.Serialize(new OidcContext { ClientId = "app-1" });
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:state")).ReturnsAsync(context);
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());
            var appClient = new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1" };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-1")).ReturnsAsync(appClient);
            OidcClientRegistration? checkedClient = null;
            LoginPolicy.Decide = (_, _, client, _) =>
            {
                checkedClient = client;
                return LoginPolicyDecision.Denied("This sign-in provider is not available for this application.");
            };

            var result = await Create().GetOidcSocialAuthorizationUrlAsync("cid", "state", "https://app/cb");

            result.Should().BeOfType<ObjectResult>().Subject.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            checkedClient.Should().BeSameAs(appClient);
            LoginPolicy.Checks.Should().Equal((LoginChannel.Oidc, LoginMethods.Social));
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
        }

        [Fact]
        public async Task GetLoginOptions_ListsPasswordAndSocial_OnlyWhenAllowed()
        {
            LoginPolicy.Options = new LoginOptions(false, true, [SocialProvider()]);

            var result = await Create().GetLoginOptionsAsync();

            var json = JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value);
            json.Should().Contain("\"social\"");
            json.Should().NotContain("\"password\"");
        }

        [Fact]
        public async Task GetLoginOptions_WithClientId_UsesTheOidcClient()
        {
            var appClient = new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1" };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-1")).ReturnsAsync(appClient);
            var policy = new Mock<ILoginPolicyService>();
            policy.Setup(p => p.GetOptionsByPlaceAsync(appClient)).ReturnsAsync(
                new LoginOptionsByPlace(Embedded: new LoginOptions(false, false, []), Oidc: new LoginOptions(true, false, [])));
            var service = new AuthenticationService(NullLogger<AuthenticationService>.Instance, _cache.Object, _repo.Object, _domain.Object,
                _session.Object, _tenants.Object, _activity.Object, _refresh.Object, policy.Object, _httpFactory.Object);

            var result = await service.GetLoginOptionsAsync("app-1");

            // The existing fields describe the OIDC place, the one client_id asks about.
            var json = JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value);
            json.Should().Contain("\"password\"");
            json.Should().Contain("\"SsoInfo\":null");
            policy.Verify(p => p.GetOptionsByPlaceAsync(appClient), Times.Once);
        }

        [Fact]
        public async Task GetLoginOptions_WithAnAppClient_UsesTheEmbeddedChannel_NarrowedByThatClient()
        {
            var appClient = new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1" };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-1")).ReturnsAsync(appClient);
            var policy = new Mock<ILoginPolicyService>();
            policy.Setup(p => p.GetOptionsByPlaceAsync(appClient)).ReturnsAsync(
                new LoginOptionsByPlace(Embedded: new LoginOptions(false, true, [SocialProvider()]), Oidc: new LoginOptions(true, false, [])));
            var service = new AuthenticationService(NullLogger<AuthenticationService>.Instance, _cache.Object, _repo.Object, _domain.Object,
                _session.Object, _tenants.Object, _activity.Object, _refresh.Object, policy.Object, _httpFactory.Object);

            var result = await service.GetLoginOptionsAsync(appClientId: "app-1");

            // The existing fields describe the embedded place: social with its provider, no password.
            var json = JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value, WebJson);
            json.Should().StartWith(
                "{\"allowedGrantTypes\":[\"authorization_code\",\"client_credentials\",\"refresh_token\",\"social\"]," +
                "\"ssoInfo\":[{\"provider\":\"google\",");
            json.Should().Contain("\"clientId\":\"cid\"");
            policy.Verify(p => p.GetOptionsByPlaceAsync(appClient), Times.Once);
        }

        // ---------- GetLoginOptionsAsync: the added signIn block ----------

        /// <summary>What ASP.NET writes on the wire (camelCase, nulls kept).</summary>
        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        [Fact]
        public async Task GetLoginOptions_KeepsTheExistingFieldsExactly_AndAddsSignInAfterThem()
        {
            LoginPolicy.Options = new LoginOptions(true, false, []);

            var result = await Create().GetLoginOptionsAsync();

            // Pinned byte for byte: apps built on allowedGrantTypes / ssoInfo must see what they always saw.
            JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value, WebJson).Should().Be(
                "{\"allowedGrantTypes\":[\"authorization_code\",\"client_credentials\",\"refresh_token\",\"password\"]," +
                "\"ssoInfo\":null," +
                "\"signIn\":{\"embedded\":{\"password\":true,\"social\":false,\"emailOtp\":false},\"oidc\":{\"password\":true,\"social\":false,\"emailFirst\":false}}}");
        }

        [Fact]
        public async Task EmailOtp_H15_EmbeddedEmailOtpOn_IsReportedAsSignInEmbeddedEmailOtp()
        {
            LoginPolicy.OptionsByPlace = new LoginOptionsByPlace(
                Embedded: new LoginOptions(true, false, []),
                Oidc: new LoginOptions(true, false, []),
                EmbeddedEmailOtp: true);

            var result = await Create().GetLoginOptionsAsync();

            var json = JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value, WebJson);
            json.Should().Contain("\"embedded\":{\"password\":true,\"social\":false,\"emailOtp\":true}");
            // An internal grant label only: never offered as a grant type.
            json.Should().NotContain("email_otp");
        }

        [Fact]
        public async Task GetLoginOptions_SignIn_ReportsBothPlaces_WhileTheExistingFieldsDescribeTheAskedPlace()
        {
            // Embedded off, OIDC on, password off, social on: what an app's own login page has to work with.
            LoginPolicy.OptionsByPlace = new LoginOptionsByPlace(
                Embedded: new LoginOptions(false, false, []),
                Oidc: new LoginOptions(false, true, [SocialProvider()]));

            var result = await Create().GetLoginOptionsAsync();

            JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value, WebJson).Should().Be(
                "{\"allowedGrantTypes\":[\"authorization_code\",\"client_credentials\",\"refresh_token\"]," +
                "\"ssoInfo\":null," +
                "\"signIn\":{\"embedded\":{\"password\":false,\"social\":false,\"emailOtp\":false},\"oidc\":{\"password\":false,\"social\":true,\"emailFirst\":false}}}");
        }

        [Fact]
        public async Task GetLoginOptions_SignIn_IsWorkedOutForTheNamedClient_InBothPlaces()
        {
            var appClient = new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1" };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-1")).ReturnsAsync(appClient);
            var policy = new Mock<ILoginPolicyService>();
            policy.Setup(p => p.GetOptionsByPlaceAsync(appClient)).ReturnsAsync(
                new LoginOptionsByPlace(new LoginOptions(true, false, []), new LoginOptions(false, true, [SocialProvider()])));
            var service = new AuthenticationService(NullLogger<AuthenticationService>.Instance, _cache.Object, _repo.Object, _domain.Object,
                _session.Object, _tenants.Object, _activity.Object, _refresh.Object, policy.Object, _httpFactory.Object);

            var result = await service.GetLoginOptionsAsync(appClientId: "app-1");

            JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value, WebJson).Should().EndWith(
                "\"signIn\":{\"embedded\":{\"password\":true,\"social\":false,\"emailOtp\":false},\"oidc\":{\"password\":false,\"social\":true,\"emailFirst\":false}}}");
            policy.Verify(p => p.GetOptionsByPlaceAsync(appClient), Times.Once);
            policy.Verify(p => p.GetOptionsAsync(It.IsAny<LoginChannel>(), It.IsAny<OidcClientRegistration?>()), Times.Never);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GetLoginOptions_AnUnknownOrInactiveAppClient_IsRefused(bool known)
        {
            if (known)
                _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-1")).ReturnsAsync(new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1", IsActive = false });

            var result = await Create().GetLoginOptionsAsync(appClientId: "app-1");

            JsonSerializer.Serialize(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value).Should().Contain("invalid_client");
        }

        [Fact]
        public async Task GetLoginOptions_BothClientIds_IsRefused()
        {
            var result = await Create().GetLoginOptionsAsync("hosted-1", "app-1");

            JsonSerializer.Serialize(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value).Should().Contain("invalid_request");
        }

        [Fact]
        public async Task GetSocialAuthUrl_WithAnAppClient_ChecksThatClientsPolicy()
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());
            var appClient = new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1" };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-1")).ReturnsAsync(appClient);
            OidcClientRegistration? checkedClient = null;
            LoginPolicy.Decide = (_, _, client, _) =>
            {
                checkedClient = client;
                return LoginPolicyDecision.Denied("This sign-in provider is not available for this application.");
            };

            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "https://app/cb", "app-1");

            result.Should().BeOfType<ObjectResult>().Subject.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            checkedClient.Should().BeSameAs(appClient);
            LoginPolicy.Checks.Should().Equal((LoginChannel.Embedded, LoginMethods.Social));
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
        }

        [Fact]
        public async Task GetSocialAuthUrl_AnUnknownAppClient_IsRefused_AndNothingCached()
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());

            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "https://app/cb", "missing");

            JsonSerializer.Serialize(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value).Should().Contain("invalid_client");
            LoginPolicy.Checks.Should().BeEmpty();
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
        }

        [Fact]
        public async Task GetSocialAuthUrl_WithoutAnAppClient_ChecksWithNoClient()
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);
            var clients = new List<OidcClientRegistration?>();
            LoginPolicy.Decide = (_, _, client, _) =>
            {
                clients.Add(client);
                return LoginPolicyDecision.Allowed;
            };

            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "https://app/cb");

            result.Should().BeOfType<OkObjectResult>();
            clients.Should().Equal(new OidcClientRegistration?[] { null });
            _repo.Verify(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task GetSocialAuthUrl_HappyPath_ReturnsUrl_AndCachesState()
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "https://app/cb");

            result.Should().BeOfType<OkObjectResult>();
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Once);
        }

        [Theory]
        [InlineData("https://evil.example/cb")]
        [InlineData("https://APP/cb")]
        [InlineData("https://app/cb/")]
        public async Task GetSocialAuthUrl_UnregisteredRedirectUri_IsRefused_AndNothingCached(string redirectUri)
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());

            var result = await Create().GetSocialAuthorizationUrlAsync("cid", redirectUri);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            JsonSerializer.Serialize(bad.Value).Should().Contain("invalid_redirect_uri");
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
        }

        [Theory]
        [InlineData("https://app/cb")]
        [InlineData("")]
        public async Task GetSocialAuthUrl_CachesTheCheckedRegisteredRedirectUri(string redirectUri)
        {
            var provider = SocialProvider();
            provider.RedirectUris = new List<string> { "https://app/cb", "https://other/cb" };
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(provider);
            string? cached = null;
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((_, value, _) => cached = value)
                .ReturnsAsync(true);

            var result = await Create().GetSocialAuthorizationUrlAsync("cid", redirectUri);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            JsonSerializer.Deserialize<StateInfo>(cached!)!.RedirectUri.Should().Be("https://app/cb");
            JsonSerializer.Serialize(ok.Value).Should().Contain(Uri.EscapeDataString("https://app/cb"));
        }

        [Fact]
        public async Task GetSocialAuthUrl_NoRegisteredRedirectUri_AndNoneGiven_IsRefused()
        {
            var provider = SocialProvider();
            provider.RedirectUris = new List<string>();
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(provider);

            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "");

            JsonSerializer.Serialize(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value)
                .Should().Contain("invalid_redirect_uri");
        }

        [Fact]
        public async Task GetSocialAuthUrl_Failure_DoesNotReturnTheExceptionMessage()
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ThrowsAsync(new InvalidOperationException("internal detail"));

            var result = await Create().GetSocialAuthorizationUrlAsync("cid", "https://app/cb");

            var json = JsonSerializer.Serialize(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value);
            json.Should().Contain("authorization_url_generation_failed");
            json.Should().NotContain("internal detail");
        }

        // ---------- GetOidcSocialAuthorizationUrlAsync ----------

        [Fact]
        public async Task GetOidcSocialAuthUrl_EmptyClientId_BadRequest()
        {
            var result = await Create().GetOidcSocialAuthorizationUrlAsync("", "state", "https://app/cb");
            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task GetOidcSocialAuthUrl_EmptyState_BadRequest()
        {
            var result = await Create().GetOidcSocialAuthorizationUrlAsync("cid", "", "https://app/cb");
            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task GetOidcSocialAuthUrl_InvalidOidcState_BadRequest()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string)null!);
            var result = await Create().GetOidcSocialAuthorizationUrlAsync("cid", "state", "https://app/cb");
            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task GetOidcSocialAuthUrl_HappyPath_ReturnsUrl()
        {
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:state")).ReturnsAsync("{}");
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            var result = await Create().GetOidcSocialAuthorizationUrlAsync("cid", "state", "https://app/cb");

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task GetOidcSocialAuthUrl_UnregisteredRedirectUri_IsRefused_AndNothingCached()
        {
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:state")).ReturnsAsync("{}");
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());

            var result = await Create().GetOidcSocialAuthorizationUrlAsync("cid", "state", "https://evil.example/cb");

            JsonSerializer.Serialize(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value)
                .Should().Contain("invalid_redirect_uri");
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
        }

        [Theory]
        [InlineData("https://app/cb")]
        [InlineData("")]
        public async Task GetOidcSocialAuthUrl_StoresTheCheckedRedirectUri_InTheSocialState(string redirectUri)
        {
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:state")).ReturnsAsync("{}");
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(SocialProvider());
            string? cached = null;
            _cache.Setup(c => c.AddStringValueAsync(It.Is<string>(k => k.StartsWith("oidc_social_state:")), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((_, value, _) => cached = value)
                .ReturnsAsync(true);

            var result = await Create().GetOidcSocialAuthorizationUrlAsync("cid", "state", redirectUri);

            result.Should().BeOfType<OkObjectResult>();
            JsonSerializer.Deserialize<OidcSocialStateContext>(cached!)!.ProviderRedirectUri.Should().Be("https://app/cb");
        }

        [Fact]
        public async Task GetOidcSocialAuthUrl_Failure_DoesNotReturnTheExceptionMessage()
        {
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:state")).ThrowsAsync(new InvalidOperationException("internal detail"));

            var result = await Create().GetOidcSocialAuthorizationUrlAsync("cid", "state", "https://app/cb");

            JsonSerializer.Serialize(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value)
                .Should().NotContain("internal detail");
        }

        private async Task<string> OidcSocialAuthorizationUrlFor(OidcContext context, string provider = "google")
        {
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:state")).ReturnsAsync(JsonSerializer.Serialize(context));
            var identityProvider = SocialProvider();
            identityProvider.Provider = provider;
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(identityProvider);
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            var result = await Create().GetOidcSocialAuthorizationUrlAsync("cid", "state", "https://app/cb");

            var body = JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value);
            return JsonDocument.Parse(body).RootElement.GetProperty("authorizationUrl").GetString()!;
        }

        [Fact]
        public async Task GetOidcSocialAuthUrl_FirstAttempt_SendsNoPrompt()
        {
            var url = await OidcSocialAuthorizationUrlFor(new OidcContext { ClientId = "app-1" });

            url.Should().NotContain("prompt=");
        }

        [Theory]
        [InlineData("google")]
        [InlineData("Microsoft")]
        public async Task GetOidcSocialAuthUrl_UseADifferentAccount_AsksGoogleAndMicrosoftForTheirAccountChooser(string provider)
        {
            var url = await OidcSocialAuthorizationUrlFor(
                new OidcContext { ClientId = "app-1", ProviderPrompt = SsoSignInIntent.SelectAccountPrompt }, provider);

            url.Should().EndWith("&prompt=select_account");
        }

        [Fact]
        public async Task GetOidcSocialAuthUrl_UseADifferentAccount_SendsNoPromptToOtherProviders()
        {
            var url = await OidcSocialAuthorizationUrlFor(
                new OidcContext { ClientId = "app-1", ProviderPrompt = SsoSignInIntent.SelectAccountPrompt }, "keycloak");

            url.Should().NotContain("prompt=");
        }

        [Fact]
        public async Task GetOidcSocialAuthUrl_UnknownStoredPrompt_IsNotForwarded()
        {
            var url = await OidcSocialAuthorizationUrlFor(new OidcContext { ClientId = "app-1", ProviderPrompt = "consent" });

            url.Should().NotContain("prompt=");
        }

        // ---------- TriggerBackchannelLogoutAllAsync ----------

        [Fact]
        public async Task TriggerBackchannelLogoutAll_NoUris_ReturnsTrue()
        {
            _repo.Setup(r => r.GetOIDCCredentialsByTenantAsync()).ReturnsAsync(new List<OidcClientRegistration>
            {
                new() { ItemId = "c1", ClientId = "c1", BackChannelLogoutUri = null }
            });

            var result = await Create().TriggerBackchannelLogoutAllAsync(new DefaultHttpContext().Request);
            result.Should().BeTrue();
        }

        [Fact]
        public async Task TriggerBackchannelLogoutAll_SendsAFingerprint_NotTheSessionCookie()
        {
            const string sessionId = "KnWBG9ueDVFND2WZa2X9G8_raw-session";
            _repo.Setup(r => r.GetOIDCCredentialsByTenantAsync()).ReturnsAsync(new List<OidcClientRegistration>
            {
                new() { ItemId = "c1", ClientId = "c1", BackChannelLogoutUri = "https://app.example.com/logout" }
            });
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string>());
            var handler = new CapturingHandler();
            _httpFactory.Setup(f => f.CreateClient(OutboundHttpClients.BackchannelLogout)).Returns(new HttpClient(handler));

            var context = HttpContextWithCookie(IdpConstants.BuildIdpSessionCookieKey(TenantId), sessionId);
            var result = await Create().TriggerBackchannelLogoutAllAsync(context.Request);

            result.Should().BeTrue();
            handler.Bodies.Should().ContainSingle();
            handler.Bodies[0].Should().NotContain(sessionId);
            using var body = System.Text.Json.JsonDocument.Parse(handler.Bodies[0]);
            body.RootElement.GetProperty("session_id").GetString().Should().Be(SecretLogMask.Fingerprint(sessionId));
            body.RootElement.GetProperty("user_id").GetString().Should().Be("actor-1");
        }

        private sealed class CapturingHandler : HttpMessageHandler
        {
            public List<string> Bodies { get; } = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            }
        }

        // ---------- BuildOidcUserInfoAsync ----------

        [Fact]
        public async Task BuildOidcUserInfo_NoSub_ReturnsInvalid()
        {
            var (isValid, info) = await Create().BuildOidcUserInfoAsync(new System.Security.Claims.ClaimsPrincipal());
            isValid.Should().BeFalse();
            info.Should().BeEmpty();
        }

        // The console asks who is signed in on every page load. Inside a deleted environment there is no user store left
        // to read, and a failure here would look like a sign-out.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task BuildOidcUserInfo_InsideAnEnvironment_ReadsTheUserOnlyWhileTheEnvironmentExists(bool exists)
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "environment-1", roles: null, userId: "user-9", impersonated: true,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: "imp-1", applicationDomain: "test"));
            var environment = new Tenant
            {
                TenantId = "environment-1",
                DbConnectionString = string.Empty,
                JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow },
            };
            _tenants.Setup(t => t.GetTenantByID("environment-1")).Returns(exists ? environment : null);
            var user = _repo.Setup(r => r.GetUserByIdAsync("user-9"));
            if (exists)
            {
                user.ReturnsAsync(new User { ItemId = "user-9", Email = "jane@x.com" });
            }
            else
            {
                user.ThrowsAsync(new InvalidOperationException("Could not initialize database for tenant 'environment-1'"));
            }

            var principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim("sub", "user-9"),
                new System.Security.Claims.Claim("scope", "openid profile email"),
                new System.Security.Claims.Claim(BlocksContext.TENANT_ID_CLAIM, "environment-1"),
            ]));

            var (isValid, info) = await Create().BuildOidcUserInfoAsync(principal);

            isValid.Should().BeTrue();
            info["sub"].Should().Be("user-9");
            info[BlocksContext.TENANT_ID_CLAIM].Should().Be("environment-1");
            info.ContainsKey("email").Should().Be(exists);
        }

        [Fact]
        public async Task BuildOidcUserInfo_WithSubAndProfileScope_ReturnsUserInfo()
        {
            var identity = new System.Security.Claims.ClaimsIdentity(new[]
            {
                new System.Security.Claims.Claim("sub", "user-9"),
                new System.Security.Claims.Claim("scope", "openid profile email")
            });
            var principal = new System.Security.Claims.ClaimsPrincipal(identity);
            _repo.Setup(r => r.GetUserByIdAsync("user-9")).ReturnsAsync(new User
            {
                ItemId = "user-9", FirstName = "Jane", LastName = "Doe", UserName = "jane", Email = "jane@x.com"
            });

            var (isValid, info) = await Create().BuildOidcUserInfoAsync(principal);

            isValid.Should().BeTrue();
            info["sub"].Should().Be("user-9");
            info["name"].Should().Be("Jane Doe");
            info["email"].Should().Be("jane@x.com");
        }

        // ---------- BuildStandardOidcUserInfoAsync ----------

        [Fact]
        public async Task BuildStandardOidcUserInfo_NoSub_ReturnsNull()
        {
            var info = await Create().BuildStandardOidcUserInfoAsync(new ClaimsPrincipal());

            info.Should().BeNull();
            _repo.Verify(r => r.GetUserByIdAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task BuildStandardOidcUserInfo_UnknownUser_ReturnsNull()
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "client-1") }));
            _repo.Setup(r => r.GetUserByIdAsync("client-1")).ReturnsAsync((User)null!);

            var info = await Create().BuildStandardOidcUserInfoAsync(principal);

            info.Should().BeNull();
        }

        [Fact]
        public async Task BuildStandardOidcUserInfo_TokenWithoutScopeClaim_ReturnsProfileAndEmailOnly()
        {
            // IAM access tokens carry no scope claim, and they do carry Blocks claims that must stay out.
            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("sub", "user-9"),
                new Claim(BlocksContext.TENANT_ID_CLAIM, TenantId),
                new Claim(BlocksContext.ORGANIZATION_ID_CLAIM, "default"),
                new Claim(BlocksContext.ROLES_CLAIM, "admin"),
                new Claim(BlocksContext.PERMISSION_CLAIM, "p1")
            }));
            _repo.Setup(r => r.GetUserByIdAsync("user-9")).ReturnsAsync(new User
            {
                ItemId = "user-9", UserName = "jane@x.com", Email = "jane@x.com", PhoneNumber = "+8801700000000"
            });

            var info = await Create().BuildStandardOidcUserInfoAsync(principal);

            info.Should().BeEquivalentTo(new Dictionary<string, object>
            {
                ["sub"] = "user-9",
                ["preferred_username"] = "jane@x.com",
                ["email"] = "jane@x.com"
            });
        }

        [Fact]
        public async Task BuildStandardOidcUserInfo_TokenWithScopeClaim_HonoursIt()
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("sub", "user-9"),
                new Claim("scope", "openid phone")
            }));
            _repo.Setup(r => r.GetUserByIdAsync("user-9")).ReturnsAsync(new User
            {
                ItemId = "user-9", FirstName = "Jane", UserName = "jane", Email = "jane@x.com", PhoneNumber = "+8801700000000"
            });

            var info = await Create().BuildStandardOidcUserInfoAsync(principal);

            info.Should().BeEquivalentTo(new Dictionary<string, object>
            {
                ["sub"] = "user-9",
                ["phone_number"] = "+8801700000000"
            });
        }

        [Fact]
        public async Task BuildStandardOidcUserInfo_UserIdClaimFallback_IsUsedAsSub()
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(BlocksContext.USER_ID_CLAIM, "user-9") }));
            _repo.Setup(r => r.GetUserByIdAsync("user-9")).ReturnsAsync(new User { ItemId = "user-9", UserName = "jane" });

            var info = await Create().BuildStandardOidcUserInfoAsync(principal);

            info!["sub"].Should().Be("user-9");
        }

        // ---------- Identity provider pass-throughs ----------

        [Fact]
        public async Task IdentityProvider_PassThroughs_DelegateToDomainService()
        {
            _domain.Setup(d => d.GetIdentityProviderAsync("google")).ReturnsAsync(SocialProvider());
            _domain.Setup(d => d.GetIdentityProviderByIdAsync("idp-1")).ReturnsAsync(Authentication.DomainService.Shared.ResponseModel.IdentityProviderResponse.From(SocialProvider(), null));
            _domain.Setup(d => d.GetAllIdentityProvidersAsync()).ReturnsAsync(new List<Authentication.DomainService.Shared.ResponseModel.IdentityProviderResponse> { Authentication.DomainService.Shared.ResponseModel.IdentityProviderResponse.From(SocialProvider(), null) });
            _domain.Setup(d => d.DeleteIdentityProviderAsync("idp-1")).ReturnsAsync(new BaseResponse { IsSuccess = true });
            _domain.Setup(d => d.UpdateIdentityProviderStatusAsync("idp-1", true)).ReturnsAsync(new BaseResponse { IsSuccess = true });

            var svc = Create();
            (await svc.GetIdentityProviderAsync("google")).Should().NotBeNull();
            (await svc.GetIdentityProviderByIdAsync("idp-1")).Should().NotBeNull();
            (await svc.GetAllIdentityProvidersAsync()).Should().HaveCount(1);
            (await svc.DeleteIdentityProviderAsync("idp-1")).IsSuccess.Should().BeTrue();
            (await svc.UpdateIdentityProviderStatusAsync("idp-1", true)).IsSuccess.Should().BeTrue();
        }

        // ---------- HandleTokenResponseConditionallyAsync ----------

        [Fact]
        public async Task HandleTokenResponseConditionally_Error_ReturnsErrorObject()
        {
            var response = new TokenResponse { Error = "invalid_grant", ErrorDescription = "bad", StatusCode = 400 };
            var result = await Create().HandleTokenResponseConditionallyAsync(response, new DefaultHttpContext().Response, true, "c1");
            result.Should().NotBeNull();
        }

        [Fact]
        public async Task HandleTokenResponseConditionally_NoCookie_ReturnsTokensInBody()
        {
            var response = new TokenResponse { AccessToken = "at", RefreshToken = "rt", TokenType = "Bearer", ExpiresUtc = DateTime.UtcNow.AddMinutes(5) };
            var result = await Create().HandleTokenResponseConditionallyAsync(response, new DefaultHttpContext().Response, false, "c1");
            result.Should().NotBeNull();
        }

        // ---------- EnsureIdpSessionForOidcCallbackAsync ----------

        [Fact]
        public async Task EnsureIdpSessionForOidcCallback_EmptyUserId_ReturnsFalse()
        {
            var result = await Create().EnsureIdpSessionForOidcCallbackAsync(new DefaultHttpContext(), "", "tenant-1");
            result.Should().BeFalse();
        }

        // ---------- BuildTokenResponse / ResolveUseTokensCookie / EnsureIdpSessionForLogin ----------

        private const string AppOrigin = "https://app.example.com";

        private static string BuildJwt(string? clientId, string userId, string tenantId)
        {
            var claims = new List<Claim>
            {
                new(BlocksContext.USER_ID_CLAIM, userId),
                new(BlocksContext.TENANT_ID_CLAIM, tenantId)
            };
            if (clientId != null)
            {
                claims.Add(new Claim("client_id", clientId));
            }

            var token = new JwtSecurityToken(claims: claims);
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        private static Tenant TenantWithApps() => new()
        {
            TenantId = TenantId,
            IsRootTenant = true,
            DbConnectionString = string.Empty,
            JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow },
            Applications = new List<Applications> { new() { Domain = AppOrigin, CookieDomain = ".example.com" } }
        };

        private static TokenResponse ValidTokenResponse(string accessToken) => new()
        {
            AccessToken = accessToken,
            RefreshToken = "refresh-token",
            TokenType = "Bearer",
            ExpiresIn = 3600,
            Scope = "openid email",
            IdToken = "id-token",
            ExpiresUtc = DateTime.UtcNow.AddHours(1),
            RefreshExpiresUtc = DateTime.UtcNow.AddHours(2)
        };

        [Fact]
        public async Task BuildFlowResult_TokenResponseHasError_ReturnsErrorStatus()
        {
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult
            {
                TokenResponse = new TokenResponse { Error = "invalid_grant", ErrorDescription = "bad", StatusCode = 403 }
            }, new DefaultHttpContext());

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        }

        [Fact]
        public async Task BuildFlowResult_TokenResponseErrorWithoutStatus_DefaultsToBadRequest()
        {
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult
            {
                TokenResponse = new TokenResponse { Error = "invalid_grant", StatusCode = 0 }
            }, new DefaultHttpContext());

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        }

        [Fact]
        public async Task BuildFlowResult_ClientPrefersBody_ReturnsTokensInBodyAndCreatesSession()
        {
            var jwt = BuildJwt("client-1", "user-1", TenantId);
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("client-1"))
                .ReturnsAsync(new OidcClientRegistration { ItemId = "client-1", ClientId = "client-1", UseTokensCookie = false });
            _session.Setup(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync("sess-1");

            var ctx = new DefaultHttpContext();
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = ValidTokenResponse(jwt) }, ctx);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            ok.Value.Should().NotBeNull();
            var payload = ok.Value.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
            payload.Should().ContainKey("access_token");
            _session.Verify(s => s.CreateSessionAsync("user-1", TenantId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task BuildFlowResult_H2_TrustedGatewayXff_LoginSessionStoresResolvedClientIp()
        {
            var jwt = BuildJwt("client-1", "user-1", TenantId);
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("client-1"))
                .ReturnsAsync(new OidcClientRegistration { ItemId = "client-1", ClientId = "client-1", UseTokensCookie = false });
            _session.Setup(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync("sess-1");

            // RemoteIpAddress as the forwarded-header middleware leaves it for a trusted gateway hop.
            var ctx = await XUnitTest.ApiTests.ForwardedHeadersTestPipeline.ThroughTrustedGatewayAsync("198.51.100.99, 203.0.113.10");
            await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = ValidTokenResponse(jwt) }, ctx);

            _session.Verify(s => s.CreateSessionAsync("user-1", TenantId, "203.0.113.10"), Times.Once);
        }

        [Fact]
        public async Task BuildFlowResult_NoClientId_UsesCookies_WhenDomainResolves()
        {
            var jwt = BuildJwt(null, "user-1", TenantId);
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(TenantWithApps());
            _session.Setup(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync("sess-1");

            var ctx = new DefaultHttpContext();
            ctx.Request.Headers["Origin"] = AppOrigin;

            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = ValidTokenResponse(jwt) }, ctx);

            result.Should().BeOfType<OkObjectResult>();
            ctx.Response.Headers.Should().ContainKey("Set-Cookie");
        }

        /// <summary>
        /// The token mint has already created the IdP session and recorded it on the refresh token.
        /// The login flow must reuse that id rather than create a second live session the logout
        /// can never reach.
        /// </summary>
        [Fact]
        public async Task BuildFlowResult_NoCookie_ReusesSessionRecordedOnRefreshToken()
        {
            var jwt = BuildJwt("client-1", "user-1", TenantId);
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("client-1"))
                .ReturnsAsync(new OidcClientRegistration { ItemId = "client-1", ClientId = "client-1", UseTokensCookie = false });
            _cache.Setup(c => c.GetStringValueAsync("refresh-token"))
                .ReturnsAsync(JsonSerializer.Serialize(new RefreshTokenCache { RefreshToken = "refresh-token", SessionId = "sess-mint", UserId = "user-1", TenantId = TenantId }));
            _session.Setup(s => s.GetSessionAsync("sess-mint")).ReturnsAsync(LiveSession("sess-mint", ("user-1", TenantId)));
            _session.Setup(s => s.RotateSessionAsync("sess-mint", It.IsAny<string>())).ReturnsAsync("sess-rotated");

            var ctx = new DefaultHttpContext();
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = ValidTokenResponse(jwt) }, ctx);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _session.Verify(s => s.RotateSessionAsync("sess-mint", It.IsAny<string>()), Times.Once);
            ctx.Response.Headers.SetCookie.ToString().Should().Contain("sess-rotated");
        }

        /// <summary>
        /// A cookie naming a dead session must not win over the token: the mint already replaced that
        /// session and recorded the replacement on the refresh token.
        /// </summary>
        [Fact]
        public async Task BuildFlowResult_DeadCookie_UsesSessionRecordedOnRefreshToken_InsteadOfCreatingAnother()
        {
            var jwt = BuildJwt("client-1", "user-1", TenantId);
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("client-1"))
                .ReturnsAsync(new OidcClientRegistration { ItemId = "client-1", ClientId = "client-1", UseTokensCookie = false });
            _cache.Setup(c => c.GetStringValueAsync("refresh-token"))
                .ReturnsAsync(JsonSerializer.Serialize(new RefreshTokenCache { RefreshToken = "refresh-token", SessionId = "sess-mint", UserId = "user-1", TenantId = TenantId }));
            var dead = LiveSession("sess-dead", ("user-1", TenantId));
            dead.RevokedAt = DateTime.UtcNow.AddMinutes(-1);
            _session.Setup(s => s.GetSessionAsync("sess-dead")).ReturnsAsync(dead);
            _session.Setup(s => s.GetSessionAsync("sess-mint")).ReturnsAsync(LiveSession("sess-mint", ("user-1", TenantId)));
            _session.Setup(s => s.RotateSessionAsync("sess-mint", It.IsAny<string>())).ReturnsAsync("sess-rotated");

            var ctx = HttpContextWithCookie(IdpConstants.BuildIdpSessionCookieKey(TenantId), "sess-dead");
            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = ValidTokenResponse(jwt) }, ctx);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _session.Verify(s => s.GetSessionAsync("sess-dead"), Times.Never);
            ctx.Response.Headers.SetCookie.ToString().Should().Contain("sess-rotated");
        }

        [Fact]
        public async Task BuildFlowResult_ExistingValidSession_WithMatchingAccount_UpdatesActivityAndRotates()
        {
            var jwt = BuildJwt("client-1", "user-1", TenantId);
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("client-1"))
                .ReturnsAsync(new OidcClientRegistration { ItemId = "client-1", ClientId = "client-1", UseTokensCookie = false });

            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-existing");

            _session.Setup(s => s.GetSessionAsync("sess-existing")).ReturnsAsync(new IdpSessionModel
            {
                SessionId = "sess-existing",
                Accounts = new List<IdpSessionAccount> { new() { UserId = "user-1", TenantId = TenantId } },
                IdleExpiry = DateTime.UtcNow.AddHours(1),
                AbsoluteExpiry = DateTime.UtcNow.AddHours(2)
            });
            _session.Setup(s => s.UpdateActivityAsync("sess-existing")).ReturnsAsync(true);
            _session.Setup(s => s.RotateSessionAsync("sess-existing", It.IsAny<string>())).ReturnsAsync("sess-rotated");

            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = ValidTokenResponse(jwt) }, ctx);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.UpdateActivityAsync("sess-existing"), Times.Once);
            _session.Verify(s => s.RotateSessionAsync("sess-existing", It.IsAny<string>()), Times.Once);
            _session.Verify(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task BuildFlowResult_ExistingValidSession_WithoutMatchingAccount_AddsAccount()
        {
            var jwt = BuildJwt("client-1", "user-1", TenantId);
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("client-1"))
                .ReturnsAsync(new OidcClientRegistration { ItemId = "client-1", ClientId = "client-1", UseTokensCookie = false });

            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-existing");

            _session.Setup(s => s.GetSessionAsync("sess-existing")).ReturnsAsync(new IdpSessionModel
            {
                SessionId = "sess-existing",
                Accounts = new List<IdpSessionAccount> { new() { UserId = "other-user", TenantId = TenantId } },
                IdleExpiry = DateTime.UtcNow.AddHours(1),
                AbsoluteExpiry = DateTime.UtcNow.AddHours(2)
            });
            _session.Setup(s => s.AddAccountAsync("sess-existing", "user-1", TenantId, "user-1")).ReturnsAsync(true);
            _session.Setup(s => s.RotateSessionAsync("sess-existing", It.IsAny<string>())).ReturnsAsync("sess-rotated");

            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = ValidTokenResponse(jwt) }, ctx);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.AddAccountAsync("sess-existing", "user-1", TenantId, "user-1"), Times.Once);
        }

        [Fact]
        public async Task BuildFlowResult_ExistingRevokedSession_CreatesNewSession()
        {
            var jwt = BuildJwt("client-1", "user-1", TenantId);
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("client-1"))
                .ReturnsAsync(new OidcClientRegistration { ItemId = "client-1", ClientId = "client-1", UseTokensCookie = false });

            var cookieKey = IdpConstants.BuildIdpSessionCookieKey(TenantId);
            var ctx = HttpContextWithCookie(cookieKey, "sess-existing");

            _session.Setup(s => s.GetSessionAsync("sess-existing")).ReturnsAsync(new IdpSessionModel
            {
                SessionId = "sess-existing",
                RevokedAt = DateTime.UtcNow,
                IdleExpiry = DateTime.UtcNow.AddHours(1),
                AbsoluteExpiry = DateTime.UtcNow.AddHours(2)
            });
            _session.Setup(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync("sess-new");

            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = ValidTokenResponse(jwt) }, ctx);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.CreateSessionAsync("user-1", TenantId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task BuildFlowResult_AccessTokenMissingClaims_SkipsSessionEnsure()
        {
            // Token with no user_id/tenant_id claims: EnsureIdpSessionForLoginAsync returns before touching the session store.
            var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(claims: new[] { new Claim("client_id", "client-1") }));
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("client-1"))
                .ReturnsAsync(new OidcClientRegistration { ItemId = "client-1", ClientId = "client-1", UseTokensCookie = false });

            var result = await Create().BuildFlowResultAsync(new AuthenticationFlowResult { TokenResponse = ValidTokenResponse(token) }, new DefaultHttpContext());

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        // ---------- GetPrincipalFromTokenAsync ----------

        [Fact]
        public async Task GetPrincipalFromToken_TenantNotFound_ReturnsNull()
        {
            _tenants.Setup(t => t.GetTenantByID("missing")).Returns((Tenant)null!);

            var result = await Create().GetPrincipalFromTokenAsync(new DefaultHttpContext().Request, "missing");

            result.Should().BeNull();
        }

        [Fact]
        public async Task GetPrincipalFromToken_NoToken_ReturnsNull()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(TenantWithApps());

            var result = await Create().GetPrincipalFromTokenAsync(new DefaultHttpContext().Request, TenantId);

            result.Should().BeNull();
        }

        // ---------- #753 §6.7: signIn.oidc.emailFirst (H14, C18, C19, C24/P2) ----------

        private static IdentityProvider OidcEntry(string itemId, string provider = "microsoft") => new()
        {
            ItemId = itemId, Provider = provider, ProviderType = "social", ClientId = $"{itemId}-client",
            ClientSecret = "s", TokenEndpointAuthMethod = "client_secret_post", DisplayName = itemId, IsActive = true, AuthorizationUrl = "https://provider.example.com/authorize",
            RedirectUris = new List<string> { "https://app/cb" }
        };

        /// <summary>
        /// Runs <c>login-options</c> with an IAM login page offering <paramref name="password"/> and
        /// <paramref name="entries"/> provider entries, the embedded page offering one other entry, and the
        /// project state given; returns <c>signIn.oidc.emailFirst</c>.
        /// </summary>
        private async Task<bool> EmailFirst(EmailFirstSignInState? state, bool password, int entries, bool domains)
        {
            var oidcEntries = Enumerable.Range(1, entries).Select(i => OidcEntry($"ms-{i}")).ToList();
            LoginPolicy.OptionsByPlace = new LoginOptionsByPlace(
                Embedded: new LoginOptions(true, true, [OidcEntry("embedded-only", "google")]),
                Oidc: new LoginOptions(password, entries > 0, oidcEntries));
            _repo.Setup(r => r.GetEmailFirstSignInStateAsync()).ReturnsAsync(state!);
            _repo.Setup(r => r.AnyIdentityProviderHasDomainsAsync(It.IsAny<IReadOnlyCollection<string>>())).ReturnsAsync(domains);

            var result = await Create().GetLoginOptionsAsync();

            var json = JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value, WebJson);
            return JsonDocument.Parse(json).RootElement.GetProperty("signIn").GetProperty("oidc").GetProperty("emailFirst").GetBoolean();
        }

        private void DomainsQueried(int times) =>
            _repo.Verify(r => r.AnyIdentityProviderHasDomainsAsync(It.IsAny<IReadOnlyCollection<string>>()), Times.Exactly(times));

        [Theory]
        // switch, OIDC, password, entries, domains => emailFirst, domains queried
        [InlineData(false, true, true, 1, true, false, false)]   // C18: switch off
        [InlineData(false, false, true, 2, true, false, false)]  // C18: switch off, OIDC off
        [InlineData(true, false, true, 1, true, false, false)]   // C18 cc 51: OIDC off, stored switch kept
        [InlineData(true, true, true, 1, true, true, true)]      // H14 (a)(b)(c): password + one entry with domains
        [InlineData(true, true, false, 1, true, false, false)]   // C18 cc 74: one way only (one entry, password off)
        [InlineData(true, true, true, 0, true, false, false)]    // C18: password only, no entry
        [InlineData(false, true, false, 0, false, false, false)] // C18: nothing at all
        [InlineData(true, true, false, 2, true, true, true)]     // H14 cc 77: two entries of one kind, password off
        [InlineData(true, true, true, 1, false, false, true)]    // C18 cc 52: (a)(c) hold, no entry has domains
        [InlineData(true, true, false, 2, false, false, true)]   // C18: two entries, no domains
        [InlineData(true, true, true, 3, true, true, true)]      // H14: password + three entries
        public async Task H14_C18_EmailFirst_TruthTable(bool emailFirstSwitch, bool oidcEnabled, bool password, int entries, bool domains,
            bool expected, bool domainsQueried)
        {
            var emailFirst = await EmailFirst(new EmailFirstSignInState(emailFirstSwitch, oidcEnabled), password, entries, domains);

            emailFirst.Should().Be(expected);
            // P2: exactly one configuration read, and at most one domains query, only once (a) and (c) hold.
            _repo.Verify(r => r.GetEmailFirstSignInStateAsync(), Times.Once);
            DomainsQueried(domainsQueried ? 1 : 0);
        }

        [Fact]
        public async Task C18_P2_SwitchOff_CostsOneConfigurationRead_AndNoDomainsQuery()
        {
            var emailFirst = await EmailFirst(new EmailFirstSignInState(false, true), password: true, entries: 2, domains: true);

            emailFirst.Should().BeFalse();
            _repo.Verify(r => r.GetEmailFirstSignInStateAsync(), Times.Once);
            DomainsQueried(0);
        }

        [Fact]
        public async Task C18_NoStoredState_IsFalse_WithoutADomainsQuery()
        {
            var emailFirst = await EmailFirst(null, password: true, entries: 2, domains: true);

            emailFirst.Should().BeFalse();
            DomainsQueried(0);
        }

        [Fact]
        public async Task C24_TheDomainsQuery_GetsExactlyTheOidcPlacesProviderIds()
        {
            await EmailFirst(new EmailFirstSignInState(true, true), password: false, entries: 3, domains: true);

            _repo.Verify(r => r.AnyIdentityProviderHasDomainsAsync(
                It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { "ms-1", "ms-2", "ms-3" }))), Times.Once);
        }

        [Fact]
        public async Task C24_EmailFirst_IsWorkedOutForTheNamedClientsOidcPlace()
        {
            var hosted = new OidcClientRegistration { ItemId = "hosted-1", ClientId = "hosted-1" };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("hosted-1")).ReturnsAsync(hosted);
            _repo.Setup(r => r.GetEmailFirstSignInStateAsync()).ReturnsAsync(new EmailFirstSignInState(true, true));
            _repo.Setup(r => r.AnyIdentityProviderHasDomainsAsync(It.IsAny<IReadOnlyCollection<string>>())).ReturnsAsync(true);
            var policy = new Mock<ILoginPolicyService>();
            policy.Setup(p => p.GetOptionsByPlaceAsync(hosted)).ReturnsAsync(new LoginOptionsByPlace(
                Embedded: new LoginOptions(false, false, []),
                Oidc: new LoginOptions(true, true, [OidcEntry("hosted-ms")])));
            var service = new AuthenticationService(NullLogger<AuthenticationService>.Instance, _cache.Object, _repo.Object, _domain.Object,
                _session.Object, _tenants.Object, _activity.Object, _refresh.Object, policy.Object, _httpFactory.Object);

            var result = await service.GetLoginOptionsAsync("hosted-1");

            JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value, WebJson)
                .Should().EndWith("\"oidc\":{\"password\":true,\"social\":true,\"emailFirst\":true}}}");
            policy.Verify(p => p.GetOptionsByPlaceAsync(hosted), Times.Once);
            _repo.Verify(r => r.AnyIdentityProviderHasDomainsAsync(
                It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { "hosted-ms" }))), Times.Once);
        }

        [Fact]
        public async Task C19_EmailFirstTrue_LeavesEveryExistingFieldUnchanged()
        {
            // Embedded place asked about (no client): its fields first, then signIn; only emailFirst is new.
            LoginPolicy.OptionsByPlace = new LoginOptionsByPlace(
                Embedded: new LoginOptions(true, false, []),
                Oidc: new LoginOptions(true, true, [OidcEntry("ms-1")]));
            _repo.Setup(r => r.GetEmailFirstSignInStateAsync()).ReturnsAsync(new EmailFirstSignInState(true, true));
            _repo.Setup(r => r.AnyIdentityProviderHasDomainsAsync(It.IsAny<IReadOnlyCollection<string>>())).ReturnsAsync(true);

            var result = await Create().GetLoginOptionsAsync();

            JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value, WebJson).Should().Be(
                "{\"allowedGrantTypes\":[\"authorization_code\",\"client_credentials\",\"refresh_token\",\"password\"]," +
                "\"ssoInfo\":null," +
                "\"signIn\":{\"embedded\":{\"password\":true,\"social\":false,\"emailOtp\":false},\"oidc\":{\"password\":true,\"social\":true,\"emailFirst\":true}}}");
        }
    }
}
