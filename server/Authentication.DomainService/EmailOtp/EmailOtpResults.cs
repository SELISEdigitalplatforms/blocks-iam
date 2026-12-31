using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Authentication.DomainService.EmailOtp
{
    /// <summary>Error answers in the shape <c>POST auth/login</c> gives them (see <c>BuildFlowResultAsync</c>).</summary>
    public static class EmailOtpResults
    {
        public static ObjectResult Error(int statusCode, string error, string? description, bool captchaRequired = false, string? captchaSiteKey = null) =>
            new(new
            {
                error,
                error_description = description,
                captcha_required = captchaRequired,
                captcha_site_key = captchaSiteKey
            })
            {
                StatusCode = statusCode
            };

        public static ObjectResult InvalidRequest() =>
            Error(StatusCodes.Status400BadRequest, EmailOtpErrors.InvalidRequest, EmailOtpErrors.InvalidRequestDescription);

        public static ObjectResult ChallengeInvalid() =>
            Error(StatusCodes.Status400BadRequest, EmailOtpErrors.ChallengeInvalid, EmailOtpErrors.ChallengeInvalidDescription);

        public static ObjectResult BrowserMismatch() =>
            Error(StatusCodes.Status403Forbidden, EmailOtpErrors.BrowserMismatch, EmailOtpErrors.BrowserMismatchDescription);

        public static ObjectResult Unavailable() =>
            Error(StatusCodes.Status503ServiceUnavailable, EmailOtpErrors.Unavailable, EmailOtpErrors.UnavailableDescription);

        /// <summary>A <c>429</c> with <c>Retry-After</c> in seconds.</summary>
        public static ObjectResult TooMany(HttpResponse response, string error, string description, int retryAfterSeconds)
        {
            response.Headers.RetryAfter = Math.Max(1, retryAfterSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Error(StatusCodes.Status429TooManyRequests, error, description);
        }
    }
}
