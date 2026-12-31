using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.EmailOtp
{
    /// <summary>Body of <c>POST auth/otp/start</c>.</summary>
    public sealed class StartEmailOtpRequest
    {
        public string? Email { get; set; }

        /// <summary>Required when the project enforces captcha, as on <c>POST auth/login</c>.</summary>
        public string? CaptchaCode { get; set; }
    }

    /// <summary>Body of <c>POST auth/otp/resend</c>. The browser cookie travels with it.</summary>
    public sealed class ResendEmailOtpRequest
    {
        public string? ChallengeId { get; set; }
    }

    /// <summary>
    /// Body of <c>POST auth/otp/verify</c>: the challenge id and the mailed code, or, to finish a second factor the
    /// verification asked for, the MFA fields exactly as <c>POST auth/login</c> takes them.
    /// </summary>
    public sealed class VerifyEmailOtpRequest
    {
        public string? ChallengeId { get; set; }

        /// <summary>Exactly 6 digits.</summary>
        public string? Code { get; set; }

        /// <summary>Ignored: the email always comes from the challenge.</summary>
        public string? Email { get; set; }

        public string? MfaId { get; set; }
        public string? MfaCode { get; set; }
        public UserMfaType? MfaType { get; set; }

        public bool IsMfaCompletion =>
            !string.IsNullOrWhiteSpace(MfaId) || !string.IsNullOrWhiteSpace(MfaCode) || MfaType.HasValue;
    }

    /// <summary>The <c>200</c> answer of <c>start</c> and <c>resend</c>: the same fields for every email.</summary>
    public sealed class EmailOtpChallengeResponse
    {
        public bool IsSuccess { get; set; } = true;
        public string ChallengeId { get; set; } = string.Empty;
        public int ExpiresInSeconds { get; set; }
        public int ResendAfterSeconds { get; set; }
    }

    /// <summary>The <c>error</c> values the email code endpoints answer with, beside those shared with <c>auth/login</c>.</summary>
    public static class EmailOtpErrors
    {
        public const string InvalidRequest = "invalid_request";
        public const string ChallengeInvalid = "otp_challenge_invalid";
        public const string InvalidCode = "otp_invalid_code";
        public const string BrowserMismatch = "otp_browser_mismatch";
        public const string AccountNotAllowed = "account_not_allowed";
        public const string EmailNotAllowed = "email_not_allowed";
        public const string SignUpInProgress = "otp_sign_up_in_progress";
        public const string ResendTooSoon = "otp_resend_too_soon";
        public const string RateLimited = "otp_rate_limited";
        public const string ProvisioningFailed = "user_provisioning_failed";
        public const string Unavailable = "otp_unavailable";

        public const string InvalidRequestDescription = "Send a valid email, challenge id and 6-digit code.";
        public const string ChallengeInvalidDescription = "This code has expired or was already used. Request a new code.";
        public const string InvalidCodeDescription = "The code is not correct.";
        public const string BrowserMismatchDescription = "Continue in the browser where you started, or request a new code.";
        public const string LoginNotAllowedDescription = "Email code sign-in is not available for this project.";
        public const string AccountNotAllowedDescription = "This account cannot sign in.";
        public const string AccountLockedDescription = "Account is temporarily locked due to failed authentication attempts";
        public const string SignUpInProgressDescription = "An account for this email is being created. Try again in a moment.";
        public const string ResendTooSoonDescription = "Wait before asking for another code.";
        public const string RateLimitedDescription = "Too many codes were requested. Try again later.";
        public const string ProvisioningFailedDescription = "The account could not be created.";
        public const string UnavailableDescription = "Email codes are not available right now. Try again later.";
    }

    /// <summary>The fixed limits of email codes (spec D7) and the one configurable value.</summary>
    public static class EmailOtpLimits
    {
        public const int ChallengeLifetimeSeconds = 300;
        public const int ResendCooldownSeconds = 60;
        public const int MaxWrongCodes = 5;
        public const int MaxSendsPerEmailPerHour = 5;
        public const int DefaultMaxSendsPerIpPerHour = 50;
        public const int LimitWindowSeconds = 3600;
        public const int CreationLockSeconds = 30;
        public const int CreationLockWaitMilliseconds = 3000;
        public const int MaxEmailLength = 254;

        /// <summary>Configuration key of the per-IP hourly send limit.</summary>
        public const string MaxSendsPerIpPerHourKey = "EmailOtp:MaxSendsPerIpPerHour";
    }
}
