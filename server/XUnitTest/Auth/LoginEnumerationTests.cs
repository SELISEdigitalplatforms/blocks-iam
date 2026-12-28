using System.Text.Json;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Services;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Idp.DomainService.Oidc.Services;
using Mfa.DomainService.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth
{
    /// <summary>
    /// SPEC36 H1/H2/C1/C2/C24: /oidc/login and /auth/login answer an unknown, a pending, a disabled and an
    /// unverified name, a wrong password, a locked account (wrong or right password) and an account whose
    /// stored hash cannot be read identically: status, body and response headers, before and after a lock,
    /// with the captcha off and on. Real Mongo for the user lookup, the reservation and the lock.
    /// </summary>
    public sealed class LoginEnumerationTests : IDisposable
    {
        private const string Right = "Right#Pass1";
        private const string Wrong = "Wrong-Pass-1!";
        private readonly RealMongo _mongo;
        private readonly IMongoCollection<User> _users;
        private readonly AuthenticationRepository _repo;
        private readonly IdentityConfiguration _config = new(); // threshold 5
        private readonly Mock<ICaptchaEvaluator> _captcha = new();
        private readonly Mock<ICacheClient> _cache = new(MockBehavior.Strict);
        private readonly Mock<IAuthenticationRepository> _hostedRepo = new();
        private readonly Mock<IAuthenticationRepository> _embeddedRepo = new();

        public LoginEnumerationTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "t1", roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: "t1", impersonationSessionId: null, applicationDomain: "test"));
            _mongo = new RealMongo();
            _users = _mongo.Database.GetCollection<User>("Users");
            _repo = new AuthenticationRepository(_mongo.ProviderFor(), new OidcDiscoveryClient(new Mock<IHttpClientFactory>().Object), new Mock<IKeyValueStore>().Object, new XUnitTest.TestDoubles.PassThroughIamDataAccess());
            _captcha.Setup(c => c.VerifyAsync("good", It.IsAny<string>())).ReturnsAsync((object)new { Verified = true });

            Seed("active@x.com", _ => { });
            Seed("pending@x.com", u => { u.Active = false; u.IsVerified = false; u.Status = UserLifecycleStatus.PendingVerification; });
            Seed("disabled@x.com", u => { u.Active = false; u.Status = UserLifecycleStatus.Disabled; });
            Seed("unverified@x.com", u => u.IsVerified = false);
            Seed("locked@x.com", u => { u.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10); u.LockoutCount = 1; u.LastLockoutUtc = DateTime.UtcNow; });
            Seed("badhash@x.com", u => u.Password = "not-a-bcrypt-hash");
        }

        public void Dispose()
        {
            _mongo.Dispose();
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        /// <summary>Every case and the password it sends. All must get the wrong-password answer.</summary>
        public static TheoryData<bool> CaptchaOffAndOn => new() { false, true };

        private static readonly (string User, string Password)[] Cases =
        {
            ("ghost@x.com", Wrong), ("pending@x.com", Right), ("disabled@x.com", Right), ("unverified@x.com", Right),
            ("active@x.com", Wrong), ("locked@x.com", Wrong), ("locked@x.com", Right), ("badhash@x.com", Right)
        };

        private void Seed(string email, Action<User> change)
        {
            var user = new User
            {
                ItemId = "id-" + email,
                UserName = email,
                Email = email,
                Active = true,
                IsVerified = true,
                Status = UserLifecycleStatus.Active,
                Password = BCrypt.Net.BCrypt.HashPassword(Right, 4),
                OrganizationIds = ["default"]
            };
            change(user);
            _users.InsertOne(user);
        }

        private void Captcha(bool enforced) =>
            _captcha.Setup(c => c.GetEnforcedConfigurationAsync()).ReturnsAsync(enforced
                ? new CaptchaConfiguration { IsEnable = true, CaptchaKey = "site-key", Provider = "recaptcha", CaptchaSecret = "s" }
                : null);

        private Task<User> DbUserAsync(string email) => _users.Find(u => u.UserName == email).FirstAsync();

        private static void ForwardUsers(Mock<IAuthenticationRepository> repo, AuthenticationRepository real, IdentityConfiguration config)
        {
            repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(config);
            repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string?>()))
                .Returns((string u, string? o) => real.GetUserByUsernameAsync(u, o));
            repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Returns((string u, int t, DateTime n) => real.TryReserveLoginAttemptAsync(u, t, n));
            repo.Setup(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()))
                .Returns((string u, DateTime n) => real.ReleaseLoginAttemptAsync(u, n));
            repo.Setup(r => r.LockAccountIfLoginThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Returns((string u, int t, int d, DateTime n) => real.LockAccountIfLoginThresholdReachedAsync(u, t, d, n));
        }

        private static Mock<IAuthenticationDomainService> AuthDomain()
        {
            var authDomain = new Mock<IAuthenticationDomainService>();
            authDomain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            return authDomain;
        }

        // ---------- /auth/login ----------

        private AuthenticationFlowService Embedded()
        {
            var verifier = new PasswordCredentialVerifier(
                NullLogger<PasswordCredentialVerifier>.Instance, new Mock<ITenants>().Object, _repo,
                new Mock<IAccountService>().Object, new Mock<IUserActivityDispatcher>().Object, AuthDomain().Object);
            var password = new PasswordAuthenticationService(NullLogger<PasswordAuthenticationService>.Instance,
                new Mock<IOAuthJwtAccessTokenManager>().Object, new Mock<ICryptoService>().Object, _repo, verifier);
            var strategy = new Mock<IAuthStrategy>();
            strategy.Setup(s => s.AuthenticatePasswordAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>()))
                .Returns((TokenRequest r, IdentityConfiguration c) => password.AuthenticateAsync(r, c));
            ForwardUsers(_embeddedRepo, _repo, _config);

            return new AuthenticationFlowService(_embeddedRepo.Object, strategy.Object, new Mock<ITokenRefresher>().Object,
                new Mock<IAuthenticationService>().Object, _captcha.Object,
                new OidcLoginAuditWriter(AuthDomain().Object, new Mock<IUserActivityDispatcher>().Object, NullLogger<OidcLoginAuditWriter>.Instance),
                NullLogger<AuthenticationFlowService>.Instance, new Mock<IRefreshTokenRepository>().Object,
                new Mock<IRefreshSessionResolver>().Object, new FakeLoginPolicy());
        }

        /// <summary>Everything that reaches the client: the flow result or the token response, and the headers.</summary>
        private static string Answer(AuthenticationFlowResult r, HttpContext http) =>
            (r.TokenResponse != null
                ? $"{r.TokenResponse.StatusCode}|{JsonSerializer.Serialize(r.TokenResponse)}"
                : $"{r.StatusCode}|{r.Error}|{r.ErrorDescription}|{r.CaptchaRequired}|{r.CaptchaSiteKey}")
            + "|headers:" + string.Join(",", http.Response.Headers.Keys.OrderBy(k => k, StringComparer.Ordinal));

        private async Task<string> EmbeddedAsync(AuthenticationFlowService sut, string username, string password, string? captchaCode)
        {
            var http = new DefaultHttpContext();
            return Answer(await sut.ExecuteEmbeddedLoginAsync(
                new EmbeddedLoginRequest { Username = username, Password = password, CaptchaCode = captchaCode }, http.Request), http);
        }

        // ---------- /oidc/login ----------

        private OidcLoginOrchestrator Hosted()
        {
            ForwardUsers(_hostedRepo, _repo, _config);
            _hostedRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ReturnsAsync(new OidcClientRegistration { ClientId = "client-1", RedirectUris = ["https://app.example.com/callback"] });

            var authService = new Mock<IAuthenticationService>();
            var tenants = new Mock<ITenants>();
            var userRepo = new Mock<IUserRepository>();
            var endpoint = new OidcAuthorizationEndpoint(
                new OidcAuthorizationSessionStores(
                    new Mock<IAuthorizationCodeRepository>().Object,
                    new Mock<IIdpSessionRepository>().Object,
                    new Mock<Authentication.DomainService.Oidc.Services.IIdpSessionService>().Object,
                    new Mock<IPkceService>().Object,
                    new Mock<ILinkSessionRepository>().Object),
                new OidcAuthorizationIdentityStores(userRepo.Object, _hostedRepo.Object, authService.Object, tenants.Object, _cache.Object,
                    new Mock<IResourceRepository>().Object, new FakeLoginPolicy()),
                NullLogger<OidcAuthorizationEndpoint>.Instance);

            return new OidcLoginOrchestrator(_hostedRepo.Object, new Mock<IMfaChallengeIssuer>().Object, authService.Object, tenants.Object,
                _cache.Object, userRepo.Object, new PasswordHasher(NullLogger<PasswordHasher>.Instance),
                new OidcLoginAuditWriter(AuthDomain().Object, new Mock<IUserActivityDispatcher>().Object, NullLogger<OidcLoginAuditWriter>.Instance),
                new OidcCaptchaEvaluator(_captcha.Object), endpoint, NullLogger<OidcLoginOrchestrator>.Instance, new FakeLoginPolicy(),
                accountService: new Mock<IAccountService>().Object, authenticationDomainService: AuthDomain().Object);
        }

        private static string Answer(IActionResult r, HttpContext http) => (r switch
        {
            ObjectResult o => $"{o.StatusCode}|{JsonSerializer.Serialize(o.Value)}",
            _ => r.GetType().Name
        }) + "|headers:" + string.Join(",", http.Response.Headers.Keys.OrderBy(k => k, StringComparer.Ordinal));

        private static async Task<string> HostedAsync(OidcLoginOrchestrator sut, string username, string password, string? captchaCode)
        {
            var http = new DefaultHttpContext();
            return Answer(await sut.ExecuteAsync(new OidcLoginRequest
            {
                Username = username,
                Password = password,
                CaptchaCode = captchaCode,
                ClientId = "client-1",
                RedirectUri = "https://app.example.com/callback",
                TenantId = "t1"
            }, http.Request, http.Response), http);
        }

        private const string HostedWrong = "401|{\"error\":\"invalid_credentials\"}|headers:";

        private static string EmbeddedWrong =>
            $"401|{JsonSerializer.Serialize(new TokenResponse { Error = OAuthError.InValidUseNamePassword, ErrorDescription = OAuthError.InvalidUsernamePasswordDescription, StatusCode = 401 })}|headers:";

        [RealMongoTheory]
        [MemberData(nameof(CaptchaOffAndOn))]
        public async Task OidcLogin_EveryFailure_GetsTheSameStatusBodyAndHeaders_BeforeAndAfterALock(bool captcha)
        {
            Captcha(captcha);
            var code = captcha ? "good" : null;
            var sut = Hosted();

            foreach (var (user, password) in Cases)
            {
                (await HostedAsync(sut, user, password, code)).Should().Be(HostedWrong, $"{user} must look like a wrong password");
            }

            // The active account goes on to its lock and beyond: every answer stays the same.
            for (var i = 0; i < 6; i++)
            {
                (await HostedAsync(sut, "active@x.com", Wrong, code)).Should().Be(HostedWrong);
            }

            var locked = await DbUserAsync("active@x.com");
            locked.LockoutUntilUtc.Should().BeAfter(DateTime.UtcNow, "the fifth wrong password locked it");
            (await HostedAsync(sut, "active@x.com", Right, code)).Should().Be(HostedWrong, "the right password while locked looks wrong too");

            _cache.Invocations.Should().BeEmpty("no per-name state in Redis, for any name");
        }

        [RealMongoTheory]
        [MemberData(nameof(CaptchaOffAndOn))]
        public async Task AuthLogin_EveryFailure_GetsTheSameStatusBodyAndHeaders_BeforeAndAfterALock(bool captcha)
        {
            Captcha(captcha);
            var code = captcha ? "good" : null;
            var sut = Embedded();

            foreach (var (user, password) in Cases)
            {
                (await EmbeddedAsync(sut, user, password, code)).Should().Be(EmbeddedWrong, $"{user} must look like a wrong password");
            }

            for (var i = 0; i < 6; i++)
            {
                (await EmbeddedAsync(sut, "active@x.com", Wrong, code)).Should().Be(EmbeddedWrong);
            }

            (await DbUserAsync("active@x.com")).LockoutUntilUtc.Should().BeAfter(DateTime.UtcNow);
            (await EmbeddedAsync(sut, "active@x.com", Right, code)).Should().Be(EmbeddedWrong);
        }

        [RealMongoFact]
        public async Task LockedAccount_IsNeitherReservedNorCounted_OnEitherEndpoint()
        {
            Captcha(false);
            await HostedAsync(Hosted(), "locked@x.com", Wrong, null);
            await EmbeddedAsync(Embedded(), "locked@x.com", Wrong, null);
            await HostedAsync(Hosted(), "locked@x.com", Right, null);

            var user = await DbUserAsync("locked@x.com");
            user.FailedLoginCount.Should().Be(0);
            user.LastFailedLoginUtc.Should().BeNull();
            user.LockoutCount.Should().Be(1, "the existing lock is honoured, not extended");
        }

        [RealMongoTheory]
        [InlineData("ghost@x.com")]
        [InlineData("active@x.com")]
        [InlineData("locked@x.com")]
        public async Task CaptchaEnforced_NoCode_SameCaptchaAnswerForEveryName_WithoutReadingTheUser(string username)
        {
            Captcha(true);

            (await HostedAsync(Hosted(), username, Wrong, null)).Should().Be(
                "400|{\"error\":\"captcha_enabled\",\"error_description\":\"Captcha verification is required\",\"captcha_required\":true,\"captcha_site_key\":\"site-key\"}|headers:");
            (await EmbeddedAsync(Embedded(), username, Wrong, null)).Should().Be("400|captcha_enabled|Captcha verification is required|True|site-key|headers:");

            _hostedRepo.Verify(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
            _embeddedRepo.Verify(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        }
    }
}
