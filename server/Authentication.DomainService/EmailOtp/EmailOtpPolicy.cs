using Authentication.DomainService.Authentication.LoginPolicies;
using Blocks.Genesis;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Authentication.DomainService.EmailOtp
{
    /// <summary>The tenant facts every email code step works from, read once per request.</summary>
    public sealed class EmailOtpTenant
    {
        public required string TenantId { get; init; }
        public required string TenantSalt { get; init; }
        public required IamTenantConfiguration Configuration { get; init; }

        /// <summary>The tenant record, for the cookie's domain rules.</summary>
        public Tenant? Tenant { get; init; }

        public bool SignUpOn => Configuration.IsEmailOtpSignUpEnabled;
        public bool SignInOn => Configuration.IsEmailOtpSignInEnabled;
    }

    /// <summary>Either the tenant facts, or the answer that stops the request.</summary>
    public sealed record EmailOtpGate(EmailOtpTenant? Tenant, ObjectResult? Refusal);

    public interface IEmailOtpPolicy
    {
        /// <summary>
        /// Whether email codes are available here: not the root tenant, embedded login on, and at least one of the two
        /// switches on (else <c>403 login_method_not_allowed</c>); and a tenant salt to key the codes with (else
        /// <c>503 otp_unavailable</c>). Read on every step, so a switch turned off after <c>start</c> applies at once.
        /// </summary>
        Task<EmailOtpGate> OpenAsync();
    }

    public sealed class EmailOtpPolicy : IEmailOtpPolicy
    {
        private readonly IIdentityAccessManagementRepository _repository;
        private readonly ITenants _tenants;

        public EmailOtpPolicy(IIdentityAccessManagementRepository repository, ITenants tenants)
        {
            _repository = repository;
            _tenants = tenants;
        }

        public static ObjectResult LoginNotAllowed() =>
            EmailOtpResults.Error(StatusCodes.Status403Forbidden, LoginPolicyRules.Error, EmailOtpErrors.LoginNotAllowedDescription);

        public async Task<EmailOtpGate> OpenAsync()
        {
            var tenantId = BlocksContext.GetContext()?.TenantId;
            var tenant = string.IsNullOrWhiteSpace(tenantId) ? null : _tenants.GetTenantByID(tenantId);

            // The admin console's own tenant never offers email codes.
            if (string.IsNullOrWhiteSpace(tenantId) || tenant?.IsRootTenant == true)
            {
                return new EmailOtpGate(null, LoginNotAllowed());
            }

            var configuration = await _repository.GetTenantConfigurationAsync();
            if (configuration == null
                || !(configuration.IsEmailOtpSignUpEnabled || configuration.IsEmailOtpSignInEnabled)
                || !LoginPolicyRules.CheckChannel(configuration.LoginPolicy, LoginChannel.Embedded).IsAllowed)
            {
                return new EmailOtpGate(null, LoginNotAllowed());
            }

            if (string.IsNullOrWhiteSpace(tenant?.TenantSalt))
            {
                return new EmailOtpGate(null, EmailOtpResults.Unavailable());
            }

            return new EmailOtpGate(new EmailOtpTenant
            {
                TenantId = tenantId,
                TenantSalt = tenant.TenantSalt,
                Configuration = configuration,
                Tenant = tenant
            }, null);
        }
    }
}
