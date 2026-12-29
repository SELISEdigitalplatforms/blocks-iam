using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.Oidc.Contracts;
using Authentication.DomainService.Oidc.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Serialization;

namespace Blocks.Api.Controllers
{
    [ApiController]
    [Route("oidc")]
    public class AuthorizationController : ControllerBase // NOSONAR S6960 — already flagged on dev; #753 only adds login_hint to Authorize, split tracked separately
    {
        private readonly IAuthorizationFlowService _authorizationFlowService;
        private readonly IOidcCallbackHandler _oidcCallbackHandler;
        private readonly IAuthenticationService _authenticationService;
        private readonly DeviceAuthorizationEndpoint _deviceAuthorizationEndpoint;
        private readonly ISsoSignupConfirmationService _signupConfirmations;
        private readonly ISsoAccountLinkService _accountLinks;


        public AuthorizationController(IAuthorizationFlowService authorizationFlowService,
                                       IOidcCallbackHandler oidcCallbackHandler,
                                       IAuthenticationService authenticationService,
                                       DeviceAuthorizationEndpoint deviceAuthorizationEndpoint,
                                       ISsoSignupConfirmationService signupConfirmations,
                                       ISsoAccountLinkService accountLinks)
        {
            _authorizationFlowService = authorizationFlowService;
            _oidcCallbackHandler = oidcCallbackHandler;
            _authenticationService = authenticationService;
            _deviceAuthorizationEndpoint = deviceAuthorizationEndpoint;
            _signupConfirmations = signupConfirmations;
            _accountLinks = accountLinks;
        }

        /// <summary>
        /// OIDC Login Endpoint — authenticates credentials, sets IDP session, then issues authorization code.
        /// Use this for headless / API-based OIDC flows where the browser UI is not available.
        /// </summary>
        [HttpPost("login")]
        [AllowAnonymous]
        public async Task<IActionResult> OidcLogin([FromBody] OidcLoginRequest request)
        {
            return await _authorizationFlowService.ExecuteOidcLoginAsync(request, Request, Response);
        }

        /// <summary>
        /// OAuth 2.0 Authorization Endpoint (RFC 6749 Section 3.1)
        /// Initiates authorization code flow with PKCE
        /// </summary>
        [HttpGet("authorize")]
        [AllowAnonymous]
        public async Task<IActionResult> Authorize( // NOSONAR S107 — 10 OIDC query parameters on dev; #753 adds login_hint as its spec says
            [FromQuery] string client_id,
            [FromQuery] string response_type,
            [FromQuery] string redirect_uri,
            [FromQuery] string scope,
            [FromQuery] string state,
            [FromQuery] string? nonce,
            [FromQuery] string? code_challenge,
            [FromQuery] string code_challenge_method = "S256",
            [FromQuery] string? prompt = null,
            [FromQuery] string? tenant_id = null,
            [FromQuery] string? login_hint = null)
        {
            // login_hint (OIDC Core 3.1.2.1) only reaches the login page URL of an unauthenticated request.
            return await _authorizationFlowService.AuthorizeAsync(
                client_id,
                response_type,
                redirect_uri,
                scope,
                state,
                nonce,
                code_challenge ?? string.Empty,
                code_challenge_method,
                prompt,
                tenant_id,
                Request,
                Response,
                loginHint: login_hint);
        }

        /// <summary>
        /// OAuth 2.0 Token Endpoint (RFC 6749 Section 3.2)
        /// Supports both authorization_code and refresh_token grants
        /// </summary>
        [HttpPost("token")]
        [AllowAnonymous]
        public async Task<IActionResult> Token([FromForm] string grant_type)
        {
            return await _authorizationFlowService.TokenAsync(grant_type, Request);
        }

