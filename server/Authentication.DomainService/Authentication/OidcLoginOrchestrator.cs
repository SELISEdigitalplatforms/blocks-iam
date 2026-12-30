using Authentication.DomainService.Authentication.EmailDomainRouting;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.Entities;
using Iam.DomainService.Utilities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Dtos;
using Blocks.Genesis;
using Iam.DomainService.Entities;
using Iam.DomainService.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Mfa.DomainService.Entities;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using System.Text.Json;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Accounts;

namespace Authentication.DomainService.Authentication
{
    /// <summary>
    /// Orchestrates the OIDC headless login flow:
    /// social provider redirect → MFA challenge/completion → password captcha/MFA → call <see cref="OidcAuthorizationEndpoint.AuthorizeAsync"/>.
    /// Extracted from <c>AuthorizationFlowService.ExecuteOidcLoginAsync</c> to shrink the orchestrator.
    /// </summary>
    public sealed class OidcLoginOrchestrator
    {
        private const string DefaultScope = "openid profile email offline_access";
        private const string ErrorInvalidRequest = "invalid_request";
        private const string ErrorInvalidClient = "invalid_client";

        /// <summary>
        /// Falls back to the default scope when the caller supplies none.
        ///
        /// Deliberately whitespace-aware rather than a null check: the login form posts
        /// `scope: ""` when it has no scope in the URL, and an empty string slips past `??`
        /// only to be rejected downstream by OidcAuthRequestValidator as "scope is
        /// required". That happens whenever the login page is reached other than through a
        /// full authorize request — e.g. the "log in" link on an activation email.
        /// </summary>
        private static string ResolveScope(string? scope) =>
            string.IsNullOrWhiteSpace(scope) ? DefaultScope : scope;

        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly IMfaChallengeIssuer _mfaChallengeIssuer;
        private readonly IAuthenticationService _authenticationService;
        private readonly ITenants _tenants;
        private readonly ICacheClient _cacheClient;
        private readonly IUserRepository _userRepository;
        private readonly PasswordHasher _passwordHasher;
        private readonly OidcLoginAuditWriter _auditWriter;
        private readonly OidcCaptchaEvaluator _captchaEvaluator;
        private readonly OidcAuthorizationEndpoint _authorizationEndpoint;
        private readonly ILogger<OidcLoginOrchestrator> _logger;
        private readonly IAccountService? _accountService;
        private readonly IAuthenticationDomainService? _authenticationDomainService;

        private readonly IMfaAttemptGate _mfaAttemptGate;
        private readonly ILoginPolicyService _loginPolicy;

        public OidcLoginOrchestrator( // NOSONAR S107 — already 14 dependencies on dev; #781 adds the optional lock-notice pair (account service, device detector) its spec requires
            IAuthenticationRepository authenticationRepository,
            IMfaChallengeIssuer mfaChallengeIssuer,
            IAuthenticationService authenticationService,
            ITenants tenants,
            ICacheClient cacheClient,
            IUserRepository userRepository,
            PasswordHasher passwordHasher,
            OidcLoginAuditWriter auditWriter,
            OidcCaptchaEvaluator captchaEvaluator,
            OidcAuthorizationEndpoint authorizationEndpoint,
            ILogger<OidcLoginOrchestrator> logger,
            ILoginPolicyService loginPolicy,
            IMfaAttemptGate? mfaAttemptGate = null,
            IAccountService? accountService = null,
            IAuthenticationDomainService? authenticationDomainService = null)
        {
            _accountService = accountService;
            _authenticationDomainService = authenticationDomainService;
            _loginPolicy = loginPolicy;
            _authenticationRepository = authenticationRepository;
            _mfaAttemptGate = mfaAttemptGate ?? new MfaAttemptGate(authenticationRepository, accountService);
            _mfaChallengeIssuer = mfaChallengeIssuer;
            _authenticationService = authenticationService;
            _tenants = tenants;
            _cacheClient = cacheClient;
            _userRepository = userRepository;
            _passwordHasher = passwordHasher;
            _auditWriter = auditWriter;
            _captchaEvaluator = captchaEvaluator;
            _authorizationEndpoint = authorizationEndpoint;
            _logger = logger;
        }

