using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;

namespace Authentication.DomainService.Shared.RequestModel
{
    public sealed class ImpersonateRequest
    {
        private const string TargetTenantIdField = "targeted_tenant_id";

        // ModelBinder only names the field in the validation answer; the JSON name comes from JsonPropertyName.
        [JsonPropertyName(TargetTenantIdField)]
        [ModelBinder(Name = TargetTenantIdField)]
        [Required(ErrorMessage = TargetTenantIdField + " is required.")]
        public string TargetTenantId { get; set; }

        [JsonPropertyName("organization_id")]
        public string? OrganizationId { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("impersonation_id")]
        public string? ImpersonationId { get; set; }

        /// <summary>
        /// The user starting the impersonation, set only by the server's own sign-in flow (the IdP callback).
        /// Never read from a request body: an HTTP caller's user always comes from its token.
        /// </summary>
        [JsonIgnore]
        public string? ImpersontingUserId { get; set; }

        [JsonPropertyName("client_id")]
        public string? ClientId {get; set;}

    }

    public sealed class StopImpersonationRequest
    {
        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("impersonation_id")]
        public string? ImpersonationId { get; set; }
    }

    public sealed class ImpersonateResponse
    {
        public bool impersonation_mode { get; set; } = true;
        public bool org_switched { get; set; } = false;
    }

    public sealed class StopImpersonationResponse
    {
        public bool impersonation_mode { get; set; } = false;
        public string? error { get; set; }
    }
}