        /// <summary>
        /// OAuth 2.0 Device Authorization Endpoint (RFC 8628 Section 3.1).
        /// Accepts application/x-www-form-urlencoded <c>client_id</c>, <c>scope</c>
        /// and returns device_code, user_code, verification_uri, expires_in, interval.
        /// </summary>
        [HttpPost("device_authorization")]
        [AllowAnonymous]
        public async Task<IActionResult> DeviceAuthorization(CancellationToken ct)
        {
            return await _deviceAuthorizationEndpoint.HandleAsync(Request, ct);
        }

        #region OIDC Federated Authentication (OpenID Connect 1.0)

        /// <summary>
        /// OIDC callback handler (Browser Redirect Pattern - GET)
        /// Receives authorization code from provider via browser redirect
        /// Exchanges code for tokens, validates JWT signature and claims
        /// RFC 6749: OAuth 2.0 | RFC 3986: OpenID Connect | RFC 7519: JWT | RFC 5280: X.509
        /// </summary>
        [HttpGet("callback")]
        [HttpPost("callback")]
        [AllowAnonymous]
        public async Task<IActionResult> HandleOidcCallbackGet(
            [FromQuery] string code,
            [FromQuery] string state,
            [FromQuery] string? error = null,
            [FromQuery] string? error_description = null,
            [FromBody] OidcCallbackRequest? request = null)
        {
            if (request != null)
            {
                code = request.Code;
                state = request.State;
            }

            // The provider refused rather than issuing a code -- most often the user pressing
            // Cancel on its consent screen. There is nothing to exchange, but the state still
            // points at the OIDC request, so this can be shown on the login page the user
            // started from instead of ending the journey on an error body.
            if (!string.IsNullOrWhiteSpace(error))
            {
                var providerFailure = await _oidcCallbackHandler.HandleProviderErrorAsync(
                    state ?? string.Empty,
                    error!,
                    error_description);

                return BuildCallbackFailure(providerFailure);
            }

            if (string.IsNullOrWhiteSpace(code))
                return BuildCallbackFailure(new OidcCallbackResult
                {
                    ErrorCode = "authorization_code_missing",
                    ErrorMessage = "Authorization code is required"
                });

            if (string.IsNullOrWhiteSpace(state))
                return BuildCallbackFailure(new OidcCallbackResult
                {
                    ErrorCode = "state_missing",
                    ErrorMessage = "State parameter is required"
                });

            return await ProcessOidcCallback(code, state);
        }

        private async Task<IActionResult> ProcessOidcCallback(string code, string state)
        {
            // Resolve the provider callback back into the original OIDC request context.
            var result = await _oidcCallbackHandler.HandleCallbackAsync(code, state);

            if (!result.IsSuccess)
            {
                return BuildCallbackFailure(result);
            }

            // A browser navigation still gets the 302. The SPA fetches this endpoint as JSON when
            // the sign-in started from a mobile app login, so it can hand off to the app-scheme
            // redirect itself; that GET receives the same URL as { redirect_uri } instead.
            var returnRedirectResponse = !(HttpMethods.IsGet(Request.Method) &&
                Request.Headers.Accept.Any(header =>
                    header != null && header.Contains("application/json", StringComparison.OrdinalIgnoreCase)));

            // No account, and the project asks first: bind the pause to this browser and show the
            // "No account for this email yet" page instead of finishing the OIDC request.
            if (result.RequiresSignupConfirmation)
            {
                _signupConfirmations.WriteBrowserBinding(Request, Response, result.SignupConfirmationSecret!);
                var confirmationUrl = OidcRedirectUrlBuilder.BuildSsoSignupConfirmationUrl(result.SignupConfirmationId!, result.TenantId);

                return returnRedirectResponse
                    ? Redirect(confirmationUrl)
                    : Ok(new { status = SignupConfirmationRequiredStatus, redirect_uri = confirmationUrl });
            }

            // A Microsoft identity whose email belongs to an account not linked to it: bind the pause to this browser
            // and show "This email already has an account" instead of signing anyone in.
            if (result.RequiresAccountLink)
            {
                _accountLinks.WriteBrowserBinding(Request, Response, result.AccountLinkSecret!);
                var linkUrl = OidcRedirectUrlBuilder.BuildSsoAccountLinkUrl(result.AccountLinkId!, result.TenantId);

                return returnRedirectResponse
                    ? Redirect(linkUrl)
                    : Ok(new { status = AccountLinkRequiredStatus, redirect_uri = linkUrl });
            }

            return await _authorizationFlowService.AuthorizeAsync(
                result.ClientId,
                "code",
                result.RedirectUri,
                result.Scope ?? "openid profile email offline_access",
                result.OriginalState ?? string.Empty,
                result.Nonce ?? string.Empty,
                result.CodeChallenge ?? string.Empty,
                result.CodeChallengeMethod ?? "S256",
                null,
                result.TenantId ?? string.Empty,
                Request,
                Response,
                result.BlocksUserId,
                returnRedirectResponse,
                loginMethod: LoginMethods.Social);
        }

