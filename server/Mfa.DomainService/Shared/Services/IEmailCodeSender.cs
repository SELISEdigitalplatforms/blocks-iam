using Mfa.DomainService.Entities;
using Mfa.DomainService.Shared;

namespace Mfa.DomainService.Services
{
    /// <summary>
    /// An email one-time code sent with a mail template the caller names instead of the tenant's MFA template, for a
    /// code that is not a second factor (an account verification code). The template is kept with the code, so
    /// <see cref="IOtpService.ResendAsync"/> on the email OTP service re-sends it with the same template, and
    /// <see cref="IOtpService.VerifyAsync"/> checks it like any email code.
    /// </summary>
    public interface IEmailCodeSender
    {
        Task<OtpGenerationResponse> GenerateWithTemplateAsync(UserInfo userInfo, string mailPurpose);
    }
}