        public async Task<IActionResult> ExecuteAsync(OidcLoginRequest request, HttpRequest httpRequest, HttpResponse httpResponse)
        {
            if (!string.IsNullOrWhiteSpace(request.ProviderClientId))
            {
                return await InitiateSocialLoginAsync(request);
            }

            if (!string.IsNullOrWhiteSpace(request.MfaId) || !string.IsNullOrWhiteSpace(request.MfaCode))
            {
                return await CompleteMfaLoginAsync(request, httpRequest, httpResponse);
            }

            return await ExecutePasswordLoginAsync(request, httpRequest);
        }

        private async Task<IActionResult> InitiateSocialLoginAsync(OidcLoginRequest request)
        {
            // Checked before the context is cached or any provider is read.
            if (!LoginHintRules.IsValidHint(request.LoginHint))
            {
                return new BadRequestObjectResult(new
                {
                    error = LoginHintRules.InvalidRequest,
                    error_description = LoginHintRules.InvalidOidcLoginHintMessage
                });
            }

            // The cached pair later drives the social callback's routing, so it is checked before
            // anything is cached or any provider is asked.
            var (clientError, _) = await CheckClientAsync(request.ClientId, request.RedirectUri);
            if (clientError != null)
            {
                return clientError;
            }

            var oidcState = Guid.NewGuid().ToString("n");
            var contextKey = $"oidc_context:{oidcState}";
            var contextValue = JsonSerializer.Serialize(new OidcContext
            {
                ClientId = request.ClientId ?? string.Empty,
                ProviderClientId = request.ProviderClientId ?? string.Empty,
                State = request.State ?? string.Empty,
                RedirectUri = request.RedirectUri ?? string.Empty,
                ProviderRedirectUri = request.ProviderRedirectUri ?? string.Empty,
                Scope = request.Scope,
                Nonce = request.Nonce,
                CodeChallenge = request.CodeChallenge,
                CodeChallengeMethod = request.CodeChallengeMethod,
                TenantId = request.TenantId,
                CreatedAt = DateTime.UtcNow,
                Intent = SsoSignInIntent.Normalize(request.Intent),
                LoginHint = LoginHintRules.IsAbsent(request.LoginHint) ? null : request.LoginHint
            });
            await _cacheClient.AddStringValueAsync(contextKey, contextValue, IdpConstants.OidcAuthorizationCodeCacheTtlSeconds);

            return await _authenticationService.GetOidcSocialAuthorizationUrlAsync(request.ProviderClientId, oidcState, request.ProviderRedirectUri ?? string.Empty);
        }

        private async Task<IActionResult> ExecutePasswordLoginAsync(OidcLoginRequest request, HttpRequest httpRequest)
        {
            var (inputError, user, tenant, requestedTenantId) = await ValidateInputsAsync(request);
            if (inputError != null)
            {
                return inputError;
            }

            // No usable account (unknown, pending, disabled, unverified): one dummy-hash check and the
            // wrong-password answer. No state is read or written for the name.
            if (user == null)
            {
                UnknownUserLoginGuard.VerifyAgainstDummy(request.Password, tenant?.TenantSalt);
                return InvalidCredentials();
            }

            // Hidden lock: one hash check against the stored hash (result ignored), nothing reserved or
            // counted, the locked audit, and the wrong-password answer, even for the right password.
            if (user.LockoutUntilUtc.HasValue && user.LockoutUntilUtc.Value > DateTime.UtcNow)
            {
                VerifyPassword(request, user, tenant);
                return await AccountLockedAsync(request, user, httpRequest);
            }

            // Reserve the password check atomically before BCrypt (see PasswordCredentialVerifier):
            // parallel requests share the stale user read above.
            var authConfiguration = await _authenticationRepository.GetAuthenticationConfigurationAsync() ?? new IdentityConfiguration();
            var reserved = await _authenticationRepository.TryReserveLoginAttemptAsync(
                user.ItemId, authConfiguration.GetNumberOfWrongAttemptsToLockTheAccount, DateTime.UtcNow);
            if (reserved == null)
            {
                VerifyPassword(request, user, tenant);
                return await AccountLockedAsync(request, user, httpRequest);
            }

            if (!VerifyPassword(request, user, tenant))
            {
                return await HandleInvalidPasswordAsync(request, user, reserved, authConfiguration, httpRequest);
            }

            if (!await _authenticationRepository.ReleaseLoginAttemptAsync(user.ItemId, DateTime.UtcNow))
            {
                return await AccountLockedAsync(request, user, httpRequest);
            }

            if (await _mfaChallengeIssuer.IsRequiredAsync(user!))
            {
                return await StartMfaChallengeAsync(user!, request, requestedTenantId);
            }

            await ResetAuthFailureCountersAsync(user!);

            var authorizeResult = await _authorizationEndpoint.AuthorizeAsync(
                request.ClientId ?? string.Empty,
                "code",
                request.RedirectUri ?? string.Empty,
                ResolveScope(request.Scope),
                request.State ?? string.Empty,
                request.Nonce ?? string.Empty,
                request.CodeChallenge ?? string.Empty,
                request.CodeChallengeMethod ?? IdpConstants.PkceMethodS256,
                null,
                requestedTenantId ?? string.Empty,
                httpRequest.HttpContext.Request,
                httpRequest.HttpContext.Response,
                user!.ItemId,
                false,
                mfaCompleted: false,
                loginMethod: LoginMethods.Password);

            return await AuditLoginSuccessUnlessRefusedAsync(authorizeResult, () => _auditWriter.WriteAsync(request, user!, httpRequest, LoginAuditEvents.LoginSuccess, LoginAuditEvents.OidcLoginSuccess));
        }

