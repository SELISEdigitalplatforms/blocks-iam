using Authentication.DomainService.Authentication;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.EmailOtp
{
    /// <summary>
    /// The three anonymous email code endpoints: <c>POST auth/otp/start</c>, <c>resend</c> and <c>verify</c>.
    /// Every answer is built here, including the browser cookie and <c>Retry-After</c>.
    /// </summary>
    public interface IEmailOtpFlowService
    {
        Task<IActionResult> StartAsync(StartEmailOtpRequest? request, HttpContext httpContext);

        Task<IActionResult> ResendAsync(ResendEmailOtpRequest? request, HttpContext httpContext);

        Task<IActionResult> VerifyAsync(VerifyEmailOtpRequest? request, HttpContext httpContext);
    }

    /// <summary>The Redis stores, the mail queue and the configuration the flow uses.</summary>
    public sealed class EmailOtpInfrastructure
    {
        public IEmailOtpChallengeStore Challenges { get; }
        public IEmailOtpLimiter Limiter { get; }
        public IEmailOtpMailer Mailer { get; }
        public IConfiguration Configuration { get; }

        public EmailOtpInfrastructure(IEmailOtpChallengeStore challenges, IEmailOtpLimiter limiter, IEmailOtpMailer mailer, IConfiguration configuration)
        {
            Challenges = challenges;
            Limiter = limiter;
            Mailer = mailer;
            Configuration = configuration;
        }
    }

    /// <summary>
    /// The challenge is bound to the browser that asked for it: the id travels in the body, a random secret only in
    /// the HttpOnly cookie <c>blocks-email-otp-{tenantId}</c>, and Redis keeps the secret's SHA-256. A request without
    /// the right cookie never touches the wrong-code count. Redis failures answer <c>503 otp_unavailable</c>.
    /// </summary>
    public sealed class EmailOtpFlowService : IEmailOtpFlowService
    {
        private readonly EmailOtpInfrastructure _infrastructure;
        private readonly IEmailOtpPolicy _policy;
        private readonly ICaptchaEvaluator _captcha;
        private readonly IEmailOtpSignIn _signIn;
        private readonly IEmailOtpTokenIssuer _tokens;
        private readonly IEmailOtpAudit _audit;
        private readonly ILogger<EmailOtpFlowService> _logger;

        public EmailOtpFlowService(
            EmailOtpInfrastructure infrastructure,
            IEmailOtpPolicy policy,
            ICaptchaEvaluator captcha,
            IEmailOtpSignIn signIn,
            IEmailOtpTokenIssuer tokens,
            IEmailOtpAudit audit,
            ILogger<EmailOtpFlowService> logger)
        {
            _infrastructure = infrastructure;
            _policy = policy;
            _captcha = captcha;
            _signIn = signIn;
            _tokens = tokens;
            _audit = audit;
            _logger = logger;
        }

        private IEmailOtpChallengeStore Challenges => _infrastructure.Challenges;

        public async Task<IActionResult> StartAsync(StartEmailOtpRequest? request, HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            try
            {
                return await StartCoreAsync(request, httpContext);
            }
            catch (EmailOtpUnavailableException ex)
            {
                _logger.LogWarning(ex, "Email code start refused: Redis is unavailable");
                return EmailOtpResults.Unavailable();
            }
        }

        public async Task<IActionResult> ResendAsync(ResendEmailOtpRequest? request, HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            try
            {
                return await ResendCoreAsync(request, httpContext);
            }
            catch (EmailOtpUnavailableException ex)
            {
                _logger.LogWarning(ex, "Email code resend refused: Redis is unavailable");
                return EmailOtpResults.Unavailable();
            }
        }

        public async Task<IActionResult> VerifyAsync(VerifyEmailOtpRequest? request, HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            try
            {
                return await VerifyCoreAsync(request, httpContext);
            }
            catch (EmailOtpUnavailableException ex)
            {
                _logger.LogWarning(ex, "Email code verification refused: Redis is unavailable");
                return EmailOtpResults.Unavailable();
            }
        }

        // validate -> availability -> captcha -> IP limit -> email limit -> read account -> store challenge -> queue mail
        private async Task<IActionResult> StartCoreAsync(StartEmailOtpRequest? request, HttpContext httpContext)
        {
            if (request == null || !EmailOtpSecrets.TryNormalizeEmail(request.Email, out var email))
            {
                return EmailOtpResults.InvalidRequest();
            }

            var gate = await _policy.OpenAsync();
            if (gate.Refusal != null)
            {
                return gate.Refusal;
            }

            var tenant = gate.Tenant!;
            var captchaRefusal = await CheckCaptchaAsync(request.CaptchaCode);
            if (captchaRefusal != null)
            {
                return captchaRefusal;
            }

            var limited = await HitLimitsAsync(tenant, email, httpContext);
            if (limited != null)
            {
                return limited;
            }

            var plan = await _signIn.PlanMailAsync(tenant, email);

            var challengeId = EmailOtpSecrets.NewChallengeId();
            var code = EmailOtpSecrets.NewCode();
            var secret = EmailOtpSecrets.NewBrowserSecret();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var expires = now + EmailOtpLimits.ChallengeLifetimeSeconds;

            await Challenges.CreateAsync(new EmailOtpChallenge
            {
                ChallengeId = challengeId,
                TenantId = tenant.TenantId,
                Email = email,
                CodeHmac = EmailOtpSecrets.CodeHmac(tenant.TenantSalt, challengeId, code),
                SecretHash = EmailOtpSecrets.Sha256Hex(secret),
                WrongCodes = 0,
                LastSentUnix = now,
                ExpiresUnix = expires
            });

            if (plan.Send && !await TryQueueMailAsync(email, code, plan.Language))
            {
                await Challenges.DeleteAsync(tenant.TenantId, challengeId);
                return EmailOtpResults.Unavailable();
            }

            // A new start replaces the cookie, so an older challenge stops working in this browser.
            SsoSignupCookie.AppendKey(
                httpContext.Request,
                httpContext.Response,
                tenant.Tenant,
                IdpConstants.BuildEmailOtpCookieKey(tenant.TenantId),
                secret,
                DateTimeOffset.FromUnixTimeSeconds(expires).UtcDateTime);

            await _audit.WriteAsync(LoginAuditEvents.EmailOtpStarted, plan.UserId, email, httpContext.Request);

            return new OkObjectResult(new EmailOtpChallengeResponse
            {
                ChallengeId = challengeId,
                ExpiresInSeconds = EmailOtpLimits.ChallengeLifetimeSeconds,
                ResendAfterSeconds = EmailOtpLimits.ResendCooldownSeconds
            });
        }

        // validate -> read challenge -> tenant -> cookie -> availability -> cool-down -> limits -> new code -> mail
        private async Task<IActionResult> ResendCoreAsync(ResendEmailOtpRequest? request, HttpContext httpContext)
        {
            if (request == null || !EmailOtpSecrets.IsWellFormedChallengeId(request.ChallengeId))
            {
                return EmailOtpResults.InvalidRequest();
            }

            var challengeId = request.ChallengeId!;
            var (challenge, refusal) = await LoadBoundChallengeAsync(challengeId, httpContext);
            if (refusal != null)
            {
                return refusal;
            }

            var gate = await _policy.OpenAsync();
            if (gate.Refusal != null)
            {
                return gate.Refusal;
            }

            var tenant = gate.Tenant!;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var waited = now - challenge!.LastSentUnix;
            if (waited < EmailOtpLimits.ResendCooldownSeconds)
            {
                return EmailOtpResults.TooMany(httpContext.Response, EmailOtpErrors.ResendTooSoon, EmailOtpErrors.ResendTooSoonDescription,
                    (int)(EmailOtpLimits.ResendCooldownSeconds - waited));
            }

            var limited = await HitLimitsAsync(tenant, challenge.Email, httpContext);
            if (limited != null)
            {
                return limited;
            }

            var code = EmailOtpSecrets.NewCode();
            var resent = await Challenges.ResendAsync(
                tenant.TenantId,
                challengeId,
                challenge.SecretHash,
                EmailOtpSecrets.CodeHmac(tenant.TenantSalt, challengeId, code),
                now,
                EmailOtpLimits.ResendCooldownSeconds);

            switch (resent.Status)
            {
                case EmailOtpResendStatus.TooSoon:
                    return EmailOtpResults.TooMany(httpContext.Response, EmailOtpErrors.ResendTooSoon, EmailOtpErrors.ResendTooSoonDescription, resent.RetryAfterSeconds);
                case EmailOtpResendStatus.Missing:
                    return EmailOtpResults.ChallengeInvalid();
                case EmailOtpResendStatus.BrowserMismatch:
                    return EmailOtpResults.BrowserMismatch();
                default:
                    break;
            }

            var plan = await _signIn.PlanMailAsync(tenant, challenge.Email);
            if (plan.Send && !await TryQueueMailAsync(challenge.Email, code, plan.Language))
            {
                return EmailOtpResults.Unavailable();
            }

            await _audit.WriteAsync(LoginAuditEvents.EmailOtpResent, plan.UserId, challenge.Email, httpContext.Request);

            return new OkObjectResult(new EmailOtpChallengeResponse
            {
                ChallengeId = challengeId,
                ExpiresInSeconds = (int)Math.Max(1, challenge.ExpiresUnix - now),
                ResendAfterSeconds = EmailOtpLimits.ResendCooldownSeconds
            });
        }

        // validate -> read challenge -> tenant -> cookie -> availability -> atomic code check -> account decision -> tokens
        private async Task<IActionResult> VerifyCoreAsync(VerifyEmailOtpRequest? request, HttpContext httpContext)
        {
            if (request == null)
            {
                return EmailOtpResults.InvalidRequest();
            }

            if (request.IsMfaCompletion)
            {
                return await CompleteMfaAsync(request, httpContext);
            }

            if (!EmailOtpSecrets.IsWellFormedChallengeId(request.ChallengeId) || !EmailOtpSecrets.IsWellFormedCode(request.Code))
            {
                return EmailOtpResults.InvalidRequest();
            }

            var challengeId = request.ChallengeId!;
            var (challenge, refusal) = await LoadBoundChallengeAsync(challengeId, httpContext);
            if (refusal != null)
            {
                return refusal;
            }

            var gate = await _policy.OpenAsync();
            if (gate.Refusal != null)
            {
                return gate.Refusal;
            }

            var tenant = gate.Tenant!;
            var configuration = await _tokens.GetConfigurationAsync();
            if (configuration == null)
            {
                return EmailOtpResults.Error(StatusCodes.Status400BadRequest, OAuthError.AuthConfigMissing, null);
            }

            var check = await Challenges.CheckCodeAsync(
                tenant.TenantId,
                challengeId,
                challenge!.SecretHash,
                EmailOtpSecrets.CodeHmac(tenant.TenantSalt, challengeId, request.Code!),
                EmailOtpLimits.MaxWrongCodes);

            switch (check.Status)
            {
                case EmailOtpCheckStatus.Missing:
                    return EmailOtpResults.ChallengeInvalid();
                case EmailOtpCheckStatus.BrowserMismatch:
                    await _audit.WriteAsync(LoginAuditEvents.EmailOtpBrowserMismatch, null, challenge.Email, httpContext.Request, isFailure: true);
                    return EmailOtpResults.BrowserMismatch();
                case EmailOtpCheckStatus.WrongCode:
                    await _audit.WriteAsync(LoginAuditEvents.EmailOtpWrongCode, null, challenge.Email, httpContext.Request, isFailure: true);
                    return EmailOtpResults.Error(StatusCodes.Status400BadRequest, EmailOtpErrors.InvalidCode, EmailOtpErrors.InvalidCodeDescription);
                case EmailOtpCheckStatus.Spent:
                    await _audit.WriteAsync(LoginAuditEvents.EmailOtpWrongCode, null, challenge.Email, httpContext.Request, isFailure: true);
                    ClearCookie(httpContext, tenant);
                    return EmailOtpResults.ChallengeInvalid();
                default:
                    break;
            }

            ClearCookie(httpContext, tenant);
            // The email is the one the challenge holds; an email in the request is never read.
            var email = check.Email ?? challenge.Email;
            await _audit.WriteAsync(LoginAuditEvents.EmailOtpVerified, null, email, httpContext.Request);
            return await _signIn.CompleteAsync(tenant, email, configuration, httpContext);
        }

        private async Task<IActionResult> CompleteMfaAsync(VerifyEmailOtpRequest request, HttpContext httpContext)
        {
            var gate = await _policy.OpenAsync();
            if (gate.Refusal != null)
            {
                return gate.Refusal;
            }

            var configuration = await _tokens.GetConfigurationAsync();
            if (configuration == null)
            {
                return EmailOtpResults.Error(StatusCodes.Status400BadRequest, OAuthError.AuthConfigMissing, null);
            }

            return await _tokens.CompleteMfaAsync(request, configuration, httpContext);
        }

        /// <summary>
        /// The challenge behind the id, checked against this request's tenant and this browser's cookie. A challenge of
        /// another tenant reads as unknown; a missing or wrong cookie as another browser. Nothing is changed.
        /// </summary>
        private async Task<(EmailOtpChallenge? Challenge, IActionResult? Refusal)> LoadBoundChallengeAsync(string challengeId, HttpContext httpContext)
        {
            var tenantId = BlocksContext.GetContext()?.TenantId;
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                return (null, EmailOtpResults.ChallengeInvalid());
            }

            var challenge = await Challenges.GetAsync(tenantId, challengeId);
            if (challenge == null || !string.Equals(challenge.TenantId, tenantId, StringComparison.Ordinal))
            {
                return (null, EmailOtpResults.ChallengeInvalid());
            }

            var secret = SsoSignupCookie.ReadKey(httpContext.Request, IdpConstants.BuildEmailOtpCookieKey(tenantId));
            if (!EmailOtpSecrets.SecretMatches(secret, challenge.SecretHash))
            {
                await _audit.WriteAsync(LoginAuditEvents.EmailOtpBrowserMismatch, null, challenge.Email, httpContext.Request, isFailure: true);
                return (null, EmailOtpResults.BrowserMismatch());
            }

            return (challenge, null);
        }

        /// <summary>The IP limit first, then the email limit, which counts every request whether or not an account exists.</summary>
        private async Task<IActionResult?> HitLimitsAsync(EmailOtpTenant tenant, string email, HttpContext httpContext)
        {
            // After the trusted-proxy middleware; X-Forwarded-For is never read here.
            var ip = OidcRedirectUrlBuilder.GetClientIpAddress(httpContext.Request);
            var byIp = await _infrastructure.Limiter.HitIpAsync(tenant.TenantId, ip, MaxSendsPerIp());
            var outcome = byIp.IsAllowed
                ? await _infrastructure.Limiter.HitEmailAsync(tenant.TenantId, email, EmailOtpLimits.MaxSendsPerEmailPerHour)
                : byIp;
            if (outcome.IsAllowed)
            {
                return null;
            }

            await _audit.WriteAsync(LoginAuditEvents.EmailOtpLimited, null, email, httpContext.Request, isFailure: true);
            return EmailOtpResults.TooMany(httpContext.Response, EmailOtpErrors.RateLimited, EmailOtpErrors.RateLimitedDescription, outcome.RetryAfterSeconds);
        }

        private int MaxSendsPerIp()
        {
            var configured = _infrastructure.Configuration[EmailOtpLimits.MaxSendsPerIpPerHourKey];
            return int.TryParse(configured, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0
                ? value
                : EmailOtpLimits.DefaultMaxSendsPerIpPerHour;
        }

        private async Task<bool> TryQueueMailAsync(string email, string code, string language)
        {
            try
            {
                await _infrastructure.Mailer.QueueAsync(email, code, language);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The email code mail for {EmailFingerprint} could not be queued", LogText.Fingerprint(email));
                return false;
            }
        }

        /// <summary>Captcha on every start when the project enforces it, before any account is read.</summary>
        private async Task<IActionResult?> CheckCaptchaAsync(string? captchaCode)
        {
            var configuration = await _captcha.GetEnforcedConfigurationAsync();
            if (configuration == null)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(captchaCode))
            {
                return EmailOtpResults.Error(StatusCodes.Status400BadRequest, OAuthError.CaptchaEnabled,
                    OidcCaptchaEvaluator.CaptchaRequiredDescription, captchaRequired: true, captchaSiteKey: configuration.CaptchaKey);
            }

            var verification = await _captcha.VerifyAsync(captchaCode, configuration.Provider);
            return verification.GetType().GetProperty("Verified")?.GetValue(verification) is true
                ? null
                : EmailOtpResults.Error(StatusCodes.Status400BadRequest, OAuthError.CaptchaInvalid,
                    OidcCaptchaEvaluator.CaptchaInvalidDescription, captchaRequired: true, captchaSiteKey: configuration.CaptchaKey);
        }

        private static void ClearCookie(HttpContext httpContext, EmailOtpTenant tenant) =>
            SsoSignupCookie.ClearKey(httpContext.Request, httpContext.Response, tenant.Tenant, IdpConstants.BuildEmailOtpCookieKey(tenant.TenantId));
    }
}
