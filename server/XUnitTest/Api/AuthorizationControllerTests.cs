using Authentication.DomainService.Authentication;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.Oidc.Services;
using Blocks.Api.Controllers;
using FluentAssertions;
using Idp.DomainService.Oidc.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Moq;

namespace XUnitTest.ApiTests
{
    /// <summary>
    /// Unit tests for <see cref="AuthorizationController"/> (OAuth/OIDC authorization endpoints).
    /// The flow service, callback handler and authentication service are mocked. The concrete
    /// <see cref="DeviceAuthorizationEndpoint"/> is built from mocked dependencies so the reachable
    /// controller branches around it can be exercised.
    /// </summary>
    public class AuthorizationControllerTests
    {
        private readonly Mock<IAuthorizationFlowService> _flowService = new();
        private readonly Mock<IOidcCallbackHandler> _callbackHandler = new();
        private readonly Mock<IAuthenticationService> _authService = new();
        private readonly Mock<IDeviceAuthorizationService> _deviceAuthService = new();
        private readonly Mock<ISsoSignupConfirmationService> _signupConfirmations = new();
        private readonly Mock<ISsoAccountLinkService> _accountLinks = new();

        private DeviceAuthorizationEndpoint BuildDeviceEndpoint()
        {
            var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            return new DeviceAuthorizationEndpoint(
                _deviceAuthService.Object,
                accessor,
                NullLogger<DeviceAuthorizationEndpoint>.Instance);
        }

        private AuthorizationController CreateController(DefaultHttpContext? httpContext = null)
        {
            var controller = new AuthorizationController(
                _flowService.Object,
                _callbackHandler.Object,
                _authService.Object,
                BuildDeviceEndpoint(),
                _signupConfirmations.Object,
                _accountLinks.Object);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = httpContext ?? new DefaultHttpContext()
            };
            return controller;
        }

        // ---------- OidcLogin ----------