        /// <summary>
        /// The client check every branch of this endpoint runs before it reads a user, checks a
        /// captcha, password or code, counts an attempt, writes an audit event or the cache, or asks a
        /// provider: a client id, a redirect_uri unless the client is a usable device-flow client
        /// (RFC 8628 clients have none), a usable client, and a non-blank redirect_uri that is
        /// registered for it exactly. Returns the client when every check passes.
        /// </summary>
        private async Task<(IActionResult? Error, OidcClientRegistration? Client)> CheckClientAsync(string? clientId, string? redirectUri)
        {
            if (string.IsNullOrWhiteSpace(clientId))
            {
                return (new BadRequestObjectResult(new { error = ErrorInvalidClient, error_description = "client_id is required" }), null);
            }

            var oidcClient = await _authenticationRepository.GetOidcClientRegistrationAsync(clientId);
            var usable = RegisteredRedirectUris.IsUsable(oidcClient);

            // Checked ahead of "client not found" (the precedence this endpoint has always had), so an
            // unknown client without an address still gets the redirect_uri answer.
            if (string.IsNullOrWhiteSpace(redirectUri) && !(usable && oidcClient.IsDeviceFlowClient))
            {
                return (new BadRequestObjectResult(new { error = ErrorInvalidRequest, error_description = "redirect_uri is required" }), null);
            }

            // An inactive client gets the same answer as an unknown one.
            if (!usable)
            {
                return (new BadRequestObjectResult(new { error = ErrorInvalidClient, error_description = $"OIDC client '{clientId}' not found or not configured in the tenant resolved from the request" }), null);
            }

            // Every client, device flow included: a non-blank address must be registered.
            if (!string.IsNullOrWhiteSpace(redirectUri) && !RegisteredRedirectUris.IsRegistered(oidcClient, redirectUri))
            {
                _logger.LogWarning("Invalid redirect_uri rejected for OIDC client {ClientId}", RegisteredRedirectUris.ForLog(clientId));
                return (new BadRequestObjectResult(new { error = ErrorInvalidRequest, error_description = "Invalid redirect_uri" }), null);
            }

            return (null, oidcClient);
        }

