using System.Diagnostics.CodeAnalysis;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Authentication
{
    /// <summary>
    /// The one rule for "is this application address registered for this client", shared by authorize,
    /// <c>POST /api/oidc/login</c>, the return-target endpoint and the account-email links.
    /// <para>
    /// A requested address is registered only when it equals an entry exactly: ordinal, with no case
    /// folding, trailing-slash, encoding or default-port normalisation (RFC 6749 section 3.1.2.3).
    /// The trusted origin is looser on purpose, for the "back to the application" controls: it never
    /// echoes the requested value and is always built from the matching registered entry.
    /// </para>
    /// </summary>
    public static class RegisteredRedirectUris
    {
        /// <summary>
        /// A client id as it may appear in a log line: line breaks removed, so a crafted id cannot
        /// forge entries. The requested address itself is never logged.
        /// </summary>
        public static string ForLog(string? clientId) =>
            (clientId ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);

        /// <summary>Found in the request's tenant and active.</summary>
        public static bool IsUsable([NotNullWhen(true)] OidcClientRegistration? client) =>
            client != null && client.IsActive;

        /// <summary>
        /// Whether <paramref name="redirectUri"/> is non-blank and equals one of the client's registered
        /// entries exactly.
        /// </summary>
        public static bool IsRegistered(OidcClientRegistration? client, string? redirectUri) =>
            client?.RedirectUris != null
            && !string.IsNullOrWhiteSpace(redirectUri)
            && client.RedirectUris.Contains(redirectUri, StringComparer.Ordinal);

        /// <summary>
        /// The application origin <paramref name="redirectUri"/> may lead back to: built from the first
        /// registered http(s) entry with the same scheme, host and effective port, as lower-case
        /// <c>scheme://host[:port]</c> with the port only when it is not the scheme's default.
        /// Null when the requested address is not an absolute http(s) URL with a host and no user-info,
        /// or when no registered entry shares its scheme, host and port.
        /// </summary>
        public static string? TrustedOrigin(OidcClientRegistration? client, string? redirectUri)
        {
            if (client?.RedirectUris == null || !TryParseWebUri(redirectUri, out var requested))
            {
                return null;
            }

            foreach (var entry in client.RedirectUris)
            {
                if (TryParseWebUri(entry, out var registered) && SameOrigin(requested, registered))
                {
                    return BuildOrigin(registered);
                }
            }

            return null;
        }

        private static bool TryParseWebUri(string? value, out Uri uri)
        {
            uri = null!;
            if (string.IsNullOrWhiteSpace(value)
                || !Uri.TryCreate(value, UriKind.Absolute, out var parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                || !string.IsNullOrEmpty(parsed.UserInfo)
                || string.IsNullOrEmpty(parsed.Host))
            {
                return false;
            }

            uri = parsed;
            return true;
        }

        private static bool SameOrigin(Uri a, Uri b) =>
            string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port;

        private static string BuildOrigin(Uri registered)
        {
            var scheme = registered.Scheme.ToLowerInvariant();
            var host = registered.IdnHost.ToLowerInvariant();
            if (registered.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('['))
            {
                host = $"[{host}]";
            }

            return registered.IsDefaultPort
                ? $"{scheme}://{host}"
                : $"{scheme}://{host}:{registered.Port}";
        }
    }
}
