using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Iam.DomainService.Entities;
using Microsoft.AspNetCore.Mvc;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Authentication
{
    /// <summary>
    /// Decides whether a password sign-in must present a captcha and produces the
    /// appropriate result envelope (pass / require with config key). Shared by hosted and embedded
    /// sign-in and the signup-link password step. Owns the small outcome enum
    /// and result DTO that used to live as nested types inside <c>AuthorizationFlowService</c>.
    /// </summary>
    public sealed class OidcCaptchaEvaluator
    {
        public const string CaptchaRequiredDescription = "Captcha verification is required";
        public const string CaptchaInvalidDescription = "Captcha answer is invalid. Please try again.";

        private readonly ICaptchaEvaluator _captchaEvaluator;

        public OidcCaptchaEvaluator(ICaptchaEvaluator captchaEvaluator)
        {
            _captchaEvaluator = captchaEvaluator;
        }

        /// <summary>
        /// The captcha gate of password sign-in: on every attempt when the tenant's captcha is enforced
        /// (see <see cref="ICaptchaEvaluator.GetEnforcedConfigurationAsync"/>), before the user is read.
        /// When it is not enforced, any code sent is ignored and the provider is not called.
        /// </summary>
        public async Task<OidcCaptchaEvaluation> EvaluateAsync(string? captchaCode)
        {
            var captchaConfiguration = await _captchaEvaluator.GetEnforcedConfigurationAsync();
            if (captchaConfiguration == null)
            {
                return OidcCaptchaEvaluation.Pass();
            }

            if (string.IsNullOrWhiteSpace(captchaCode))
            {
                return OidcCaptchaEvaluation.Require(OAuthError.CaptchaEnabled, CaptchaRequiredDescription, captchaConfiguration.CaptchaKey, CaptchaOutcome.Missing);
            }

            var verifyCaptchaResponse = await _captchaEvaluator.VerifyAsync(captchaCode, captchaConfiguration.Provider);
            var verified = verifyCaptchaResponse.GetType().GetProperty("Verified")?.GetValue(verifyCaptchaResponse) is true;

            return verified
                ? OidcCaptchaEvaluation.Pass()
                : OidcCaptchaEvaluation.Require(OAuthError.CaptchaInvalid, CaptchaInvalidDescription, captchaConfiguration.CaptchaKey, CaptchaOutcome.Invalid);
        }

        public static IActionResult BuildResult(OidcCaptchaEvaluation evaluation)
        {
            return new BadRequestObjectResult(new
            {
                error = evaluation.Error,
                error_description = evaluation.ErrorDescription,
                captcha_required = true,
                captcha_site_key = evaluation.SiteKey
            });
        }

        /// <summary>
        /// Result of the captcha gate evaluated during OIDC authentication.
        /// Returned as part of <see cref="OidcCaptchaEvaluation"/> so the
        /// controller layer can decide whether to issue a 400 or continue.
        /// </summary>
        public enum CaptchaOutcome
        {
            /// <summary>Captcha was not required, or the supplied answer was accepted.</summary>
            Pass,

            /// <summary>Captcha is required but the caller did not supply an answer.</summary>
            Missing,

            /// <summary>Captcha was supplied but the provider rejected it.</summary>
            Invalid
        }

        public sealed class OidcCaptchaEvaluation
        {
            public bool Required { get; init; }
            public string? Error { get; init; }
            public string? ErrorDescription { get; init; }
            public string? SiteKey { get; init; }
            public CaptchaOutcome Outcome { get; init; } = CaptchaOutcome.Pass;

            public static OidcCaptchaEvaluation Pass() => new() { Required = false, Outcome = CaptchaOutcome.Pass };

            public static OidcCaptchaEvaluation Require(string error, string description, string? siteKey, CaptchaOutcome outcome) =>
                new() { Required = true, Error = error, ErrorDescription = description, SiteKey = siteKey, Outcome = outcome };
        }
    }
}