        private async Task<(IActionResult? Error, User? User, Tenant? Tenant, string? RequestedTenantId)> ValidateInputsAsync(OidcLoginRequest request)
        {
            var (clientError, oidcClient) = await CheckClientAsync(request.ClientId, request.RedirectUri);
            if (clientError != null)
            {
                return (clientError, null, null, null);
            }

            if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
            {
                return (new BadRequestObjectResult(new { error = ErrorInvalidRequest, error_description = "username and password are required" }), null, null, null);
            }

            // Tenant login policy, before any user lookup or password check.
            var policy = await _loginPolicy.CheckAsync(LoginChannel.Oidc, LoginMethods.Password, oidcClient);
            if (!policy.IsAllowed)
            {
                return (LoginNotAllowed(policy), null, null, null);
            }

            // Captcha on every attempt when the tenant enforces it. The user is not read before it passes.
            var captchaResult = await _captchaEvaluator.EvaluateAsync(request.CaptchaCode);
            if (captchaResult.Required)
            {
                return (OidcCaptchaEvaluator.BuildResult(captchaResult), null, null, null);
            }

            var user = await _authenticationRepository.GetUserByUsernameAsync(request.Username);
            var tenant = _tenants.GetTenantByID(request.TenantId);

            // No usable account (unknown, pending, disabled): no error here, a null user. The
            // caller answers it like a wrong password on a real account.
            if (user == null || !user.Active || !user.IsVerified)
            {
                return (null, null, tenant, request.TenantId);
            }

            return (null, user, tenant, request.TenantId);
        }

        /// <summary>The one answer of every failed password sign-in on this endpoint.</summary>
        private static IActionResult InvalidCredentials() =>
            new UnauthorizedObjectResult(new { error = "invalid_credentials" });

        private bool VerifyPassword(OidcLoginRequest request, User user, Tenant? tenant)
        {
            try
            {
                return _passwordHasher.Verify(request.Password, user.Password ?? string.Empty, tenant?.TenantSalt);
            }
            catch
            {
                return false;
            }
        }

        private async Task<IActionResult> HandleInvalidPasswordAsync(
            OidcLoginRequest request, User user, User reserved, IdentityConfiguration authConfiguration, HttpRequest httpRequest)
        {
            // The attempt is already counted by the reservation; only the one that took the last slot can lock.
            var threshold = authConfiguration.GetNumberOfWrongAttemptsToLockTheAccount;
            var lockedUser = reserved.FailedLoginCount >= threshold
                ? await _authenticationRepository.LockAccountIfLoginThresholdReachedAsync(
                    user.ItemId,
                    threshold,
                    authConfiguration.AccountLockDurationInMinutes,
                    DateTime.UtcNow)
                : null;

            if (lockedUser != null)
            {
                // Only the request whose update wrote the lock gets here, so the lock is announced once.
                await NotifyLockedAsync(lockedUser, httpRequest);
                return await AccountLockedAsync(request, user, httpRequest);
            }

            await _auditWriter.WriteAsync(request, user, httpRequest, LoginAuditEvents.LoginFailure, LoginAuditEvents.OidcLoginFailure);
            return InvalidCredentials();
        }

        /// <summary>The locked audit, then the same answer as a wrong password: the lock is never shown.</summary>
        private async Task<IActionResult> AccountLockedAsync(OidcLoginRequest request, User user, HttpRequest httpRequest)
        {
            await _auditWriter.WriteAsync(request, user, httpRequest, LoginAuditEvents.LoginFailureAccountLocked, LoginAuditEvents.OidcLoginAccountLocked);
            return InvalidCredentials();
        }

        private async Task NotifyLockedAsync(User lockedUser, HttpRequest httpRequest)
        {
            if (_accountService == null)
            {
                return;
            }

            try
            {
                var client = RequestClientInfoProvider.From(httpRequest, _authenticationDomainService);
                await _accountService.NotifyAccountLockedAsync(
                    lockedUser,
                    new AccountLockNotice(AccountLockNotice.FailedLogins, client.DeviceInformation, client.IpAddress));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to announce the account lock after failed sign-in for user: {UserId}", lockedUser.ItemId);
            }
        }

