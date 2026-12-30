using XUnitTest.TestDoubles;
using Authentication.DomainService.Authentication.LoginPolicies;
using XUnitTest.TestSupport;
using System.Security.Claims;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Entities;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Oidc.Services;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Entities;
using Iam.DomainService.Users;
using Idp.DomainService.Oidc.Contracts;
using Idp.DomainService.Oidc.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Iam.DomainService.Resources;
using Iam.DomainService.Shared.Entities;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth.Oidc
{
    /// <summary>
    /// Branch coverage for <see cref="OidcAuthorizationEndpoint.AuthorizeAsync"/>: request validation,
    /// session resolution, lockout gates, client / redirect_uri checks, error redirects, code issuance
    /// (redirect and JSON variants), AMR / impersonation enrichment and the server_error paths.
    /// </summary>
    public class OidcAuthorizationEndpointTests : IDisposable
    {
        private readonly Mock<IAuthorizationCodeRepository> _authCodeRepo = new();
        private readonly Mock<IIdpSessionRepository> _sessionRepo = new();
        private readonly Mock<IIdpSessionService> _sessionService = new();
        private readonly Mock<IPkceService> _pkce = new();
        private readonly Mock<IUserRepository> _userRepo = new();
        private readonly Mock<IAuthenticationRepository> _authRepo = new();
        private readonly Mock<Authentication.DomainService.Authentication.IAuthenticationService> _authService = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<IResourceRepository> _resourceRepo = new();
        private readonly FakeLoginPolicy _loginPolicy = new();
        private readonly Mock<ILinkSessionRepository> _linkSessions = new();

        private readonly OidcAuthorizationEndpoint _endpoint;

        private const string RedirectUri = "https://app.example.com/callback";

        public OidcAuthorizationEndpointTests()
        {
            // The issuance gate (spec #668) reads organization status; these tests assume enabled organizations.
            _resourceRepo.WithActiveOrganizations();
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: "actor-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));

            // Benign defaults so deep paths do not blow up on un-stubbed members.
            _pkce.Setup(p => p.GenerateRandomCode(It.IsAny<int>())).Returns("authcode123");
            _sessionRepo.Setup(s => s.CreateAsync(It.IsAny<IdpSessionModel>())).ReturnsAsync("new-sess");
            _sessionRepo.Setup(s => s.UpdateActivityAsync(It.IsAny<string>())).ReturnsAsync(true);
            _sessionRepo.Setup(s => s.AddAccountAsync(It.IsAny<string>(), It.IsAny<IdpSessionAccount>())).ReturnsAsync(true);
            _authCodeRepo.Setup(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>())).ReturnsAsync("code-id");
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string)null!);
            _userRepo.Setup(u => u.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _sessionService.Setup(s => s.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
            _sessionService.Setup(s => s.RotateSessionAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync("rotated-sess");

            _endpoint = new OidcAuthorizationEndpoint(
                new OidcAuthorizationSessionStores(
                    _authCodeRepo.Object,
                    _sessionRepo.Object,
                    _sessionService.Object,
                    _pkce.Object,
                    _linkSessions.Object),
                new OidcAuthorizationIdentityStores(
                    _userRepo.Object,
                    _authRepo.Object,
                    _authService.Object,
                    _tenants.Object,
                    _cache.Object,
                    _resourceRepo.Object,
                    _loginPolicy),
                NullLogger<OidcAuthorizationEndpoint>.Instance);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        // ---------- helpers ----------

        private static object? Prop(object? value, string name) =>
            value?.GetType().GetProperty(name)?.GetValue(value);

        private static HttpContext Ctx(string? cookie = null)
        {
            var ctx = new DefaultHttpContext();
            if (!string.IsNullOrEmpty(cookie))
            {
                ctx.Request.Headers["Cookie"] = cookie;
            }
            return ctx;
        }

        private Task<IActionResult> Authorize(
            string client_id = "client-1",
            string response_type = "code",
            string redirect_uri = RedirectUri,
            string scope = "openid profile",
            string state = "st",
            string nonce = "nonce-1",
            string code_challenge = "",
            string code_challenge_method = "",
            string? prompt = null,
            string? tenant_id = null,
            HttpContext? ctx = null,
            string? blocksUserId = null,
            bool returnRedirectResponse = true,
            bool mfaCompleted = false,
            string? loginMethod = null)
        {
            ctx ??= new DefaultHttpContext();
            return _endpoint.AuthorizeAsync(
                client_id, response_type, redirect_uri, scope, state, nonce,
                code_challenge, code_challenge_method, prompt, tenant_id,
                ctx.Request, ctx.Response, blocksUserId, returnRedirectResponse, mfaCompleted, loginMethod);
        }

        // RequirePkce off by default here: these tests are about the rest of the flow and send no
        // challenge. The PKCE rule has its own tests below.
        private void ClientExists(string redirectUri = RedirectUri, bool requirePkce = false) =>
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(new OidcClientRegistration
                {
                    ClientId = "client-1",
                    RedirectUris = new List<string> { redirectUri },
                    RequirePkce = requirePkce
                });

        /// <summary>
        /// IAM's standalone error page (spec #782 C1): only error, error_description and tenant_id; no
        /// client, address or other request value that a crafted link could have supplied.
        /// </summary>
        private static void ShouldBeErrorPage(IActionResult result, string error, string? tenantId = null)
        {
            var url = result.Should().BeOfType<RedirectResult>().Subject.Url;
            url.Should().StartWith("/oidc/error?");
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri("https://iam.test" + url).Query);
            query["error"].ToString().Should().Be(error);
            query.Keys.Should().BeSubsetOf(new[] { "error", "error_description", "tenant_id" });
            if (tenantId == null)
            {
                query.Should().NotContainKey("tenant_id");
            }
            else
            {
                query["tenant_id"].ToString().Should().Be(tenantId);
            }
        }

        private static User ValidUser(string id = "user-1") => new()
        {
            ItemId = id,
            Email = "u@example.com",
            Active = true,
            IsVerified = true,
            UserMfaType = UserMfaType.Email
        };

        private static IdpSessionModel Session(string sessionId, params IdpSessionAccount[] accounts) => new()
        {
            SessionId = sessionId,
            Accounts = accounts.ToList(),
            RevokedAt = null,
            IdleExpiry = DateTime.UtcNow.AddHours(1),
            AbsoluteExpiry = DateTime.UtcNow.AddHours(5)
        };

        // ================= SPEC2: link sessions (Redis, per tenant) =================

        private static LinkSessionModel LinkSession(string clientId = "client-1", string tenantId = "t1") => new()
        {
            SessionId = "LS",
            UserId = "link-user",
            TenantId = tenantId,
            ClientId = clientId,
            OrganizationId = "org-1",
            Roles = new() { "r1" },
            Amr = new() { "link" },
            IssuedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(20)
        };

        [Fact]
        public async Task AuthorizeAsync_LinkCookie_IssuesOneLinkCode_ThenTheSessionIsSpent_AndClearsTheCookie()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser("link-user"));
            var stored = true;
            _linkSessions.Setup(l => l.GetBySessionIdAsync("t1", "LS")).ReturnsAsync(() => stored ? LinkSession() : null);
            _linkSessions.Setup(l => l.DeleteAsync("t1", "LS")).Callback(() => stored = false).Returns(Task.CompletedTask);
            var first = Ctx("blocks-link-session-t1=LS");

            var handOff = await Authorize(tenant_id: "t1", ctx: first);

            handOff.Should().BeOfType<RedirectResult>().Subject.Url.Should().Contain("code=authcode123");
            _linkSessions.Verify(l => l.DeleteAsync("t1", "LS"), Times.Once);
            first.Response.Headers.SetCookie.ToString().Should().Contain("blocks-link-session-t1=;");
            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m => m.IsLinkAuthentication && m.UserId == "link-user")), Times.Once);

            // The app's logout never reaches the IAM-host cookie, so the browser may still send it. The
            // next sign-in for the same client must show the login page, not the invitee again.
            var nextSignIn = await Authorize(tenant_id: "t1", ctx: Ctx("blocks-link-session-t1=LS"));

            nextSignIn.Should().BeOfType<RedirectResult>().Subject.Url.Should().StartWith("/oidc/login?");
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_LinkCookie_NoCodeIssued_SessionKeptForARetry()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((User)null!);
            _linkSessions.Setup(l => l.GetBySessionIdAsync("t1", "LS")).ReturnsAsync(LinkSession());
            var ctx = Ctx("blocks-link-session-t1=LS");

            var result = await Authorize(tenant_id: "t1", ctx: ctx);

            result.Should().BeOfType<RedirectResult>().Subject.Url.Should().Contain("error=access_denied");
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
            _linkSessions.Verify(l => l.DeleteAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            ctx.Response.Headers.SetCookie.ToString().Should().NotContain("blocks-link-session-t1");
        }

        [Theory]
        [InlineData("other-client", "t1")]
        [InlineData("client-1", "other-tenant")]
        public async Task AuthorizeAsync_LinkSessionOfAnotherClientOrTenant_IsIgnored_NotDeleted(string clientId, string tenantId)
        {
            ClientExists();
            _linkSessions.Setup(l => l.GetBySessionIdAsync("t1", "LS")).ReturnsAsync(LinkSession(clientId, tenantId));

            var result = await Authorize(tenant_id: "t1", ctx: Ctx("blocks-link-session-t1=LS"));

            result.Should().BeOfType<RedirectResult>().Subject.Url.Should().StartWith("/oidc/login?");
            _linkSessions.Verify(l => l.DeleteAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_PasswordLogin_DeletesTheLinkSession_AndClearsTheCookie()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            var ctx = Ctx("blocks-link-session-t1=LS");

            var result = await Authorize(tenant_id: "t1", ctx: ctx, blocksUserId: "user-1");

            result.Should().BeOfType<RedirectResult>();
            _linkSessions.Verify(l => l.DeleteAsync("t1", "LS"), Times.Once);
            _linkSessions.Verify(l => l.GetBySessionIdAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            ctx.Response.Headers.SetCookie.ToString().Should().Contain("blocks-link-session-t1=;");
            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m => !m.IsLinkAuthentication && m.UserId == "user-1")), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_BlankTenant_WithLinkCookie_NoLinkSessionReadOrDelete()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            var silent = await Authorize(tenant_id: "", ctx: Ctx("blocks-link-session=LS"));
            var password = await Authorize(tenant_id: null, ctx: Ctx("blocks-link-session=LS"), blocksUserId: "user-1");

            silent.Should().BeOfType<RedirectResult>().Subject.Url.Should().StartWith("/oidc/login?");
            password.Should().BeOfType<RedirectResult>().Subject.Url.Should().Contain("code=authcode123");
            _linkSessions.Verify(l => l.GetBySessionIdAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _linkSessions.Verify(l => l.DeleteAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_LinkSessionStoreDown_FailsTheRequest_NoCode()
        {
            ClientExists();
            _linkSessions.Setup(l => l.GetBySessionIdAsync("t1", "LS")).ThrowsAsync(new TimeoutException("redis down"));

            var result = await Authorize(tenant_id: "t1", ctx: Ctx("blocks-link-session-t1=LS"), returnRedirectResponse: false);

            result.Should().NotBeOfType<RedirectResult>();
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
        }

        // ================= validation branches =================

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidRequest_WhenAllRequiredParamsMissing()
        {
            var result = await Authorize(client_id: "", response_type: "", redirect_uri: "", scope: "",
                returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
            var desc = Prop(bad.Value, "error_description") as string;
            desc.Should().Contain("client_id is required");
            desc.Should().Contain("response_type is required");
            desc.Should().Contain("redirect_uri is required");
            desc.Should().Contain("scope is required");
        }

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidRequest_WhenResponseTypeNotCode()
        {
            var result = await Authorize(response_type: "token", returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            (Prop(bad.Value, "error_description") as string).Should().Contain("response_type must be 'code'");
        }

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidRequest_WhenScopeMissingOpenid()
        {
            var result = await Authorize(scope: "profile email", returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            (Prop(bad.Value, "error_description") as string).Should().Contain("scope must include 'openid'");
        }

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidRequest_WhenCodeChallengeFormatInvalid()
        {
            var result = await Authorize(code_challenge: "too-short", code_challenge_method: "S256",
                returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            (Prop(bad.Value, "error_description") as string).Should().Contain("code_challenge has invalid format");
        }

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidRequest_WhenCodeChallengeMethodMissing()
        {
            var challenge = new string('a', 43); // valid BASE64URL length, method omitted
            var result = await Authorize(code_challenge: challenge, code_challenge_method: "",
                returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            (Prop(bad.Value, "error_description") as string)
                .Should().Contain("code_challenge_method is required when code_challenge is provided");
        }

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidRequest_WhenCodeChallengeMethodNotS256()
        {
            var result = await Authorize(code_challenge: "", code_challenge_method: "plain",
                returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            (Prop(bad.Value, "error_description") as string).Should().Contain("plain method not supported");
        }

        [Fact]
        public async Task AuthorizeAsync_RedirectsToErrorPage_WhenValidationFails_AndRedirectUriPresent()
        {
            // Must NOT bounce to redirect_uri before it is matched to a registered client
            // (CWE-601 / RFC 6749 §4.1.2.1), nor carry it: the standalone error page (spec #782 C1).
            var result = await Authorize(scope: "profile", returnRedirectResponse: true, tenant_id: "t1");

            ShouldBeErrorPage(result, "invalid_request", tenantId: "t1");
        }

        [Fact]
        public async Task AuthorizeAsync_DoesNotRedirectToExternalHost_WhenValidationFails_WithAttackerRedirectUri()
        {
            const string attacker = "https://2369250200165828074.owasp.org";
            var result = await Authorize(
                client_id: "client_id",
                response_type: "response_type",
                redirect_uri: attacker,
                scope: "scope",
                returnRedirectResponse: true);

            ShouldBeErrorPage(result, "invalid_request");
            ((RedirectResult)result).Url.Should().NotContain("owasp.org");
        }

        [Fact]
        public async Task AuthorizeAsync_RejectsUnregisteredRedirectUri_BeforeLogin_WhenClientKnown()
        {
            ClientExists("https://app.example.com/callback");
            const string attacker = "https://evil.example/callback";

            var result = await Authorize(redirect_uri: attacker, returnRedirectResponse: true);

            ShouldBeErrorPage(result, "invalid_request");
            var redirect = (RedirectResult)result;
            redirect.Url.Should().Contain("error_description=Invalid%20redirect_uri");
            redirect.Url.Should().NotContain("evil.example");
        }

        // ================= session / auth resolution =================

        [Fact]
        public async Task AuthorizeAsync_RedirectsToLogin_WhenNoSessionAndNoUser()
        {
            // A registered client with this address (H1): the login page carries the verified address.
            ClientExists();

            var result = await Authorize();

            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().StartWith("/oidc/login?");
            redirect.Url.Should().Contain("client_id=client-1");
            redirect.Url.Should().Contain("redirect_uri=");
        }

        [Fact]
        public async Task AuthorizeAsync_ResolvesUserFromSessionCookie_AndIssuesCode()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "user-1", TenantId = "" }));

            var ctx = Ctx("idp_session_id=SID");
            var result = await Authorize(ctx: ctx);

            result.Should().BeOfType<RedirectResult>();
            _sessionRepo.Verify(s => s.UpdateActivityAsync("SID"), Times.AtLeastOnce);
            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m => m.UserId == "user-1")), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_IssuedCode_RecordsTheSigningInBrowsersAddressAndUserAgent()
        {
            const string chromeOnWindows = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/155.0.0.0 Safari/537.36";
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "user-1", TenantId = "" }));

            var ctx = Ctx("idp_session_id=SID");
            ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.10");
            ctx.Request.Headers.UserAgent = chromeOnWindows;
            await Authorize(ctx: ctx);

            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m =>
                m.CreatedByIpAddress == "203.0.113.10" && m.CreatedByUserAgent == chromeOnWindows)), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_PromptLogin_IgnoresLiveSessionCookie_AndRedirectsToLogin()
        {
            ClientExists();
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "user-1", TenantId = "" }));

            var result = await Authorize(prompt: "login", ctx: Ctx("idp_session_id=SID"));

            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().StartWith("/oidc/login?");
            _sessionRepo.Verify(s => s.GetBySessionIdAsync(It.IsAny<string>()), Times.Never);
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_PromptLogin_StillIssuesCode_WhenCredentialsJustVerified()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync("user-1")).ReturnsAsync(ValidUser());

            var result = await Authorize(prompt: "login", blocksUserId: "user-1");

            result.Should().BeOfType<RedirectResult>();
            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m => m.UserId == "user-1")), Times.Once);
        }

        // ================= tenant login policy =================

        [Fact]
        public async Task AuthorizeAsync_OidcLoginTurnedOff_IsRefused_BeforeAnyUserOrSessionWork()
        {
            ClientExists();
            _loginPolicy.ChannelDecision = LoginPolicyDecision.Denied("Signing in through the login page is turned off for this project.");

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false, loginMethod: LoginMethods.Password);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be(LoginPolicyRules.Error);
            _userRepo.Verify(u => u.GetUserByIdAsync(It.IsAny<string>()), Times.Never);
            _sessionRepo.Verify(s => s.CreateAsync(It.IsAny<IdpSessionModel>()), Times.Never);
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_JustVerifiedSignIn_WithAMethodTheClientRefuses_IsRefused()
        {
            ClientExists();
            _loginPolicy.Decide = (_, method, _, _) => method == LoginMethods.Social
                ? LoginPolicyDecision.Denied("Social sign-in is turned off for this application.")
                : LoginPolicyDecision.Allowed;

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false, loginMethod: LoginMethods.Social);

            Prop(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value, "error").Should().Be(LoginPolicyRules.Error);
            _loginPolicy.Checks.Should().Equal((LoginChannel.Oidc, LoginMethods.Social));
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_SilentSignIn_WithAnAccountTheClientRefuses_GoesToTheLoginPage()
        {
            ClientExists();
            _loginPolicy.SessionAccountAllowed = a => a.LoginMethod != LoginMethods.Social;
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "user-1", TenantId = "", LoginMethod = LoginMethods.Social }));

            var result = await Authorize(ctx: Ctx("idp_session_id=SID"));

            result.Should().BeOfType<RedirectResult>().Subject.Url.Should().StartWith("/oidc/login?");
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_NewSession_RecordsHowTheUserSignedIn()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            await Authorize(blocksUserId: "user-1", loginMethod: LoginMethods.Password);

            _sessionRepo.Verify(s => s.CreateAsync(It.Is<IdpSessionModel>(m =>
                m.Accounts.Count == 1 && m.Accounts[0].LoginMethod == LoginMethods.Password)), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_SameUserSignsInAgain_UpdatesTheRecordedMethod()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "user-1", TenantId = "t1", LoginMethod = LoginMethods.Social }));

            await Authorize(ctx: Ctx("idp_session_id_t1=SID"), tenant_id: "t1", blocksUserId: "user-1", loginMethod: LoginMethods.Password);

            _sessionRepo.Verify(s => s.SetAccountLoginMethodAsync("SID", "user-1", "t1", LoginMethods.Password), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_AddsAccountToSession_WhenUserNotInSession()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser("user-3"));
            // Two accounts => resolution does not collapse to a single user, so blocksUserId survives.
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID",
                    new IdpSessionAccount { UserId = "user-1", TenantId = "tenant-a" },
                    new IdpSessionAccount { UserId = "user-2", TenantId = "tenant-b" }));

            var ctx = Ctx("idp_session_id=SID");
            var result = await Authorize(ctx: ctx, blocksUserId: "user-3");

            result.Should().BeOfType<RedirectResult>();
            _sessionRepo.Verify(s => s.AddAccountAsync("SID", It.Is<IdpSessionAccount>(a => a.UserId == "user-3")), Times.Once);
        }

        // ================= credentialed login vs. live session =================
        //
        // The quadrant that was never covered: blocksUserId set (the login orchestrator has just
        // verified a password) AND a live session cookie in the same request. Resolving from the
        // cookie here handed the new user an authorization code minted for the previous one.

        [Fact]
        public async Task AuthorizeAsync_VerifiedPassword_BeatsLiveSessionCookieForAnotherUser()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>()))
                .ReturnsAsync((string id) => ValidUser(id));
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "previous-user", TenantId = "tenant-1" }));

            var result = await Authorize(
                tenant_id: "tenant-1",
                ctx: Ctx("idp_session_id_tenant-1=SID"),
                blocksUserId: "just-authenticated-user");

            result.Should().BeOfType<RedirectResult>();
            _authCodeRepo.Verify(
                a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m => m.UserId == "just-authenticated-user")),
                Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_VerifiedPassword_RevokesSessionBelongingToAnotherUser()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>()))
                .ReturnsAsync((string id) => ValidUser(id));
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "previous-user", TenantId = "tenant-1" }));

            await Authorize(
                tenant_id: "tenant-1",
                ctx: Ctx("idp_session_id_tenant-1=SID"),
                blocksUserId: "just-authenticated-user");

            // Torn down, not extended: the previous user must not stay resumable in this browser.
            _sessionService.Verify(s => s.RevokeSessionAsync("SID", "reauthenticated_as_different_user"), Times.Once);
            _sessionRepo.Verify(s => s.AddAccountAsync("SID", It.IsAny<IdpSessionAccount>()), Times.Never);
            _sessionRepo.Verify(s => s.CreateAsync(It.Is<IdpSessionModel>(
                m => m.Accounts.Count == 1 && m.Accounts[0].UserId == "just-authenticated-user")), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_VerifiedPassword_RotatesSessionWhenItIsTheSameUser()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>()))
                .ReturnsAsync((string id) => ValidUser(id));
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "user-1", TenantId = "tenant-1" }));

            await Authorize(
                tenant_id: "tenant-1",
                ctx: Ctx("idp_session_id_tenant-1=SID"),
                blocksUserId: "user-1");

            // Session fixation: the id the browser arrived with must not survive authentication.
            _sessionService.Verify(s => s.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _sessionService.Verify(s => s.RotateSessionAsync("SID", "password_login"), Times.Once);
            _authCodeRepo.Verify(
                a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m => m.UserId == "user-1" && m.IdpSessionId == "rotated-sess")),
                Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_SilentSso_StillResolvesFromSessionAndDoesNotRotate()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "user-1", TenantId = "tenant-1" }));

            await Authorize(tenant_id: "tenant-1", ctx: Ctx("idp_session_id_tenant-1=SID"));

            // No password was presented, so nothing outranks the session and nothing is torn down.
            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m => m.UserId == "user-1")), Times.Once);
            _sessionService.Verify(s => s.RotateSessionAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _sessionService.Verify(s => s.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_VerifiedPassword_LeavesOtherTenantsAccountsAlone()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>()))
                .ReturnsAsync((string id) => ValidUser(id));
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "other-user", TenantId = "tenant-b" }));

            await Authorize(
                tenant_id: "tenant-1",
                ctx: Ctx("idp_session_id_tenant-1=SID"),
                blocksUserId: "user-1");

            // Multi-account SSO holds one user per tenant; signing in to tenant-1 must not sign the
            // person out of tenant-b.
            _sessionService.Verify(s => s.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _sessionRepo.Verify(s => s.AddAccountAsync("SID", It.Is<IdpSessionAccount>(a => a.UserId == "user-1")), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_VerifiedPassword_KeepsCurrentSessionWhenRotationFails()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "user-1", TenantId = "tenant-1" }));
            _sessionService.Setup(s => s.RotateSessionAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((string?)null);

            await Authorize(
                tenant_id: "tenant-1",
                ctx: Ctx("idp_session_id_tenant-1=SID"),
                blocksUserId: "user-1");

            // Rotation is best-effort: losing it must not cost the user their login.
            _authCodeRepo.Verify(
                a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m => m.UserId == "user-1" && m.IdpSessionId == "SID")),
                Times.Once);
        }

        // ================= lockout gates =================

        [Fact]
        public async Task AuthorizeAsync_ReturnsAccountLocked_WhenUserLockedOut()
        {
            ClientExists();
            var locked = ValidUser();
            locked.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10);
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(locked);

            var result = await Authorize(blocksUserId: "user-1");

            // A browser navigated here, so the refusal has to land somewhere the user can read
            // it: the login page raises its blocking dialog off these parameters.
            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().StartWith("/oidc/login?");
            redirect.Url.Should().Contain("error=account_locked");
            redirect.Url.Should().Contain("error_description=Account%20is%20temporarily%20locked");
        }

        [Fact]
        public async Task AuthorizeAsync_ReturnsAccountLocked_ViaBuildError_WhenLockedAfterClientCheck()
        {
            ClientExists();
            var locked = ValidUser();
            locked.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10);
            _userRepo.SetupSequence(u => u.GetUserByIdAsync(It.IsAny<string>()))
                .ReturnsAsync(ValidUser())   // first (lockout pre-check) passes
                .ReturnsAsync(locked);       // second (post client check) is locked

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("account_locked");
        }

        // ================= client / redirect_uri checks =================

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidClient_WhenClientNotRegistered()
        {
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((User)null!);
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync((OidcClientRegistration)null!);

            var result = await Authorize(blocksUserId: "user-1");

            // Same-origin on purpose: RFC 6749 section 4.1.2.1 forbids bouncing an unrecognised
            // client back to the redirect_uri it supplied, and the error page never carries it.
            ShouldBeErrorPage(result, "invalid_client");
        }

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidClient_AsBody_WhenNotRedirect()
        {
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((User)null!);
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync((OidcClientRegistration)null!);

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_client");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("user-1")]
        public async Task AuthorizeAsync_InactiveClient_IsRefusedAsInvalidClient_BeforeAnyUserOrSessionWork(string? blocksUserId)
        {
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(new OidcClientRegistration
                {
                    ClientId = "client-1",
                    RedirectUris = new List<string> { RedirectUri },
                    RequirePkce = false,
                    IsActive = false
                });

            var result = await Authorize(blocksUserId: blocksUserId, returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_client");
            _userRepo.Verify(u => u.GetUserByIdAsync(It.IsAny<string>()), Times.Never);
        }

        // KLAX pentest 2026-12-16: an unregistered client_id, with any redirect_uri and scope, was
        // passed on to the login page and only refused after the user signed in.
        [Fact]
        public async Task AuthorizeAsync_UnknownClient_NotSignedIn_IsRefusedBeforeTheLoginPage_AndNeverUsesItsRedirectUri()
        {
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync((OidcClientRegistration)null!);

            var result = await Authorize(client_id: "random-client", redirect_uri: "https://attacker.example/cb", scope: "openid admin");

            ShouldBeErrorPage(result, "invalid_client");
            ((RedirectResult)result).Url.Should().NotContain("attacker.example");
            _userRepo.Verify(u => u.GetUserByIdAsync(It.IsAny<string>()), Times.Never);
            _sessionRepo.Verify(s => s.GetBySessionIdAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_UnknownScopes_AreDroppedBeforeTheLoginPage()
        {
            ClientExists();

            var result = await Authorize(scope: "openid profile admin api://everything");

            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().StartWith("/oidc/login?");
            redirect.Url.Should().Contain("scope=openid%20profile%20offline_access&");
        }

        [Fact]
        public async Task AuthorizeAsync_StandardScopes_AreKept_EvenWhenTheRegisteredListIsNarrower()
        {
            // Live registrations list only "openid offline_access" while their apps ask for profile and
            // email; userinfo answers name and email by these scopes, so they must not be cut.
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(new OidcClientRegistration
                {
                    ClientId = "client-1",
                    RedirectUris = new List<string> { RedirectUri },
                    RequirePkce = false,
                    AllowedScopes = new List<string> { "openid", "offline_access" }
                });

            var result = await Authorize(scope: "openid profile email admin");

            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().Contain("scope=openid%20profile%20email%20offline_access&");
        }

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidRequest_WhenRedirectUriNotRegistered()
        {
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            ClientExists("https://other.example.com/callback");

            var result = await Authorize(blocksUserId: "user-1");

            // Also same-origin: an unregistered redirect_uri is precisely what must not be
            // redirected to, or offered as the way back.
            ShouldBeErrorPage(result, "invalid_request");
            ((RedirectResult)result).Url.Should().Contain("error_description=Invalid%20redirect_uri");
        }

        [Fact]
        public async Task AuthorizeAsync_ReturnsInvalidRedirectUri_AsBody_WhenNotRedirect()
        {
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            ClientExists("https://other.example.com/callback");

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
            Prop(bad.Value, "error_description").Should().Be("Invalid redirect_uri");
        }

        // ================= user-not-found error variants =================

        [Fact]
        public async Task AuthorizeAsync_ReturnsAccessDenied_WhenUserNotFound_NonRedirect()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((User)null!);

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("access_denied");
            Prop(bad.Value, "error_description").Should().Be("User not found");
        }

        [Fact]
        public async Task AuthorizeAsync_RedirectsWithAccessDenied_WhenUserNotFound_Redirect()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((User)null!);

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: true);

            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().StartWith(RedirectUri);
            redirect.Url.Should().Contain("error=access_denied");
        }

        // ================= code issuance (happy path) =================

        [Fact]
        public async Task AuthorizeAsync_RefusesLoginWithoutChallenge_WhenClientRequiresPkce()
        {
            ClientExists(requirePkce: true);
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
            (Prop(bad.Value, "error_description") as string).Should().Contain("code_challenge is required");
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_IssuesCode_WithChallenge_WhenClientRequiresPkce()
        {
            ClientExists(requirePkce: true);
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            var result = await Authorize(blocksUserId: "user-1", code_challenge: new string('a', 43),
                code_challenge_method: "S256", returnRedirectResponse: true);

            result.Should().BeOfType<RedirectResult>().Subject.Url.Should().Contain("code=authcode123");
        }

        [Fact]
        public async Task AuthorizeAsync_IssuesCode_AndRedirects_OnValidRequest()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: true);

            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().StartWith(RedirectUri);
            redirect.Url.Should().Contain("code=authcode123");
            redirect.Url.Should().Contain("state=st");
            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m =>
                m.Code == "authcode123"
                && m.ClientId == "client-1"
                && m.UserId == "user-1"
                && m.Scope == "openid profile offline_access"
                && !string.IsNullOrWhiteSpace(m.IdpSessionId))), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_StoresExistingIdpSessionId_OnAuthorizationCode()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _sessionRepo.Setup(s => s.GetBySessionIdAsync("SID"))
                .ReturnsAsync(Session("SID", new IdpSessionAccount { UserId = "user-1", TenantId = "tenant-1" }));

            var ctx = Ctx("idp_session_id_tenant-1=SID");
            await Authorize(ctx: ctx, tenant_id: "tenant-1");

            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m =>
                m.IdpSessionId == "SID")), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_IssuesCode_ReturnsJson_WhenNotRedirect()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            (Prop(ok.Value, "redirect_uri") as string).Should().Contain("code=authcode123");
        }

        [Theory]
        [InlineData(UserMfaType.TOTP, "totp")]
        [InlineData(UserMfaType.Email, "otp")]
        public async Task AuthorizeAsync_AddsMfaAmr_WhenMfaCompleted(UserMfaType mfaType, string expectedAmr)
        {
            ClientExists();
            var user = ValidUser();
            user.UserMfaType = mfaType;
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);

            await Authorize(blocksUserId: "user-1", mfaCompleted: true);

            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m =>
                m.Amr.Contains("pwd") && m.Amr.Contains(expectedAmr))), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_SetsImpersonationFields_WhenPrincipalHasImpersonatedClaims()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("impersonated", "true"),
                new Claim("sub", "imp-user"),
                new Claim("tenant_id", "ten-x")
            }));
            _authService.Setup(s => s.GetPrincipalFromTokenAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync(principal);

            await Authorize(blocksUserId: "user-1");

            _authCodeRepo.Verify(a => a.CreateAsync(It.Is<AuthorizationCodeModel>(m =>
                m.Impersonated && m.ImpersonatedUserId == "imp-user" && m.TargetedTenantId == "ten-x")), Times.Once);
        }

        [Fact]
        public async Task AuthorizeAsync_PersistsLastUsedOrganization_WhenChanged()
        {
            ClientExists();
            var user = ValidUser();
            user.OrganizationIds = new List<string> { "org-1" };
            user.LastUsedOrganizationId = null;
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);
            // Only a real organization is worth remembering, and only multi-org tenants have any:
            // with the mode off the scope is "default", a sentinel, which is never persisted here.
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });

            var result = await Authorize(blocksUserId: "user-1");

            result.Should().BeOfType<RedirectResult>();
            // A single-field $set, not a document replace: the replace wrote back every other field
            // as it looked when the user was read earlier in this request, which could revert a
            // concurrent write - the login counter among them.
            _authRepo.Verify(r => r.UpdatePartialAsync<User>(
                    "user-1",
                    It.Is<Dictionary<string, object>>(d =>
                        d.Count == 1 && (string)d[nameof(User.LastUsedOrganizationId)] == "org-1"),
                    It.IsAny<string>()),
                Times.Once);
            _userRepo.Verify(u => u.UpdateUserAsync(It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_StillIssuesCode_WhenPersistOrganizationThrows()
        {
            ClientExists();
            var user = ValidUser();
            user.OrganizationIds = new List<string> { "org-1" };
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);
            _authRepo.Setup(r => r.UpdatePartialAsync<User>(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()))
                .ThrowsAsync(new Exception("db down"));

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: true);

            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().Contain("code=authcode123");
        }

        // ================= exception / server_error paths =================

        [Fact]
        public async Task AuthorizeAsync_Returns500_WhenRepositoryThrows_BeforeClientResolved()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ThrowsAsync(new Exception("boom"));

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false);

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(500);
            Prop(obj.Value, "error").Should().Be("server_error");
        }

        [Fact]
        public async Task AuthorizeAsync_RedirectsWithServerError_WhenThrowsAfterClientResolved()
        {
            ClientExists();
            _userRepo.SetupSequence(u => u.GetUserByIdAsync(It.IsAny<string>()))
                .ReturnsAsync(ValidUser())               // first (lockout pre-check) passes
                .ThrowsAsync(new Exception("boom"));     // second (after canRedirectToClient=true) throws

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: true);

            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().StartWith(RedirectUri);
            redirect.Url.Should().Contain("error=server_error");
        }
    

        // ================= mobile app-scheme redirect URIs =================

        private const string AppRedirectUri = "com.klaxai.app://login/callback";
        private static readonly string Challenge = new('a', 43);

        [Fact]
        public async Task AuthorizeAsync_AppSchemeRedirect_WithChallenge_GoesToLoginWithoutError()
        {
            ClientExists(AppRedirectUri, requirePkce: true);

            var result = await Authorize(redirect_uri: AppRedirectUri, code_challenge: Challenge,
                code_challenge_method: "S256");

            var redirect = result.Should().BeOfType<RedirectResult>().Subject;
            redirect.Url.Should().StartWith("/oidc/login?");
            redirect.Url.Should().NotContain("error=");
        }

        [Fact]
        public async Task AuthorizeAsync_AppSchemeRedirect_ExactMatch_IssuesCodeToTheAppUri()
        {
            ClientExists(AppRedirectUri, requirePkce: true);
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            var redirect = await Authorize(redirect_uri: AppRedirectUri, code_challenge: Challenge,
                code_challenge_method: "S256", blocksUserId: "user-1", returnRedirectResponse: true);
            var json = await Authorize(redirect_uri: AppRedirectUri, code_challenge: Challenge,
                code_challenge_method: "S256", blocksUserId: "user-1", returnRedirectResponse: false);

            var location = redirect.Should().BeOfType<RedirectResult>().Subject.Url;
            location.Should().StartWith(AppRedirectUri + "?code=authcode123&state=st");
            var body = json.Should().BeOfType<OkObjectResult>().Subject;
            (Prop(body.Value, "redirect_uri") as string).Should().Be(location);
        }

        [Theory]
        [InlineData("COM.KLAXAI.APP://login/callback")]
        [InlineData("com.klaxai.app://login/Callback")]
        [InlineData("com.klaxai.app://login/callback/")]
        [InlineData("com.klaxai.app://login/callback/extra")]
        public async Task AuthorizeAsync_AppSchemeRedirect_Variant_IsRefused(string variant)
        {
            ClientExists(AppRedirectUri, requirePkce: true);
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            var result = await Authorize(redirect_uri: variant, code_challenge: Challenge,
                code_challenge_method: "S256", blocksUserId: "user-1", returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error_description").Should().Be("Invalid redirect_uri");
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_AppSchemeRedirect_WithoutChallenge_IsRefusedBeforeLogin()
        {
            ClientExists(AppRedirectUri, requirePkce: true);

            var result = await Authorize(redirect_uri: AppRedirectUri, returnRedirectResponse: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            (Prop(bad.Value, "error_description") as string).Should().Contain("PKCE code_challenge is required");
            _authCodeRepo.Verify(a => a.CreateAsync(It.IsAny<AuthorizationCodeModel>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeAsync_DeviceFlowClient_InJsonMode_StillReturnsSuccess()
        {
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(new OidcClientRegistration { ClientId = "client-1", IsDeviceFlowClient = true });
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            var result = await Authorize(blocksUserId: "user-1", returnRedirectResponse: false);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            Prop(ok.Value, "success").Should().Be(true);
        }

        // ================= #753 §6.6: login_hint on /authorize (H12, C17, C21) =================

        private (OidcAuthorizationEndpoint Endpoint, CapturingLogger<OidcAuthorizationEndpoint> Logger) EndpointWithCapturedLog()
        {
            var logger = new CapturingLogger<OidcAuthorizationEndpoint>();
            var endpoint = new OidcAuthorizationEndpoint(
                new OidcAuthorizationSessionStores(_authCodeRepo.Object, _sessionRepo.Object, _sessionService.Object, _pkce.Object, _linkSessions.Object),
                new OidcAuthorizationIdentityStores(_userRepo.Object, _authRepo.Object, _authService.Object, _tenants.Object, _cache.Object, _resourceRepo.Object, _loginPolicy),
                logger);
            return (endpoint, logger);
        }

        private static Task<IActionResult> AuthorizeWithHint(OidcAuthorizationEndpoint endpoint, string? loginHint,
            string redirect_uri = RedirectUri, string scope = "openid profile", string? tenant_id = "proj-1")
        {
            var ctx = new DefaultHttpContext();
            return endpoint.AuthorizeAsync(
                "client-1", "code", redirect_uri, scope, "st", "nonce-1", "", "", null, tenant_id,
                ctx.Request, ctx.Response, loginHint: loginHint);
        }

        [Fact]
        public async Task H12_Unauthenticated_WithAHint_RedirectsToTheLoginPage_WithTheHintAfterTenantId()
        {
            ClientExists();

            var result = await AuthorizeWithHint(_endpoint, "jdoe@selisegroup.com");

            var url = result.Should().BeOfType<RedirectResult>().Subject.Url;
            url.Should().StartWith("/oidc/login?client_id=client-1");
            url.Should().EndWith("&tenant_id=proj-1&login_hint=jdoe%40selisegroup.com");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public async Task H12_C19_Unauthenticated_WithoutAHint_RedirectsAsToday(string? hint)
        {
            ClientExists();

            var withHint = await AuthorizeWithHint(_endpoint, hint);
            var today = await Authorize(tenant_id: "proj-1");

            ((RedirectResult)withHint).Url.Should().Be(((RedirectResult)today).Url).And.NotContain("login_hint");
        }

        [Fact]
        public async Task H12_TheHintIsPassedAsGiven_NotValidated_ButEncoded()
        {
            ClientExists();

            var result = await AuthorizeWithHint(_endpoint, "not an email&prompt=none");

            result.Should().BeOfType<RedirectResult>().Subject.Url
                .Should().EndWith("&login_hint=not%20an%20email%26prompt%3Dnone");
        }

        [Fact]
        public async Task C17_AValidationErrorRedirect_NeverCarriesTheHint()
        {
            var result = await AuthorizeWithHint(_endpoint, "jdoe@selisegroup.com", scope: "profile");

            var url = result.Should().BeOfType<RedirectResult>().Subject.Url;
            url.Should().Contain("error=invalid_request").And.NotContain("login_hint").And.NotContain("selisegroup");
        }

        [Fact]
        public async Task C17_AnUnregisteredRedirectUri_ErrorRedirect_NeverCarriesTheHint()
        {
            ClientExists();

            var result = await AuthorizeWithHint(_endpoint, "jdoe@selisegroup.com", redirect_uri: "https://evil.example.com/cb");

            var url = result.Should().BeOfType<RedirectResult>().Subject.Url;
            url.Should().Contain("error=invalid_request").And.NotContain("login_hint");
        }

        [Fact]
        public async Task C21_TheUnauthenticatedRedirectsLogLine_MasksTheHint()
        {
            ClientExists();
            var (endpoint, logger) = EndpointWithCapturedLog();

            await AuthorizeWithHint(endpoint, "jdoe.private@selisegroup.com");

            logger.Entries.Should().Contain(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Debug
                && e.Message == "Authorization request for client-1 carries a login hint ***@selisegroup.com");
            logger.Entries.Select(e => e.AllText).Should().AllSatisfy(text => text.Should().NotContain("jdoe.private"));
        }
    
        // ================= #782: unverified refusals never carry the address (C1-C4, C17, C18, H1, H2) =================

        private const string Unregistered = "https://elsewhere.example.net/cb";

        private void DeviceFlowClientExists() =>
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(new OidcClientRegistration
                {
                    ClientId = "client-1",
                    RedirectUris = new List<string>(),
                    RequirePkce = false,
                    IsDeviceFlowClient = true
                });

        [Fact]
        public async Task C2_UnregisteredAddress_IsRefusedBeforeTheLoginPolicy_OnTheErrorPage()
        {
            ClientExists();
            _loginPolicy.ChannelDecision = LoginPolicyDecision.Denied("IAM login page is off");

            var result = await Authorize(redirect_uri: Unregistered, tenant_id: "t1");

            ShouldBeErrorPage(result, "invalid_request", tenantId: "t1");
            ((RedirectResult)result).Url.Should().Be("/oidc/error?error=invalid_request&error_description=Invalid%20redirect_uri&tenant_id=t1");
        }

        [Fact]
        public async Task C1_ValidationFailure_UnknownClient_UnregisteredAddress_CarryNoRequestValue()
        {
            ClientExists();
            var validation = await Authorize(response_type: "token", redirect_uri: Unregistered);
            ShouldBeErrorPage(validation, "invalid_request");

            var unregistered = await Authorize(redirect_uri: Unregistered, state: "s1", nonce: "n1", code_challenge: "cc", code_challenge_method: "S256");
            ShouldBeErrorPage(unregistered, "invalid_request");

            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ReturnsAsync((OidcClientRegistration)null!);
            var unknown = await Authorize(client_id: "nobody", redirect_uri: Unregistered);
            ShouldBeErrorPage(unknown, "invalid_client");
            ((RedirectResult)unknown).Url.Should().Contain("error_description=The%20application%20that%20sent%20you%20here%20is%20not%20recognised.");
        }

        [Fact]
        public async Task H2_VerifiedRequest_RefusedByThePolicy_KeepsTheLoginPageWithTheVerifiedAddress()
        {
            ClientExists();
            _loginPolicy.ChannelDecision = LoginPolicyDecision.Denied("IAM login page is off");

            var result = await Authorize(tenant_id: "t1");

            var url = result.Should().BeOfType<RedirectResult>().Subject.Url;
            url.Should().StartWith("/oidc/login?");
            url.Should().Contain("error=" + LoginPolicyRules.Error);
            url.Should().Contain("redirect_uri=" + Uri.EscapeDataString(RedirectUri));
        }

        [Fact]
        public async Task H2_VerifiedRequest_WithoutRequiredPkce_KeepsTheLoginPageWithTheVerifiedAddress()
        {
            ClientExists(requirePkce: true);

            var result = await Authorize();

            var url = result.Should().BeOfType<RedirectResult>().Subject.Url;
            url.Should().StartWith("/oidc/login?");
            url.Should().Contain("error_description=PKCE%20code_challenge%20is%20required");
            url.Should().Contain("redirect_uri=" + Uri.EscapeDataString(RedirectUri));
        }

        [Fact]
        public async Task C3_ExceptionBeforeTheAddressIsVerified_GoesToTheErrorPage()
        {
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("db down"));

            var result = await Authorize(redirect_uri: Unregistered, tenant_id: "t1");

            ShouldBeErrorPage(result, "server_error", tenantId: "t1");
            ((RedirectResult)result).Url.Should().Contain("error_description=Internal%20server%20error");
        }

        [Fact]
        public async Task ExceptionAfterVerification_BeforeTheClientRedirect_KeepsTheLoginPage()
        {
            ClientExists();
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("db down"));

            var result = await Authorize(blocksUserId: "user-1");

            var url = result.Should().BeOfType<RedirectResult>().Subject.Url;
            url.Should().StartWith("/oidc/login?");
            url.Should().Contain("error=server_error");
        }

        [Fact]
        public async Task C4_DeviceFlowClient_BrowserRefusals_GoToTheErrorPage()
        {
            DeviceFlowClientExists();
            _loginPolicy.ChannelDecision = LoginPolicyDecision.Denied("IAM login page is off");

            var result = await Authorize(redirect_uri: "", tenant_id: "t1");

            ShouldBeErrorPage(result, LoginPolicyRules.Error, tenantId: "t1");
        }

        [Fact]
        public async Task SecondRegistrationCheck_Failing_GoesToTheErrorPage()
        {
            _authRepo.SetupSequence(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(new OidcClientRegistration { ClientId = "client-1", RedirectUris = new List<string> { RedirectUri }, RequirePkce = false })
                .ReturnsAsync(new OidcClientRegistration { ClientId = "client-1", RedirectUris = new List<string> { "https://app.example.com/other" }, RequirePkce = false });
            _userRepo.Setup(u => u.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());

            var result = await Authorize(blocksUserId: "user-1");

            ShouldBeErrorPage(result, "invalid_request");
        }

        [Theory]
        [InlineData("https://app.example.com/callback/")]
        [InlineData("https://APP.example.com/callback")]
        [InlineData("https://app.example.com:443/callback")]
        [InlineData("https://app.example.com/Callback")]
        public async Task C8_TheAddressMustMatchTheRegistrationExactly(string requested)
        {
            ClientExists();

            var result = await Authorize(redirect_uri: requested);

            ShouldBeErrorPage(result, "invalid_request");
        }

        [Fact]
        public async Task C18_ApiCallers_KeepTodaysBodies()
        {
            ClientExists();
            var unregistered = await Authorize(redirect_uri: Unregistered, returnRedirectResponse: false);
            var bad = unregistered.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
            Prop(bad.Value, "error_description").Should().Be("Invalid redirect_uri");

            _loginPolicy.ChannelDecision = LoginPolicyDecision.Denied("IAM login page is off");
            var policy = await Authorize(returnRedirectResponse: false);
            var refused = policy.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(refused.Value, "error").Should().Be(LoginPolicyRules.Error);
        }

        [Fact]
        public async Task C17_TheRefusalLog_NamesTheClient_NeverTheAddress()
        {
            ClientExists();
            var (endpoint, logger) = EndpointWithCapturedLog();
            var ctx = new DefaultHttpContext();

            await endpoint.AuthorizeAsync("client-1", "code", Unregistered, "openid", "st", "n", "", "", null, "t1", ctx.Request, ctx.Response);

            logger.Entries.Should().Contain(e => e.Message.Contains("client-1"));
            logger.Entries.Select(e => e.AllText).Should().AllSatisfy(text => text.Should().NotContain("elsewhere.example.net"));
        }
    }
}