        /// <summary>
        /// A failed provider callback arrives as a browser navigation, so a JSON body leaves the
        /// user looking at raw error text in the address bar. Browsers are sent to the login page
        /// when the OIDC request context survived the failure, and to the standalone error page
        /// when it did not. Callers that POST here, or that ask for JSON outright, are APIs
        /// rather than browsers and keep getting the body.
        /// </summary>
        private IActionResult BuildCallbackFailure(OidcCallbackResult result)
        {
            var errorCode = result.ErrorCode ?? "access_denied";
            var errorMessage = result.ErrorMessage ?? "Sign-in could not be completed.";

            if (WantsJsonResponse())
            {
                return BadRequest(new { error = errorCode, error_description = errorMessage });
            }

            // The OIDC request survived the failure, so the user can be put back on the login
            // page they started from, where the SPA raises a dialog carrying this error and
            // offers the way back to the application.
            if (!string.IsNullOrWhiteSpace(result.ClientId) && !string.IsNullOrWhiteSpace(result.RedirectUri))
            {
                return LocalRedirect(OidcRedirectUrlBuilder.BuildLoginErrorUrl(
                    new OidcLoginUrlRequest
                    {
                        ClientId = result.ClientId!,
                        ResponseType = "code",
                        RedirectUri = result.RedirectUri!,
                        Scope = result.Scope ?? "openid profile email offline_access",
                        State = result.OriginalState ?? string.Empty,
                        Nonce = result.Nonce ?? string.Empty,
                        CodeChallenge = result.CodeChallenge ?? string.Empty,
                        CodeChallengeMethod = result.CodeChallengeMethod ?? "S256",
                        TenantId = result.TenantId
                    },
                    errorCode,
                    errorMessage));
            }

            // No request left to rebuild -- an expired or already-consumed state. There is no
            // login card to raise a dialog over and no application to offer a way back to, so
            // the error gets a page of its own rather than a body in the address bar.
            return LocalRedirect(OidcRedirectUrlBuilder.BuildErrorPageUrl(errorCode, errorMessage, result.TenantId));
        }

        /// <summary>
        /// Whether this caller parses a body rather than following a redirect. Anything that is
        /// not a browser navigation gets the body it always got: a POST is an API caller by
        /// definition, and the SPA's device-flow leg fetches this endpoint and asks for JSON
        /// outright. A browser navigation asks for HTML and never names <c>application/json</c>,
        /// so it falls through to the redirects above.
        /// </summary>
        private bool WantsJsonResponse()
        {
            if (!HttpMethods.IsGet(Request.Method))
            {
                return true;
            }

            return Request.Headers.Accept.Any(header =>
                header != null && header.Contains("application/json", StringComparison.OrdinalIgnoreCase));
        }

        #endregion

        #region SSO sign-up confirmation ("No account for this email yet")

        /// <summary>The JSON answer's <c>status</c> when a JSON caller of the callback must open the confirmation page.</summary>
        public const string SignupConfirmationRequiredStatus = "signup_confirmation_required";

