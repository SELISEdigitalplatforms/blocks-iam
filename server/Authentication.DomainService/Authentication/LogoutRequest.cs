using System.Text.Json.Serialization;

namespace Authentication.DomainService.Authentication
{
    public sealed class LogoutRequest
    {
        public string? RefreshToken { get; set; }

        /// <summary>
        /// The standard OAuth name (<c>refresh_token</c>), which the Blocks CLI sends. Used only when
        /// <c>refreshToken</c> is not present.
        /// </summary>
        [JsonPropertyName("refresh_token")]
        public string? OAuthRefreshToken { get; set; }
    }

    public sealed class LogoutAllRequest
    {
        public bool UseBackchannel { get; set; } = false;
    }

    public sealed class LogoutResponse
    {
        public bool IsSuccess { get; set; }

        [JsonIgnore]
        public IReadOnlyList<string> IdpSessionIds { get; set; } = Array.Empty<string>();
    }
}
