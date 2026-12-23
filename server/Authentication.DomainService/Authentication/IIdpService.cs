using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Authentication.DomainService.Authentication
{
    /// <summary>
    /// IDP Service
    /// Handles identity provider flow initiation and callback handling for OIDC
    /// </summary>
    public interface IIdpService
    {
        /// <summary>
        /// Start authentication flow with identity provider
        /// Generates OIDC state, nonce, and PKCE parameters
        /// Returns redirect to provider authorize endpoint
        ///
        /// <para>
        /// With <paramref name="flow"/> set to <c>signup</c> everything up to and including
        /// the cached flow context is identical; only the returned <c>redirect_uri</c>
        /// differs, pointing at the IAM signup page rather than at authorize. The signup
        /// page links back to <c>/oidc/login</c>, which replays this state, so the context
        /// has to be there for <see cref="HandleCallbackAsync"/> to redeem.
        /// </para>
        /// </summary>
        Task<IActionResult> StartAuthenticationFlowAsync(string clientId, string redirectUri, string? forwardedTo, string? flow = null, HttpRequest? httpRequest = null);

        /// <summary>
        /// Handle authorization code callback from identity provider
        /// Validates state, exchanges code for tokens, creates user session
        /// RFC 6749: OAuth 2.0 Authorization Code Flow | RFC 7636: PKCE
        /// </summary>
        Task<IActionResult> HandleCallbackAsync(string? code, string? state, string? error, string? error_description, HttpRequest httpRequest, HttpResponse httpResponse);

        Task<IActionResult> GetUiConfigAsync();

        /// <summary>
        /// Whether <paramref name="redirectUri"/> is registered for the usable client <paramref name="clientId"/>
        /// in the request's tenant, and which application origin the sign-in pages may lead back to.
        /// Always answers 200 with <see cref="ReturnTargetResponse"/>; the body is the same for an unknown
        /// client as for an unregistered address, and holds no requested value that is not a registered entry.
        /// </summary>
        Task<IActionResult> GetReturnTargetAsync(string? clientId, string? redirectUri);

        /// <summary>
        /// Reports whether a candidate password satisfies the tenant's rule, without disclosing
        /// what the rule is. Runs the same check the account endpoints enforce on submit.
        /// </summary>
        Task<IActionResult> CheckPasswordAsync(string? password);
    }

    /// <summary>Body of <c>GET /api/idp/return-target</c>.</summary>
    public sealed class ReturnTargetResponse
    {
        /// <summary>The registered entry equal to the requested address, or null.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("redirectUri")]
        public string? RedirectUri { get; init; }

        /// <summary>The trusted origin built from a registered http(s) entry, or null.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("applicationOrigin")]
        public string? ApplicationOrigin { get; init; }
    }
}
