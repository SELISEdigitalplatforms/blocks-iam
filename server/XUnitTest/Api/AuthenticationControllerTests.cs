using System.Reflection;
using Api.Controllers;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Authentication.RequestModel;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.ResponseModel;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.AccessGrant;
using Authentication.DomainService.SignupLinks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Authorization;
using Moq;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.ApiTests
{
    /// <summary>
    /// Unit tests for <see cref="AuthenticationController"/>. All injected services are mocked; each
    /// test asserts the returned <see cref="IActionResult"/> type/status and verifies the delegated
    /// service call. Only branches contained in the controller actions are exercised.
    /// </summary>
    public class AuthenticationControllerTests : IDisposable
    {
        private const string ActorUserId = "actor-1";

        private readonly Mock<IAuthenticationService> _authService = new();
        private readonly Mock<IAccountService> _accountService = new();
        private readonly Mock<IAuthenticationFlowService> _flowService = new();
        private readonly Mock<IAuthenticationConfigurationService> _configService = new();
        private readonly Mock<IAuthenticationRepository> _authRepo = new();
        private readonly Mock<IAuthenticationDomainService> _domainService = new();
        private readonly Mock<ISignupLinkRedemptionOrchestrator> _signupLinkRedemption = new();
        private readonly Mock<IClientCredentialGrantGuard> _clientCredentialGuard = CreateAllowingGuard();

        private static Mock<IClientCredentialGrantGuard> CreateAllowingGuard()
        {
            var guard = new Mock<IClientCredentialGrantGuard>();
            guard.Setup(g => g.MaySaveAsync(It.IsAny<SaveClientCredentialRequest>())).ReturnsAsync(true);
            guard.Setup(g => g.MayChangeAsync(It.IsAny<string?>())).ReturnsAsync(true);
            return guard;
        }

        public AuthenticationControllerTests()
        {
            BlocksContext.IsTestMode = true;
            SetContext(impersonated: false);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private static void SetContext(bool impersonated)
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: ActorUserId, impersonated: impersonated,
                isAuthenticated: true, requestUri: "https://test/auth", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        }

        private AuthenticationController CreateController()
        {
            var controller = new AuthenticationController(
                _authService.Object,
                _accountService.Object,
                _flowService.Object,
                _configService.Object,
                _domainService.Object,
                _signupLinkRedemption.Object,
                _clientCredentialGuard.Object);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            };
            return controller;
        }

        // ---------- ExecuteSignup ----------

        [Fact]
        public async Task ExecuteSignup_Success_ReturnsOk()
        {
            _accountService.Setup(s => s.SignupAccountAsync(It.IsAny<SignupUserRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = true });

            var result = await CreateController().ExecuteSignup(new SignupUserRequest());

            result.Should().BeOfType<OkObjectResult>();
            _accountService.Verify(s => s.SignupAccountAsync(It.IsAny<SignupUserRequest>()), Times.Once);
        }

        [Fact]
        public async Task ExecuteSignup_Failure_ReturnsBadRequest()
        {
            _accountService.Setup(s => s.SignupAccountAsync(It.IsAny<SignupUserRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = false });

            var result = await CreateController().ExecuteSignup(new SignupUserRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task ExecuteSignup_IgnoresCallerClaimedSsoIdentity()
        {
            SignupUserRequest? passed = null;
            _accountService.Setup(s => s.SignupAccountAsync(It.IsAny<SignupUserRequest>()))
                .Callback<SignupUserRequest>(r => passed = r)
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = true });

            await CreateController().ExecuteSignup(new SignupUserRequest
            {
                Email = "victim@example.com",
                IsSsoSignup = true,
                Provider = "google",
                ExternalUserId = "attacker-sub"
            });

            passed.Should().NotBeNull();
            passed!.IsSsoSignup.Should().BeFalse();
            passed.Provider.Should().BeNull();
            passed.ExternalUserId.Should().BeNull();
        }

        // ---------- RetrieveLoginOptions ----------

        [Fact]
        public async Task RetrieveLoginOptions_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("options");
            _authService.Setup(s => s.GetLoginOptionsAsync()).ReturnsAsync(sentinel);

            var result = await CreateController().RetrieveLoginOptions();

            result.Should().BeSameAs(sentinel);
        }

        [Fact]
        public async Task RetrieveLoginOptions_PassesBothClientIdsThrough()
        {
            var sentinel = new OkObjectResult("options");
            _authService.Setup(s => s.GetLoginOptionsAsync("hosted-1", "app-1")).ReturnsAsync(sentinel);

            var result = await CreateController().RetrieveLoginOptions("hosted-1", "app-1");

            result.Should().BeSameAs(sentinel);
        }

        // ---------- ExecutePasswordLogin ----------

        [Fact]
        public async Task ExecutePasswordLogin_DelegatesFlowThenBuildsResult()
        {
            var flowResult = new AuthenticationFlowResult();
            var built = new OkObjectResult("logged-in");
            _flowService.Setup(f => f.ExecuteEmbeddedLoginAsync(It.IsAny<EmbeddedLoginRequest>(), It.IsAny<HttpRequest>()))
                .ReturnsAsync(flowResult);
            _authService.Setup(s => s.BuildFlowResultAsync(flowResult, It.IsAny<HttpContext>()))
                .ReturnsAsync(built);

            var result = await CreateController().ExecutePasswordLogin(new EmbeddedLoginRequest());

            result.Should().BeSameAs(built);
            _flowService.Verify(f => f.ExecuteEmbeddedLoginAsync(It.IsAny<EmbeddedLoginRequest>(), It.IsAny<HttpRequest>()), Times.Once);
        }

        // ---------- InitiateAccountRecovery ----------

        [Fact]
        public async Task InitiateAccountRecovery_Success_ReturnsOk()
        {
            _accountService.Setup(s => s.RecoverAccountAsync(It.IsAny<RecoveryUserRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = true });

            var result = await CreateController().InitiateAccountRecovery(new RecoveryUserRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task InitiateAccountRecovery_Failure_ReturnsBadRequest()
        {
            _accountService.Setup(s => s.RecoverAccountAsync(It.IsAny<RecoveryUserRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = false });

            var result = await CreateController().InitiateAccountRecovery(new RecoveryUserRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        // ---------- ExecutePasswordReset ----------

        [Fact]
        public async Task ExecutePasswordReset_Success_ReturnsOk()
        {
            _accountService.Setup(s => s.ResetAccountPasswordAsync(It.IsAny<ResetPasswordRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = true });

            var result = await CreateController().ExecutePasswordReset(new ResetPasswordRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task ExecutePasswordReset_Failure_ReturnsBadRequest()
        {
            _accountService.Setup(s => s.ResetAccountPasswordAsync(It.IsAny<ResetPasswordRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = false });

            var result = await CreateController().ExecutePasswordReset(new ResetPasswordRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        // ---------- UpdatePassword ----------

        [Fact]
        public async Task UpdatePassword_Success_ReturnsOk()
        {
            _accountService.Setup(s => s.ChangePasswordAsync(It.IsAny<ChangePasswordRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = true });

            var result = await CreateController().UpdatePassword(new ChangePasswordRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task UpdatePassword_Failure_ReturnsBadRequest()
        {
            _accountService.Setup(s => s.ChangePasswordAsync(It.IsAny<ChangePasswordRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = false });

            var result = await CreateController().UpdatePassword(new ChangePasswordRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task UpdatePassword_Locked_Returns423()
        {
            _accountService.Setup(s => s.ChangePasswordAsync(It.IsAny<ChangePasswordRequest>()))
                .ReturnsAsync(new BaseAccountResponse
                {
                    Errors = new Dictionary<string, string> { { Iam.DomainService.Accounts.AccountService.AccountLockedErrorKey, "locked" } }
                });

            var result = await CreateController().UpdatePassword(new ChangePasswordRequest());

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(423);
        }

        // ---------- Activate ----------

        [Fact]
        public async Task Activate_Success_ReturnsOk()
        {
            _accountService.Setup(s => s.ActivateAccountAsync(It.IsAny<ActivateUserRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = true });

            var result = await CreateController().Activate(new ActivateUserRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task Activate_Failure_ReturnsBadRequest()
        {
            _accountService.Setup(s => s.ActivateAccountAsync(It.IsAny<ActivateUserRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = false });

            var result = await CreateController().Activate(new ActivateUserRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        // ---------- ResendActivation ----------

        [Fact]
        public async Task ResendActivation_Success_ReturnsOk()
        {
            _accountService.Setup(s => s.ResendActivationAsync(It.IsAny<ResendActivationRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = true });

            var result = await CreateController().ResendActivation(new ResendActivationRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task ResendActivationRefusedByAccessGrantIs403()
        {
            _accountService.Setup(s => s.ResendActivationAsync(It.IsAny<ResendActivationRequest>()))
                .ReturnsAsync(new BaseAccountResponse { Errors = AccessGrantErrors.Create() });

            var result = await CreateController().ResendActivation(new ResendActivationRequest { UserId = "boss" });

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        [Fact]
        public async Task ResendActivation_Failure_ReturnsBadRequest()
        {
            _accountService.Setup(s => s.ResendActivationAsync(It.IsAny<ResendActivationRequest>()))
                .ReturnsAsync(new BaseAccountResponse { IsSuccess = false });

            var result = await CreateController().ResendActivation(new ResendActivationRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        // ---------- ValidateActivationCode ----------

        [Fact]
        public async Task ValidateActivationCode_Success_ReturnsOk()
        {
            _accountService.Setup(s => s.ValidateAccountActivationCodeAsync(It.IsAny<ValidateActivationCodeRequest>()))
                .ReturnsAsync(new ActivationCodeValidationResponse { IsSuccess = true });

            var result = await CreateController().ValidateActivationCode(new ValidateActivationCodeRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        /// <summary>
        /// An unusable code is still an answer to the question asked. A non-2xx would strip the
        /// body on the way out, leaving the caller unable to tell a spent code from a fabricated
        /// one or to offer the resend the expired one deserves.
        /// </summary>
        [Fact]
        public async Task ValidateActivationCode_UnusableCode_StillReturnsOkWithTheStatus()
        {
            _accountService.Setup(s => s.ValidateAccountActivationCodeAsync(It.IsAny<ValidateActivationCodeRequest>()))
                .ReturnsAsync(new ActivationCodeValidationResponse
                {
                    IsSuccess = false,
                    Status = ActivationCodeStatus.AlreadyActivated,
                    UserId = "u-99"
                });

            var result = await CreateController().ValidateActivationCode(new ValidateActivationCodeRequest());

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            ok.Value.Should().BeOfType<ActivationCodeValidationResponse>()
                .Which.Status.Should().Be(ActivationCodeStatus.AlreadyActivated);
        }

        // ---------- InitiateSocialAuthentication ----------

        [Fact]
        public async Task InitiateSocialAuthentication_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("url");
            _authService.Setup(s => s.GetSocialAuthorizationUrlAsync("client", "https://cb"))
                .ReturnsAsync(sentinel);

            var result = await CreateController().InitiateSocialAuthentication("client", "https://cb");

            result.Should().BeSameAs(sentinel);
        }

        [Fact]
        public async Task InitiateSocialAuthentication_PassesTheAppClientThrough()
        {
            var sentinel = new OkObjectResult("url");
            _authService.Setup(s => s.GetSocialAuthorizationUrlAsync("client", "https://cb", "app-1"))
                .ReturnsAsync(sentinel);

            var result = await CreateController().InitiateSocialAuthentication("client", "https://cb", "app-1");

            result.Should().BeSameAs(sentinel);
        }

        // ---------- HandleSocialCallback ----------

        [Fact]
        public async Task HandleSocialCallback_DelegatesFlowThenBuildsResult()
        {
            var flowResult = new AuthenticationFlowResult();
            var built = new OkObjectResult("cb");
            _flowService.Setup(f => f.ExecuteSocialLoginAsync(It.IsAny<SocialLoginRequest>(), It.IsAny<HttpRequest>()))
                .ReturnsAsync(flowResult);
            _authService.Setup(s => s.BuildFlowResultAsync(flowResult, It.IsAny<HttpContext>()))
                .ReturnsAsync(built);

            var result = await CreateController().HandleSocialCallback(new SocialLoginRequest());

            result.Should().BeSameAs(built);
        }

        // ---------- RefreshAccessToken ----------

        [Fact]
        public async Task RefreshAccessToken_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("refreshed");
            _flowService.Setup(f => f.ExecuteRefreshAsync(
                    It.IsAny<RefreshRequest>(), It.IsAny<System.Security.Claims.ClaimsPrincipal>(),
                    It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().RefreshAccessToken(new RefreshRequest());

            result.Should().BeSameAs(sentinel);
        }

        // ---------- ExecuteLogout ----------

        [Fact]
        public async Task ExecuteLogout_NoRefreshToken_ReturnsBadRequest()
        {
            _authService.Setup(s => s.ExecuteLogoutAsync(It.IsAny<LogoutRequest>(), It.IsAny<HttpContext>()))
                .ReturnsAsync(new LogoutFlowResult
                {
                    StatusCode = StatusCodes.Status400BadRequest,
                    Error = "invalid_request",
                    ErrorDescription = "Refresh token is required for logout"
                });

            var result = await CreateController().ExecuteLogout(new LogoutRequest { RefreshToken = "" });

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task ExecuteLogout_ServiceFails_ReturnsBadRequest()
        {
            _authService.Setup(s => s.ExecuteLogoutAsync(It.IsAny<LogoutRequest>(), It.IsAny<HttpContext>()))
                .ReturnsAsync(new LogoutFlowResult
                {
                    StatusCode = StatusCodes.Status400BadRequest,
                    LogoutResponse = new LogoutResponse { IsSuccess = false }
                });

            var result = await CreateController().ExecuteLogout(new LogoutRequest { RefreshToken = "rt" });

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task ExecuteLogout_Success_ReturnsOk()
        {
            _authService.Setup(s => s.ExecuteLogoutAsync(It.IsAny<LogoutRequest>(), It.IsAny<HttpContext>()))
                .ReturnsAsync(new LogoutFlowResult
                {
                    StatusCode = StatusCodes.Status200OK,
                    LogoutResponse = new LogoutResponse { IsSuccess = true, IdpSessionIds = new[] { "sess-1" } }
                });

            var result = await CreateController().ExecuteLogout(new LogoutRequest { RefreshToken = "rt" });

            result.Should().BeOfType<OkObjectResult>();
            _signupLinkRedemption.Verify(s => s.EndLinkSessionAsync(It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()), Times.Once);
        }

        [Fact]
        public async Task ExecuteLogout_Fails_DoesNotTouchTheLinkSession()
        {
            _authService.Setup(s => s.ExecuteLogoutAsync(It.IsAny<LogoutRequest>(), It.IsAny<HttpContext>()))
                .ReturnsAsync(new LogoutFlowResult
                {
                    StatusCode = StatusCodes.Status400BadRequest,
                    LogoutResponse = new LogoutResponse { IsSuccess = false }
                });

            await CreateController().ExecuteLogout(new LogoutRequest { RefreshToken = "rt" });

            _signupLinkRedemption.Verify(s => s.EndLinkSessionAsync(It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()), Times.Never);
        }

        // ---------- SwitchOrganizationContext ----------

        [Fact]
        public async Task SwitchOrganizationContext_DelegatesFlowThenBuildsResult()
        {
            var flowResult = new AuthenticationFlowResult();
            var built = new OkObjectResult("switched");
            _flowService.Setup(f => f.ExecuteSwitchOrganizationAsync(
                    It.IsAny<SwitchOrganizationRequest>(), It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<HttpRequest>()))
                .ReturnsAsync(flowResult);
            _authService.Setup(s => s.BuildFlowResultAsync(flowResult, It.IsAny<HttpContext>()))
                .ReturnsAsync(built);

            var result = await CreateController().SwitchOrganizationContext(new SwitchOrganizationRequest());

            result.Should().BeSameAs(built);
        }

        // ---------- InitiateImpersonation ----------

        [Fact]
        public async Task InitiateImpersonation_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("impersonated");
            _flowService.Setup(f => f.ExecuteImpersonateAsync(
                    It.IsAny<ImpersonateRequest>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().InitiateImpersonation(new ImpersonateRequest());

            result.Should().BeSameAs(sentinel);
        }

        // ---------- StopImpersonation ----------

        [Fact]
        public async Task StopImpersonation_NotImpersonating_ReturnsBadRequest()
        {
            // Default context has Impersonated = false.
            var result = await CreateController().StopImpersonation(new StopImpersonationRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
            _flowService.Verify(f => f.ExecuteStopImpersonationAsync(
                It.IsAny<StopImpersonationRequest>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()), Times.Never);
        }

        [Fact]
        public async Task StopImpersonation_Impersonating_DelegatesAndReturnsResult()
        {
            SetContext(impersonated: true);
            var sentinel = new OkObjectResult("stopped");
            _flowService.Setup(f => f.ExecuteStopImpersonationAsync(
                    It.IsAny<StopImpersonationRequest>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().StopImpersonation(new StopImpersonationRequest());

            result.Should().BeSameAs(sentinel);
        }

        // ---------- GetImpersonationStatus ----------

        [Fact]
        public async Task GetImpersonationStatus_ReturnsOk()
        {
            var result = await CreateController().GetImpersonationStatus();

            result.Should().BeOfType<OkObjectResult>();
        }

        // ---------- ExecuteGlobalLogout ----------

        [Fact]
        public async Task ExecuteGlobalLogout_ServiceFails_ReturnsBadRequest()
        {
            _authService.Setup(s => s.LogoutAll(It.IsAny<HttpRequest>()))
                .ReturnsAsync(new LogoutResponse { IsSuccess = false });

            var result = await CreateController().ExecuteGlobalLogout(new LogoutAllRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
            _signupLinkRedemption.Verify(s => s.EndLinkSessionAsync(It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteGlobalLogout_Success_NoBackchannel_ReturnsOk()
        {
            _authService.Setup(s => s.LogoutAll(It.IsAny<HttpRequest>()))
                .ReturnsAsync(new LogoutResponse { IsSuccess = true, IdpSessionIds = new[] { "sess-1" } });
            _authService.Setup(s => s.UpdateIdpSessionForLogoutAsync(It.IsAny<HttpContext>(),
                    It.IsAny<System.Security.Claims.ClaimsPrincipal>(), true, It.IsAny<IEnumerable<string>>()))
                .ReturnsAsync(false);

            var result = await CreateController().ExecuteGlobalLogout(new LogoutAllRequest { UseBackchannel = false });

            result.Should().BeOfType<OkObjectResult>();
            _signupLinkRedemption.Verify(s => s.EndLinkSessionAsync(It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()), Times.Once);
            _authService.Verify(s => s.TriggerBackchannelLogoutAllAsync(It.IsAny<HttpRequest>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteGlobalLogout_NullRequest_UsesDefaultAndReturnsOk()
        {
            _authService.Setup(s => s.LogoutAll(It.IsAny<HttpRequest>()))
                .ReturnsAsync(new LogoutResponse { IsSuccess = true });

            var result = await CreateController().ExecuteGlobalLogout(null);

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task ExecuteGlobalLogout_Backchannel_TriggersBackchannel()
        {
            _authService.Setup(s => s.LogoutAll(It.IsAny<HttpRequest>()))
                .ReturnsAsync(new LogoutResponse { IsSuccess = true });
            _authService.Setup(s => s.TriggerBackchannelLogoutAllAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync(true);

            var result = await CreateController().ExecuteGlobalLogout(new LogoutAllRequest { UseBackchannel = true });

            result.Should().BeOfType<OkObjectResult>();
            _authService.Verify(s => s.TriggerBackchannelLogoutAllAsync(It.IsAny<HttpRequest>()), Times.Once);
        }

        // ---------- RetrieveUserInformation ----------

        [Fact]
        public async Task RetrieveUserInformation_InvalidToken_ReturnsUnauthorized()
        {
            _authService.Setup(s => s.BuildOidcUserInfoAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal>()))
                .ReturnsAsync((false, new Dictionary<string, object>()));

            var result = await CreateController().RetrieveUserInformation();

            result.Should().BeOfType<UnauthorizedObjectResult>();
        }

        [Fact]
        public async Task RetrieveUserInformation_Valid_ReturnsOk()
        {
            _authService.Setup(s => s.BuildOidcUserInfoAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal>()))
                .ReturnsAsync((true, new Dictionary<string, object> { { "sub", "u-1" } }));

            var result = await CreateController().RetrieveUserInformation();

            result.Should().BeOfType<OkObjectResult>();
        }

        // ---------- GetOidcUserInfo (standard OIDC UserInfo) ----------

        [Fact]
        public async Task GetOidcUserInfo_Valid_ReturnsOkWithTheStandardClaims()
        {
            var claims = new Dictionary<string, object> { ["sub"] = "u-1", ["preferred_username"] = "u@x.com" };
            _authService.Setup(s => s.BuildStandardOidcUserInfoAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal>()))
                .ReturnsAsync(claims);

            var result = await CreateController().GetOidcUserInfo();

            result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(claims);
            _authService.Verify(s => s.BuildOidcUserInfoAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal>()), Times.Never);
        }

        [Fact]
        public async Task GetOidcUserInfo_NoUser_ReturnsUnauthorizedWithBearerChallenge()
        {
            _authService.Setup(s => s.BuildStandardOidcUserInfoAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal>()))
                .ReturnsAsync((Dictionary<string, object>?)null);
            var controller = CreateController();

            var result = await controller.GetOidcUserInfo();

            result.Should().BeOfType<UnauthorizedObjectResult>();
            controller.Response.Headers.WWWAuthenticate.ToString().Should().StartWith("Bearer error=\"invalid_token\"");
        }

        [Fact]
        public void UserInfoRoutes_UserinfoServesGetAndPost_AndMeStaysGet()
        {
            // Discovery advertises {api}/auth/userinfo (OidcServices.ResolveEndpoints); OIDC Core 5.3
            // requires GET and POST there. auth/me is the Blocks shape and must keep its own route.
            var userInfo = typeof(AuthenticationController).GetMethod(nameof(AuthenticationController.GetOidcUserInfo))!;
            var me = typeof(AuthenticationController).GetMethod(nameof(AuthenticationController.RetrieveUserInformation))!;

            userInfo.GetCustomAttributes(typeof(HttpGetAttribute), false).Cast<HttpGetAttribute>()
                .Select(a => a.Template).Should().Equal("userinfo");
            userInfo.GetCustomAttributes(typeof(HttpPostAttribute), false).Cast<HttpPostAttribute>()
                .Select(a => a.Template).Should().Equal("userinfo");
            userInfo.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false).Should().NotBeEmpty();
            me.GetCustomAttributes(typeof(HttpGetAttribute), false).Cast<HttpGetAttribute>()
                .Select(a => a.Template).Should().Equal("me");
        }

        // ---------- CreateIdentityProvider ----------

        [Fact]
        public async Task CreateIdentityProvider_NullRequest_ReturnsBadRequest()
        {
            var result = await CreateController().CreateIdentityProvider(null);

            result.Should().BeOfType<BadRequestObjectResult>();
            _authService.Verify(s => s.CreateIdentityProviderAsync(It.IsAny<SaveIdentityProviderRequest>()), Times.Never);
        }

        [Fact]
        public async Task CreateIdentityProvider_Success_ReturnsOk()
        {
            _authService.Setup(s => s.CreateIdentityProviderAsync(It.IsAny<SaveIdentityProviderRequest>()))
                .ReturnsAsync(new BaseResponse { IsSuccess = true });

            var result = await CreateController().CreateIdentityProvider(new SaveIdentityProviderRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task CreateIdentityProvider_Failure_ReturnsBadRequest()
        {
            _authService.Setup(s => s.CreateIdentityProviderAsync(It.IsAny<SaveIdentityProviderRequest>()))
                .ReturnsAsync(new BaseResponse { IsSuccess = false });

            var result = await CreateController().CreateIdentityProvider(new SaveIdentityProviderRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        // ---------- GetAllIdentityProviders ----------

        [Fact]
        public async Task GetAllIdentityProviders_ReturnsOk()
        {
            _authService.Setup(s => s.GetAllIdentityProvidersAsync())
                .ReturnsAsync(new List<IdentityProviderResponse>());

            var result = await CreateController().GetAllIdentityProviders();

            result.Should().BeOfType<OkObjectResult>();
        }

        // ---------- GetIdentityProviderById ----------

        [Fact]
        public async Task GetIdentityProviderById_NotFound_ReturnsNotFound()
        {
            _authService.Setup(s => s.GetIdentityProviderByIdAsync("missing"))
                .ReturnsAsync((IdentityProviderResponse)null);

            var result = await CreateController().GetIdentityProviderById("missing");

            result.Should().BeOfType<NotFoundObjectResult>();
        }

        [Fact]
        public async Task GetIdentityProviderById_Found_ReturnsOk()
        {
            _authService.Setup(s => s.GetIdentityProviderByIdAsync("id-1"))
                .ReturnsAsync(IdentityProviderResponse.From(new Blocks.Genesis.Entities.Iam.IdentityProvider
                {
                    Provider = "google",
                    ProviderType = "social",
                    ClientId = "cid",
                    ClientSecret = "secret",
                    TokenEndpointAuthMethod = "client_secret_post"
                }, null));

            var result = await CreateController().GetIdentityProviderById("id-1");

            result.Should().BeOfType<OkObjectResult>();
        }

        // ---------- UpdateIdentityProvider ----------

        [Fact]
        public async Task UpdateIdentityProvider_NullRequest_ReturnsBadRequest()
        {
            var result = await CreateController().UpdateIdentityProvider("id-1", null);

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task UpdateIdentityProvider_Success_ReturnsOk()
        {
            _authService.Setup(s => s.UpdateIdentityProviderAsync("id-1", It.IsAny<UpdateIdentityProviderRequest>()))
                .ReturnsAsync(new BaseResponse { IsSuccess = true });

            var result = await CreateController().UpdateIdentityProvider("id-1", new UpdateIdentityProviderRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task UpdateIdentityProvider_Failure_ReturnsBadRequest()
        {
            _authService.Setup(s => s.UpdateIdentityProviderAsync("id-1", It.IsAny<UpdateIdentityProviderRequest>()))
                .ReturnsAsync(new BaseResponse { IsSuccess = false });

            var result = await CreateController().UpdateIdentityProvider("id-1", new UpdateIdentityProviderRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        // ---------- DeleteIdentityProvider ----------

        [Fact]
        public async Task DeleteIdentityProvider_Success_ReturnsOk()
        {
            _authService.Setup(s => s.DeleteIdentityProviderAsync("id-1"))
                .ReturnsAsync(new BaseResponse { IsSuccess = true });

            var result = await CreateController().DeleteIdentityProvider("id-1");

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task DeleteIdentityProvider_Failure_ReturnsBadRequest()
        {
            _authService.Setup(s => s.DeleteIdentityProviderAsync("id-1"))
                .ReturnsAsync(new BaseResponse { IsSuccess = false });

            var result = await CreateController().DeleteIdentityProvider("id-1");

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        // ---------- UpdateIdentityProviderStatus ----------

        [Fact]
        public async Task UpdateIdentityProviderStatus_Success_ReturnsOk()
        {
            _authService.Setup(s => s.UpdateIdentityProviderStatusAsync("id-1", true))
                .ReturnsAsync(new BaseResponse { IsSuccess = true });

            var result = await CreateController().UpdateIdentityProviderStatus("id-1", new UpdateStatusRequest { IsActive = true });

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task UpdateIdentityProviderStatus_Failure_ReturnsBadRequest()
        {
            _authService.Setup(s => s.UpdateIdentityProviderStatusAsync("id-1", false))
                .ReturnsAsync(new BaseResponse { IsSuccess = false });

            var result = await CreateController().UpdateIdentityProviderStatus("id-1", new UpdateStatusRequest { IsActive = false });

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        // ---------- Get / Update config ----------

        [Fact]
        public async Task Get_Config_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("config");
            _configService.Setup(c => c.GetAuthenticationConfigAsync()).ReturnsAsync(sentinel);

            var result = await CreateController().GetAuthenticationConfiguration();

            result.Should().BeSameAs(sentinel);
        }

        [Fact]
        public async Task Update_Config_DelegatesAndReturnsResponse()
        {
            var response = new BaseResponse { IsSuccess = true };
            _configService.Setup(c => c.UpdateAuthenticationConfigAsync(It.IsAny<UpdateAuthenticationConfigurationRequest>()))
                .ReturnsAsync(response);

            var result = await CreateController().UpdateAuthenticationConfiguration(new UpdateAuthenticationConfigurationRequest());

            result.Value.Should().BeSameAs(response);
        }

        [Theory]
        [InlineData("RefreshTokenValidForNumberMinutes", true)]
        [InlineData("AccessTokenValidForNumberMinutes", true)]
        [InlineData("AbsoluteRefreshTokenValidForNumberMinutes", true)]
        [InlineData("RememberMeRefreshTokenValidForNumberMinutes", true)]
        [InlineData("DefaultLanguage", false)]
        public async Task Update_Config_LifetimesOutOfOrder_Is400_OtherFailuresStayInTheBody(string field, bool isBadRequest)
        {
            var response = new BaseResponse { IsSuccess = false, Errors = new Dictionary<string, string> { [field] = "refused" } };
            _configService.Setup(c => c.UpdateAuthenticationConfigAsync(It.IsAny<UpdateAuthenticationConfigurationRequest>()))
                .ReturnsAsync(response);

            var result = await CreateController().UpdateAuthenticationConfiguration(new UpdateAuthenticationConfigurationRequest());

            if (isBadRequest)
            {
                result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().BeSameAs(response);
            }
            else
            {
                result.Value.Should().BeSameAs(response);
            }
        }

        // ---------- User codes (removed) ----------

        [Fact]
        public void UserCodeRoutes_AreGone()
        {
            // H1: GET/POST auth/user-codes answered 404 once nothing maps the route.
            var templates = typeof(AuthenticationController)
                .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute), true)
                    .Cast<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>())
                .Select(a => a.Template)
                .ToList();

            templates.Should().NotBeEmpty();
            templates.Should().NotContain(t => t != null && t.Contains("user-codes", StringComparison.OrdinalIgnoreCase));
            typeof(AuthenticationController).GetMethod("GenerateUserCode").Should().BeNull();
            typeof(AuthenticationController).GetMethod("GetUserCodes").Should().BeNull();
        }

        // ---------- Client credentials ----------

        [Fact]
        public async Task SaveClientCredential_DelegatesAndReturnsResponse()
        {
            var response = new SaveClientCredentialResponse { IsSuccess = true };
            _domainService.Setup(d => d.SaveClientCredentialAsync(It.IsAny<SaveClientCredentialRequest>()))
                .ReturnsAsync(response);

            var result = await CreateController().SaveClientCredential(new SaveClientCredentialRequest());

            result.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task SaveClientCredential_RefusedOrganizationChange_Is400()
        {
            var response = new SaveClientCredentialResponse { IsSuccess = false, Errors = new Dictionary<string, string> { ["immutable_field"] = "fixed" } };
            _domainService.Setup(d => d.SaveClientCredentialAsync(It.IsAny<SaveClientCredentialRequest>())).ReturnsAsync(response);

            var result = await CreateController().SaveClientCredential(new SaveClientCredentialRequest { ItemId = "cc-1" });

            result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().BeSameAs(response);
        }

        [Theory]
        [InlineData("Roles", "Unknown role: ghost")]
        [InlineData("Permissions", "Unknown permission: ghost")]
        public async Task SaveClientCredential_UnknownRoleOrPermission_Is400(string field, string message)
        {
            var response = new SaveClientCredentialResponse { IsSuccess = false, Errors = new Dictionary<string, string> { [field] = message } };
            _domainService.Setup(d => d.SaveClientCredentialAsync(It.IsAny<SaveClientCredentialRequest>())).ReturnsAsync(response);

            var result = await CreateController().SaveClientCredential(new SaveClientCredentialRequest());

            result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task SaveClientCredential_OtherFailures_KeepAnsweringInTheBody()
        {
            var response = new SaveClientCredentialResponse { IsSuccess = false, Errors = new Dictionary<string, string> { ["not_found"] = "missing" } };
            _domainService.Setup(d => d.SaveClientCredentialAsync(It.IsAny<SaveClientCredentialRequest>())).ReturnsAsync(response);

            var result = await CreateController().SaveClientCredential(new SaveClientCredentialRequest { ItemId = "cc-1" });

            result.Result.Should().BeNull();
            result.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task RotateClientCredentialSecret_DelegatesWithItemId()
        {
            var response = new RotateClientCredentialSecretResponse { IsSuccess = true, ClientSecret = "blxk_new" };
            _domainService.Setup(d => d.RotateClientCredentialSecretAsync("cc-1")).ReturnsAsync(response);

            var result = await CreateController().RotateClientCredentialSecret("cc-1");

            result.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task DeleteClientCredential_DelegatesWithItemId()
        {
            var response = new BaseResponse { IsSuccess = true };
            _domainService.Setup(d => d.DeleteClientCredentialAsync(It.Is<DeleteClientCredentialRequest>(r => r.ItemId == "cc-1")))
                .ReturnsAsync(response);

            var result = await CreateController().DeleteClientCredential("cc-1");

            result.Value.Should().BeSameAs(response);
            _domainService.Verify(d => d.DeleteClientCredentialAsync(It.Is<DeleteClientCredentialRequest>(r => r.ItemId == "cc-1")), Times.Once);
        }

        [Fact]
        public async Task SaveClientCredentialRefusedByAccessGrantIs403AndNeverReachesTheDomainService()
        {
            _clientCredentialGuard.Setup(g => g.MaySaveAsync(It.IsAny<SaveClientCredentialRequest>())).ReturnsAsync(false);

            var result = await CreateController().SaveClientCredential(new SaveClientCredentialRequest { Name = "svc", Roles = ["admin"] });

            var forbidden = result.Result.Should().BeOfType<ObjectResult>().Subject;
            forbidden.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            forbidden.Value.Should().BeOfType<SaveClientCredentialResponse>()
                .Which.Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);
            _domainService.Verify(d => d.SaveClientCredentialAsync(It.IsAny<SaveClientCredentialRequest>()), Times.Never);
        }

        [Fact]
        public async Task RotateAndDeleteClientCredentialRefusedByAccessGrantAre403()
        {
            _clientCredentialGuard.Setup(g => g.MayChangeAsync("cc-1")).ReturnsAsync(false);
            var controller = CreateController();

            var rotate = await controller.RotateClientCredentialSecret("cc-1");
            var delete = await controller.DeleteClientCredential("cc-1");

            rotate.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            delete.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            _domainService.Verify(d => d.RotateClientCredentialSecretAsync(It.IsAny<string>()), Times.Never);
            _domainService.Verify(d => d.DeleteClientCredentialAsync(It.IsAny<DeleteClientCredentialRequest>()), Times.Never);
        }

        [Fact]
        public async Task GetClientCredentials_DelegatesToDomainService()
        {
            // Through the domain service, not the repository: that is where the caller's
            // organization scope is applied, and the listed documents carry ClientSecret.
            var list = new List<ClientCredential>();
            _domainService.Setup(d => d.GetClientCredentialsAsync(It.IsAny<GetAllClientCredentialsRequest>())).ReturnsAsync(list);

            var result = await CreateController().GetClientCredentials();

            result.Should().BeSameAs(list);
            _authRepo.Verify(r => r.GetClientCredentialsAsync(It.IsAny<string?>()), Times.Never);
        }

        // ---------- #753 email-domain routing: route and binding shape (C15, C21, D10) ----------

        private static MethodInfo Action(string name) =>
            typeof(AuthenticationController).GetMethod(name, BindingFlags.Public | BindingFlags.Instance)!;

        [Fact]
        public void RetrieveLoginOptionsByEmail_IsAnAnonymousPost_BoundOnlyFromTheBody_C21()
        {
            var method = Action(nameof(AuthenticationController.RetrieveLoginOptionsByEmail));

            method.GetCustomAttribute<HttpPostAttribute>()!.Template.Should().Be("login-options/by-email");
            method.GetCustomAttribute<AllowAnonymousAttribute>().Should().NotBeNull();
            method.GetCustomAttributes<HttpGetAttribute>().Should().BeEmpty();

            var parameters = method.GetParameters();
            parameters.Should().ContainSingle();
            parameters[0].ParameterType.Should().Be(typeof(LoginOptionsByEmailRequest));
            var fromBody = parameters[0].GetCustomAttribute<FromBodyAttribute>();
            fromBody.Should().NotBeNull("the body is the only input; the query string is never read (C21)");
            fromBody!.EmptyBodyBehavior.Should().Be(EmptyBodyBehavior.Allow, "an empty body reaches the service, which answers invalid_request");
            parameters.Should().NotContain(p => p.GetCustomAttribute<FromQueryAttribute>() != null);
        }

        [Fact]
        public void InitiateSocialAuthenticationWithHint_IsAnAnonymousPost_BoundOnlyFromTheBody_C21()
        {
            var method = Action(nameof(AuthenticationController.InitiateSocialAuthenticationWithHint));

            method.GetCustomAttribute<HttpPostAttribute>()!.Template.Should().Be("social/initiate");
            method.GetCustomAttribute<AllowAnonymousAttribute>().Should().NotBeNull();

            var parameters = method.GetParameters();
            parameters.Should().ContainSingle();
            parameters[0].ParameterType.Should().Be(typeof(InitiateSocialAuthenticationRequest));
            parameters[0].GetCustomAttribute<FromBodyAttribute>().Should().NotBeNull();
            parameters.Should().NotContain(p => p.GetCustomAttribute<FromQueryAttribute>() != null);
        }

        [Fact]
        public void GetInitiateSocialAuthentication_StillBindsExactlyClientIdRedirectUriOidcClientId_NoLoginHint_C15()
        {
            var method = Action(nameof(AuthenticationController.InitiateSocialAuthentication));

            method.GetCustomAttribute<HttpGetAttribute>()!.Template.Should().Be("social/initiate");
            var bound = method.GetParameters()
                .Select(p => p.GetCustomAttribute<FromQueryAttribute>()?.Name ?? p.Name)
                .ToList();
            bound.Should().Equal("clientId", "redirectUri", "oidcClientId");
            bound.Should().NotContain(n => n!.Contains("hint", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void NoAction_DeclaresOrReturns429_D10_C11()
        {
            var declared = typeof(AuthenticationController)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetCustomAttributes<ProducesResponseTypeAttribute>().Select(a => (m.Name, a.StatusCode)))
                .Where(x => x.StatusCode == StatusCodes.Status429TooManyRequests)
                .ToList();
            declared.Should().BeEmpty("no throttling, 429 or Retry-After is added (D10)");

            var source = File.ReadAllText(Path.Combine(ServerDirectory(), "Api", "Controllers", "AuthenticationController.cs"));
            source.Should().NotContain("429").And.NotContain("TooManyRequests").And.NotContain("Retry-After");
        }

        private static string ServerDirectory()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BlocksIAM.sln")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName ?? throw new InvalidOperationException("server directory not found");
        }

        // ---------- #753 delegation ----------

        [Fact]
        public async Task RetrieveLoginOptionsByEmail_PassesTheBodyToTheService()
        {
            var request = new LoginOptionsByEmailRequest { Email = "alice@example.com", ClientId = "iam-page" };
            var sentinel = new OkObjectResult(new { method = "provider" });
            _authService.Setup(s => s.GetLoginOptionsByEmailAsync(request)).ReturnsAsync(sentinel);

            var result = await CreateController().RetrieveLoginOptionsByEmail(request);

            result.Should().BeSameAs(sentinel);
            _authService.Verify(s => s.GetLoginOptionsByEmailAsync(request), Times.Once);
        }

        [Fact]
        public async Task RetrieveLoginOptionsByEmail_NullBody_StillReachesTheService()
        {
            var sentinel = new BadRequestObjectResult(new { error = "invalid_request" });
            _authService.Setup(s => s.GetLoginOptionsByEmailAsync(null)).ReturnsAsync(sentinel);

            var result = await CreateController().RetrieveLoginOptionsByEmail(null);

            result.Should().BeSameAs(sentinel);
        }

        [Fact]
        public async Task InitiateSocialAuthenticationWithHint_PassesTheBodyToTheService()
        {
            var request = new InitiateSocialAuthenticationRequest
            {
                ClientId = "google-client", RedirectUri = "https://example.com/cb",
                LoginHint = "alice@example.com", Prompt = "select_account"
            };
            var sentinel = new OkObjectResult(new { authorizationUrl = "https://idp.example.com/auth" });
            _authService.Setup(s => s.InitiateSocialAuthenticationAsync(request)).ReturnsAsync(sentinel);

            var result = await CreateController().InitiateSocialAuthenticationWithHint(request);

            result.Should().BeSameAs(sentinel);
            _authService.Verify(s => s.InitiateSocialAuthenticationAsync(request), Times.Once);
            _authService.Verify(s => s.GetSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        }

        [Fact]
        public async Task GetAllIdentityProviders_ReturnsTheProvidersWithTheirDomains_H2()
        {
            var providers = new List<IdentityProviderResponse> { IdentityProviderResponse.From(Idp(), ["example.com"]) };
            _authService.Setup(s => s.GetAllIdentityProvidersAsync()).ReturnsAsync(providers);

            var result = await CreateController().GetAllIdentityProviders();

            var data = result.Should().BeOfType<OkObjectResult>().Subject.Value!.GetType().GetProperty("data")!
                .GetValue(((OkObjectResult)result).Value);
            data.Should().BeSameAs(providers);
            ((List<IdentityProviderResponse>)data!)[0].Domains.Should().Equal("example.com");
        }

        [Fact]
        public async Task GetIdentityProviderById_ReturnsTheProviderWithItsDomains_H2()
        {
            var provider = IdentityProviderResponse.From(Idp(), null);
            _authService.Setup(s => s.GetIdentityProviderByIdAsync("idp-1")).ReturnsAsync(provider);

            var result = await CreateController().GetIdentityProviderById("idp-1");

            var value = result.Should().BeOfType<OkObjectResult>().Subject.Value!;
            value.GetType().GetProperty("data")!.GetValue(value).Should().BeSameAs(provider);
            provider.Domains.Should().BeEmpty("no domains record reads as []");
        }

        private static Blocks.Genesis.Entities.Iam.IdentityProvider Idp() => new()
        {
            ItemId = "idp-1", Provider = "google", ProviderType = "social", ClientId = "cid",
            ClientSecret = "secret", TokenEndpointAuthMethod = "client_secret_post"
        };
    }
}