        [Fact]
        public async Task OidcLogin_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("logged-in");
            _flowService.Setup(f => f.ExecuteOidcLoginAsync(It.IsAny<OidcLoginRequest>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().OidcLogin(new OidcLoginRequest());

            result.Should().BeSameAs(sentinel);
        }

        // ---------- Authorize ----------

        [Fact]
        public async Task Authorize_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("authorized");
            _flowService.Setup(f => f.AuthorizeAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(),
                    It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().Authorize(
                "client", "code", "https://cb", "openid", "state", null, null);

            result.Should().BeSameAs(sentinel);
        }

        // ---------- Token ----------

        [Fact]
        public async Task Token_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("token");
            _flowService.Setup(f => f.TokenAsync("authorization_code", It.IsAny<HttpRequest>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().Token("authorization_code");

            result.Should().BeSameAs(sentinel);
        }

        // ---------- DeviceAuthorization ----------

        [Fact]
        public async Task DeviceAuthorization_NonPost_ReturnsBadRequest()
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = "GET";

            var result = await CreateController(httpContext).DeviceAuthorization(CancellationToken.None);

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task DeviceAuthorization_PostWithForm_ReturnsOk()
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = "POST";
            httpContext.Request.ContentType = "application/x-www-form-urlencoded";
            httpContext.Request.Form = new FormCollection(new Dictionary<string, StringValues>
            {
                ["client_id"] = "cid",
                ["scope"] = "openid"
            });
            _deviceAuthService.Setup(s => s.RequestAsync(It.IsAny<DeviceAuthorizationRequest>(), It.IsAny<HttpRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeviceAuthorizationResponse());

            var result = await CreateController(httpContext).DeviceAuthorization(CancellationToken.None);

            result.Should().BeOfType<OkObjectResult>();
        }

        // ---------- HandleOidcCallbackGet ----------

        [Fact]
        public async Task HandleOidcCallback_MissingCode_ReturnsBadRequest()
        {
            var result = await CreateController().HandleOidcCallbackGet("", "state");

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task HandleOidcCallback_MissingState_ReturnsBadRequest()
        {
            var result = await CreateController().HandleOidcCallbackGet("code", "");

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task HandleOidcCallback_BodyOverridesQuery_UsesBodyValues()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("body-code", "body-state"))
                .ReturnsAsync(new OidcCallbackResult { IsSuccess = false, ErrorMessage = "nope" });

            var result = await CreateController().HandleOidcCallbackGet(
                "query-code", "query-state",
                request: new OidcCallbackRequest { Code = "body-code", State = "body-state" });

            result.Should().BeOfType<BadRequestObjectResult>();
            _callbackHandler.Verify(h => h.HandleCallbackAsync("body-code", "body-state"), Times.Once);
        }

        [Fact]
        public async Task HandleOidcCallback_HandlerFails_ReturnsBadRequest()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state"))
                .ReturnsAsync(new OidcCallbackResult { IsSuccess = false, ErrorMessage = "token_exchange_failed" });

            var result = await CreateController().HandleOidcCallbackGet("code", "state");

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task HandleOidcCallback_HandlerSucceeds_DelegatesToAuthorize()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state"))
                .ReturnsAsync(new OidcCallbackResult
                {
                    IsSuccess = true,
                    ClientId = "client",
                    RedirectUri = "https://cb",
                    TenantId = "tenant-1"
                });
            var sentinel = new OkObjectResult("authorized");
            _flowService.Setup(f => f.AuthorizeAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(),
                    It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().HandleOidcCallbackGet("code", "state");

            result.Should().BeSameAs(sentinel);
        }

        private static DefaultHttpContext GetContext()
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = HttpMethods.Get;
            return httpContext;
        }

        private static OidcCallbackResult SignupDisabledFailure()
        {
            return new OidcCallbackResult
            {
                IsSuccess = false,
                ErrorCode = "signup_disabled",
                ErrorMessage = "No account exists for this email",
                ClientId = "client",
                RedirectUri = "https://cb",
                OriginalState = "state-1",
                Scope = "openid",
                TenantId = "tenant-1"
            };
        }

        [Fact]
        public async Task HandleOidcCallback_BrowserFailureWithContext_RedirectsToLoginWithError()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state"))
                .ReturnsAsync(SignupDisabledFailure());

            var result = await CreateController(GetContext()).HandleOidcCallbackGet("code", "state");

            var redirect = result.Should().BeOfType<LocalRedirectResult>().Subject;
            redirect.Url.Should().StartWith("/oidc/login?");
            redirect.Url.Should().Contain("error=signup_disabled");
            redirect.Url.Should().Contain("error_description=No%20account%20exists%20for%20this%20email");
            redirect.Url.Should().Contain("client_id=client");
            redirect.Url.Should().Contain("state=state-1");
            redirect.Url.Should().Contain("tenant_id=tenant-1");
        }

        [Fact]
        public async Task HandleOidcCallback_BrowserFailureWithoutContext_RedirectsToErrorPage()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state"))
                .ReturnsAsync(new OidcCallbackResult
                {
                    IsSuccess = false,
                    ErrorCode = "invalid_state",
                    ErrorMessage = "Invalid or expired OIDC state"
                });

            var result = await CreateController(GetContext()).HandleOidcCallbackGet("code", "state");

