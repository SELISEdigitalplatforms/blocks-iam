using Blocks.Genesis;
using Iam.DomainService.Batch;
using Iam.DomainService.Utilities;
using Blocks.Genesis.Entities.Iam;
using Mfa.DomainService.Entities;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.Oidc.Services
{
    /// <summary>
    /// Sends the code that proves an account by its email ("This email already has an account").
    /// </summary>
    public interface IAccountVerificationCodeSender
    {
        /// <summary>
        /// A new code to the recipient's email, in the <see cref="IdpConstants.AccountVerificationMailTemplate"/> template. A
        /// tenant that has no such template yet gets it in its MFA template, so the code still arrives. Re-send it with
        /// the email OTP service's <see cref="IOtpService.ResendAsync"/>: the code keeps its template and, when
        /// <paramref name="resendCooldownSeconds"/> is given, that spacing between sends (else the service's default).
        /// </summary>
        Task<OtpGenerationResponse> SendAsync(UserInfo recipient, int? resendCooldownSeconds = null);
    }

    public sealed class AccountVerificationCodeSender : IAccountVerificationCodeSender
    {
        /// <summary>The mail service's last language when the requested one has no template (blocks-os-net-react MailService).</summary>
        private const string MailFallbackLanguage = "en-US";

        private readonly IEmailCodeSender _emailCodeSender;
        private readonly IBatchMailTemplateRepository _mailTemplates;
        private readonly ILogger<AccountVerificationCodeSender> _logger;

        public AccountVerificationCodeSender(
            IEmailCodeSender emailCodeSender,
            IBatchMailTemplateRepository mailTemplates,
            ILogger<AccountVerificationCodeSender> logger)
        {
            _emailCodeSender = emailCodeSender;
            _mailTemplates = mailTemplates;
            _logger = logger;
        }

        public async Task<OtpGenerationResponse> SendAsync(UserInfo recipient, int? resendCooldownSeconds = null)
        {
            ArgumentNullException.ThrowIfNull(recipient);

            // Null template: the tenant's MFA template. Either way the code keeps the caller's resend spacing.
            var template = await TenantHasTemplateAsync(recipient.Language) ? IdpConstants.AccountVerificationMailTemplate : null;
            return await _emailCodeSender.GenerateCodeAsync(recipient, new EmailCodeOptions
            {
                MailPurpose = template,
                ResendCooldownSeconds = resendCooldownSeconds
            });
        }

        /// <summary>
        /// Whether the mail service would find the template for a mail without an organization: the Default organization's
        /// copy, in the recipient's language or the mail service's fallback language. The mail service drops a mail it
        /// has no template for without telling anyone, so an unknown answer counts as no.
        /// </summary>
        private async Task<bool> TenantHasTemplateAsync(string? language)
        {
            var tenantId = BlocksContext.GetContext()?.TenantId;
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                return false;
            }

            var languages = new[] { string.IsNullOrWhiteSpace(language) ? MailFallbackLanguage : language, MailFallbackLanguage }
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            try
            {
                var templates = await _mailTemplates.GetAsync(tenantId, [IdpConstants.AccountVerificationMailTemplate], languages);
                if (languages.Any(l => BatchMailTemplates.Choose(
                        templates, IdpConstants.AccountVerificationMailTemplate, l, IdpConstants.DefaultOrganizationId) != null))
                {
                    return true;
                }

                _logger.LogWarning(
                    "Tenant {TenantId} has no {Template} mail template; the account verification code goes out in the MFA template",
                    tenantId,
                    IdpConstants.AccountVerificationMailTemplate);
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not read the {Template} mail template of tenant {TenantId}; the account verification code goes out in the MFA template",
                    IdpConstants.AccountVerificationMailTemplate,
                    tenantId);
                return false;
            }
        }
    }
}
