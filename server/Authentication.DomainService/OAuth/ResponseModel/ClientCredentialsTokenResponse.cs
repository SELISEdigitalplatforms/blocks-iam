using System.Text.Json.Serialization;

namespace Authentication.DomainService.OAuth.ResponseModel
{
    /// <summary>
    /// The success answer of the <c>client_credentials</c> grant. Every name is explicit, so renaming a property
    /// here never changes the answer.
    /// </summary>
    public sealed class ClientCredentialsTokenResponse
    {
        // The camelCase fields are kept for existing apps that read them. Do not remove them.
        [JsonPropertyName("accessToken")]
        public string? AccessToken { get; init; }

        [JsonPropertyName("tokenType")]
        public string TokenType { get; init; } = "Bearer";

        /// <summary>The token's lifetime in seconds.</summary>
        [JsonPropertyName("expiresIn")]
        public int ExpiresIn { get; init; }

        [JsonPropertyName("expiresUtc")]
        public DateTime ExpiresUtc { get; init; }

        // The same values under the names of RFC 6749 section 5.1, which standard OAuth tools read.
        [JsonPropertyName("access_token")]
        public string? StandardAccessToken => AccessToken;

        [JsonPropertyName("token_type")]
        public string StandardTokenType => TokenType;

        [JsonPropertyName("expires_in")]
        public int StandardExpiresIn => ExpiresIn;
    }
}
