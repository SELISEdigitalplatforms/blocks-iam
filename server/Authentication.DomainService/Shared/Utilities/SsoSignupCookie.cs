using Blocks.Genesis;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;

namespace Authentication.DomainService.Utilities;

/// <summary>
/// Writes the cookie that binds a paused SSO sign-up to the browser that started it
/// (<c>blocks-sso-signup-{tenantId}</c>). The value is a random secret whose hash the pending sign-up stores,
/// so knowing the confirmation id from the page URL is not enough to complete it.
/// HttpOnly, Secure, SameSite=Lax, Path=/, the same scope as the signup-link session cookie.
/// The key-based members serve the other browser-bound pause, the account link (<c>blocks-sso-link-{tenantId}</c>).
/// </summary>
public static class SsoSignupCookie
{
    public static void Append(
        HttpRequest request,
        HttpResponse response,
        Tenant? tenant,
        string? tenantId,
        string secret,
        DateTime expiresUtc) =>
        AppendKey(request, response, tenant, IdpConstants.BuildSsoSignupCookieKey(tenantId), secret, expiresUtc);

    public static string? Read(HttpRequest request, string? tenantId) =>
        ReadKey(request, IdpConstants.BuildSsoSignupCookieKey(tenantId));

    /// <summary>Expires the cookie under the same scope <see cref="Append"/> wrote it with.</summary>
    public static void Clear(HttpRequest request, HttpResponse response, Tenant? tenant, string? tenantId) =>
        ClearKey(request, response, tenant, IdpConstants.BuildSsoSignupCookieKey(tenantId));

    public static void AppendKey(
        HttpRequest request,
        HttpResponse response,
        Tenant? tenant,
        string cookieKey,
        string secret,
        DateTime expiresUtc)
    {
        response.Cookies.Append(cookieKey, secret, CreateOptions(request, tenant, expiresUtc));
    }

    public static string? ReadKey(HttpRequest request, string cookieKey) => request.Cookies[cookieKey];

    public static void ClearKey(HttpRequest request, HttpResponse response, Tenant? tenant, string cookieKey)
    {
        response.Cookies.Delete(cookieKey, CreateOptions(request, tenant, DateTime.UtcNow.AddDays(-1)));
    }

    private static CookieOptions CreateOptions(HttpRequest request, Tenant? tenant, DateTime expiresUtc)
    {
        var options = DomainResolver.CreateCookieOptions(IdpSessionCookie.ResolveCookieDomain(tenant, request), expiresUtc);
        options.SameSite = SameSiteMode.Lax;
        options.Secure = true;
        options.HttpOnly = true;
        options.Path = "/";
        return options;
    }
}
