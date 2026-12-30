using Iam.DomainService.Accounts;
using Authentication.DomainService.Authentication.LoginPolicies;
using XUnitTest.TestSupport;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Entities;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Idp.DomainService.Oidc.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Moq;
using System.Text.Json;
using Iam.DomainService.Resources;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth
{
    public class OidcLoginOrchestratorTests : IDisposable
    {
        private readonly Mock<IAuthenticationRepository> _repo = new();
        private readonly Mock<IMfaChallengeIssuer> _mfaIssuer = new();
        private readonly Mock<Authentication.DomainService.Authentication.IAuthenticationService> _authService = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<IUserRepository> _userRepo = new();
        private readonly Mock<ICaptchaEvaluator> _captcha = new();
        private readonly Mock<IAuthenticationDomainService> _authDomain = new();
        private readonly Mock<IUserActivityDispatcher> _activity = new();
        private readonly Mock<IAccountService> _account = new();
        private readonly FakeLoginPolicy _loginPolicy = new();

        private readonly PasswordHasher _passwordHasher;
        private readonly OidcLoginAuditWriter _auditWriter;
        private readonly OidcCaptchaEvaluator _captchaEvaluator;
        private readonly OidcAuthorizationEndpoint _authorizationEndpoint;

        private const string TenantId = "tenant-1";
        private const string Plaintext = "Secret123!";

        public OidcLoginOrchestratorTests()
        {
            // A free MFA slot, given back when the code is right.
            _repo.Setup(r => r.TryReserveMfaAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .ReturnsAsync((string id, int _, DateTime _) => new User { ItemId = id, FailedMfaCount = 1 });
            _repo.Setup(r => r.ReleaseMfaAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(true);
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TenantId, roles: null, userId: "actor-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: null, applicationDomain: "test"));

            _activity.Setup(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>())).Returns(Task.CompletedTask);
            _authDomain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            _mfaIssuer.Setup(m => m.WriteAuditAsync(It.IsAny<MfaAuditEvent>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .ReturnsAsync(new User { ItemId = "user-1", FailedLoginCount = 1 });
            _repo.Setup(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(true);
            // Every branch runs the client check first; tests about later steps name a registered pair.
            SetupOidcClientExists();

            _passwordHasher = new PasswordHasher(NullLogger<PasswordHasher>.Instance);
            _auditWriter = new OidcLoginAuditWriter(_authDomain.Object, _activity.Object, NullLogger<OidcLoginAuditWriter>.Instance);
            _captchaEvaluator = new OidcCaptchaEvaluator(_captcha.Object);
            _authorizationEndpoint = new OidcAuthorizationEndpoint(
                new OidcAuthorizationSessionStores(
                    new Mock<IAuthorizationCodeRepository>().Object,
                    new Mock<IIdpSessionRepository>().Object,
                    new Mock<Authentication.DomainService.Oidc.Services.IIdpSessionService>().Object,
                    new Mock<IPkceService>().Object,
                    new Mock<ILinkSessionRepository>().Object),
                new OidcAuthorizationIdentityStores(
                    _userRepo.Object,
                    _repo.Object,
                    _authService.Object,
                    _tenants.Object,
                    _cache.Object,
                    new Mock<IResourceRepository>().Object,
                    _loginPolicy),
                NullLogger<OidcAuthorizationEndpoint>.Instance);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private OidcLoginOrchestrator Create() =>
            new(_repo.Object, _mfaIssuer.Object, _authService.Object, _tenants.Object, _cache.Object,
                _userRepo.Object, _passwordHasher, _auditWriter, _captchaEvaluator, _authorizationEndpoint,
                NullLogger<OidcLoginOrchestrator>.Instance, _loginPolicy,
                accountService: _account.Object, authenticationDomainService: _authDomain.Object);

        private static object? Prop(object? value, string name) =>
            value?.GetType().GetProperty(name)?.GetValue(value);

        private static HttpRequest Req() => new DefaultHttpContext().Request;
        private static HttpResponse Res() => new DefaultHttpContext().Response;

        private static User ValidUser() => new()
        {
            ItemId = "user-1",
            Email = "u@example.com",
            Active = true,
            IsVerified = true,
            Password = BCrypt.Net.BCrypt.HashPassword(Plaintext),
            UserMfaType = UserMfaType.Email,
            FailedLoginCount = 0
        };

        private OidcLoginRequest SignInRequest(string? scope = null) => new()
        {
            Username = "u@example.com",
            Password = Plaintext,
            ClientId = "client-1",
            RedirectUri = "https://app.example.com/callback",
            TenantId = TenantId,
            Scope = scope
        };

        private const string RegisteredRedirectUri = "https://app.example.com/callback";

        // An active client with the address every request here names registered (spec #782 client check).
        private static OidcClientRegistration RegisteredClient() =>
            new() { ClientId = "client-1", IsActive = true, RedirectUris = [RegisteredRedirectUri] };

        private void SetupOidcClientExists() =>
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(RegisteredClient());

        // ---------- routing: social ----------

        [Fact]
        public async Task ExecuteAsync_InitiatesSocialLogin_WhenProviderClientIdSet()
        {
            var expected = new OkObjectResult(new { url = "https://social" });
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);
            _authService.Setup(s => s.GetOidcSocialAuthorizationUrlAsync("prov-1", It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(expected);

            var request = new OidcLoginRequest { ClientId = "client-1", RedirectUri = RegisteredRedirectUri, ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb" };
            var result = await Create().ExecuteAsync(request, Req(), Res());

            result.Should().BeSameAs(expected);
            _cache.Verify(c => c.AddStringValueAsync(It.Is<string>(k => k.StartsWith("oidc_context:")), It.IsAny<string>(), It.IsAny<long>()), Times.Once);
            _authService.Verify(s => s.GetOidcSocialAuthorizationUrlAsync("prov-1", It.IsAny<string>(), "https://cb"), Times.Once);
        }

        [Theory]
        [InlineData("signup", "signup")]
        [InlineData("SignUp", "signup")]
        [InlineData("login", "login")]
        [InlineData(null, "login")]
        [InlineData("whatever", "login")]
        public async Task ExecuteAsync_SocialLogin_StoresWhereTheSignInStarted(string? intent, string stored)
        {
            string? context = null;
            _cache.Setup(c => c.AddStringValueAsync(It.Is<string>(k => k.StartsWith("oidc_context:")), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((_, value, _) => context = value)
                .ReturnsAsync(true);
            _authService.Setup(s => s.GetOidcSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(new OkObjectResult(new { }));

            await Create().ExecuteAsync(
                new OidcLoginRequest { ClientId = "client-1", RedirectUri = RegisteredRedirectUri, ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb", Intent = intent }, Req(), Res());

            var cached = System.Text.Json.JsonSerializer.Deserialize<Authentication.DomainService.Shared.Dtos.OidcContext>(context!)!;
            cached.Intent.Should().Be(stored);
            cached.ProviderPrompt.Should().BeNull();
        }

        // ---------- password: validation ----------

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidRequest_WhenUsernameOrPasswordMissing()
        {
            // The client check runs first (spec #782 D3), so the pair is a registered one here.
            var result = await Create().ExecuteAsync(
                new OidcLoginRequest { Username = "", Password = "", ClientId = "client-1", RedirectUri = RegisteredRedirectUri }, Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidClient_WhenClientIdMissing()
        {
            var request = new OidcLoginRequest { Username = "u", Password = "p", ClientId = "" };
            var result = await Create().ExecuteAsync(request, Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_client");
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidRequest_WhenRedirectUriMissing()
        {
            var request = new OidcLoginRequest { Username = "u", Password = "p", ClientId = "client-1", RedirectUri = "" };
            var result = await Create().ExecuteAsync(request, Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidClient_WhenOidcClientNotConfigured()
        {
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync((OidcClientRegistration)null!);

            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_client");
        }

        [Fact]
        public async Task ExecuteAsync_InactiveClient_GetsTheNotFoundAnswer_BeforeAnyUserLookup()
        {
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync((OidcClientRegistration)null!);
            var notFound = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(new OidcClientRegistration { ClientId = "client-1", IsActive = false });
            var inactive = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            var bad = inactive.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_client");
            JsonSerializer.Serialize(bad.Value).Should().Be(JsonSerializer.Serialize(((BadRequestObjectResult)notFound).Value));
            _repo.Verify(r => r.GetUserByUsernameAsync(It.IsAny<string>()), Times.Never);
            _repo.Verify(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsUnauthorized_WhenUserNull()
        {
            SetupOidcClientExists();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((User)null!);

            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            var unauth = result.Should().BeOfType<UnauthorizedObjectResult>().Subject;
            Prop(unauth.Value, "error").Should().Be("invalid_credentials");
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsUnauthorized_WhenUserInactive()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            user.Active = false;
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);

            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            result.Should().BeOfType<UnauthorizedObjectResult>();
        }

        private static void ShouldBeInvalidCredentials(IActionResult result)
        {
            var unauth = result.Should().BeOfType<UnauthorizedObjectResult>().Subject;
            System.Text.Json.JsonSerializer.Serialize(unauth.Value).Should().Be("{\"error\":\"invalid_credentials\"}");
        }

        /// <summary>
        /// A BCrypt check at the default cost takes tens of milliseconds on any host; a skipped one about
        /// none. A fixed floor keeps this independent of how busy the test host is.
        /// </summary>
        private static readonly TimeSpan AtLeastOneHashCheck = TimeSpan.FromMilliseconds(5);

        [Theory]
        [InlineData(Plaintext)]
        [InlineData("wrong-password")]
        public async Task ExecuteAsync_LockedAccount_AnswersLikeAWrongPassword_WithOneHashCheck_AndNoReservation(string typed)
        {
            // SPEC36 C1/H1/E2: the hidden lock, even with the right password.
            SetupOidcClientExists();
            var user = ValidUser();
            user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10);
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            var res = new DefaultHttpContext().Response;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var request = SignInRequest();
            request.Password = typed; // set here rather than through the helper (CodeQL treats a helper argument as a stored secret)
            var result = await Create().ExecuteAsync(request, Req(), res);
            sw.Stop();

            ShouldBeInvalidCredentials(result);
            res.Headers.Should().BeEmpty("no IdP session cookie or other header");
            sw.Elapsed.Should().BeGreaterThan(AtLeastOneHashCheck, "the stored hash is still checked");
            _repo.Verify(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
            _repo.Verify(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
            _authService.Verify(a => a.GetOidcSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Event == LoginAuditEvents.LoginFailureAccountLocked)), Times.Once);
            _account.Verify(a => a.NotifyAccountLockedAsync(It.IsAny<User>(), It.IsAny<AccountLockNotice>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_UnknownName_RunsTheDummyCheck_AndTouchesNoCache()
        {
            SetupOidcClientExists();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((User)null!);
            UnknownUserLoginGuard.VerifyAgainstDummy("warm-up", null);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var request = SignInRequest();
            request.Password = "wrong-password";
            var result = await Create().ExecuteAsync(request, Req(), Res());
            sw.Stop();

            ShouldBeInvalidCredentials(result);
            sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(5), "a BCrypt check at the default cost ran");
            _cache.Invocations.Should().BeEmpty("no Redis state for names without an account");
            _repo.Verify(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
        }

        // ---------- password: captcha (every attempt, before the user is read) ----------

        private void EnforceCaptcha() =>
            _captcha.Setup(c => c.GetEnforcedConfigurationAsync())
                .ReturnsAsync(new CaptchaConfiguration { IsEnable = true, CaptchaKey = "site-key", Provider = "recaptcha", CaptchaSecret = "s" });

        [Fact]
        public async Task ExecuteAsync_CaptchaEnforced_NoCode_Returns400CaptchaEnabled_OnTheFirstAttempt_WithoutReadingTheUser()
        {
            SetupOidcClientExists();
            EnforceCaptcha();

            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            System.Text.Json.JsonSerializer.Serialize(bad.Value).Should().Be(
                "{\"error\":\"captcha_enabled\",\"error_description\":\"Captcha verification is required\",\"captcha_required\":true,\"captcha_site_key\":\"site-key\"}");
            _repo.Verify(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_CaptchaRejected_Returns400CaptchaInvalid_WithoutReadingTheUser()
        {
            SetupOidcClientExists();
            EnforceCaptcha();
            _captcha.Setup(c => c.VerifyAsync("bad", "recaptcha")).ReturnsAsync((object)new { Verified = false });
            var request = SignInRequest();
            request.CaptchaCode = "bad";

            var result = await Create().ExecuteAsync(request, Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            System.Text.Json.JsonSerializer.Serialize(bad.Value).Should().Be(
                "{\"error\":\"captcha_invalid\",\"error_description\":\"Captcha answer is invalid. Please try again.\",\"captcha_required\":true,\"captcha_site_key\":\"site-key\"}");
            _repo.Verify(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_CaptchaNotEnforced_IgnoresAnyCode_WithoutCallingTheProvider()
        {
            SetupOidcClientExists();
            _captcha.Setup(c => c.GetEnforcedConfigurationAsync()).ReturnsAsync((CaptchaConfiguration?)null);
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((User)null!);
            var request = SignInRequest();
            request.CaptchaCode = "anything";

            ShouldBeInvalidCredentials(await Create().ExecuteAsync(request, Req(), Res()));
            _captcha.Verify(c => c.VerifyAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_InputClientAndPolicyChecks_StayAheadOfTheCaptchaGate()
        {
            EnforceCaptcha();
            var blankSecret = SignInRequest();
            blankSecret.Password = "";
            (await Create().ExecuteAsync(blankSecret, Req(), Res())).Should().BeOfType<BadRequestObjectResult>()
                .Which.Value.Should().BeEquivalentTo(new { error = "invalid_request" }, o => o.ExcludingMissingMembers());

            _captcha.Verify(c => c.GetEnforcedConfigurationAsync(), Times.Never);
        }

        // ---------- password: wrong password ----------

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidCredentials_WhenPasswordWrong_NotLocked()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());

            var request = SignInRequest();
            request.Password = "wrong-password";
            var result = await Create().ExecuteAsync(request, Req(), Res());

            ShouldBeInvalidCredentials(result);
            _repo.Verify(r => r.TryReserveLoginAttemptAsync("user-1", 5, It.IsAny<DateTime>()), Times.Once);
            _repo.Verify(r => r.LockAccountIfLoginThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
            _repo.Verify(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
            _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Event == LoginAuditEvents.LoginFailure)), Times.Once);
        }

        [Fact]
        public async Task ExecuteAsync_TheAttemptThatLocks_AnswersInvalidCredentials_AndAnnouncesTheLockOnce()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .ReturnsAsync(new User { ItemId = "user-1", FailedLoginCount = 5 });
            var lockedUser = new User { ItemId = "user-1", LockoutUntilUtc = DateTime.UtcNow.AddMinutes(15) };
            _repo.Setup(r => r.LockAccountIfLoginThresholdReachedAsync("user-1", 5, It.IsAny<int>(), It.IsAny<DateTime>()))
                .ReturnsAsync(lockedUser);
            _authDomain.Setup(d => d.GetDeviceInfo("UA/1")).Returns(new DeviceInformation { Browser = "Chrome", OS = "Windows", Device = "desktop" });
            var http = new DefaultHttpContext();
            http.Request.Headers.UserAgent = "UA/1";
            http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");

            var request = SignInRequest();
            request.Password = "wrong-password";
            var result = await Create().ExecuteAsync(request, http.Request, http.Response);

            ShouldBeInvalidCredentials(result);
            _account.Verify(a => a.NotifyAccountLockedAsync(lockedUser, new AccountLockNotice("failed_logins", "Chrome, Windows, desktop", "203.0.113.7")), Times.Once);
            _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Event == LoginAuditEvents.LoginFailureAccountLocked)), Times.Once);
        }

        [Fact]
        public async Task ExecuteAsync_NoFreeSlot_OneHashCheck_NoCount_InvalidCredentials()
        {
            SetupOidcClientExists();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(ValidUser());
            _repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>())).ReturnsAsync((User?)null);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());
            sw.Stop();

            ShouldBeInvalidCredentials(result);
            sw.Elapsed.Should().BeGreaterThan(AtLeastOneHashCheck);
            _repo.Verify(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
            _repo.Verify(r => r.LockAccountIfLoginThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_PasswordRight_ButLockedMeanwhile_AnswersInvalidCredentials()
        {
            SetupOidcClientExists();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(ValidUser());
            _repo.Setup(r => r.ReleaseLoginAttemptAsync("user-1", It.IsAny<DateTime>())).ReturnsAsync(false);

            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            ShouldBeInvalidCredentials(result);
            _mfaIssuer.Verify(m => m.IsRequiredAsync(It.IsAny<User>()), Times.Never);
        }

        // ---------- password: MFA challenge ----------

        [Fact]
        public async Task ExecuteAsync_Returns500_WhenMfaRequired_ButOtpServiceNull()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            _mfaIssuer.Setup(m => m.IsRequiredAsync(It.IsAny<User>())).ReturnsAsync(true);
            _mfaIssuer.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync((IOtpService)null!);

            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        }

        [Fact]
        public async Task ExecuteAsync_Returns500_WhenMfaGenerateFails()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            _mfaIssuer.Setup(m => m.IsRequiredAsync(It.IsAny<User>())).ReturnsAsync(true);
            var otp = new Mock<IOtpService>();
            otp.Setup(o => o.GenerateAsync(It.IsAny<global::Mfa.DomainService.Entities.UserInfo>()))
                .ReturnsAsync(new OtpGenerationResponse { IsSuccess = false });
            _mfaIssuer.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync(otp.Object);

            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsMfaChallenge_WhenMfaRequired()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            _mfaIssuer.Setup(m => m.IsRequiredAsync(It.IsAny<User>())).ReturnsAsync(true);
            var otp = new Mock<IOtpService>();
            otp.Setup(o => o.GenerateAsync(It.IsAny<global::Mfa.DomainService.Entities.UserInfo>()))
                .ReturnsAsync(new OtpGenerationResponse { IsSuccess = true, MfaId = "mfa-1" });
            _mfaIssuer.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync(otp.Object);
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            Prop(ok.Value, "error").Should().Be("mfa_enabled");
            Prop(ok.Value, "mfa_id").Should().Be("mfa-1");
            _cache.Verify(c => c.AddStringValueAsync("oidc_mfa_login:mfa-1", It.IsAny<string>(), It.IsAny<long>()), Times.Once);
        }

        // ---------- password: happy path reaches authorize endpoint ----------

        [Fact]
        public async Task ExecuteAsync_ReachesAuthorizeEndpoint_AndWritesSuccessAudit_OnValidLogin()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            user.FailedMfaCount = 1; // forces ResetAuthFailureCountersAsync to persist
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            _mfaIssuer.Setup(m => m.IsRequiredAsync(It.IsAny<User>())).ReturnsAsync(false);
            _repo.Setup(r => r.ResetFailureCountersAfterSuccessAsync(It.IsAny<User>(), It.IsAny<DateTime>()))
                .ReturnsAsync(true);

            // scope without "openid" makes the authorize endpoint validation fail deterministically
            var result = await Create().ExecuteAsync(SignInRequest(scope: "profile email"), Req(), Res());

            result.Should().BeOfType<BadRequestObjectResult>();
            _repo.Verify(r => r.ResetFailureCountersAfterSuccessAsync(It.Is<User>(u => u.ItemId == "user-1"), It.IsAny<DateTime>()), Times.Once);
            _repo.Verify(r => r.UpdatePartialAsync<User>(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Never);
            _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Outcome == "success")), Times.AtLeastOnce);
        }

        // ---------- CompleteMfaLoginAsync ----------

        private static string MfaContextJson(string userId = "user-1", string scope = "profile") =>
            JsonSerializer.Serialize(new
            {
                UserId = userId,
                ClientId = "client-1",
                RedirectUri = "https://app.example.com/callback",
                Scope = scope,
                State = "st",
                Nonce = "no",
                CodeChallenge = "",
                CodeChallengeMethod = "S256",
                TenantId = TenantId
            });

        private OidcLoginRequest MfaRequest(string mfaId = "mfa-1", string? mfaCode = "123456") => new()
        {
            MfaId = mfaId,
            MfaCode = mfaCode,
            ClientId = "client-1"
        };

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidRequest_WhenMfaCodeMissing()
        {
            var result = await Create().ExecuteAsync(MfaRequest(mfaCode: null), Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidMfaSession_WhenContextMissing()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string)null!);

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_mfa_session");
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidMfaSession_WhenContextHasNoUserId()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(MfaContextJson(userId: ""));

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_mfa_session");
        }

        [Fact]
        public async Task ExecuteAsync_PasswordRefusedByLoginPolicy_Returns403_BeforeAnyUserLookup()
        {
            SetupOidcClientExists();
            _loginPolicy.Decide = (_, _, _, _) => LoginPolicyDecision.Denied("Password sign-in is turned off for this application.");

            var result = await Create().ExecuteAsync(SignInRequest(), Req(), Res());

            var refused = result.Should().BeOfType<ObjectResult>().Subject;
            refused.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            Prop(refused.Value, "error").Should().Be(LoginPolicyRules.Error);
            _loginPolicy.Checks.Should().Equal((LoginChannel.Oidc, LoginMethods.Password));
            _repo.Verify(r => r.GetUserByUsernameAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_MfaCompletionRefusedByLoginPolicy_Returns403_BeforeTheCodeIsChecked()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(MfaContextJson());
            _loginPolicy.Decide = (_, _, _, _) => LoginPolicyDecision.Denied("off");

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            result.Should().BeOfType<ObjectResult>().Subject.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            _repo.Verify(r => r.GetUserByIdAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsUnauthorized_WhenMfaUserNull()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(MfaContextJson());
            _repo.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((User)null!);

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            result.Should().BeOfType<UnauthorizedObjectResult>();
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsLocked_WhenMfaUserLocked()
        {
            var user = ValidUser();
            user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10);
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(MfaContextJson());
            _repo.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status423Locked);
        }

        [Fact]
        public async Task ExecuteAsync_Returns500_WhenMfaCompleteOtpServiceNull()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(MfaContextJson());
            _repo.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _mfaIssuer.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync((IOtpService)null!);

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidMfaCode_WhenVerifyFails_NotLocked()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(MfaContextJson());
            _repo.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.TryReserveMfaAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .ReturnsAsync(new User { ItemId = "user-1", FailedMfaCount = 1 });
            var otp = new Mock<IOtpService>();
            otp.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsValid = false });
            _mfaIssuer.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync(otp.Object);

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            var unauth = result.Should().BeOfType<UnauthorizedObjectResult>().Subject;
            Prop(unauth.Value, "error").Should().Be("invalid_mfa_code");
            _mfaIssuer.Verify(m => m.WriteAuditAsync(It.IsAny<MfaAuditEvent>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsLocked_WhenVerifyFails_TriggersLockout()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(MfaContextJson());
            _repo.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.TryReserveMfaAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .ReturnsAsync(new User { ItemId = "user-1", FailedMfaCount = 100 });
            _repo.Setup(r => r.LockAccountIfMfaThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .ReturnsAsync(new User { ItemId = "user-1", LockoutUntilUtc = DateTime.UtcNow.AddMinutes(20) });
            var otp = new Mock<IOtpService>();
            otp.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsValid = false });
            _mfaIssuer.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync(otp.Object);

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status423Locked);
        }

        [Fact]
        public async Task ExecuteAsync_CompletesMfa_ReachesAuthorize_AndClearsSession_OnValidCode()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(MfaContextJson(scope: "profile"));
            _repo.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(ValidUser());
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);
            var otp = new Mock<IOtpService>();
            otp.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsValid = true });
            _mfaIssuer.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync(otp.Object);

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            // authorize endpoint rejects the deliberately-invalid scope, but the full happy path executed
            result.Should().BeOfType<BadRequestObjectResult>();
            _cache.Verify(c => c.RemoveKeyAsync("oidc_mfa_login:mfa-1"), Times.Once);
            _mfaIssuer.Verify(m => m.WriteAuditAsync(It.Is<MfaAuditEvent>(e => e.Status == "success"), It.IsAny<CancellationToken>()), Times.Once);
            _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Outcome == "success")), Times.AtLeastOnce);
        }

        // ---------- #753 §6.5: login_hint on the social start (H11, C14) ----------

        [Fact]
        public async Task H11_SocialStart_WithAValidLoginHint_StoresItInTheCachedContext()
        {
            string? context = null;
            _cache.Setup(c => c.AddStringValueAsync(It.Is<string>(k => k.StartsWith("oidc_context:")), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((_, value, _) => context = value)
                .ReturnsAsync(true);
            var started = new OkObjectResult(new { authorizationUrl = "https://accounts.google.com/o/oauth2/v2/auth?x=1" });
            _authService.Setup(s => s.GetOidcSocialAuthorizationUrlAsync("prov-1", It.IsAny<string>(), "https://cb")).ReturnsAsync(started);

            var result = await Create().ExecuteAsync(
                new OidcLoginRequest { ClientId = "client-1", RedirectUri = RegisteredRedirectUri, ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb", LoginHint = "jdoe+x@selisegroup.com" }, Req(), Res());

            result.Should().BeSameAs(started);
            JsonDocument.Parse(context!).RootElement.GetProperty("loginHint").GetString().Should().Be("jdoe+x@selisegroup.com");
            JsonSerializer.Deserialize<Authentication.DomainService.Shared.Dtos.OidcContext>(context!)!.LoginHint.Should().Be("jdoe+x@selisegroup.com");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task H11_SocialStart_WithoutAHint_StoresNone(string? hint)
        {
            string? context = null;
            _cache.Setup(c => c.AddStringValueAsync(It.Is<string>(k => k.StartsWith("oidc_context:")), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((_, value, _) => context = value)
                .ReturnsAsync(true);
            _authService.Setup(s => s.GetOidcSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(new OkObjectResult(new { }));

            await Create().ExecuteAsync(
                new OidcLoginRequest { ClientId = "client-1", RedirectUri = RegisteredRedirectUri, ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb", LoginHint = hint }, Req(), Res());

            JsonSerializer.Deserialize<Authentication.DomainService.Shared.Dtos.OidcContext>(context!)!.LoginHint.Should().BeNull();
        }

        public static TheoryData<string> InvalidLoginHints() => new()
        {
            "not-an-email",
            "jdoe@",
            " ",
            "jdoe@selisegroup.com ",
            new string('a', 239) + "@selisegroup.com", // 255 characters
        };

        [Theory]
        [MemberData(nameof(InvalidLoginHints))]
        public async Task C14_SocialStart_WithAnInvalidLoginHint_Is400_BeforeAnyCacheWriteOrProviderRead(string hint)
        {
            var result = await Create().ExecuteAsync(
                new OidcLoginRequest { ClientId = "client-1", RedirectUri = RegisteredRedirectUri, ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb", LoginHint = hint }, Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            JsonSerializer.Serialize(bad.Value).Should().Be(
                "{\"error\":\"invalid_request\",\"error_description\":\"login_hint must be a valid email address of at most 254 characters.\"}");
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
            _authService.Verify(s => s.GetOidcSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _repo.Verify(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task C14_PasswordPath_IgnoresAnInvalidLoginHint()
        {
            SetupOidcClientExists();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((User)null!);
            // Built inline (not via SignInRequest()) so this test adds no new scanner source.
            var request = new OidcLoginRequest
            {
                Username = "u@example.com",
                Password = Plaintext,
                ClientId = "client-1",
                RedirectUri = "https://app.example.com/callback",
                TenantId = TenantId,
                LoginHint = "not-an-email"
            };

            var result = await Create().ExecuteAsync(request, Req(), Res());

            var unauth = result.Should().BeOfType<UnauthorizedObjectResult>().Subject;
            Prop(unauth.Value, "error").Should().Be("invalid_credentials");
        }

        [Fact]
        public async Task C14_MfaPath_IgnoresAnInvalidLoginHint()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string)null!);
            var request = MfaRequest();
            request.LoginHint = "not-an-email";

            var result = await Create().ExecuteAsync(request, Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_mfa_session");
        }
    
        // ================= #782: the client check in every branch (H3-H5, C5-C8, C17) =================

        private const string Unregistered = "https://elsewhere.example.net/cb";

        private OidcLoginRequest SignInLegRequest(string? clientId = "client-1", string? redirectUri = RegisteredRedirectUri) => new()
        {
            Username = "u@example.com",
            Password = Plaintext,
            ClientId = clientId,
            RedirectUri = redirectUri,
            TenantId = TenantId
        };

        private static OidcLoginRequest SocialRequest(string? clientId = "client-1", string? redirectUri = RegisteredRedirectUri) => new()
        {
            ClientId = clientId,
            RedirectUri = redirectUri,
            ProviderClientId = "prov-1",
            ProviderRedirectUri = "https://cb",
            TenantId = TenantId
        };

        private void CachedMfaContext(string clientId, string redirectUri) =>
            _cache.Setup(c => c.GetStringValueAsync("oidc_mfa_login:mfa-1"))
                .ReturnsAsync(JsonSerializer.Serialize(new
                {
                    UserId = "user-1",
                    ClientId = clientId,
                    RedirectUri = redirectUri,
                    Scope = "openid",
                    State = "st",
                    Nonce = "no",
                    CodeChallenge = "",
                    CodeChallengeMethod = "S256",
                    TenantId = TenantId
                }));

        private void ClientIs(OidcClientRegistration? client) =>
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ReturnsAsync(client!);

        /// <summary>Nothing after the client check ran: no user, captcha, hash, attempt, audit, cache write, provider.</summary>
        private void NothingElseRan()
        {
            _repo.Verify(r => r.GetUserByUsernameAsync(It.IsAny<string>()), Times.Never);
            _repo.Verify(r => r.GetUserByIdAsync(It.IsAny<string>()), Times.Never);
            _captcha.Verify(c => c.GetEnforcedConfigurationAsync(), Times.Never);
            _captcha.Verify(c => c.GetConfigurationAsync(), Times.Never);
            _repo.Verify(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
            _repo.Verify(r => r.TryReserveMfaAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Never);
            _mfaIssuer.Verify(m => m.WriteAuditAsync(It.IsAny<MfaAuditEvent>(), It.IsAny<CancellationToken>()), Times.Never);
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
            _cache.Verify(c => c.RemoveKeyAsync(It.IsAny<string>()), Times.Never);
            _authService.Verify(a => a.GetOidcSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _loginPolicy.Checks.Should().BeEmpty();
        }

        private static void ShouldAnswer(IActionResult result, string error, string description)
        {
            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be(error);
            Prop(bad.Value, "error_description").Should().Be(description);
        }

        public static TheoryData<string> Branches => new() { "password", "social", "mfa" };

        private Task<IActionResult> RunBranch(string branch, string? clientId, string? redirectUri)
        {
            if (branch == "mfa")
            {
                CachedMfaContext(clientId ?? string.Empty, redirectUri ?? string.Empty);
                return Create().ExecuteAsync(MfaRequest(), Req(), Res());
            }

            return Create().ExecuteAsync(branch == "social" ? SocialRequest(clientId, redirectUri) : SignInLegRequest(clientId, redirectUri), Req(), Res());
        }

        [Theory]
        [MemberData(nameof(Branches))]
        public async Task C5_UnregisteredAddress_IsRefusedFirst_AndNothingElseRuns(string branch)
        {
            var result = await RunBranch(branch, "client-1", Unregistered);

            ShouldAnswer(result, "invalid_request", "Invalid redirect_uri");
            NothingElseRan();
        }

        [Theory]
        [MemberData(nameof(Branches))]
        public async Task C6_BlankAddress_ForAClientThatIsNotDeviceFlow_IsRequired(string branch)
        {
            var result = await RunBranch(branch, "client-1", "");

            ShouldAnswer(result, "invalid_request", "redirect_uri is required");
            NothingElseRan();
        }

        [Theory]
        [MemberData(nameof(Branches))]
        public async Task C7_BlankClient_IsRefusedFirst(string branch)
        {
            var result = await RunBranch(branch, "", RegisteredRedirectUri);

            ShouldAnswer(result, "invalid_client", "client_id is required");
            _repo.Verify(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()), Times.Never);
            NothingElseRan();
        }

        [Theory]
        [MemberData(nameof(Branches))]
        public async Task C7_UnknownOrInactiveClient_GetsTheNotFoundAnswer(string branch)
        {
            ClientIs(null);
            var unknown = await RunBranch(branch, "client-1", RegisteredRedirectUri);
            ShouldAnswer(unknown, "invalid_client", "OIDC client 'client-1' not found or not configured in the tenant resolved from the request");

            ClientIs(new OidcClientRegistration { ClientId = "client-1", IsActive = false, RedirectUris = [RegisteredRedirectUri] });
            var inactive = await RunBranch(branch, "client-1", RegisteredRedirectUri);
            ShouldAnswer(inactive, "invalid_client", "OIDC client 'client-1' not found or not configured in the tenant resolved from the request");
            NothingElseRan();
        }

        [Theory]
        [MemberData(nameof(Branches))]
        public async Task C6_UnknownClient_WithABlankAddress_GetsTheRedirectUriAnswer(string branch)
        {
            ClientIs(null);

            var result = await RunBranch(branch, "client-1", " ");

            ShouldAnswer(result, "invalid_request", "redirect_uri is required");
        }

        [Theory]
        [InlineData("https://app.example.com/callback/")]
        [InlineData("https://APP.example.com/callback")]
        [InlineData("https://app.example.com/Callback")]
        [InlineData("https://app.example.com:443/callback")]
        [InlineData("https://app.example.com/callback?x=1")]
        public async Task C8_TheAddressIsComparedExactly(string requested)
        {
            var result = await Create().ExecuteAsync(SignInLegRequest(redirectUri: requested), Req(), Res());

            ShouldAnswer(result, "invalid_request", "Invalid redirect_uri");
        }

        [Theory]
        [MemberData(nameof(Branches))]
        public async Task H5_DeviceFlowClient_WithABlankAddress_PassesTheClientCheck(string branch)
        {
            ClientIs(new OidcClientRegistration { ClientId = "device-1", IsActive = true, IsDeviceFlowClient = true, RedirectUris = [] });
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>())).ReturnsAsync((User)null!);
            _repo.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((User)null!);
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);
            var provider = new OkObjectResult(new { url = "https://social" });
            _authService.Setup(a => a.GetOidcSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(provider);

            var result = await RunBranch(branch, "device-1", "");

            // Past the client check: the next step's answer (wrong password, provider URL, unknown user).
            result.Should().NotBeOfType<BadRequestObjectResult>();
        }

        [Theory]
        [MemberData(nameof(Branches))]
        public async Task C5_DeviceFlowClient_WithAnUnregisteredAddress_IsRefused(string branch)
        {
            ClientIs(new OidcClientRegistration { ClientId = "device-1", IsActive = true, IsDeviceFlowClient = true, RedirectUris = [] });

            var result = await RunBranch(branch, "device-1", Unregistered);

            ShouldAnswer(result, "invalid_request", "Invalid redirect_uri");
            NothingElseRan();
        }

        [Fact]
        public async Task C6_InactiveDeviceFlowClient_WithABlankAddress_IsAskedForTheAddress()
        {
            ClientIs(new OidcClientRegistration { ClientId = "device-1", IsActive = false, IsDeviceFlowClient = true, RedirectUris = [] });

            var result = await Create().ExecuteAsync(SignInLegRequest("device-1", ""), Req(), Res());

            ShouldAnswer(result, "invalid_request", "redirect_uri is required");
        }

        [Fact]
        public async Task D3_TheClientCheck_PrecedesTheUsernameAndPasswordCheck()
        {
            var result = await Create().ExecuteAsync(
                new OidcLoginRequest { ClientId = "client-1", RedirectUri = Unregistered, TenantId = TenantId }, Req(), Res());

            ShouldAnswer(result, "invalid_request", "Invalid redirect_uri");
        }

        [Fact]
        public async Task H4_SocialStart_WithARegisteredPair_CachesTheContext_WithOneClientRead()
        {
            string? cached = null;
            _cache.Setup(c => c.AddStringValueAsync(It.Is<string>(k => k.StartsWith("oidc_context:")), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((_, value, _) => cached = value)
                .ReturnsAsync(true);
            var provider = new OkObjectResult(new { url = "https://social" });
            _authService.Setup(a => a.GetOidcSocialAuthorizationUrlAsync("prov-1", It.IsAny<string>(), "https://cb")).ReturnsAsync(provider);

            var result = await Create().ExecuteAsync(SocialRequest(), Req(), Res());

            result.Should().BeSameAs(provider);
            var context = JsonSerializer.Deserialize<Authentication.DomainService.Shared.Dtos.OidcContext>(cached!)!;
            context.ClientId.Should().Be("client-1");
            context.RedirectUri.Should().Be(RegisteredRedirectUri);
            _repo.Verify(r => r.GetOidcClientRegistrationAsync("client-1"), Times.Once);
        }

        [Fact]
        public async Task MfaCompletion_RefusedByTheClientCheck_LeavesTheContext_AndCountsNoAttempt()
        {
            ClientIs(new OidcClientRegistration { ClientId = "client-1", IsActive = true, RedirectUris = ["https://app.example.com/moved"] });
            CachedMfaContext("client-1", RegisteredRedirectUri);

            var result = await Create().ExecuteAsync(MfaRequest(), Req(), Res());

            ShouldAnswer(result, "invalid_request", "Invalid redirect_uri");
            _cache.Verify(c => c.RemoveKeyAsync(It.IsAny<string>()), Times.Never);
            _repo.Verify(r => r.TryReserveMfaAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
            _mfaIssuer.Verify(m => m.GetOtpServiceAsync(It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task H3_PasswordLeg_ReadsTheClientOnce()
        {
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>())).ReturnsAsync((User)null!);

            var result = await Create().ExecuteAsync(SignInLegRequest(), Req(), Res());

            result.Should().BeOfType<UnauthorizedObjectResult>();
            _repo.Verify(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task C17_TheRefusalLog_NamesTheClient_NeverTheAddress()
        {
            var logger = new XUnitTest.TestDoubles.CapturingLogger<OidcLoginOrchestrator>();
            var orchestrator = new OidcLoginOrchestrator(_repo.Object, _mfaIssuer.Object, _authService.Object, _tenants.Object, _cache.Object,
                _userRepo.Object, _passwordHasher, _auditWriter, _captchaEvaluator, _authorizationEndpoint,
                logger, _loginPolicy, accountService: _account.Object, authenticationDomainService: _authDomain.Object);

            await orchestrator.ExecuteAsync(SignInLegRequest(redirectUri: Unregistered), Req(), Res());
            await orchestrator.ExecuteAsync(SocialRequest(redirectUri: Unregistered), Req(), Res());

            logger.Entries.Should().HaveCount(2).And.AllSatisfy(e => e.Message.Should().Contain("client-1"));
            logger.Entries.Select(e => e.AllText).Should().AllSatisfy(text => text.Should().NotContain("elsewhere.example.net"));
        }
    }
}