        private async Task<IActionResult> StartMfaChallengeAsync(User user, OidcLoginRequest request, string? tenantId)
        {
            var otpService = await _mfaChallengeIssuer.GetOtpServiceAsync(user);
            if (otpService == null)
            {
                return new ObjectResult(new { error = "server_error", error_description = "Mfa provider is not available" })
                {
                    StatusCode = StatusCodes.Status500InternalServerError
                };
            }

            var challengeResponse = await otpService.GenerateAsync(new UserInfo
            {
                ItemId = user.ItemId,
                Email = user.Email,
                Language = user.Language ?? "en-US",
                PhoneNumber = user.PhoneNumber
            });

            if (challengeResponse == null || !challengeResponse.IsSuccess || string.IsNullOrWhiteSpace(challengeResponse.MfaId))
            {
                return new ObjectResult(new { error = "server_error", error_description = "Failed to generate mfa challenge" })
                {
                    StatusCode = StatusCodes.Status500InternalServerError
                };
            }

            var mfaContext = new OidcMfaLoginContext
            {
                UserId = user.ItemId,
                ClientId = request.ClientId ?? string.Empty,
                RedirectUri = request.RedirectUri ?? string.Empty,
                Scope = ResolveScope(request.Scope),
                State = request.State ?? string.Empty,
                Nonce = request.Nonce ?? string.Empty,
                CodeChallenge = request.CodeChallenge ?? string.Empty,
                CodeChallengeMethod = request.CodeChallengeMethod ?? IdpConstants.PkceMethodS256,
                TenantId = tenantId ?? string.Empty
            };

            await _cacheClient.AddStringValueAsync(
                $"oidc_mfa_login:{challengeResponse.MfaId}",
                JsonSerializer.Serialize(mfaContext),
                IdpConstants.OidcStateCacheTtlSeconds);

            return new OkObjectResult(new
            {
                error = OAuthError.MfaEnabled,
                error_description = "Mfa code required",
                mfa_id = challengeResponse.MfaId,
                user_mfa = user.UserMfaType.ToString()
            });
        }

        private static ObjectResult LoginNotAllowed(LoginPolicyDecision decision) =>
            new(new { error = LoginPolicyRules.Error, error_description = decision.Message }) { StatusCode = StatusCodes.Status403Forbidden };

        private async Task<IActionResult> CompleteMfaLoginAsync(OidcLoginRequest request, HttpRequest httpRequest, HttpResponse httpResponse)
        {
            if (string.IsNullOrWhiteSpace(request.MfaId) || string.IsNullOrWhiteSpace(request.MfaCode))
            {
                return new BadRequestObjectResult(new { error = ErrorInvalidRequest, error_description = "mfa_id and mfa_code are required" });
            }

            var (sessionError, mfaContext) = await LoadMfaSessionAsync(request.MfaId);
            if (sessionError != null)
            {
                return sessionError;
            }

            var user = await _authenticationRepository.GetUserByIdAsync(mfaContext.UserId);
            if (user == null || !user.Active || !user.IsVerified)
            {
                return new UnauthorizedObjectResult(new { error = "invalid_credentials" });
            }

            if (user.LockoutUntilUtc.HasValue && user.LockoutUntilUtc.Value > DateTime.UtcNow)
            {
                return new ObjectResult(new { error = "account_locked" }) { StatusCode = StatusCodes.Status423Locked };
            }

            var otpService = await _mfaChallengeIssuer.GetOtpServiceAsync(user);
            if (otpService == null)
            {
                return new ObjectResult(new { error = "server_error", error_description = "Mfa provider is not available" })
                {
                    StatusCode = StatusCodes.Status500InternalServerError
                };
            }

            // Counted before it is checked, so parallel codes get no more checks than the lock threshold.
            var authConfiguration = await _authenticationRepository.GetAuthenticationConfigurationAsync() ?? new IdentityConfiguration();
            var attempt = await _mfaAttemptGate.CheckAsync(user.ItemId, authConfiguration, async () =>
                (await otpService.VerifyAsync(new VerifyOtpRequest
                {
                    AuthType = user.UserMfaType,
                    MfaId = request.MfaId,
                    VerificationCode = request.MfaCode
                })).IsValid);

            if (!attempt.IsValid)
            {
                await _mfaChallengeIssuer.WriteAuditAsync(new MfaAuditEvent
                {
                    EventType = attempt.IsLocked
                        ? LoginAuditEvents.MfaAccountLocked
                        : LoginAuditEvents.MfaVerificationFailure,
                    UserId = user.ItemId,
                    ClientId = request.ClientId,
                    MfaType = user.UserMfaType,
                    Severity = IdpConstants.SeverityWarn,
                    Status = IdpConstants.StatusFailure
                });

                if (attempt.IsLocked)
                {
                    return new ObjectResult(new { error = "account_locked" }) { StatusCode = StatusCodes.Status423Locked };
                }

                return new UnauthorizedObjectResult(new { error = "invalid_mfa_code" });
            }

            await ResetAuthFailureCountersAsync(user);
            await _cacheClient.RemoveKeyAsync($"oidc_mfa_login:{request.MfaId}");

            await _mfaChallengeIssuer.WriteAuditAsync(new MfaAuditEvent
            {
                EventType = LoginAuditEvents.MfaVerificationSuccess,
                UserId = user.ItemId,
                ClientId = request.ClientId,
                MfaType = user.UserMfaType,
                Status = IdpConstants.StatusSuccess
            });

            var authorizeResult = await _authorizationEndpoint.AuthorizeAsync(
                mfaContext.ClientId ?? string.Empty,
                "code",
                mfaContext.RedirectUri ?? string.Empty,
                ResolveScope(mfaContext.Scope),
                mfaContext.State ?? string.Empty,
                mfaContext.Nonce ?? string.Empty,
                mfaContext.CodeChallenge ?? string.Empty,
                mfaContext.CodeChallengeMethod ?? IdpConstants.PkceMethodS256,
                null,
                mfaContext.TenantId ?? string.Empty,
                httpRequest,
                httpResponse,
                user.ItemId,
                false,
                mfaCompleted: true,
                loginMethod: LoginMethods.Password);

            return await AuditLoginSuccessUnlessRefusedAsync(authorizeResult, () => _auditWriter.WriteAsync(mfaContext.TenantId, mfaContext.ClientId, user, httpRequest, LoginAuditEvents.LoginSuccess, LoginAuditEvents.OidcLoginSuccess));
        }

