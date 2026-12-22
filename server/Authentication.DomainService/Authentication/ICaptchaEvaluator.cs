using Authentication.DomainService.Entities;
using Authentication.DomainService.Oidc.Repositories;
using Blocks.CaptchaDriver;
using Blocks.Genesis;

namespace Authentication.DomainService.Authentication
{
    /// <summary>
    /// Facade combining captcha service + configuration. Replaces 2 separate deps (S107).
    /// </summary>
    public interface ICaptchaEvaluator
    {
        Task<CaptchaConfiguration?> GetConfigurationAsync();

        /// <summary>
        /// The tenant's captcha configuration when password sign-in must enforce it, otherwise null.
        /// Enforced only when it is enabled, its provider is reCAPTCHA or hCaptcha, it has a site key,
        /// and it has a secret or a secret id. An enabled configuration that misses any of these is not
        /// enforced and is logged as an error (at most once a minute per tenant).
        /// </summary>
        Task<CaptchaConfiguration?> GetEnforcedConfigurationAsync();

        Task<object> VerifyAsync(string captchaCode, string configurationName);
    }
}
