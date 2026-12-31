using Authentication.DomainService.Authentication;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.EmailOtp
{
    public interface IEmailOtpAudit
    {
        /// <summary>
        /// Records one email code event (<see cref="LoginAuditEvents"/> <c>EmailOtp*</c>) and logs it. The email
        /// appears only as <see cref="LogText.Fingerprint"/>; the code, the browser secret and the cookie never do.
        /// </summary>
        Task WriteAsync(string eventType, string? userId, string? normalizedEmail, HttpRequest request, bool isFailure = false);
    }

    public sealed class EmailOtpAudit : IEmailOtpAudit
    {
        public const string Source = "auth-email-otp";
        public const string EmailFingerprintKey = "emailFingerprint";

        private readonly IUserActivityDispatcher _dispatcher;
        private readonly ILogger<EmailOtpAudit> _logger;

        public EmailOtpAudit(IUserActivityDispatcher dispatcher, ILogger<EmailOtpAudit> logger)
        {
            _dispatcher = dispatcher;
            _logger = logger;
        }

        public async Task WriteAsync(string eventType, string? userId, string? normalizedEmail, HttpRequest request, bool isFailure = false)
        {
            var fingerprint = LogText.Fingerprint(normalizedEmail);
            _logger.LogInformation("Email code {EventType} for {EmailFingerprint} (user {UserId})", eventType, fingerprint, userId ?? "none");

            try
            {
                var userAgent = request.Headers.UserAgent.ToString();
                await _dispatcher.SendUserActivityAsync(new UserActivityEvent
                {
                    UserId = userId ?? string.Empty,
                    Category = UserActivityCategory.Auth,
                    Event = eventType,
                    Source = Source,
                    Severity = isFailure ? "medium" : "low",
                    Outcome = isFailure ? IdpConstants.StatusFailure : IdpConstants.StatusSuccess,
                    ReasonCode = isFailure ? eventType : null,
                    TenantId = BlocksContext.GetContext()?.TenantId,
                    Context = new ActivityContext
                    {
                        IpAddress = OidcRedirectUrlBuilder.GetClientIpAddress(request),
                        UserAgent = userAgent
                    },
                    Metadata = new Dictionary<string, string> { { EmailFingerprintKey, fingerprint } }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to publish the email code event {EventType}", eventType);
            }
        }
    }
}
