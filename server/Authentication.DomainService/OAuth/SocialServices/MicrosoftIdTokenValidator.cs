using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Authentication.DomainService.OAuth
{
    /// <summary>What a Microsoft tenant's discovery document says: its issuer and its signing keys.</summary>
    public sealed record MicrosoftOpenIdMetadata(string? Issuer, IReadOnlyList<SecurityKey> SigningKeys);

    /// <summary>Reads (and caches) the signing keys and issuer of a Microsoft Entra tenant.</summary>
    public interface IMicrosoftOpenIdMetadataProvider
    {
        /// <summary>
        /// The tenant's metadata, from cache when fresh. <paramref name="forceRefresh"/> fetches again (at most every
        /// few minutes), for a token signed with a key the cached set does not have yet. Null when it cannot be read
        /// and nothing was cached before.
        /// </summary>
        Task<MicrosoftOpenIdMetadata?> GetAsync(string tenant, bool forceRefresh = false, CancellationToken cancellationToken = default);
    }

    public sealed class MicrosoftOpenIdMetadataProvider : IMicrosoftOpenIdMetadataProvider
    {
        private const string MicrosoftHost = "login.microsoftonline.com";
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(12);
        private static readonly TimeSpan MinimumRefreshInterval = TimeSpan.FromMinutes(5);

        private readonly IHttpService _httpService;
        private readonly ILogger<MicrosoftOpenIdMetadataProvider> _logger;
        private readonly ConcurrentDictionary<string, CachedMetadata> _cache = new(StringComparer.OrdinalIgnoreCase);

        public MicrosoftOpenIdMetadataProvider(IHttpService httpService, ILogger<MicrosoftOpenIdMetadataProvider> logger)
        {
            _httpService = httpService;
            _logger = logger;
        }

        private sealed record CachedMetadata(MicrosoftOpenIdMetadata Metadata, DateTime FetchedAtUtc);

        public async Task<MicrosoftOpenIdMetadata?> GetAsync(string tenant, bool forceRefresh = false, CancellationToken cancellationToken = default)
        {
            if (_cache.TryGetValue(tenant, out var cached))
            {
                var age = DateTime.UtcNow - cached.FetchedAtUtc;
                if (age < CacheLifetime && (!forceRefresh || age < MinimumRefreshInterval))
                {
                    return cached.Metadata;
                }
            }

            var fetched = await FetchAsync(tenant, cancellationToken);
            if (fetched == null)
            {
                // Keep serving the last good keys rather than failing every Microsoft sign-in on a blip.
                return cached?.Metadata;
            }

            _cache[tenant] = new CachedMetadata(fetched, DateTime.UtcNow);
            return fetched;
        }

        private async Task<MicrosoftOpenIdMetadata?> FetchAsync(string tenant, CancellationToken cancellationToken)
        {
            try
            {
                var discoveryUrl = SocialProviderEndpoints.MicrosoftDiscoveryUrl(tenant);
                var (discovery, discoveryError) = await _httpService.Get<MicrosoftDiscoveryDocument>(discoveryUrl, null, cancellationToken);
                if (discovery == null || !IsMicrosoftUrl(discovery.JwksUri))
                {
                    _logger.LogWarning("Microsoft discovery for tenant {Tenant} could not be read: {Error}", tenant, discoveryError);
                    return null;
                }

                var (jwks, jwksError) = await _httpService.Get<MicrosoftJwksDocument>(discovery.JwksUri!, null, cancellationToken);
                if (jwks?.Keys == null || jwks.Keys.Count == 0)
                {
                    _logger.LogWarning("Microsoft signing keys for tenant {Tenant} could not be read: {Error}", tenant, jwksError);
                    return null;
                }

                var keys = new List<SecurityKey>();
                foreach (var key in jwks.Keys)
                {
                    try
                    {
                        keys.Add(new JsonWebKey(key.GetRawText()));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Skipping an unreadable Microsoft signing key for tenant {Tenant}", tenant);
                    }
                }

                return keys.Count == 0 ? null : new MicrosoftOpenIdMetadata(discovery.Issuer, keys);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Microsoft metadata for tenant {Tenant} could not be read", tenant);
                return null;
            }
        }

        private static bool IsMicrosoftUrl(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && string.Equals(uri.Host, MicrosoftHost, StringComparison.OrdinalIgnoreCase);

        private sealed class MicrosoftDiscoveryDocument
        {
            [JsonPropertyName("issuer")]
            public string? Issuer { get; set; }

            [JsonPropertyName("jwks_uri")]
            public string? JwksUri { get; set; }
        }

        private sealed class MicrosoftJwksDocument
        {
            [JsonPropertyName("keys")]
            public List<JsonElement>? Keys { get; set; }
        }
    }

    /// <summary>Why a Microsoft id_token was not accepted. <see cref="None"/> means it was.</summary>
    public enum MicrosoftIdTokenFailure
    {
        None = 0,

        /// <summary>The token exchange returned no id_token.</summary>
        Missing,

        /// <summary>Bad signature, wrong audience, wrong or mismatched issuer, expired, or no tid/oid.</summary>
        Invalid,

        /// <summary>A valid token from a directory the identity provider entry does not let in.</summary>
        DirectoryNotAllowed,

        /// <summary>Microsoft's signing keys could not be read, so nothing could be checked.</summary>
        MetadataUnavailable
    }

    /// <summary>A Microsoft id_token after validation, with the identity and roles taken from it.</summary>
    public sealed class MicrosoftIdTokenValidation
    {
        public MicrosoftIdTokenFailure Failure { get; init; }
        public bool IsValid => Failure == MicrosoftIdTokenFailure.None;

        /// <summary>The validated token, for claims such as the email fallbacks.</summary>
        public JwtSecurityToken? Token { get; init; }

        /// <summary>The directory (<c>tid</c>), equal to the one inside <see cref="Issuer"/>.</summary>
        public string? TenantId { get; init; }

        /// <summary>The person's object id in that directory (<c>oid</c>), the same through every app registration.</summary>
        public string? ObjectId { get; init; }

        /// <summary>The tenant-specific issuer, <c>https://login.microsoftonline.com/{tid}/v2.0</c>.</summary>
        public string? Issuer { get; init; }

        public List<string> Roles { get; init; } = [];

        /// <summary>
        /// The <c>xms_edov</c> claim ("email domain owner verified"): true when the issuing directory owns the email's
        /// domain, false when it explicitly does not, null when the token did not carry it (the app registration did
        /// not request it, or Microsoft did not emit it for this account). Only present-and-false is a spoof signal.
        /// </summary>
        public bool? EmailDomainVerified { get; init; }

        public static MicrosoftIdTokenValidation Fail(MicrosoftIdTokenFailure failure) => new() { Failure = failure };
    }

    /// <summary>
    /// Validates the id_token Microsoft returns from the code exchange before anything in it is trusted: signature
    /// against the tenant's published keys, audience = the entry's client id, the tenant-specific v2.0 issuer whose
    /// directory equals the token's <c>tid</c> (for "common" too), and lifetime. Then applies the entry's directory
    /// rule (<see cref="MicrosoftDirectoryGate"/>).
    /// </summary>
    public interface IMicrosoftIdTokenValidator
    {
        Task<MicrosoftIdTokenValidation> ValidateAsync(string? idToken, IdentityProvider identityProvider, CancellationToken cancellationToken = default);
    }

    public sealed class MicrosoftIdTokenValidator : IMicrosoftIdTokenValidator
    {
        private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

        private readonly IMicrosoftOpenIdMetadataProvider _metadataProvider;
        private readonly ILogger<MicrosoftIdTokenValidator> _logger;

        public MicrosoftIdTokenValidator(IMicrosoftOpenIdMetadataProvider metadataProvider, ILogger<MicrosoftIdTokenValidator> logger)
        {
            _metadataProvider = metadataProvider;
            _logger = logger;
        }

        public async Task<MicrosoftIdTokenValidation> ValidateAsync(
            string? idToken, IdentityProvider identityProvider, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(identityProvider);

            if (string.IsNullOrWhiteSpace(idToken))
            {
                _logger.LogWarning("Microsoft returned no id_token; the sign-in cannot be verified");
                return MicrosoftIdTokenValidation.Fail(MicrosoftIdTokenFailure.Missing);
            }

            var tenant = SocialProviderEndpoints.MicrosoftTenantOf(identityProvider.WellKnownUrl);
            var metadata = await _metadataProvider.GetAsync(tenant, cancellationToken: cancellationToken);
            if (metadata == null || metadata.SigningKeys.Count == 0)
            {
                return MicrosoftIdTokenValidation.Fail(MicrosoftIdTokenFailure.MetadataUnavailable);
            }

            var token = Validate(idToken, identityProvider.ClientId, metadata.SigningKeys, out var keyNotFound);
            if (token == null && keyNotFound)
            {
                // Microsoft rolls its keys: a token signed with one the cache has not seen gets one refresh.
                var refreshed = await _metadataProvider.GetAsync(tenant, forceRefresh: true, cancellationToken);
                if (refreshed != null && refreshed.SigningKeys.Count > 0)
                {
                    metadata = refreshed;
                    token = Validate(idToken, identityProvider.ClientId, metadata.SigningKeys, out _);
                }
            }

            if (token == null)
            {
                return MicrosoftIdTokenValidation.Fail(MicrosoftIdTokenFailure.Invalid);
            }

            var tenantId = Claim(token, "tid");
            var objectId = Claim(token, "oid");
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId))
            {
                _logger.LogWarning("Microsoft id_token has no tid or oid; it names no identity");
                return MicrosoftIdTokenValidation.Fail(MicrosoftIdTokenFailure.Invalid);
            }

            if (!MicrosoftDirectoryGate.Allows(tenant, tenantId, metadata.Issuer))
            {
                _logger.LogWarning(
                    "Microsoft sign-in from directory {TenantId} refused: the identity provider entry allows {Tenant}",
                    tenantId,
                    tenant);
                return MicrosoftIdTokenValidation.Fail(MicrosoftIdTokenFailure.DirectoryNotAllowed);
            }

            return new MicrosoftIdTokenValidation
            {
                Token = token,
                TenantId = tenantId,
                ObjectId = objectId,
                Issuer = token.Issuer,
                Roles = token.Claims
                    .Where(c => c.Type == "roles" && !string.IsNullOrWhiteSpace(c.Value))
                    .Select(c => c.Value)
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                EmailDomainVerified = ParseBool(Claim(token, "xms_edov"))
            };
        }

        private JwtSecurityToken? Validate(string idToken, string? clientId, IReadOnlyList<SecurityKey> keys, out bool keyNotFound)
        {
            keyNotFound = false;
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var parameters = new TokenValidationParameters
            {
                ValidateAudience = true,
                // The token comes back from IAM's own code exchange made with this client id, so it names the same app.
                // A stored client id in another case or with spaces (Microsoft accepts both in the exchange) must not
                // refuse it; the exact compare did on prod after #719.
                AudienceValidator = (audiences, _, _) => AudienceMatches(audiences, clientId),
                ValidateIssuer = true,
                IssuerValidator = ValidateIssuer,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ClockSkew = ClockSkew,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = keys,
                RequireSignedTokens = true,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256]
            };

            try
            {
                handler.ValidateToken(idToken, parameters, out var validated);
                return validated as JwtSecurityToken;
            }
            catch (SecurityTokenSignatureKeyNotFoundException ex)
            {
                keyNotFound = true;
                _logger.LogInformation(ex, "Microsoft id_token is signed with a key not in the cached set");
                return null;
            }
            catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
            {
                _logger.LogWarning("Microsoft id_token rejected: {Reason}", ex.GetType().Name);
                return null;
            }
        }

        private bool AudienceMatches(IEnumerable<string>? audiences, string? clientId)
        {
            var expected = NormalizeClientId(clientId);
            var received = audiences?.ToList() ?? [];
            if (expected.Length > 0
                && received.Any(a => string.Equals(NormalizeClientId(a), expected, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            // Client ids are not secrets: logging both shows what differs.
            _logger.LogWarning(
                "Microsoft id_token audience [{Audiences}] does not match the identity provider's client id [{ClientId}]",
                string.Join(", ", received),
                clientId);
            return false;
        }

        private static string NormalizeClientId(string? value) => (value ?? string.Empty).Trim().Trim('{', '}').Trim();

        /// <summary>
        /// Only Microsoft's tenant-specific v2.0 issuer is accepted, and only when its directory is the one the token
        /// itself names in <c>tid</c>; a "common" entry gets tokens from any directory, each with its own issuer.
        /// </summary>
        private static string ValidateIssuer(string issuer, SecurityToken securityToken, TokenValidationParameters validationParameters)
        {
            var issuerTenant = MicrosoftDirectoryGate.TenantOfIssuer(issuer);
            var tokenTenant = securityToken is JwtSecurityToken jwt ? Claim(jwt, "tid") : null;
            if (issuerTenant == null || !string.Equals(issuerTenant, tokenTenant, StringComparison.OrdinalIgnoreCase))
            {
                throw new SecurityTokenInvalidIssuerException("The issuer is not the token's own Microsoft directory.");
            }

            return issuer;
        }

        private static string? Claim(JwtSecurityToken token, string type) =>
            token.Claims.FirstOrDefault(c => c.Type == type)?.Value;

        /// <summary>A JSON boolean claim arrives here as a string; map it, treating anything unexpected as absent (null).</summary>
        private static bool? ParseBool(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var normalized = value.Trim();
            if (string.Equals(normalized, "true", StringComparison.OrdinalIgnoreCase) || normalized == "1")
            {
                return true;
            }

            if (string.Equals(normalized, "false", StringComparison.OrdinalIgnoreCase) || normalized == "0")
            {
                return false;
            }

            return null;
        }
    }

    /// <summary>
    /// Which directories an identity provider entry lets in, by the tenant its discovery URL names: a directory id
    /// only that directory; a domain only the directory that owns it (its discovery issuer); "organizations" any
    /// work or school directory; "consumers" personal accounts only; "common" anyone.
    /// </summary>
    public static partial class MicrosoftDirectoryGate
    {
        [GeneratedRegex(@"^https://login\.microsoftonline\.com/(?<tid>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/v2\.0$", RegexOptions.CultureInvariant)]
        private static partial Regex IssuerPattern();

        /// <summary>The directory id inside a Microsoft v2.0 issuer, or null for anything else.</summary>
        public static string? TenantOfIssuer(string? issuer)
        {
            if (string.IsNullOrWhiteSpace(issuer))
            {
                return null;
            }

            var match = IssuerPattern().Match(issuer);
            return match.Success ? match.Groups["tid"].Value : null;
        }

        /// <param name="entryTenant">The tenant the entry's discovery URL names.</param>
        /// <param name="tokenTenantId">The validated token's <c>tid</c>.</param>
        /// <param name="entryDiscoveryIssuer">The entry tenant's discovery <c>issuer</c>; resolves a domain to its directory.</param>
        public static bool Allows(string entryTenant, string tokenTenantId, string? entryDiscoveryIssuer)
        {
            if (string.IsNullOrWhiteSpace(tokenTenantId))
            {
                return false;
            }

            var tenant = entryTenant?.Trim() ?? string.Empty;
            if (tenant.Length == 0 || string.Equals(tenant, SocialProviderEndpoints.MicrosoftDefaultTenant, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var isConsumer = string.Equals(tokenTenantId, SocialProviderEndpoints.MicrosoftConsumerTenantId, StringComparison.OrdinalIgnoreCase);
            if (string.Equals(tenant, SocialProviderEndpoints.MicrosoftOrganizationsTenant, StringComparison.OrdinalIgnoreCase))
            {
                return !isConsumer;
            }

            if (string.Equals(tenant, SocialProviderEndpoints.MicrosoftConsumersTenant, StringComparison.OrdinalIgnoreCase))
            {
                return isConsumer;
            }

            if (Guid.TryParse(tenant, out _))
            {
                return string.Equals(tenant, tokenTenantId, StringComparison.OrdinalIgnoreCase);
            }

            // A verified domain: the directory that owns it is the one its discovery document names.
            var owner = TenantOfIssuer(entryDiscoveryIssuer);
            return owner != null && string.Equals(owner, tokenTenantId, StringComparison.OrdinalIgnoreCase);
        }
    }
}
