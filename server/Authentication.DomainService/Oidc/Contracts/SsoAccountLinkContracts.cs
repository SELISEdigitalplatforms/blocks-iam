using System.Text.Json.Serialization;

namespace Authentication.DomainService.Oidc.Contracts
{
    /// <summary>
    /// What the "Confirm it's you" page shows. Answered only to the browser holding the link's cookie, since it names
    /// the account's email.
    /// </summary>
    public sealed class SsoAccountLinkResponse
    {
        /// <summary>The provider being connected, for example "microsoft".</summary>
        [JsonPropertyName("provider")]
        public string Provider { get; set; } = string.Empty;

        /// <summary>The email the provider returned, which is the account's email.</summary>
        [JsonPropertyName("email")]
        public string Email { get; set; } = string.Empty;

        /// <summary><c>proof</c> (the email code) or <c>mfa</c> (the account's second factor after that).</summary>
        [JsonPropertyName("step")]
        public string Step { get; set; } = SsoAccountLinkSteps.Proof;

        /// <summary>The second factor asked for at the <c>mfa</c> step, for example "Email" or "TOTP".</summary>
        [JsonPropertyName("mfa_type")]
        public string? MfaType { get; set; }

        /// <summary>An email code was sent and can be entered.</summary>
        [JsonPropertyName("code_sent")]
        public bool CodeSent { get; set; }

        /// <summary>Seconds before "Send a new code" is accepted; 0 when it is now or no code was sent.</summary>
        [JsonPropertyName("resend_after_seconds")]
        public int ResendAfterSeconds { get; set; }

        /// <summary>
        /// The account is already connected to a different account of this provider: proving the code replaces that
        /// connection with this one.
        /// </summary>
        [JsonPropertyName("replaces_connection")]
        public bool ReplacesConnection { get; set; }

        /// <summary>The hosted log in page of the OIDC request this sign-in belongs to ("Back to log in").</summary>
        [JsonPropertyName("login_url")]
        public string LoginUrl { get; set; } = string.Empty;
    }

    public static class SsoAccountLinkSteps
    {
        public const string Proof = "proof";
        public const string Mfa = "mfa";
    }

    /// <summary>Body of <c>POST /oidc/account-links/{linkId}/code/verify</c> and <c>/mfa</c>.</summary>
    public sealed class SsoAccountLinkCodeRequest
    {
        [JsonPropertyName("code")]
        public string? Code { get; set; }
    }
}