        /// <summary>What the "No account for this email yet" page shows. Only the browser holding the pause's cookie gets it.</summary>
        [HttpGet("signup-confirmations/{confirmationId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetSsoSignupConfirmation([FromRoute] string confirmationId)
        {
            var outcome = await _signupConfirmations.GetAsync(confirmationId, Request);
            return outcome.IsSuccess ? Ok(outcome.Value) : SignupConfirmationFailure(outcome.Error, outcome.Message);
        }

        /// <summary>
        /// "Create account": creates the user, then finishes the paused OIDC request. Answers JSON (the page fetches
        /// it): <c>{ redirect_uri }</c> for an application, <c>{ success: true }</c> for a device-flow client.
        /// </summary>
        [HttpPost("signup-confirmations/{confirmationId}/confirm")]
        [AllowAnonymous]
        public async Task<IActionResult> ConfirmSsoSignup([FromRoute] string confirmationId, [FromBody] ConfirmSsoSignupRequest? request = null)
        {
            var outcome = await _signupConfirmations.ConfirmAsync(confirmationId, request?.OrganizationName, Request, Response);
            if (!outcome.IsSuccess)
            {
                return SignupConfirmationFailure(outcome.Error, outcome.Message);
            }

            // A Microsoft account for this email appeared meanwhile: no account was created; the page moves on to
            // "This email already has an account".
            if (outcome.Value!.AccountLink is { } link)
            {
                _accountLinks.WriteBrowserBinding(Request, Response, link.Secret);
                return Ok(new
                {
                    status = AccountLinkRequiredStatus,
                    redirect_uri = OidcRedirectUrlBuilder.BuildSsoAccountLinkUrl(link.LinkId, link.TenantId)
                });
            }

            var context = outcome.Value!.Context;
            return await _authorizationFlowService.AuthorizeAsync(
                context.ClientId,
                "code",
                context.RedirectUri,
                string.IsNullOrWhiteSpace(context.Scope) ? "openid profile email offline_access" : context.Scope!,
                context.State ?? string.Empty,
                context.Nonce ?? string.Empty,
                context.CodeChallenge ?? string.Empty,
                string.IsNullOrWhiteSpace(context.CodeChallengeMethod) ? "S256" : context.CodeChallengeMethod!,
                null,
                string.IsNullOrWhiteSpace(context.TenantId) ? "default" : context.TenantId,
                Request,
                Response,
                outcome.Value.UserId,
                returnRedirectResponse: false,
                loginMethod: LoginMethods.Social);
        }

        /// <summary>
        /// "Use a different account": drops the pause and starts the same provider again for the same OIDC request,
        /// asking it for its account chooser. Answers <c>{ authorizationUrl }</c> as the social initiate does.
        /// </summary>
        [HttpPost("signup-confirmations/{confirmationId}/switch-account")]
        [AllowAnonymous]
        public async Task<IActionResult> SwitchSsoSignupAccount([FromRoute] string confirmationId)
        {
            var outcome = await _signupConfirmations.SwitchAccountAsync(confirmationId, Request, Response);
            return outcome.IsSuccess ? outcome.Value! : SignupConfirmationFailure(outcome.Error, outcome.Message);
        }

        /// <summary>"Back to log in": drops the pause. Nothing was written, so there is nothing else to undo.</summary>
        [HttpDelete("signup-confirmations/{confirmationId}")]
        [AllowAnonymous]
        public async Task<IActionResult> CancelSsoSignupConfirmation([FromRoute] string confirmationId)
        {
            var outcome = await _signupConfirmations.CancelAsync(confirmationId, Request, Response);
            return outcome.IsSuccess ? NoContent() : SignupConfirmationFailure(outcome.Error, outcome.Message);
        }

        /// <summary>The OIDC <c>{ error, error_description }</c> shape, as the other /oidc endpoints answer.</summary>
        private ObjectResult SignupConfirmationFailure(SsoSignupConfirmationError error, string? message)
        {
            var (status, code, description) = error switch
            {
                SsoSignupConfirmationError.NotThisBrowser => (StatusCodes.Status403Forbidden, "signup_confirmation_invalid",
                    "This sign-up can only be finished in the browser it was started in."),
                SsoSignupConfirmationError.LoginNotAllowed => (StatusCodes.Status403Forbidden, LoginPolicyRules.Error,
                    message ?? "This sign-in method is not allowed."),
                SsoSignupConfirmationError.SignupDisabled => (StatusCodes.Status403Forbidden, "signup_disabled",
                    "No account exists for this email, and signing up with SSO is turned off. Contact your administrator to get access."),
                SsoSignupConfirmationError.OrganizationUnavailable => (StatusCodes.Status409Conflict,
                    Iam.DomainService.Utilities.IdpConstants.SignupOrganizationUnavailableError,
                    Iam.DomainService.Utilities.IdpConstants.SignupOrganizationUnavailableOidcMessage),
                SsoSignupConfirmationError.EmailNotAllowed => (StatusCodes.Status403Forbidden,
                    Iam.DomainService.Users.UserManagementMutationService.EmailNotAllowedError,
                    Iam.DomainService.Users.EmailDomainRules.TenantOnlyDomainsMessage),
                SsoSignupConfirmationError.OrganizationNameTaken => (StatusCodes.Status409Conflict, "organization_name_taken",
                    "An organization with this name already exists. Choose another name."),
                SsoSignupConfirmationError.UserInactive => (StatusCodes.Status403Forbidden, "user_inactive",
                    "This account is not active. Contact your administrator to get access."),
                SsoSignupConfirmationError.ProvisioningFailed => (StatusCodes.Status500InternalServerError, "user_provisioning_failed",
                    "Failed to create user account. Please try again."),
                SsoSignupConfirmationError.AccountLinkRequired => (StatusCodes.Status409Conflict,
                    Authentication.DomainService.OAuth.ExternalIdentityErrors.AccountLinkRequired,
                    Authentication.DomainService.OAuth.ExternalIdentityErrors.AccountLinkRequiredMessage),
                _ => (StatusCodes.Status400BadRequest, "signup_confirmation_expired",
                    "This sign-up has expired or was already finished. Start again from your application.")
            };

            return new ObjectResult(new { error = code, error_description = description }) { StatusCode = status };
        }

        #endregion

        #region SSO account link ("Confirm it's you")

        /// <summary>The JSON <c>status</c> when a JSON caller must open the account-link page.</summary>
        public const string AccountLinkRequiredStatus = "account_link_required";

        /// <summary>The JSON <c>status</c> when the account's second factor is the next step.</summary>
        public const string AccountLinkMfaRequiredStatus = "mfa_required";

        /// <summary>What the "Confirm it's you" page shows. Only the browser holding the link's cookie gets it.</summary>
        [HttpGet("account-links/{linkId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetSsoAccountLink([FromRoute] string linkId)
        {
            var outcome = await _accountLinks.GetAsync(linkId, Request);
            return outcome.IsSuccess ? Ok(outcome.Value) : AccountLinkFailure(outcome.Error, outcome.Message, outcome.RetryAfterSeconds);
        }

        /// <summary>
        /// Sends (or re-sends) a code to the account's email. Answers <c>{ sent: true, resend_after_seconds }</c>: the next
        /// send is refused with <c>resend_too_soon</c> until then.
        /// </summary>
        [HttpPost("account-links/{linkId}/code")]
        [AllowAnonymous]
        public async Task<IActionResult> SendSsoAccountLinkCode([FromRoute] string linkId)
        {
            var outcome = await _accountLinks.SendCodeAsync(linkId, Request);
            return outcome.IsSuccess
                ? Ok(new { sent = true, resend_after_seconds = Iam.DomainService.Utilities.IdpConstants.SsoAccountLinkResendCooldownSeconds })
                : AccountLinkFailure(outcome.Error, outcome.Message, outcome.RetryAfterSeconds);
        }

        /// <summary>
        /// The emailed code, the only proof the page takes. Answers <c>{ status: "mfa_required", mfa_type }</c> when the
        /// account's second factor is next, otherwise links and finishes the paused OIDC request (<c>{ redirect_uri }</c>
        /// or <c>{ success: true }</c>).
        /// </summary>
        [HttpPost("account-links/{linkId}/code/verify")]
        [AllowAnonymous]
        public async Task<IActionResult> VerifySsoAccountLinkCode([FromRoute] string linkId, [FromBody] SsoAccountLinkCodeRequest? request = null)
        {
            var outcome = await _accountLinks.VerifyCodeAsync(linkId, request?.Code, Request, Response);
            return await FinishAccountLinkStepAsync(outcome);
        }

        /// <summary>The account's second factor, after the email code. Links and finishes the OIDC request.</summary>
        [HttpPost("account-links/{linkId}/mfa")]
        [AllowAnonymous]
        public async Task<IActionResult> VerifySsoAccountLinkMfa([FromRoute] string linkId, [FromBody] SsoAccountLinkCodeRequest? request = null)
        {
            var outcome = await _accountLinks.VerifyMfaAsync(linkId, request?.Code, Request, Response);
            return await FinishAccountLinkStepAsync(outcome);
        }

        /// <summary>"Use a different Microsoft account": answers <c>{ authorizationUrl }</c> as the social initiate does.</summary>
        [HttpPost("account-links/{linkId}/switch-account")]
        [AllowAnonymous]
        public async Task<IActionResult> SwitchSsoAccountLinkAccount([FromRoute] string linkId)
        {
            var outcome = await _accountLinks.SwitchAccountAsync(linkId, Request, Response);
            return outcome.IsSuccess ? outcome.Value! : AccountLinkFailure(outcome.Error, outcome.Message, outcome.RetryAfterSeconds);
        }

        /// <summary>"Back to log in": drops the pause. Nothing was linked, so there is nothing else to undo.</summary>
        [HttpDelete("account-links/{linkId}")]
        [AllowAnonymous]
        public async Task<IActionResult> CancelSsoAccountLink([FromRoute] string linkId)
        {
            var outcome = await _accountLinks.CancelAsync(linkId, Request, Response);
            return outcome.IsSuccess ? NoContent() : AccountLinkFailure(outcome.Error, outcome.Message, outcome.RetryAfterSeconds);
        }

        private async Task<IActionResult> FinishAccountLinkStepAsync(SsoAccountLinkOutcome<SsoAccountLinkStep> outcome)
        {
            if (!outcome.IsSuccess)
            {
                return AccountLinkFailure(outcome.Error, outcome.Message, outcome.RetryAfterSeconds);
            }

            var step = outcome.Value!;
            if (step.RequiresMfa)
            {
                return Ok(new { status = AccountLinkMfaRequiredStatus, mfa_type = step.MfaType });
            }

            var context = step.Context!;
            return await _authorizationFlowService.AuthorizeAsync(
                context.ClientId,
                "code",
                context.RedirectUri,
                string.IsNullOrWhiteSpace(context.Scope) ? "openid profile email offline_access" : context.Scope!,
                context.State ?? string.Empty,
                context.Nonce ?? string.Empty,
                context.CodeChallenge ?? string.Empty,
                string.IsNullOrWhiteSpace(context.CodeChallengeMethod) ? "S256" : context.CodeChallengeMethod!,
                null,
                string.IsNullOrWhiteSpace(context.TenantId) ? "default" : context.TenantId,
                Request,
                Response,
                step.UserId,
                returnRedirectResponse: false,
                mfaCompleted: step.MfaCompleted,
                loginMethod: LoginMethods.Social);
        }

        /// <summary>The OIDC <c>{ error, error_description }</c> shape, as the other /oidc endpoints answer.</summary>
        private ObjectResult AccountLinkFailure(SsoAccountLinkError error, string? message, int? retryAfterSeconds)
        {
            var (status, code, description) = error switch
            {
                SsoAccountLinkError.NotThisBrowser => (StatusCodes.Status403Forbidden, "account_link_invalid",
                    "This sign-in can only be finished in the browser it was started in."),
                SsoAccountLinkError.LoginNotAllowed => (StatusCodes.Status403Forbidden, LoginPolicyRules.Error,
                    message ?? "This sign-in method is not allowed."),
                SsoAccountLinkError.UserInactive => (StatusCodes.Status403Forbidden, "user_inactive",
                    "This account is not active. Contact your administrator to get access."),
                SsoAccountLinkError.AccountLocked => (StatusCodes.Status423Locked, "account_locked",
                    "This account is temporarily locked after too many failed attempts. Try again later."),
                SsoAccountLinkError.InvalidCode => (StatusCodes.Status401Unauthorized, "invalid_code",
                    "The code is not correct."),
                SsoAccountLinkError.CodeExpired => (StatusCodes.Status400BadRequest, "code_expired",
                    "The code has expired. Send a new one."),
                SsoAccountLinkError.TooManyAttempts => (StatusCodes.Status429TooManyRequests, "too_many_attempts",
                    "Too many wrong codes. Send a new one."),
                SsoAccountLinkError.ResendTooSoon => (StatusCodes.Status429TooManyRequests, "resend_too_soon",
                    "Wait a moment before sending another code."),
                SsoAccountLinkError.ResendLimitReached => (StatusCodes.Status429TooManyRequests, "resend_limit_reached",
                    "No more codes can be sent for this sign-in. Start again from your application."),
                SsoAccountLinkError.WrongStep => (StatusCodes.Status409Conflict, "account_link_wrong_step",
                    "This step is not available right now."),
                SsoAccountLinkError.LinkedElsewhere => (StatusCodes.Status409Conflict,
                    Authentication.DomainService.OAuth.ExternalIdentityErrors.IdentityLinkedElsewhere,
                    Authentication.DomainService.OAuth.ExternalIdentityErrors.IdentityLinkedElsewhereMessage),
                SsoAccountLinkError.Failed => (StatusCodes.Status500InternalServerError, "server_error",
                    "Something went wrong. Please try again."),
                _ => (StatusCodes.Status400BadRequest, "account_link_expired",
                    "This sign-in has expired or was already finished. Start again from your application.")
            };

            object body = retryAfterSeconds is { } retryAfter
                ? new { error = code, error_description = description, retry_after_seconds = retryAfter }
                : new { error = code, error_description = description };
            return new ObjectResult(body) { StatusCode = status };
        }

        #endregion

        public class SelectAccountSelectionRequest
        {
            [JsonPropertyName("user_id")]
            public string? UserId { get; set; }

            [JsonPropertyName("tenant_id")]
            public string? TenantId { get; set; }
        }

        public class OidcLoginSelectAccountRequest
        {
            [JsonPropertyName("user_id")]
            public string? UserId { get; set; }

            [JsonPropertyName("tenant_id")]
            public string? TenantId { get; set; }

            [JsonPropertyName("client_id")]
            public string? ClientId { get; set; }

            [JsonPropertyName("redirect_uri")]
            public string? RedirectUri { get; set; }

            [JsonPropertyName("scope")]
            public string? Scope { get; set; }

            [JsonPropertyName("state")]
            public string? State { get; set; }

            [JsonPropertyName("nonce")]
            public string? Nonce { get; set; }

            [JsonPropertyName("code_challenge")]
            public string? CodeChallenge { get; set; }

            [JsonPropertyName("code_challenge_method")]
            public string? CodeChallengeMethod { get; set; }
        }
    }
}
