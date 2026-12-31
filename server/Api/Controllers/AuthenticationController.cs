using Authentication.DomainService.Authentication;
using Authentication.DomainService.EmailOtp;
using Authentication.DomainService.Utilities;
using Authentication.DomainService.Authentication.RequestModel;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.ResponseModel;
using Authentication.DomainService.Shared.Services;
using Iam.DomainService.Utilities;
using Blocks.Genesis;
using Iam.DomainService.Accounts;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.GrantExistence;
using Authentication.DomainService.SignupLinks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Blocks.Genesis.Entities.Iam;

namespace Api.Controllers;

/// <summary>
/// Authentication and Authorization Controller
/// 
/// Manages all authentication flows:
/// - Password-based authentication (embedded credentials)
/// - Social provider authentication (OAuth 2.0)
/// - OIDC federated identity (OpenID Connect 1.0)
/// 
/// All endpoints follow RESTful conventions with professional naming and comprehensive documentation.
/// </summary>
[ApiController]
[Route("auth")]   
public class AuthenticationController : ControllerBase // NOSONAR S6960 — already flagged on dev; #753 adds its routes here as its spec says, split tracked separately
{
    private readonly IAuthenticationService _authenticationService;
    private readonly IAccountService _accountService;
    private readonly IAuthenticationFlowService _authenticationFlowService;
    private readonly IAuthenticationConfigurationService _configurationService;
    private readonly IAuthenticationDomainService _authenticationDomainService;
    private readonly ISignupLinkRedemptionOrchestrator _signupLinkRedemption;
    private readonly IClientCredentialGrantGuard _clientCredentialGrant;

    public AuthenticationController(
        IAuthenticationService authenticationService,
        IAccountService accountService,
        IAuthenticationFlowService authenticationFlowService,
        IAuthenticationConfigurationService configurationService,
        IAuthenticationDomainService authenticationDomainService,
        ISignupLinkRedemptionOrchestrator signupLinkRedemption,
        IClientCredentialGrantGuard clientCredentialGrant
    )
    {
        _authenticationService = authenticationService;
        _accountService = accountService;
        _authenticationFlowService = authenticationFlowService;
        _configurationService= configurationService;
        _authenticationDomainService = authenticationDomainService;
        _signupLinkRedemption = signupLinkRedemption;
        _clientCredentialGrant = clientCredentialGrant;
    }

    /// <summary>
    /// Execute user registration (Sign Up)
    /// Creates new user account with provided credentials
    /// Issues access and refresh tokens on success
    /// </summary>
    [HttpPost("signup")]
    [AllowAnonymous]
    public async Task<IActionResult> ExecuteSignup([FromBody] SignupUserRequest request)
    {
        // This endpoint is anonymous, so it must never accept a caller's claim of an SSO identity:
        // an SSO signup here created an active, verified user for any email and could link a
        // caller-chosen external id to a pending account. SSO users are provisioned server-side
        // after a real provider callback (SsoUserProvisioningService), never from this body.
        if (request != null)
        {
            request.IsSsoSignup = false;
            request.Provider = null;
            request.ExternalUserId = null;
        }

        var result = await _accountService.SignupAccountAsync(request!);
        return result.IsSuccess ? Ok(result) : BadRequest(result);
    }

    #region Password Authentication

    /// <summary>
    /// Retrieve available login options (identity providers and their metadata)
    /// No authentication required - public discovery endpoint.
    /// client_id: the IAM login page's options for that OIDC client.
    /// oidcClientId (optional): an app's own login form, narrowed by its OIDC client's sign-in rules.
    /// </summary>
    [HttpGet("login-options")]
    [AllowAnonymous]
    public Task<IActionResult> RetrieveLoginOptions(
        [FromQuery(Name = "client_id")] string? clientId = null,
        [FromQuery(Name = "oidcClientId")] string? appClientId = null)
    {
        return _authenticationService.GetLoginOptionsAsync(clientId, appClientId);
    }

