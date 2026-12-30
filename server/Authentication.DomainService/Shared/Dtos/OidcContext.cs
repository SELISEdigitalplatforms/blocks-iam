using System.Text.Json.Serialization;

namespace Authentication.DomainService.Shared.Dtos
{
    /// <summary>
    /// Cache payload for <c>oidc_context:{oidcState}</c> — captures the original OIDC
    /// request parameters so a downstream social-provider callback can resume the flow.
    /// </summary>
    public sealed class OidcContext
    {
        [JsonPropertyName("clientId")]
        public string ClientId { get; set; } = string.Empty;

        [JsonPropertyName("providerClientId")]
        public string ProviderClientId { get; set; } = string.Empty;

        [JsonPropertyName("state")]
        public string State { get; set; } = string.Empty;

        [JsonPropertyName("redirectUri")]
        public string RedirectUri { get; set; } = string.Empty;

        [JsonPropertyName("providerRedirectUri")]
        public string ProviderRedirectUri { get; set; } = string.Empty;

        [JsonPropertyName("scope")]
        public string? Scope { get; set; }

        [JsonPropertyName("nonce")]
        public string? Nonce { get; set; }

        [JsonPropertyName("codeChallenge")]
        public string? CodeChallenge { get; set; }

        [JsonPropertyName("codeChallengeMethod")]
        public string? CodeChallengeMethod { get; set; }

        [JsonPropertyName("tenantId")]
        public string? TenantId { get; set; }

        [JsonPropertyName("createdAt")]
        public DateTime CreatedAt { get; set; }

        /// <summary>
        /// Where the person started a social sign-in: <see cref="SsoSignInIntent.SignUp"/> from the sign-up page,
        /// otherwise <see cref="SsoSignInIntent.LogIn"/>. Decides whether a sign-in that finds no account is asked
        /// before one is created. Absent (contexts cached before this field existed) means log in.
        /// </summary>
        [JsonPropertyName("intent")]
        public string? Intent { get; set; }

        /// <summary>
        /// A prompt to send to the social provider, only <see cref="SsoSignInIntent.SelectAccountPrompt"/> today:
        /// set when the person asked to use a different account, so the provider shows its account chooser
        /// instead of silently reusing the account it is signed in with.
        /// </summary>
        [JsonPropertyName("providerPrompt")]
        public string? ProviderPrompt { get; set; }

        /// <summary>
        /// The email the person typed on the IAM login page, sent to Google and Microsoft as <c>login_hint</c>.
        /// Only routes and pre-fills: the signed-in identity always comes from the provider. Absent (older
        /// contexts) means none; cleared when the person asks to use a different account.
        /// </summary>
        [JsonPropertyName("loginHint")]
        public string? LoginHint { get; set; }
    }

    /// <summary>The values <see cref="OidcContext.Intent"/> and <see cref="OidcContext.ProviderPrompt"/> take.</summary>
    public static class SsoSignInIntent
    {
        public const string LogIn = "login";
        public const string SignUp = "signup";
        public const string SelectAccountPrompt = "select_account";

        /// <summary>Anything but an explicit sign-up is a log in.</summary>
        public static string Normalize(string? intent) =>
            string.Equals(intent?.Trim(), SignUp, StringComparison.OrdinalIgnoreCase) ? SignUp : LogIn;

        public static bool IsSignUp(string? intent) => Normalize(intent) == SignUp;
    }
}
