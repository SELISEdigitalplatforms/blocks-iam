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
        private readonly Mock<IUnknownUserLoginGuard> _guard = XUnitTest.TestSupport.UnknownLoginGuardStub.Create();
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
                NullLogger<OidcLoginOrchestrator>.Instance, _guard.Object, _loginPolicy);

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

        private OidcLoginRequest PasswordRequest(string password = Plaintext, string? scope = null) => new()
        {
            Username = "u@example.com",
            Password = password,
            ClientId = "client-1",
            RedirectUri = "https://app.example.com/callback",
            TenantId = TenantId,
            Scope = scope
        };

        private void SetupOidcClientExists() =>
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(new OidcClientRegistration { ClientId = "client-1" });

        // ---------- routing: social ----------

        [Fact]
        public async Task ExecuteAsync_InitiatesSocialLogin_WhenProviderClientIdSet()
        {
            var expected = new OkObjectResult(new { url = "https://social" });
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);
            _authService.Setup(s => s.GetOidcSocialAuthorizationUrlAsync("prov-1", It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(expected);

            var request = new OidcLoginRequest { ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb" };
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
                new OidcLoginRequest { ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb", Intent = intent }, Req(), Res());

            var cached = System.Text.Json.JsonSerializer.Deserialize<Authentication.DomainService.Shared.Dtos.OidcContext>(context!)!;
            cached.Intent.Should().Be(stored);
            cached.ProviderPrompt.Should().BeNull();
        }

        // ---------- password: validation ----------

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidRequest_WhenUsernameOrPasswordMissing()
        {
            var result = await Create().ExecuteAsync(new OidcLoginRequest { Username = "", Password = "" }, Req(), Res());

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

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_client");
        }

        [Fact]
        public async Task ExecuteAsync_InactiveClient_GetsTheNotFoundAnswer_BeforeAnyUserLookup()
        {
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync((OidcClientRegistration)null!);
            var notFound = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync(new OidcClientRegistration { ClientId = "client-1", IsActive = false });
            var inactive = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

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

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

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

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

            result.Should().BeOfType<UnauthorizedObjectResult>();
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsLocked_WhenUserLockedOut()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10);
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status423Locked);
        }

        // ---------- password: captcha ----------

        [Fact]
        public async Task ExecuteAsync_RequiresCaptcha_AndWritesAudit_WhenCaptchaMissing()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            user.FailedLoginCount = 2; // triggers captcha gate
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            _captcha.Setup(c => c.GetConfigurationAsync())
                .ReturnsAsync(new CaptchaConfiguration { IsEnable = true, CaptchaKey = "site-key" });

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "captcha_required").Should().Be(true);
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.AtLeastOnce);
        }

        // ---------- password: wrong password ----------

        [Fact]
        public async Task ExecuteAsync_ReturnsInvalidCredentials_WhenPasswordWrong_NotLocked()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());

            var result = await Create().ExecuteAsync(PasswordRequest(password: "wrong-password"), Req(), Res());

            var unauth = result.Should().BeOfType<UnauthorizedObjectResult>().Subject;
            Prop(unauth.Value, "error").Should().Be("invalid_credentials");
            _repo.Verify(r => r.TryReserveLoginAttemptAsync("user-1", 5, It.IsAny<DateTime>()), Times.Once);
            _repo.Verify(r => r.LockAccountIfLoginThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
            _repo.Verify(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsLocked_WhenPasswordWrong_TriggersLockout()
        {
            SetupOidcClientExists();
            var user = ValidUser();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(user);
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .ReturnsAsync(new User { ItemId = "user-1", FailedLoginCount = 5 });
            _repo.Setup(r => r.LockAccountIfLoginThresholdReachedAsync("user-1", 5, It.IsAny<int>(), It.IsAny<DateTime>()))
                .ReturnsAsync(new User { ItemId = "user-1", LockoutUntilUtc = DateTime.UtcNow.AddMinutes(15) });

            var result = await Create().ExecuteAsync(PasswordRequest(password: "wrong-password"), Req(), Res());

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status423Locked);
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsLocked_WithoutPasswordCheck_WhenReservationRefused()
        {
            SetupOidcClientExists();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(ValidUser());
            _repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>())).ReturnsAsync((User?)null);

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status423Locked);
            _repo.Verify(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteAsync_ReturnsLocked_WhenPasswordRight_ButLockedMeanwhile()
        {
            SetupOidcClientExists();
            _repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(ValidUser());
            _repo.Setup(r => r.ReleaseLoginAttemptAsync("user-1", It.IsAny<DateTime>())).ReturnsAsync(false);

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status423Locked);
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

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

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
            otp.Setup(o => o.GenerateAsync(It.IsAny<global::Mfa.DomainService.Entities.UserInfo>(), It.IsAny<string>()))
                .ReturnsAsync(new OtpGenerationResponse { IsSuccess = false });
            _mfaIssuer.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync(otp.Object);

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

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
            otp.Setup(o => o.GenerateAsync(It.IsAny<global::Mfa.DomainService.Entities.UserInfo>(), It.IsAny<string>()))
                .ReturnsAsync(new OtpGenerationResponse { IsSuccess = true, MfaId = "mfa-1" });
            _mfaIssuer.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync(otp.Object);
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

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
            var result = await Create().ExecuteAsync(PasswordRequest(scope: "profile email"), Req(), Res());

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

            var result = await Create().ExecuteAsync(PasswordRequest(), Req(), Res());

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
                new OidcLoginRequest { ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb", LoginHint = "jdoe+x@selisegroup.com" }, Req(), Res());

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
                new OidcLoginRequest { ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb", LoginHint = hint }, Req(), Res());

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
                new OidcLoginRequest { ProviderClientId = "prov-1", ProviderRedirectUri = "https://cb", LoginHint = hint }, Req(), Res());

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
            // Built inline (not via PasswordRequest()) so this test adds no new scanner source.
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
    }
}
