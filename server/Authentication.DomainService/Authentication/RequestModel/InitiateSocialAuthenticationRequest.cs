using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Authentication.DomainService.Authentication.RequestModel
{
    /// <summary>
    /// Body of <c>POST auth/social/initiate</c>: the GET's parameters plus an optional login hint and
    /// provider prompt. <see cref="ClientId"/> and <see cref="RedirectUri"/> are required, so a missing,
    /// empty or blank value is refused by model validation before the service runs, as on the GET.
    /// </summary>
    public sealed class InitiateSocialAuthenticationRequest
    {
        /// <summary>The provider's client id, as <c>login-options</c> <c>ssoInfo</c> lists it.</summary>
        [Required]
        [JsonPropertyName("clientId")]
        public string ClientId { get; set; } = null!;

        [Required]
        [JsonPropertyName("redirectUri")]
        public string RedirectUri { get; set; } = null!;

        /// <summary>The app's own OIDC client, whose sign-in rules apply as well.</summary>
        [JsonPropertyName("oidcClientId")]
        public string? OidcClientId { get; set; }

        /// <summary>The email the user typed; sent to Google and Microsoft as <c>login_hint</c>.</summary>
        [JsonPropertyName("loginHint")]
        public string? LoginHint { get; set; }

        /// <summary>Only <c>select_account</c>; sent to Google and Microsoft as <c>prompt</c>.</summary>
        [JsonPropertyName("prompt")]
        public string? Prompt { get; set; }
    }
}