            // Nothing left to rebuild a login URL from, so the error gets a page of its own
            // rather than a body the browser renders as raw JSON.
            var redirect = result.Should().BeOfType<LocalRedirectResult>().Subject;
            redirect.Url.Should().StartWith("/oidc/error?");
            redirect.Url.Should().Contain("error=invalid_state");
            redirect.Url.Should().Contain("error_description=Invalid%20or%20expired%20OIDC%20state");
        }

        [Fact]
        public async Task HandleOidcCallback_WithoutContext_ReturnsErrorBody_WhenJsonRequested()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state"))
                .ReturnsAsync(new OidcCallbackResult
                {
                    IsSuccess = false,
                    ErrorCode = "invalid_state",
                    ErrorMessage = "Invalid or expired OIDC state"
                });
            var httpContext = GetContext();
            httpContext.Request.Headers.Accept = "application/json";

            var result = await CreateController(httpContext).HandleOidcCallbackGet("code", "state");

            // The SPA device-flow leg fetches this endpoint; it would follow a 302 silently and
            // never report the failure.
            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task HandleOidcCallback_ProviderError_RedirectsToLoginWithProviderReason()
        {
            _callbackHandler
                .Setup(h => h.HandleProviderErrorAsync("state", "access_denied", null))
                .ReturnsAsync(new OidcCallbackResult
                {
                    IsSuccess = false,
                    ErrorCode = "access_denied",
                    ErrorMessage = "Sign-in was cancelled before it finished.",
                    ClientId = "client",
                    RedirectUri = "https://app.example.com/cb",
                    OriginalState = "state-1",
                    TenantId = "tenant-1"
                });

            var result = await CreateController(GetContext())
                .HandleOidcCallbackGet(string.Empty, "state", "access_denied");

            var redirect = result.Should().BeOfType<LocalRedirectResult>().Subject;
            redirect.Url.Should().StartWith("/oidc/login?");
            redirect.Url.Should().Contain("error=access_denied");
            _callbackHandler.Verify(
                h => h.HandleCallbackAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task HandleOidcCallback_PostedFailure_ReturnsErrorBodyRatherThanRedirect()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state"))
                .ReturnsAsync(SignupDisabledFailure());
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = HttpMethods.Post;

            var result = await CreateController(httpContext).HandleOidcCallbackGet("code", "state");

            // A POST here is an API caller, not a browser — a 302 would be useless to it.
            result.Should().BeOfType<BadRequestObjectResult>();
        }
    

        // ---------- HandleOidcCallback JSON success mode ----------

        private void SetupSuccessfulCallback()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state"))
                .ReturnsAsync(new OidcCallbackResult
                {
                    IsSuccess = true,
                    ClientId = "client",
                    RedirectUri = "com.klaxai.app://login/callback",
                    OriginalState = "state-1",
                    TenantId = "tenant-1"
                });
            _flowService.Setup(f => f.AuthorizeAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(),
                    It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()))
                .ReturnsAsync(new OkObjectResult("authorized"));
        }

        private void VerifyReturnRedirectResponse(bool expected)
        {
            _flowService.Verify(f => f.AuthorizeAsync(
                    "client", "code", "com.klaxai.app://login/callback", It.IsAny<string>(),
                    "state-1", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), "tenant-1", It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(),
                    It.IsAny<string>(), expected, It.IsAny<bool>(), "social"),
                Times.Once);
        }

        [Theory]
        [InlineData("application/json")]
        [InlineData("application/json, text/plain, */*")]
        public async Task HandleOidcCallback_GetAskingForJson_AuthorizesWithoutRedirect(string accept)
        {
            // H11: the SPA's app hand-off fetches the callback and needs { redirect_uri } back.
            SetupSuccessfulCallback();
            var httpContext = GetContext();
            httpContext.Request.Headers.Accept = accept;

            await CreateController(httpContext).HandleOidcCallbackGet("code", "state");

            VerifyReturnRedirectResponse(false);
        }

        [Theory]
        [InlineData("GET", null)]
        [InlineData("GET", "text/html,application/xhtml+xml,*/*;q=0.8")]
        [InlineData("POST", null)]
        [InlineData("POST", "application/json")]
        public async Task HandleOidcCallback_BrowserNavigationOrPost_StillAuthorizesWithRedirect(string method, string? accept)
        {
            // C14: only a GET that asks for JSON switches mode; everything else keeps the 302.
            SetupSuccessfulCallback();
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = method;
            if (accept != null)
            {
                httpContext.Request.Headers.Accept = accept;
            }

            await CreateController(httpContext).HandleOidcCallbackGet("code", "state");

            VerifyReturnRedirectResponse(true);
        }

        [Fact]
        public async Task HandleOidcCallback_GetAskingForJson_FailureBodyUnchanged()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state"))
                .ReturnsAsync(SignupDisabledFailure());
            var httpContext = GetContext();
            httpContext.Request.Headers.Accept = "application/json";

            var result = await CreateController(httpContext).HandleOidcCallbackGet("code", "state");

            var body = result.Should().BeOfType<BadRequestObjectResult>().Subject.Value;
            body.Should().BeEquivalentTo(new { error = "signup_disabled", error_description = "No account exists for this email" });
            _flowService.Verify(f => f.AuthorizeAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(),
                    It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()),
                Times.Never);
        }

        // ---------- SSO sign-up confirmation ----------

        private const string ConfirmationId = "0123456789abcdef0123456789abcdef";

        private static OidcCallbackResult PausedCallback() => new()
        {
            IsSuccess = true,
            IsOidcFlow = true,
            ClientId = "client",
            RedirectUri = "https://cb",
            TenantId = "tenant-1",
            SignupConfirmationId = ConfirmationId,
            SignupConfirmationSecret = "secret-1"
        };

        private void VerifyNoAuthorize() =>
            _flowService.Verify(f => f.AuthorizeAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(),
                    It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()),
                Times.Never);

        [Fact]
        public async Task HandleOidcCallback_Paused_BindsTheBrowser_AndRedirectsToTheConfirmationPage()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state")).ReturnsAsync(PausedCallback());

            var result = await CreateController(GetContext()).HandleOidcCallbackGet("code", "state");

            result.Should().BeOfType<RedirectResult>().Subject.Url
                .Should().Be($"/oidc/signup-confirmation?confirmation_id={ConfirmationId}&tenant_id=tenant-1");
            _signupConfirmations.Verify(s => s.WriteBrowserBinding(It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(), "secret-1"), Times.Once);
            VerifyNoAuthorize();
        }

        [Fact]
        public async Task HandleOidcCallback_Paused_JsonCaller_GetsTheConfirmationPageAsRedirectUri()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state")).ReturnsAsync(PausedCallback());
            var httpContext = GetContext();
            httpContext.Request.Headers.Accept = "application/json";

            var result = await CreateController(httpContext).HandleOidcCallbackGet("code", "state");

            result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeEquivalentTo(new
            {
                status = AuthorizationController.SignupConfirmationRequiredStatus,
                redirect_uri = $"/oidc/signup-confirmation?confirmation_id={ConfirmationId}&tenant_id=tenant-1"
            });
            _signupConfirmations.Verify(s => s.WriteBrowserBinding(It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(), "secret-1"), Times.Once);
            VerifyNoAuthorize();
        }

        [Fact]
        public async Task GetSsoSignupConfirmation_ReturnsWhatThePageShows()
        {
            var details = new Authentication.DomainService.Oidc.Contracts.SsoSignupConfirmationResponse { Provider = "google", Email = "jane@x.com" };
            _signupConfirmations.Setup(s => s.GetAsync(ConfirmationId, It.IsAny<HttpRequest>()))
                .ReturnsAsync(SsoSignupConfirmationOutcome<Authentication.DomainService.Oidc.Contracts.SsoSignupConfirmationResponse>.Success(details));

            var result = await CreateController().GetSsoSignupConfirmation(ConfirmationId);

            result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeSameAs(details);
        }

        [Fact]
        public async Task ConfirmSsoSignup_FinishesThePausedRequest_AsJson_ForTheNewUser()
        {
            var context = new Authentication.DomainService.Shared.Dtos.OidcContext
            {
                ClientId = "client-1", RedirectUri = "https://app/cb", Scope = "openid", State = "rp-state",
                Nonce = "n", CodeChallenge = "cc", CodeChallengeMethod = "S256", TenantId = "tenant-1"
            };
            _signupConfirmations.Setup(s => s.ConfirmAsync(ConfirmationId, "Acme", It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Success(new SsoSignupConfirmed { UserId = "u-new", Context = context }));
            var sentinel = new OkObjectResult(new { redirect_uri = "https://app/cb?code=x" });
            _flowService.Setup(f => f.AuthorizeAsync(
                    "client-1", "code", "https://app/cb", "openid", "rp-state", "n", "cc", "S256", null, "tenant-1",
                    It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(), "u-new", false, false, "social"))
                .ReturnsAsync(sentinel);

            var result = await CreateController().ConfirmSsoSignup(
                ConfirmationId, new Authentication.DomainService.Oidc.Contracts.ConfirmSsoSignupRequest { OrganizationName = "Acme" });

            result.Should().BeSameAs(sentinel);
        }

        [Theory]
        [InlineData(SsoSignupConfirmationError.Expired, 400, "signup_confirmation_expired")]
        [InlineData(SsoSignupConfirmationError.NotThisBrowser, 403, "signup_confirmation_invalid")]
        [InlineData(SsoSignupConfirmationError.SignupDisabled, 403, "signup_disabled")]
        [InlineData(SsoSignupConfirmationError.OrganizationUnavailable, 409, "signup_organization_unavailable")]
        [InlineData(SsoSignupConfirmationError.OrganizationNameTaken, 409, "organization_name_taken")]
        [InlineData(SsoSignupConfirmationError.UserInactive, 403, "user_inactive")]
        [InlineData(SsoSignupConfirmationError.ProvisioningFailed, 500, "user_provisioning_failed")]
        [InlineData(SsoSignupConfirmationError.LoginNotAllowed, 403, "login_method_not_allowed")]
        public async Task ConfirmSsoSignup_Refusals_UseTheOidcErrorShape(SsoSignupConfirmationError error, int status, string code)
        {
            _signupConfirmations.Setup(s => s.ConfirmAsync(ConfirmationId, It.IsAny<string?>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(error, "Not allowed here."));

            var result = await CreateController().ConfirmSsoSignup(ConfirmationId);

            var refused = result.Should().BeOfType<ObjectResult>().Subject;
            refused.StatusCode.Should().Be(status);
            System.Text.Json.JsonSerializer.Serialize(refused.Value).Should().Contain($"\"error\":\"{code}\"");
            VerifyNoAuthorize();
        }

        [Fact]
        public async Task SwitchSsoSignupAccount_AnswersTheProviderUrl()
        {
            var started = new OkObjectResult(new { authorizationUrl = "https://accounts.google.com/x" });
            _signupConfirmations.Setup(s => s.SwitchAccountAsync(ConfirmationId, It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(SsoSignupConfirmationOutcome<IActionResult>.Success(started));

            var result = await CreateController().SwitchSsoSignupAccount(ConfirmationId);

            result.Should().BeSameAs(started);
        }

        [Fact]
        public async Task CancelSsoSignupConfirmation_NoContent_OrRefusedForAnotherBrowser()
        {
            _signupConfirmations.Setup(s => s.CancelAsync(ConfirmationId, It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(SsoSignupConfirmationOutcome<bool>.Success(true));
            (await CreateController().CancelSsoSignupConfirmation(ConfirmationId)).Should().BeOfType<NoContentResult>();

            _signupConfirmations.Setup(s => s.CancelAsync(ConfirmationId, It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(SsoSignupConfirmationOutcome<bool>.Failure(SsoSignupConfirmationError.NotThisBrowser));
            (await CreateController().CancelSsoSignupConfirmation(ConfirmationId))
                .Should().BeOfType<ObjectResult>().Subject.StatusCode.Should().Be(403);
        }
            // ---------- SSO account link ("This email already has an account") ----------

        private const string LinkId = "fedcba9876543210fedcba9876543210";

        private static Authentication.DomainService.Shared.Dtos.OidcContext LinkContext() => new()
        {
            ClientId = "client-1", RedirectUri = "https://app/cb", Scope = "openid", State = "rp-state",
            Nonce = "n", CodeChallenge = "cc", CodeChallengeMethod = "S256", TenantId = "tenant-1"
        };

        [Fact]
        public async Task HandleOidcCallback_LinkRequired_BindsTheBrowser_AndRedirectsToTheLinkPage()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state")).ReturnsAsync(new OidcCallbackResult
            {
                IsSuccess = true, IsOidcFlow = true, ClientId = "client", TenantId = "tenant-1",
                AccountLinkId = LinkId, AccountLinkSecret = "link-secret"
            });

            var result = await CreateController(GetContext()).HandleOidcCallbackGet("code", "state");

            result.Should().BeOfType<RedirectResult>().Subject.Url
                .Should().Be($"/oidc/account-link?link_id={LinkId}&tenant_id=tenant-1");
            _accountLinks.Verify(a => a.WriteBrowserBinding(It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(), "link-secret"), Times.Once);
            VerifyNoAuthorize();
        }

        [Fact]
        public async Task HandleOidcCallback_LinkRequired_JsonCaller_GetsTheLinkPageAsRedirectUri()
        {
            _callbackHandler.Setup(h => h.HandleCallbackAsync("code", "state")).ReturnsAsync(new OidcCallbackResult
            {
                IsSuccess = true, IsOidcFlow = true, TenantId = "tenant-1", AccountLinkId = LinkId, AccountLinkSecret = "link-secret"
            });
            var httpContext = GetContext();
            httpContext.Request.Headers.Accept = "application/json";

            var result = await CreateController(httpContext).HandleOidcCallbackGet("code", "state");

            result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeEquivalentTo(new
            {
                status = AuthorizationController.AccountLinkRequiredStatus,
                redirect_uri = $"/oidc/account-link?link_id={LinkId}&tenant_id=tenant-1"
            });
            VerifyNoAuthorize();
        }

        [Fact]
        public async Task ConfirmSsoSignup_AccountAppearedMeanwhile_SendsThePageToTheLinkStep()
        {
            _signupConfirmations.Setup(s => s.ConfirmAsync(ConfirmationId, It.IsAny<string?>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Success(new SsoSignupConfirmed
                {
                    Context = LinkContext(),
                    AccountLink = new SsoAccountLinkPause { LinkId = LinkId, Secret = "link-secret", TenantId = "tenant-1" }
                }));

            var result = await CreateController().ConfirmSsoSignup(ConfirmationId);

            result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeEquivalentTo(new
            {
                status = AuthorizationController.AccountLinkRequiredStatus,
                redirect_uri = $"/oidc/account-link?link_id={LinkId}&tenant_id=tenant-1"
            });
            _accountLinks.Verify(a => a.WriteBrowserBinding(It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(), "link-secret"), Times.Once);
            VerifyNoAuthorize();
        }

        [Fact]
        public async Task AccountLinkCode_SecondFactorNext_AnswersMfaRequired()
        {
            _accountLinks.Setup(a => a.VerifyCodeAsync(LinkId, "246810", It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(SsoAccountLinkOutcome<SsoAccountLinkStep>.Success(new SsoAccountLinkStep { MfaType = "TOTP" }));

            var result = await CreateController().VerifySsoAccountLinkCode(
                LinkId, new Authentication.DomainService.Oidc.Contracts.SsoAccountLinkCodeRequest { Code = "246810" });

            result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeEquivalentTo(new
            {
                status = AuthorizationController.AccountLinkMfaRequiredStatus,
                mfa_type = "TOTP"
            });
            VerifyNoAuthorize();
        }

        [Fact]
        public async Task AccountLinkMfa_Linked_FinishesTheRequest_ForTheAccount_WithTheSecondFactorDone()
        {
            _accountLinks.Setup(a => a.VerifyMfaAsync(LinkId, "123456", It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(SsoAccountLinkOutcome<SsoAccountLinkStep>.Success(new SsoAccountLinkStep
                {
                    UserId = "u-1", Context = LinkContext(), MfaCompleted = true
                }));
            var sentinel = new OkObjectResult(new { redirect_uri = "https://app/cb?code=x" });
            _flowService.Setup(f => f.AuthorizeAsync(
                    "client-1", "code", "https://app/cb", "openid", "rp-state", "n", "cc", "S256", null, "tenant-1",
                    It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>(), "u-1", false, true, "social"))
                .ReturnsAsync(sentinel);

            var result = await CreateController().VerifySsoAccountLinkMfa(
                LinkId, new Authentication.DomainService.Oidc.Contracts.SsoAccountLinkCodeRequest { Code = "123456" });

            result.Should().BeSameAs(sentinel);
        }

        [Fact]
        public async Task AccountLinkCode_Send_AnswersSent_AndWhenTheNextOneIsAccepted()
        {
            _accountLinks.Setup(a => a.SendCodeAsync(LinkId, It.IsAny<HttpRequest>())).ReturnsAsync(SsoAccountLinkOutcome<bool>.Success(true));

            var result = await CreateController().SendSsoAccountLinkCode(LinkId);

            result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeEquivalentTo(new { sent = true, resend_after_seconds = 30 });
        }

        [Theory]
        [InlineData(SsoAccountLinkError.Expired, 400, "account_link_expired")]
        [InlineData(SsoAccountLinkError.NotThisBrowser, 403, "account_link_invalid")]
        [InlineData(SsoAccountLinkError.AccountLocked, 423, "account_locked")]
        [InlineData(SsoAccountLinkError.InvalidCode, 401, "invalid_code")]
        [InlineData(SsoAccountLinkError.CodeExpired, 400, "code_expired")]
        [InlineData(SsoAccountLinkError.TooManyAttempts, 429, "too_many_attempts")]
        [InlineData(SsoAccountLinkError.ResendLimitReached, 429, "resend_limit_reached")]
        [InlineData(SsoAccountLinkError.LinkedElsewhere, 409, "identity_linked_to_another_account")]
        [InlineData(SsoAccountLinkError.UserInactive, 403, "user_inactive")]
        public async Task AccountLink_Refusals_UseTheOidcErrorShape(SsoAccountLinkError error, int status, string code)
        {
            _accountLinks.Setup(a => a.VerifyCodeAsync(LinkId, It.IsAny<string?>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(error));

            var result = await CreateController().VerifySsoAccountLinkCode(LinkId);

            var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
            objectResult.StatusCode.Should().Be(status);
            objectResult.Value.Should().BeEquivalentTo(new { error = code }, options => options.ExcludingMissingMembers());
            VerifyNoAuthorize();
        }

        [Fact]
        public void AccountLink_HasNoPasswordRoute()
        {
            typeof(AuthorizationController).GetMethods()
                .SelectMany(m => m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute), false))
                .Cast<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>()
                .Select(a => a.Template)
                .Should().NotContain(t => t != null && t.StartsWith("account-links/", StringComparison.Ordinal) && t.EndsWith("/password", StringComparison.Ordinal),
                    "the email code is the only proof of the account-link page");
        }

        [Fact]
        public async Task AccountLinkCode_ResendTooSoon_SaysWhenToTryAgain()
        {
            _accountLinks.Setup(a => a.SendCodeAsync(LinkId, It.IsAny<HttpRequest>()))
                .ReturnsAsync(SsoAccountLinkOutcome<bool>.Failure(SsoAccountLinkError.ResendTooSoon, retryAfterSeconds: 42));

            var result = await CreateController().SendSsoAccountLinkCode(LinkId);

            var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
            objectResult.StatusCode.Should().Be(429);
            objectResult.Value.Should().BeEquivalentTo(new { error = "resend_too_soon", retry_after_seconds = 42 }, options => options.ExcludingMissingMembers());
        }
    }
}
