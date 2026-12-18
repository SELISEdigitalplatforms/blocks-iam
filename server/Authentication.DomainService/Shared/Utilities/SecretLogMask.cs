using System.Security.Cryptography;
using System.Text;

namespace Authentication.DomainService.Utilities
{
    /// <summary>
    /// Turns a bearer secret into a value a log line may carry. Two kinds of value need it:
    /// <list type="bullet">
    /// <item>An IdP session id. It is the <c>idp_session_id_{tenantId}</c> cookie itself, so
    /// /oidc/authorize signs its owner in from that value alone.</item>
    /// <item>A refresh token id, which is the token the client presents.</item>
    /// </list>
    /// Logs are readable by more people than the session store (the OS log viewer, archives,
    /// Loki). Writing these values verbatim let a log reader take over the sessions they named
    /// (ARTEX 2026-12-16, #162/#173).
    ///
    /// The fingerprint is the first 12 hex characters of the value's SHA-256. It cannot be turned
    /// back into the value and reveals none of its characters. Lines about the same session still
    /// share a fingerprint. To find a stored session's lines, compute the same fingerprint from its
    /// <c>SessionId</c> and search for it.
    /// </summary>
    public static class SecretLogMask
    {
        private const int FingerprintLength = 12;

        public static string Fingerprint(string? secret)
        {
            if (string.IsNullOrEmpty(secret))
                return string.Empty;

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
            return Convert.ToHexString(hash, 0, FingerprintLength / 2).ToLowerInvariant();
        }
    }
}
