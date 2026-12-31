using Authentication.DomainService.Authentication;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Accounts;
using Iam.DomainService.Entities;
using Iam.DomainService.Users;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Authentication.DomainService.EmailOtp
{
    /// <summary>Whether <c>start</c> or <c>resend</c> mails the code, and in which language.</summary>
    public sealed record EmailOtpMailPlan(bool Send, string? UserId, string Language);

    public interface IEmailOtpSignIn
    {
        /// <summary>
        /// Mail goes out only when verifying could succeed: a usable account while sign-in is on, a pending account
        /// (either switch), no account while sign-up is on. Never for a blocked, suspended or locked account.
        /// </summary>
        Task<EmailOtpMailPlan> PlanMailAsync(EmailOtpTenant tenant, string normalizedEmail);

        /// <summary>
        /// The account decision once the code is proven (spec §6 table), then the same result as <c>POST auth/login</c>.
        /// </summary>
        Task<IActionResult> CompleteAsync(EmailOtpTenant tenant, string normalizedEmail, IdentityConfiguration configuration, HttpContext httpContext);
    }

    public sealed class EmailOtpSignIn : IEmailOtpSignIn
    {
        private const int LockPollMilliseconds = 100;

        private readonly IEmailOtpAccountService _accounts;
        private readonly IEmailSignupPolicy _emailPolicy;
        private readonly ISignupOrganizationResolver _organizations;
        private readonly IEmailOtpLimiter _limiter;
        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly IEmailOtpTokenIssuer _tokens;
        private readonly IEmailOtpAudit _audit;

        public EmailOtpSignIn(
            IEmailOtpAccountService accounts,
            IEmailSignupPolicy emailPolicy,
            ISignupOrganizationResolver organizations,
            IEmailOtpLimiter limiter,
            IAuthenticationRepository authenticationRepository,
            IEmailOtpTokenIssuer tokens,
            IEmailOtpAudit audit)
        {
            _accounts = accounts;
            _emailPolicy = emailPolicy;
            _organizations = organizations;
            _limiter = limiter;
            _authenticationRepository = authenticationRepository;
            _tokens = tokens;
            _audit = audit;
        }

        public async Task<EmailOtpMailPlan> PlanMailAsync(EmailOtpTenant tenant, string normalizedEmail)
        {
            ArgumentNullException.ThrowIfNull(tenant);

            var user = await _accounts.FindByEmailAsync(normalizedEmail);
            var send = EmailOtpAccountService.Classify(user, DateTime.UtcNow) switch
            {
                EmailOtpAccountKind.Usable => tenant.SignInOn,
                EmailOtpAccountKind.Pending => tenant.SignInOn || tenant.SignUpOn,
                EmailOtpAccountKind.None => tenant.SignUpOn,
                _ => false
            };

            var language = send ? await ResolveLanguageAsync(user) : EmailOtpMailer.FallbackLanguage;
            return new EmailOtpMailPlan(send, user?.ItemId, language);
        }

        public async Task<IActionResult> CompleteAsync(EmailOtpTenant tenant, string normalizedEmail, IdentityConfiguration configuration, HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(tenant);
            ArgumentNullException.ThrowIfNull(httpContext);

            var user = await _accounts.FindByEmailAsync(normalizedEmail);
            var kind = EmailOtpAccountService.Classify(user, DateTime.UtcNow);
            if (kind != EmailOtpAccountKind.None)
            {
                return await CompleteExistingAsync(tenant, user!, kind, configuration, httpContext);
            }

            if (!tenant.SignUpOn)
            {
                return EmailOtpPolicy.LoginNotAllowed();
            }

            var ownerToken = await AcquireCreationLockAsync(tenant.TenantId, normalizedEmail);
            if (ownerToken == null)
            {
                return EmailOtpResults.Error(StatusCodes.Status409Conflict, EmailOtpErrors.SignUpInProgress, EmailOtpErrors.SignUpInProgressDescription);
            }

            User? signedUp;
            try
            {
                // Read again under the lock: a parallel verification may have created the account meanwhile.
                var existing = await _accounts.FindByEmailAsync(normalizedEmail);
                var existingKind = EmailOtpAccountService.Classify(existing, DateTime.UtcNow);
                if (existingKind != EmailOtpAccountKind.None)
                {
                    return await CompleteExistingAsync(tenant, existing!, existingKind, configuration, httpContext);
                }

                var outcome = await SignUpAsync(tenant, normalizedEmail, httpContext.Request);
                if (outcome.Refusal != null)
                {
                    return outcome.Refusal;
                }

                signedUp = outcome.User;
            }
            finally
            {
                await _limiter.ReleaseCreationAsync(tenant.TenantId, normalizedEmail, ownerToken);
            }

            return await _tokens.IssueAsync(signedUp!, configuration, httpContext);
        }

        private async Task<IActionResult> CompleteExistingAsync(
            EmailOtpTenant tenant, User user, EmailOtpAccountKind kind, IdentityConfiguration configuration, HttpContext httpContext)
        {
            switch (kind)
            {
                case EmailOtpAccountKind.Usable when !tenant.SignInOn:
                    return EmailOtpPolicy.LoginNotAllowed();
                case EmailOtpAccountKind.Locked:
                    return EmailOtpResults.Error(StatusCodes.Status423Locked, OAuthError.AccountLocked, EmailOtpErrors.AccountLockedDescription);
                case EmailOtpAccountKind.NotAllowed:
                    return EmailOtpResults.Error(StatusCodes.Status403Forbidden, EmailOtpErrors.AccountNotAllowed, EmailOtpErrors.AccountNotAllowedDescription);
                default:
                    break;
            }

            // Pending: the code proved the same inbox the activation mail would have.
            if (kind == EmailOtpAccountKind.Pending && !await _accounts.ActivatePendingAsync(user))
            {
                return EmailOtpResults.Error(StatusCodes.Status500InternalServerError, EmailOtpErrors.ProvisioningFailed, EmailOtpErrors.ProvisioningFailedDescription);
            }

            return await _tokens.IssueAsync(user, configuration, httpContext);
        }

        private sealed record SignUpOutcome(User? User, IActionResult? Refusal);

        private async Task<SignUpOutcome> SignUpAsync(EmailOtpTenant tenant, string normalizedEmail, HttpRequest request)
        {
            var emailDecision = await _emailPolicy.CheckAsync(normalizedEmail, EmailCheckScope.Full);
            if (!emailDecision.IsAllowed)
            {
                return new SignUpOutcome(null, EmailOtpResults.Error(StatusCodes.Status403Forbidden, EmailOtpErrors.EmailNotAllowed, emailDecision.Message));
            }

            var placement = await _organizations.ResolveAsync(tenant.Configuration, SignupRoute.Email);
            if (placement.Outcome == SignupOrganizationOutcome.TargetUnavailable)
            {
                return new SignUpOutcome(null, EmailOtpResults.Error(
                    StatusCodes.Status409Conflict, IdpConstants.SignupOrganizationUnavailableError, IdpConstants.SignupOrganizationUnavailableMessage));
            }

            var language = await ResolveLanguageAsync(null);
            var created = await _accounts.CreateVerifiedUserAsync(normalizedEmail, tenant.Configuration, placement.OrganizationId, language);
            if (created == null)
            {
                return new SignUpOutcome(null, EmailOtpResults.Error(
                    StatusCodes.Status500InternalServerError, EmailOtpErrors.ProvisioningFailed, EmailOtpErrors.ProvisioningFailedDescription));
            }

            await _audit.WriteAsync(LoginAuditEvents.EmailOtpSignUpCompleted, created.ItemId, normalizedEmail, request);
            return new SignUpOutcome(created, null);
        }

        /// <summary>
        /// Set only if absent; a request that finds it held waits up to 3 s for it, then takes it and reads the account
        /// again. Null when it is still held after that.
        /// </summary>
        private async Task<string?> AcquireCreationLockAsync(string tenantId, string normalizedEmail)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(EmailOtpLimits.CreationLockWaitMilliseconds);
            while (true)
            {
                var token = await _limiter.TryLockCreationAsync(tenantId, normalizedEmail);
                if (token != null || DateTime.UtcNow >= deadline)
                {
                    return token;
                }

                await Task.Delay(LockPollMilliseconds);
            }
        }

        /// <summary>The account's language, else the project default, else <c>en-US</c>.</summary>
        private async Task<string> ResolveLanguageAsync(User? user)
        {
            if (!string.IsNullOrWhiteSpace(user?.Language))
            {
                return user.Language;
            }

            var projectDefault = await _authenticationRepository.GetDefaultLanguageAsync();
            return string.IsNullOrWhiteSpace(projectDefault) ? EmailOtpMailer.FallbackLanguage : projectDefault;
        }
    }
}