    /// <summary>
    /// The social provider entries that serve an email's domain, for the IAM login page's email step and
    /// apps' own login forms. No authentication required. The body is the only input (no query string):
    /// exactly one of email or domain, and at most one of client_id (the IAM login page's OIDC client) or
    /// oidcClientId (an app's own form). Always 200 with { method: "provider", providers: [ssoInfo items] }
    /// or { method: "password", providers: [] }; never reads accounts, never returns a domain list.
    /// </summary>
    [HttpPost("login-options/by-email")]
    [AllowAnonymous]
    public Task<IActionResult> RetrieveLoginOptionsByEmail(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] LoginOptionsByEmailRequest? request)
    {
        return _authenticationService.GetLoginOptionsByEmailAsync(request);
    }

    /// <summary>
    /// Execute password-based authentication (Embedded Login)
    /// Validates username and password against stored user account
    /// Issues access and refresh tokens on success
    /// </summary>
    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> ExecutePasswordLogin([FromBody] EmbeddedLoginRequest request)
    {
        var result = await _authenticationFlowService.ExecuteEmbeddedLoginAsync(request, Request);
        return await _authenticationService.BuildFlowResultAsync(result, HttpContext);
    }

    /// <summary>
    /// Email code (OTP) sign-up and sign-in, step 1: mails a 6-digit code when verifying could succeed and binds the
    /// challenge to this browser with an HttpOnly cookie. The answer is the same for every email: 200 with
    /// challengeId, expiresInSeconds (300) and resendAfterSeconds (60). Off until the project turns on
    /// isEmailOtpSignUpEnabled (iam/signup-settings) or allowEmailOtp (iam/login-policy).
    /// Errors (status codes and limits: README, "Email code (OTP) sign-up and sign-in"): invalid_request, captcha,
    /// login_method_not_allowed, otp_rate_limited, otp_unavailable.
    /// </summary>
    [HttpPost("otp/start")]
    [AllowAnonymous]
    public Task<IActionResult> StartEmailOtp(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] StartEmailOtpRequest? request,
        [FromServices] IEmailOtpFlowService emailOtp)
    {
        Response.Headers.CacheControl = "no-store";
        return emailOtp.StartAsync(request, HttpContext);
    }

    /// <summary>
    /// Email code step 1 again: a new code under the same challenge id, 60 s after the last send, from the browser
    /// that started it. The expiry and the wrong-code count do not reset. Errors as start, plus
    /// otp_challenge_invalid, otp_browser_mismatch and otp_resend_too_soon.
    /// </summary>
    [HttpPost("otp/resend")]
    [AllowAnonymous]
    public Task<IActionResult> ResendEmailOtp(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ResendEmailOtpRequest? request,
        [FromServices] IEmailOtpFlowService emailOtp)
    {
        Response.Headers.CacheControl = "no-store";
        return emailOtp.ResendAsync(request, HttpContext);
    }

    /// <summary>
    /// Email code step 2: { challengeId, code } from the browser that started it, or { mfaId, mfaCode, mfaType } to
    /// finish a second factor. Success and MFA-required answers are those of POST auth/login. A new email is signed
    /// up only here, after the code is proven.
    /// </summary>
    [HttpPost("otp/verify")]
    [AllowAnonymous]
    public Task<IActionResult> VerifyEmailOtp(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] VerifyEmailOtpRequest? request,
        [FromServices] IEmailOtpFlowService emailOtp)
    {
        Response.Headers.CacheControl = "no-store";
        return emailOtp.VerifyAsync(request, HttpContext);
    }

    /// <summary>
    /// Initiate account recovery (password reset flow).
    /// INVARIANT: This endpoint always returns <c>200 OK</c> with <c>IsSuccess = true</c>
    /// for any well-formed request, regardless of whether the account exists, is active,
    /// or has ever been registered. The actual reason (unknown email / inactive user /
    /// send failure) is audited server-side only and never exposed in the response.
    /// For unknown or inactive users, the service silently routes the request to an
    /// activation email instead of a reset email to prevent account enumeration.
    /// </summary>
    [HttpPost("recover")]
    [AllowAnonymous]
    public async Task<IActionResult> InitiateAccountRecovery([FromBody] RecoveryUserRequest request)
    {
        var result = await _accountService.RecoverAccountAsync(request);
        return result.IsSuccess ? Ok(result) : BadRequest(result);
    }

    /// <summary>
    /// Execute password reset with recovery token
    /// Validates token before allowing password change
    /// </summary>
    [HttpPost("reset-password")]
    [AllowAnonymous]
    public async Task<IActionResult> ExecutePasswordReset([FromBody] ResetPasswordRequest request)
    {
        var result = await _accountService.ResetAccountPasswordAsync(request);
        return result.IsSuccess ? Ok(result) : BadRequest(result);
    }

    /// <summary>
    /// Update password for authenticated user
    /// Requires current password for security validation
    /// </summary>
    [HttpPost("change-password", Name = "iam.account.change-password")]
    [ProtectedEndPoint("blocks-iam::auth::change-password")]
    [RootConsoleApi]
    public async Task<IActionResult> UpdatePassword([FromBody] ChangePasswordRequest request)
    {
        var result = await _accountService.ChangePasswordAsync(request);
        if (result.Errors.ContainsKey(Iam.DomainService.Accounts.AccountService.AccountLockedErrorKey))
        {
            return StatusCode(StatusCodes.Status423Locked, result);
        }
        return result.IsSuccess ? Ok(result) : BadRequest(result);
    }

    #endregion

    #region Account Activation

    /// <summary>
    /// Activate user account
    /// Validates activation code and marks account as active
    /// User can log in after successful activation
    /// </summary>
    /// <param name="command">Activation request with user email and verification code</param>
    /// <returns>Activation result with user details</returns>
    /// <response code="200">Account activated successfully</response>
    /// <response code="400">Invalid or expired activation code</response>
    [HttpPost("activate")]
    [AllowAnonymous]
    public async Task<IActionResult> Activate([FromBody] ActivateUserRequest command)
    {
        var result = await _accountService.ActivateAccountAsync(command);
        if (!result.IsSuccess)
        {
            return BadRequest(result);
        }

        // Signup-link activation keys come back with where to go next: an OIDC link's authorize
        // URL into its client, or an embedded link's session when the configuration asks for one.
        var signedIn = await _signupLinkRedemption.CompleteActivationAsync(command?.Code, Request, Response);
        if (signedIn == null)
        {
            return Ok(result);
        }

        // Additive: the activation fields every existing caller reads stay exactly where they
        // were, and the link's fields are layered on top. A non-200 (an MFA challenge) is
        // returned untouched, because it is not an activation response at all.
        if (signedIn is ObjectResult { Value: Dictionary<string, object?> tokens } ok
            && (ok.StatusCode ?? StatusCodes.Status200OK) == StatusCodes.Status200OK)
        {
            tokens["isSuccess"] = result.IsSuccess;
            tokens["itemId"] = result.ItemId;
            return Ok(tokens);
        }

        return signedIn;
    }

    /// <summary>
    /// Resend account activation email
    /// Generates new activation code and sends to user's email
    /// Use if user did not receive initial activation email
    /// </summary>
    /// <param name="command">Request with user email to resend activation</param>
    /// <returns>Activation code send result</returns>
    /// <response code="200">Activation email resent successfully</response>
    /// <response code="400">User not found or already activated</response>
    [HttpPost("resend-activation")]
    [ProtectedEndPoint("blocks-iam::auth::resend-activation")]
    public async Task<IActionResult> ResendActivation([FromBody] ResendActivationRequest command)
    {
        var result = await _accountService.ResendActivationAsync(command);
        if (AccessGrantErrors.IsGrantNotAllowed(result.Errors))
        {
            return StatusCode(StatusCodes.Status403Forbidden, result);
        }

        return result.IsSuccess ? Ok(result) : BadRequest(result);
    }

    /// <summary>
    /// Validate account activation code
    /// Checks if activation code is valid without activating account
    /// Use to verify code before user interaction
    /// </summary>
    /// <param name="command">Request with email and activation code</param>
    /// <returns>Validation result carrying the code's status</returns>
    /// <response code="200">Status of the code: Valid, Expired, AlreadyActivated or Invalid</response>
    [HttpPost("validate-activation")]
    [AllowAnonymous]
    public async Task<IActionResult> ValidateActivationCode([FromBody] ValidateActivationCodeRequest command)
    {
        // Always 200: the caller asked what a code is, and "expired" or "already activated" is an
        // answer, not a failed request. A non-2xx costs the client the body -- the status and the
        // user id it needs to offer a resend -- and leaves it with nothing but "invalid".
        // IsSuccess still marks a usable code, so callers reading that are unaffected.
        var result = await _accountService.ValidateAccountActivationCodeAsync(command);
        return Ok(result);
    }

    #endregion

    #region Social Provider Authentication (OAuth 2.0)

    /// <summary>
    /// Initiate social provider authentication (OAuth 2.0 Authorization Code Flow)
    /// Generates PKCE code challenge and state parameter
    /// Returns authorization URL to redirect user to social provider
    /// RFC 6749: OAuth 2.0 Framework | RFC 7636: PKCE
    /// </summary>
    [HttpGet("social/initiate")]
    [AllowAnonymous]
    public Task<IActionResult> InitiateSocialAuthentication(
        [FromQuery] string clientId,
        [FromQuery] string redirectUri,
        [FromQuery(Name = "oidcClientId")] string? appClientId = null)
    {
        return _authenticationService.GetSocialAuthorizationUrlAsync(clientId, redirectUri, appClientId);
    }

    /// <summary>
    /// Initiate social provider authentication from a JSON body: the GET's checks, errors and response
    /// ({ authorizationUrl, requirePkce }), plus an optional loginHint (a valid email) and prompt
    /// ("select_account"), appended for Google and Microsoft. clientId and redirectUri are required.
    /// </summary>
    [HttpPost("social/initiate")]
    [AllowAnonymous]
    public Task<IActionResult> InitiateSocialAuthenticationWithHint([FromBody] InitiateSocialAuthenticationRequest request)
    {
        return _authenticationService.InitiateSocialAuthenticationAsync(request);
    }

    /// <summary>
    /// Social provider callback handler (API Pattern)
    /// Receives authorization code from social provider via POST body
    /// Exchanges code for tokens, validates JWT, creates/updates user
    /// Sets secure HTTP-only cookie with tokens
    /// Endpoint:
    /// - POST /social/callback with request body
    /// RFC 6749: OAuth 2.0 | RFC 3986: OpenID Connect | RFC 7519: JWT
    /// </summary>
    [HttpPost("social/callback")]
    [AllowAnonymous]
    public async Task<IActionResult> HandleSocialCallback([FromBody] SocialLoginRequest request)
    {
        var result = await _authenticationFlowService.ExecuteSocialLoginAsync(request, Request);

        return await _authenticationService.BuildFlowResultAsync(result, HttpContext);
    }

    #endregion


    #region Token & Session Management

    /// <summary>
    /// Refresh access token using refresh token
    /// Validates refresh token and issues new tokens
    /// Maintains session continuity without re-authentication
    /// RFC 6749: OAuth 2.0 Refresh Token Grant
    /// </summary>
    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> RefreshAccessToken([FromBody] RefreshRequest request)
    {
        return await _authenticationFlowService.ExecuteRefreshAsync(request, User, Request, Response);
    }

    /// <summary>
    /// Execute user logout
    /// Revokes refresh token, invalidates session, clears cookies
    /// </summary>
    [HttpPost("logout")]
    [Authorize]
    [RootConsoleApi]
    [EnvironmentExitApi]
    public async Task<IActionResult> ExecuteLogout([FromBody] LogoutRequest request)
    {
        var result = await _authenticationService.ExecuteLogoutAsync(request ?? new LogoutRequest(), HttpContext);

        if (!string.IsNullOrWhiteSpace(result.Error))
        {
            return BadRequest(new
            {
                error = result.Error,
                error_description = result.ErrorDescription
            });
        }

        if (result.StatusCode != StatusCodes.Status200OK && result.LogoutResponse is not null)
        {
            return BadRequest(result.LogoutResponse);
        }

        await _signupLinkRedemption.EndLinkSessionAsync(Request, Response);
        return Ok(result.LogoutResponse);
    }

    /// <summary>
    /// Switch organization context (Multi-tenant Organization Switching)
    /// Authenticated user switches to different organization
    /// Reissues tokens with new organization context
    /// Needs the session's refresh token: refresh_token in the body, otherwise the session cookie.
    /// Without either, or when it is no longer valid, the answer is 401 session_expired.
    /// The new tokens are set as cookies when possible, otherwise returned in the body.
    /// </summary>
    [HttpPost("switch-org")]
    [Authorize]
    public async Task<IActionResult> SwitchOrganizationContext([FromBody] SwitchOrganizationRequest request)
    {
        var result = await _authenticationFlowService.ExecuteSwitchOrganizationAsync(request, User, Request);
        return await _authenticationService.BuildFlowResultAsync(result, HttpContext);
    }

    // <summary>
    /// Initiate user impersonation (Administrator Feature)
    /// Allows admins to impersonate users for support/debugging
    /// All actions audited and linked back to admin
    /// Requires admin role - cannot impersonate other admins
    /// </summary>
    [HttpPost("impersonate")]
    [Authorize]
    [RootConsoleApi]
    public async Task<IActionResult> InitiateImpersonation([FromBody] ImpersonateRequest request)
    {
        // Reset BlocksContext to original tenant context in case this impersonation request is coming from an existing impersonation session (organization switch or tenant switch within impersonation), we want to validate permissions and issue tokens based on the original/root tenant context and not the current impersonated context
        DomainResolver.ResetToOriginalBlocksContextForImpersonation();
        return await _authenticationFlowService.ExecuteImpersonateAsync(request, Request, Response);
    }

    /// <summary>
    /// Stop user impersonation (Revert to Original Admin)
    /// Admin stops impersonating user and reverts to original context
    /// </summary>
    [HttpPost("impersonation/stop")]
    [Authorize]
    [EnvironmentExitApi]
    public async Task<IActionResult> StopImpersonation([FromBody] StopImpersonationRequest request)
    {
        // Reset BlocksContext to original tenant context in case this impersonation request is coming from an existing impersonation session (organization switch or tenant switch within impersonation), we want to validate permissions and issue tokens based on the original/root tenant context and not the current impersonated context
        if (!BlocksContext.GetContext().Impersonated)
        {
            return BadRequest(new StopImpersonationResponse
            {
                error = "Not_allowed"
            });
        }

        DomainResolver.ResetToOriginalBlocksContextForImpersonation();
        return await _authenticationFlowService.ExecuteStopImpersonationAsync(request, Request, Response);
    }

    [HttpPost("impersonation/status")]
    [Authorize]
    [RootConsoleApi]
    [EnvironmentExitApi]
    public async Task<IActionResult> GetImpersonationStatus()
    {
        var blocksContext = BlocksContext.GetContext();

        return Ok(new
        {
            Impersonated = blocksContext.Impersonated,
            OriginalTenantId = blocksContext.OriginalTenantId,
            ImpersonatedTenantId = blocksContext.TenantId
        });
    }


    /// <summary>
    /// Execute global logout across all sessions (Logout All Devices)
    /// Revokes all refresh tokens for user across all devices
    /// User must re-authenticate on all devices
    /// Optionally triggers backchannel logout notifications
    /// </summary>
    [HttpPost("logout-all")]
    [Authorize]
    [RootConsoleApi]
    public async Task<IActionResult> ExecuteGlobalLogout([FromBody] LogoutAllRequest? request = null)
    {
        request ??= new LogoutAllRequest();
        var logoutAllResult = await _authenticationService.LogoutAll(Request);
        if (!logoutAllResult.IsSuccess)
        {
            return BadRequest(new
            {
                IsSuccess = false,
                Message = "Service logout-all failed"
            });
        }

        _authenticationService.DeleteCookie(Request);

        var shouldClearIdpSessionCookie = await _authenticationService.UpdateIdpSessionForLogoutAsync(
            HttpContext,
            User,
            isGlobalLogout: true,
            logoutAllResult.IdpSessionIds);
        if (shouldClearIdpSessionCookie)
        {
            _authenticationService.ClearIdpSessionCookie(Response);
        }

        var backchannelSuccess = true;
        if (request.UseBackchannel)
        {
            backchannelSuccess = await _authenticationService.TriggerBackchannelLogoutAllAsync(Request);
        }

        await _signupLinkRedemption.EndLinkSessionAsync(Request, Response);
        return Ok(new
        {
            IsSuccess = true,
            ServiceLoggedOut = true,
            SessionLoggedOut = true,
            BackchannelTriggered = request.UseBackchannel,
            BackchannelSuccess = backchannelSuccess
        });
    }

    #endregion

    #region User Information & Discovery

    /// <summary>
    /// Retrieve authenticated user information for Blocks apps.
    /// Returns sub, name, preferred_username and email plus the Blocks claims (tenant, organization,
    /// roles, permissions). Third-party relying parties use the standard GET/POST auth/userinfo.
    /// </summary>
    [HttpGet("me")]
    [Authorize]
    [RootConsoleApi]
    [EnvironmentExitApi]
    public async Task<IActionResult> RetrieveUserInformation()
    {
        var (isValid, userInfo) = await _authenticationService.BuildOidcUserInfoAsync(User);
        if (!isValid)
        {
            return Unauthorized(new { error = "invalid_token", error_description = "Missing required 'sub' claim in token" });
        }

        return Ok(userInfo);
    }

    /// <summary>
    /// OpenID Connect UserInfo endpoint (OpenID Connect Core 1.0 §5.3), the URL discovery advertises
    /// as userinfo_endpoint. Accepts GET and POST with a Bearer access token and returns standard
    /// claims only (sub, profile and email claims); Blocks-specific data stays on GET auth/me.
    /// </summary>
    [HttpGet("userinfo")]
    [HttpPost("userinfo")]
    [Authorize]
    [Produces("application/json")]
    public async Task<IActionResult> GetOidcUserInfo()
    {
        var userInfo = await _authenticationService.BuildStandardOidcUserInfoAsync(User);
        if (userInfo == null)
        {
            const string description = "The access token does not identify a user";
            // RFC 6750 §3, as OpenID Connect Core 1.0 §5.3.3 requires for UserInfo errors.
            Response.Headers.WWWAuthenticate = $"Bearer error=\"invalid_token\", error_description=\"{description}\"";
            return Unauthorized(new { error = "invalid_token", error_description = description });
        }

        return Ok(userInfo);
    }

    #endregion

    #region Identity Provider Management (CRUD)

    /// <summary>
    /// Create identity provider configuration
    /// Registers new OAuth 2.0 / OIDC provider for tenant
    /// Validates configuration and tests JWKS endpoint
    /// Requires authorization (admin role)
    /// </summary>
    [HttpPost("identity-providers")]
    [ProtectedEndPoint("blocks-iam::auth::mutate-identity-providers")]
    public async Task<IActionResult> CreateIdentityProvider(
        [FromBody] SaveIdentityProviderRequest request,
        [FromServices] Iam.DomainService.Billing.IIamBillingGuard? billingGuard = null)
    {
        if (request == null)
        {
            return BadRequest(new { error = "invalid_payload", message = "Request body is required." });
        }

        // A new SSO provider may be a plan feature: billing decides (iam.identity-provider.create); 403 when refused.
        if (billingGuard is not null)
        {
            var billing = await billingGuard.CheckAsync(null, Iam.DomainService.Billing.BillingOperations.IdentityProviderCreate);
            if (billing.IsDenied)
            {
                return StatusCode(StatusCodes.Status403Forbidden, Iam.DomainService.Billing.BillingRefusals.Response(billing.Refusal!));
            }
        }

        var result = await _authenticationService.CreateIdentityProviderAsync(request);
        return result.IsSuccess ? Ok(result) : BadRequest(result);
    }

    [HttpGet("identity-providers")]
    [ProtectedEndPoint("blocks-iam::auth::identity-providers")]
    public async Task<IActionResult> GetAllIdentityProviders()
    {
        var providers = await _authenticationService.GetAllIdentityProvidersAsync();
        return Ok(new { data = providers, isSuccess = true });
    }

    /// <summary>
    /// Get identity provider by ID
    /// Retrieves specific provider configuration
    /// Does NOT return sensitive credentials (client_secret, private key)
    /// </summary>
    [HttpGet("identity-providers/{id}")]
    [ProtectedEndPoint("blocks-iam::auth::identity-providers")]
    public async Task<IActionResult> GetIdentityProviderById([FromRoute] string id)
    {
        var provider = await _authenticationService.GetIdentityProviderByIdAsync(id);
        if (provider == null)
            return NotFound(new { isSuccess = false, message = "Provider not found" });

        return Ok(new { data = provider, isSuccess = true });
    }

    /// <summary>
    /// Update identity provider configuration
    /// Modifies existing provider settings (partial merge; null fields are left unchanged).
    /// Provider, ProviderType, Protocol and ClientId are immutable and must echo the existing value if supplied.
    /// </summary>
    [HttpPut("identity-providers/{id}")]
    [ProtectedEndPoint("blocks-iam::auth::mutate-identity-providers")]
    public async Task<IActionResult> UpdateIdentityProvider([FromRoute] string id, [FromBody] UpdateIdentityProviderRequest request)
    {
        if (request == null)
        {
            return BadRequest(new { error = "invalid_payload", message = "Request body is required." });
        }

        var result = await _authenticationService.UpdateIdentityProviderAsync(id, request);
        return result.IsSuccess ? Ok(result) : BadRequest(result);
    }

    /// <summary>
    /// Delete identity provider configuration
    /// Removes the provider and cascades to delete the related OIDC client registration (if any).
    /// Deletion is irreversible.
    /// </summary>
    [HttpDelete("identity-providers/{id}")]
    [ProtectedEndPoint("blocks-iam::auth::mutate-identity-providers")]
    public async Task<IActionResult> DeleteIdentityProvider([FromRoute] string id)
    {
        var result = await _authenticationService.DeleteIdentityProviderAsync(id);
        return result.IsSuccess ? Ok(result) : BadRequest(result);
    }

    /// <summary>
    /// Enable or disable identity provider
    /// Toggles provider activation status without deleting configuration
    /// Preferred over deletion for temporary disabling
    /// </summary>
    [HttpPatch("identity-providers/{id}/status")]
    [ProtectedEndPoint("blocks-iam::auth::mutate-identity-providers")]
    public async Task<IActionResult> UpdateIdentityProviderStatus([FromRoute] string id, [FromBody] UpdateStatusRequest request)
    {
        var result = await _authenticationService.UpdateIdentityProviderStatusAsync(id, request.IsActive);
        return result.IsSuccess ? Ok(result) : BadRequest(result);
    }

    #endregion

    [HttpGet("config")]
    [ProtectedEndPoint("blocks-iam::auth::identity-config")]
    public async Task<IActionResult> GetAuthenticationConfiguration()
    {
        return await _configurationService.GetAuthenticationConfigAsync();
    }

    [HttpPost("config")]
    [ProtectedEndPoint("blocks-iam::auth::mutate-identity-config")]
    public async Task<ActionResult<BaseResponse>> UpdateAuthenticationConfiguration([FromBody] UpdateAuthenticationConfigurationRequest configuration)
    {
        var result = await _configurationService.UpdateAuthenticationConfigAsync(configuration);

        // The other failures keep answering 200 with isSuccess false, which existing callers read.
        return TokenLifetimeOrder.IsProjectLifetimeError(result.Errors) ? BadRequest(result) : result;
    }

    #region Client Credential Management

    [HttpPost("client-credentials")]
    [ProtectedEndPoint("blocks-iam::auth::mutate-client-credentials")]
    public async Task<ActionResult<SaveClientCredentialResponse>> SaveClientCredential([FromBody] SaveClientCredentialRequest request)
    {
        if (!await _clientCredentialGrant.MaySaveAsync(request).ConfigureAwait(false))
        {
            return GrantNotAllowed(new SaveClientCredentialResponse());
        }

        var result = await _authenticationDomainService.SaveClientCredentialAsync(request);

        // The other failures keep answering 200 with isSuccess false, which existing callers read.
        if (result.Errors?.ContainsKey(AuthenticationDomainService.ErrorImmutableField) == true
            || GrantExistenceErrors.IsUnknownGrant(result.Errors))
        {
            return BadRequest(result);
        }

        return result;
    }

    [HttpPost("client-credentials/{id}/rotate-secret")]
    [ProtectedEndPoint("blocks-iam::auth::mutate-client-credentials")]
    public async Task<ActionResult<RotateClientCredentialSecretResponse>> RotateClientCredentialSecret([FromRoute] string id)
    {
        if (!await _clientCredentialGrant.MayChangeAsync(id).ConfigureAwait(false))
        {
            return GrantNotAllowed(new RotateClientCredentialSecretResponse());
        }

        return await _authenticationDomainService.RotateClientCredentialSecretAsync(id);
    }

    [HttpDelete("client-credentials/{id}")]
    [ProtectedEndPoint("blocks-iam::auth::mutate-client-credentials")]
    public async Task<ActionResult<BaseResponse>> DeleteClientCredential([FromRoute] string id)
    {
        if (!await _clientCredentialGrant.MayChangeAsync(id).ConfigureAwait(false))
        {
            return GrantNotAllowed(new BaseResponse());
        }

        return await _authenticationDomainService.DeleteClientCredentialAsync(new DeleteClientCredentialRequest
        {
            ItemId = id
        });
    }

    /// <summary>
    /// A access grant refusal (R8): 403 with the generic error, in the response shape
    /// the endpoint always returns.
    /// </summary>
    private ObjectResult GrantNotAllowed(BaseResponse response)
    {
        response.IsSuccess = false;
        response.Errors = AccessGrantErrors.Create();
        return StatusCode(StatusCodes.Status403Forbidden, response);
    }

    [HttpGet("client-credentials")]
    [ProtectedEndPoint("blocks-iam::auth::client-credentials")]
    public async Task<List<ClientCredential>> GetClientCredentials()
    {
        // Through the domain service rather than the repository, because that is where the
        // caller's organization scope is applied.
        return await _authenticationDomainService.GetClientCredentialsAsync(new GetAllClientCredentialsRequest());
    }

    #endregion

}
