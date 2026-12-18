using System.Text.Json.Serialization;

namespace Authentication.DomainService.Authentication.RequestModel
{
    /// <summary>
    /// Body of <c>POST auth/login-options/by-email</c>. Exactly one of <see cref="Email"/> or
    /// <see cref="Domain"/>, and at most one of <see cref="ClientId"/> or <see cref="OidcClientId"/>.
    /// Null, empty and blank values count as absent. The project never comes from here.
    /// </summary>
    public sealed class LoginOptionsByEmailRequest
    {
        [JsonPropertyName("email")]
        public string? Email { get; set; }

        [JsonPropertyName("domain")]
        public string? Domain { get; set; }

        /// <summary>The IAM login page's OIDC client: its options apply.</summary>
        [JsonPropertyName("client_id")]
        public string? ClientId { get; set; }

        /// <summary>An app's own login form naming its OIDC client: the embedded options narrowed by it apply.</summary>
        [JsonPropertyName("oidcClientId")]
        public string? OidcClientId { get; set; }
    }
}