        /// <summary>
        /// The cached sign-in an MFA code completes, once its client and address pass the client check and
        /// the login policy still allows the method. A refusal leaves the context to expire and counts no attempt.
        /// </summary>
        private async Task<(IActionResult? Error, OidcMfaLoginContext Context)> LoadMfaSessionAsync(string mfaId)
        {
            var contextRaw = await _cacheClient.GetStringValueAsync($"oidc_mfa_login:{mfaId}");
            if (string.IsNullOrWhiteSpace(contextRaw))
            {
                return (new BadRequestObjectResult(new { error = "invalid_mfa_session", error_description = "Mfa login session is expired or invalid" }), null!);
            }

            var mfaContext = JsonSerializer.Deserialize<OidcMfaLoginContext>(contextRaw);
            if (mfaContext == null || string.IsNullOrWhiteSpace(mfaContext.UserId))
            {
                return (new BadRequestObjectResult(new { error = "invalid_mfa_session", error_description = "Mfa login session is invalid" }), null!);
            }

            // The cached pair is checked again: the client may have been switched off, or the address
            // removed from its registration, since the password step.
            var (clientError, mfaClient) = await CheckClientAsync(mfaContext.ClientId, mfaContext.RedirectUri);
            if (clientError != null)
            {
                return (clientError, null!);
            }

            // A method turned off between the password step and the code step stops here.
            var policy = await _loginPolicy.CheckAsync(LoginChannel.Oidc, LoginMethods.Password, mfaClient);
            return policy.IsAllowed ? (null, mfaContext) : (LoginNotAllowed(policy), null!);
        }

        // A sign-in refused for a disabled organization is not a successful login (spec #668 Q7).
        private static async Task<IActionResult> AuditLoginSuccessUnlessRefusedAsync(IActionResult authorizeResult, Func<Task> writeLoginSuccess)
        {
            if (authorizeResult is not OrganizationRefusalResult)
            {
                await writeLoginSuccess();
            }

            return authorizeResult;
        }

        private async Task ResetAuthFailureCountersAsync(User user)
        {
            // Atomic and conditional: never clears an active lock, and never forgives a wrong password counted
            // after this sign-in read the user.
            await _authenticationRepository.ResetFailureCountersAfterSuccessAsync(user, DateTime.UtcNow).ConfigureAwait(false);
        }

        internal sealed class OidcMfaLoginContext
        {
            public string UserId { get; set; } = string.Empty;
            public string ClientId { get; set; } = string.Empty;
            public string RedirectUri { get; set; } = string.Empty;
            public string Scope { get; set; } = string.Empty;
            public string State { get; set; } = string.Empty;
            public string Nonce { get; set; } = string.Empty;
            public string CodeChallenge { get; set; } = string.Empty;
            public string CodeChallengeMethod { get; set; } = IdpConstants.PkceMethodS256;
            public string TenantId { get; set; } = string.Empty;
        }
    }
}
