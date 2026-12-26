using Authentication.DomainService.Authentication.RequestModel;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.ResponseModel;
using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Authentication
{
    public interface IAuthenticationService
    {
        Task<IActionResult> BuildFlowResultAsync(AuthenticationFlowResult result, HttpContext httpContext);
        Task<bool> UpdateIdpSessionForLogoutAsync(HttpContext httpContext, ClaimsPrincipal user, bool isGlobalLogout);
        Task<bool> UpdateIdpSessionForLogoutAsync(HttpContext httpContext, ClaimsPrincipal user, bool isGlobalLogout, IEnumerable<string>? fallbackSessionIds);
        void ClearIdpSessionCookie(HttpResponse response);
        Task<LogoutResponse> LogoutUser(string refreshToken, HttpRequest httpRequest);
        Task<LogoutResponse> LogoutAll(HttpRequest httpRequest);
        Task<LogoutResponse> LogoutUserFromAllSites(HttpRequest httpRequest);
        Task<LogoutResponse> LogoutUserFromAllSites(HttpRequest httpRequest, string? explicitRefreshToken);
        Task<LogoutFlowResult> ExecuteLogoutAsync(LogoutRequest request, HttpContext httpContext);
        string CookieToken(HttpRequest request);
        bool DeleteCookie(HttpRequest request);
        bool DeleteAllCookies(HttpRequest request);
        Task AppendSessionCookies(HttpContext httpContext, string? accessToken, string? refreshToken, DateTime? accessExpiresUtc = null, DateTime? refreshExpiresUtc = null);
        Task<IActionResult> GetLoginOptionsAsync(string? oidcClientId = null, string? appClientId = null);
        Task<IActionResult> GetSocialAuthorizationUrlAsync(string clientId, string redirectUri, string? appClientId = null);
        /// <summary>
        /// The allowed social provider entries that serve an email's domain, in the <c>ssoInfo</c> shape of
        /// <see cref="GetLoginOptionsAsync"/>. Never reads accounts.
        /// </summary>
        Task<IActionResult> GetLoginOptionsByEmailAsync(LoginOptionsByEmailRequest? request);
        /// <summary>
        /// <see cref="GetSocialAuthorizationUrlAsync"/> for a JSON body, with an optional login hint and
        /// <c>prompt=select_account</c> for Google and Microsoft.
        /// </summary>
        Task<IActionResult> InitiateSocialAuthenticationAsync(InitiateSocialAuthenticationRequest request);
        Task<IActionResult> GetOidcSocialAuthorizationUrlAsync(string providerClientId, string oidcState, string providerRedirectUri);
        Task<OidcClientRegistration> GetClientCredentialAsync(string clientId);
        Task<object> HandleTokenResponseConditionallyAsync(TokenResponse response, HttpResponse httpResponse, bool useTokensCookie, string? clientId = null);
        Task<ClaimsPrincipal?> GetPrincipalFromTokenAsync(HttpRequest request, string tenantId, bool IsUserInfoGetRequest = false);
        Task<(bool IsValid, Dictionary<string, object> UserInfo)> BuildOidcUserInfoAsync(ClaimsPrincipal principal);
        /// <summary>Standard OIDC UserInfo claims for the token's user, or null when the token names no user.</summary>
        Task<Dictionary<string, object>?> BuildStandardOidcUserInfoAsync(ClaimsPrincipal principal);
        Task<bool> TriggerBackchannelLogoutAllAsync(HttpRequest httpRequest);
        Task<bool> EnsureIdpSessionForOidcCallbackAsync(HttpContext httpContext, string userId, string tenantId);
        Task<BaseResponse> CreateIdentityProviderAsync(SaveIdentityProviderRequest request);
        Task<IdentityProvider?> GetIdentityProviderAsync(string provider);
        Task<IdentityProviderResponse?> GetIdentityProviderByIdAsync(string id);
        Task<List<IdentityProviderResponse>> GetAllIdentityProvidersAsync();
        Task<BaseResponse> UpdateIdentityProviderAsync(string id, UpdateIdentityProviderRequest request);
        Task<BaseResponse> DeleteIdentityProviderAsync(string id);
        Task<BaseResponse> UpdateIdentityProviderStatusAsync(string id, bool isActive);
        Task<RotateOidcClientSecretResponse> RotateOidcClientSecretAsync(string itemId);
        /// <summary>
        /// Whether <paramref name="targetTenantId"/> is shared with <paramref name="userId"/> through
        /// ProjectPeoples. The person is a member when one of their rows for that tenant has
        /// <c>IsCreator == true</c> OR <c>IsInvitationConfirmed == true</c>; an invitation that is not
        /// accepted yet does not count, and a missing or non-boolean flag reads as false. Re-checked on
        /// impersonation start AND on every impersonated refresh, so a revoked share ends the session at
        /// the next rotation rather than surviving to the absolute cap.
        /// Fails closed: an error reading the share reads as "not shared".
        /// </summary>
        Task<bool> IsTenantSharedWithUserAsync(string userId, string targetTenantId);
        Task<IActionResult> ExecuteImpersonateAsync(ImpersonateRequest request, HttpRequest httpRequest, HttpResponse httpResponse);
        Task<IActionResult> ExecuteStopImpersonationAsync(StopImpersonationRequest request, HttpRequest httpRequest, HttpResponse httpResponse);
    }

public sealed class LogoutFlowResult
    {
        public LogoutResponse? LogoutResponse { get; set; }
        public int StatusCode { get; set; } = StatusCodes.Status400BadRequest;
        public string? Error { get; set; }
        public string? ErrorDescription { get; set; }
    }
}
