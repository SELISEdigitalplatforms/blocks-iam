using Blocks.Genesis;
using Iam.DomainService.Batch;
using Iam.DomainService.Dtos;
using Iam.DomainService.Utilities;
using Mfa.DomainService.Configuration;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.EmailOtp
{
    public interface IEmailOtpMailer
    {
        /// <summary>
        /// Queues one mail on <c>blocks_email_listener</c> with the code as <c>TwoFactorCode</c> and nothing else (no
        /// link). A failure to queue is thrown, so the caller can answer <c>otp_unavailable</c>.
        /// </summary>
        Task QueueAsync(string email, string code, string language);
    }

    /// <summary>
    /// The <see cref="IdpConstants.AccountVerificationMailTemplate"/> template when the tenant has it in the language
    /// or the mail service's fallback language, else the project's MFA template, as the account verification code does.
    /// </summary>
    public sealed class EmailOtpMailer : IEmailOtpMailer
    {
        /// <summary>The mail service's last language when the requested one has no template.</summary>
        public const string FallbackLanguage = "en-US";

        private const string DefaultMfaTemplate = "MfaViaEmail";

        private readonly IMessageClient _messageClient;
        private readonly IBatchMailTemplateRepository _mailTemplates;
        private readonly IMfaConfigurationService _mfaConfiguration;
        private readonly ILogger<EmailOtpMailer> _logger;

        public EmailOtpMailer(
            IMessageClient messageClient,
            IBatchMailTemplateRepository mailTemplates,
            IMfaConfigurationService mfaConfiguration,
            ILogger<EmailOtpMailer> logger)
        {
            _messageClient = messageClient;
            _mailTemplates = mailTemplates;
            _mfaConfiguration = mfaConfiguration;
            _logger = logger;
        }

        public async Task QueueAsync(string email, string code, string language)
        {
            var purpose = await ResolveTemplateAsync(language);
            await _messageClient.SendToConsumerAsync(new ConsumerMessage<SendMail>
            {
                ConsumerName = IdpConstants.MailQueue,
                Payload = new SendMail
                {
                    To = [email],
                    Cc = [],
                    Bcc = [],
                    Purpose = purpose,
                    Language = language,
                    BodyDataContext = new Dictionary<string, string> { { "TwoFactorCode", code } }
                }
            });
        }

        private async Task<string> ResolveTemplateAsync(string language)
        {
            if (await TenantHasTemplateAsync(language))
            {
                return IdpConstants.AccountVerificationMailTemplate;
            }

            var configured = (await _mfaConfiguration.GetAsync())?.MfaTemplate?.TemplateName;
            return string.IsNullOrWhiteSpace(configured) ? DefaultMfaTemplate : configured;
        }

        /// <summary>
        /// Whether the mail service would find the template for a mail without an organization. The mail service drops
        /// a mail it has no template for without telling anyone, so an unknown answer counts as no.
        /// </summary>
        private async Task<bool> TenantHasTemplateAsync(string language)
        {
            var tenantId = BlocksContext.GetContext()?.TenantId;
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                return false;
            }

            var languages = new[] { language, FallbackLanguage }.Distinct(StringComparer.Ordinal).ToArray();
            try
            {
                var templates = await _mailTemplates.GetAsync(tenantId, [IdpConstants.AccountVerificationMailTemplate], languages);
                return languages.Any(l => BatchMailTemplates.Choose(
                    templates, IdpConstants.AccountVerificationMailTemplate, l, IdpConstants.DefaultOrganizationId) != null);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the {Template} mail template; the email code goes out in the MFA template",
                    IdpConstants.AccountVerificationMailTemplate);
                return false;
            }
        }
    }
}
