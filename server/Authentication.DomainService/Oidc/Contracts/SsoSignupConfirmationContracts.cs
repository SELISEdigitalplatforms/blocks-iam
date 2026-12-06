using System.Text.Json.Serialization;

namespace Authentication.DomainService.Oidc.Contracts
{
    /// <summary>
    /// Body of <c>POST /oidc/signup-confirmations/{confirmationId}/confirm</c>: "Create account" on the
    /// "No account for this email yet" page.
    /// </summary>
    public sealed class ConfirmSsoSignupRequest
    {
        /// <summary>
        /// The name for the organization a new account gets of its own. Read only when the page asked for it
        /// (<see cref="SsoSignupConfirmationResponse.AsksOrganizationName"/>); blank keeps the generated name.
        /// </summary>
        [JsonPropertyName("organization_name")]
        public string? OrganizationName { get; set; }
    }

    /// <summary>
    /// What the "No account for this email yet" page shows. Answered only to the browser holding the
    /// confirmation's cookie, since it names the email the provider returned.
    /// </summary>
    public sealed class SsoSignupConfirmationResponse
    {
        /// <summary>The provider key, for example "google" or "microsoft".</summary>
        [JsonPropertyName("provider")]
        public string Provider { get; set; } = string.Empty;

        [JsonPropertyName("email")]
        public string Email { get; set; } = string.Empty;

        [JsonPropertyName("display_name")]
        public string? DisplayName { get; set; }

        /// <summary>True when a new account would get an organization of its own, so the page asks its name.</summary>
        [JsonPropertyName("asks_organization_name")]
        public bool AsksOrganizationName { get; set; }

        /// <summary>The name used when the person leaves the organization name blank, when one is known.</summary>
        [JsonPropertyName("suggested_organization_name")]
        public string? SuggestedOrganizationName { get; set; }

        /// <summary>The hosted log in page of the OIDC request this sign-in belongs to ("Back to log in").</summary>
        [JsonPropertyName("login_url")]
        public string LoginUrl { get; set; } = string.Empty;
    }
}
