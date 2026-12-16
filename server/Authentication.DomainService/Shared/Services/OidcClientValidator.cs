using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Idp.DomainService.Oidc.Contracts;
using System.Security.Cryptography;
using System.Text;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Shared.Services
{
    /// <summary>
    /// Single source of truth for which OAuth grant types a given <see cref="OidcClientRegistration"/>
    /// may use. The effective grant set is derived from the boolean <see cref="OidcClientRegistration.IsDeviceFlowClient"/>
    /// flag and the standard three-grant set (authorization_code, refresh_token, client_credentials) —
    /// the boolean determines the client's capability mode; no grant-type list is persisted on the client.
    /// </summary>
    public static class OidcClientValidator
    {
        public static bool IsGrantAllowed(OidcClientRegistration? client, string grantType)
        {
            if (client == null || !client.IsActive)
            {
                return false;
            }

            if (string.Equals(grantType, GrantTypes.DeviceCode, StringComparison.OrdinalIgnoreCase))
            {
                return client.IsDeviceFlowClient;
            }

            if (string.Equals(grantType, GrantTypes.AuthCode, StringComparison.OrdinalIgnoreCase))
            {
                return !client.IsDeviceFlowClient;
            }

            // Device clients mint their initial token via the device_code grant, but RFC 8628
            // still expects them to refresh like any other client — refresh_token is not
            // authorization_code and must not be gated on IsDeviceFlowClient.
            if (string.Equals(grantType, GrantTypes.RefreshToken, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(grantType, GrantTypes.ClientCredential, StringComparison.OrdinalIgnoreCase))
            {
                if (client.IsDeviceFlowClient)
                {
                    return false;
                }

                var method = client.TokenEndpointAuthMethod;
                return !string.IsNullOrWhiteSpace(method)
                    && !string.Equals(method, "none", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        public static bool RequiresClientAuthentication(OidcClientRegistration? client)
        {
            if (client == null)
            {
                return false;
            }

            if (string.Equals(client.ClientType, "public", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return !string.IsNullOrWhiteSpace(client.TokenEndpointAuthMethod)
                && !string.Equals(client.TokenEndpointAuthMethod, "none", StringComparison.OrdinalIgnoreCase);
        }

        public static bool SecretsMatch(string? presentedSecret, string? registeredSecret)
        {
            if (string.IsNullOrEmpty(presentedSecret) || string.IsNullOrEmpty(registeredSecret))
            {
                return false;
            }

            var presented = Encoding.UTF8.GetBytes(presentedSecret);
            var registered = Encoding.UTF8.GetBytes(registeredSecret);
            return presented.Length == registered.Length
                && CryptographicOperations.FixedTimeEquals(presented, registered);
        }

        public static bool IsPublicClient(OidcClientRegistration? client, string grantType)
        {
            if (client == null)
            {
                return false;
            }

            if (string.Equals(grantType, GrantTypes.DeviceCode, StringComparison.OrdinalIgnoreCase))
            {
                return client.IsDeviceFlowClient;
            }

            if (string.Equals(grantType, GrantTypes.AuthCode, StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(client.ClientType, "public", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        /// <summary>
        /// Whether an authorization code for this client may only be redeemed with PKCE. Every client
        /// that does not authenticate at the token endpoint has no proof but PKCE (RFC 9700 2.1.1) —
        /// not only those marked <c>public</c>: a registration with a blank type and no auth method
        /// used to need neither a secret nor a verifier.
        /// </summary>
        public static bool RequiresPkceForCodeExchange(OidcClientRegistration? client) =>
            client != null && !RequiresClientAuthentication(client);

        /// <summary>
        /// The scope an authorization request is granted (RFC 6749 3.3): only standard OIDC scopes,
        /// and of those only what the client is registered for when it has a list. <c>openid</c> and
        /// <c>offline_access</c> are always kept — the request was validated to carry <c>openid</c>, and
        /// IAM adds <c>offline_access</c> to every saved client. Unknown values are dropped, not refused,
        /// so no existing sign-in breaks.
        /// </summary>
        public static string FilterAuthorizeScope(OidcClientRegistration? client, string? requestedScope)
        {
            var registered = client?.AllowedScopes?
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var restrictToRegistered = registered is { Count: > 0 };

            var granted = (requestedScope ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(s => ScopeConstants.StandardOidc.Contains(s, StringComparer.Ordinal))
                .Where(s => !restrictToRegistered
                    || ScopeConstants.AlwaysGranted.Contains(s, StringComparer.Ordinal)
                    || registered!.Contains(s))
                .Distinct(StringComparer.Ordinal);

            return string.Join(' ', granted);
        }

        public static IReadOnlyList<string> ValidateScopes(
            OidcClientRegistration? client,
            string? requestedScope,
            IEnumerable<string> supportedScopes)
        {
            if (client == null)
            {
                return [];
            }

            var allowed = new HashSet<string>(client.AllowedScopes ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var supported = new HashSet<string>(supportedScopes, StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(requestedScope))
            {
                return allowed.Intersect(supported).ToList();
            }

            var requested = requestedScope
                .Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            var result = new List<string>();
            foreach (var s in requested)
            {
                if (allowed.Contains(s) && supported.Contains(s))
                {
                    result.Add(s);
                }
            }
            return result;
        }
    }

    public static class ScopeConstants
    {
        public static readonly IReadOnlyList<string> Supported = new[]
        {
            "openid",
            "profile",
            "email",
            "offline_access"
        };

        /// <summary>The OIDC Core 5.4 scopes plus <c>offline_access</c>: what an authorize request may carry.</summary>
        public static readonly IReadOnlyList<string> StandardOidc = new[]
        {
            "openid",
            "profile",
            "email",
            "phone",
            "address",
            "offline_access"
        };

        /// <summary>Kept for every client whatever its registered list says.</summary>
        public static readonly IReadOnlyList<string> AlwaysGranted = new[] { "openid", "offline_access" };
    }
}