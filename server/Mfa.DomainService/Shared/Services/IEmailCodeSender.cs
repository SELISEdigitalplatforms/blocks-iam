using Mfa.DomainService.Entities;
using Mfa.DomainService.Shared;

namespace Mfa.DomainService.Services
{
    /// <summary>
    /// An email one-time code sent the caller's way, for a code that is not a second factor (an account verification
    /// code): in a mail template the caller names instead of the tenant's MFA template, and with its own resend
    /// cool-down. Both are kept with the code, so <see cref="IOtpService.ResendAsync"/> on the email OTP service
    /// re-sends it the same way, and <see cref="IOtpService.VerifyAsync"/> checks it like any email code.
    /// </summary>
    public interface IEmailCodeSender
    {
        Task<OtpGenerationResponse> GenerateCodeAsync(UserInfo userInfo, EmailCodeOptions options);
    }

    /// <summary>How <see cref="IEmailCodeSender.GenerateCodeAsync"/> sends a code.</summary>
    public sealed class EmailCodeOptions
    {
        /// <summary>The mail template (mail purpose). Null: the tenant's MFA template.</summary>
        public string? MailPurpose { get; init; }

        /// <summary>Seconds before the code may be re-sent. Null: the email OTP service's default.</summary>
        public int? ResendCooldownSeconds { get; init; }
    }
}
