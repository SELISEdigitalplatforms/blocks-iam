using Authentication.DomainService.Oidc.Repositories;
using Azure.Core;
using Azure.Identity;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Blocks.Genesis;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Iam.DomainService.Entities;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Utilities;
using Blocks.Genesis.Entities.Iam;

namespace Idp.DomainService.Oidc.Services;

public interface ITokenGenerationService
{
    Task<string> GenerateIdTokenAsync(Contracts.OidcClaims claims, string issuer, int expiresInSeconds);
    Task<string> GenerateAccessTokenAsync(Contracts.OidcClaims claims, string issuer, int expiresInSeconds);
    Task<RefreshTokenModel> GenerateRefreshTokenAsync(Contracts.OidcClaims claims, string issuer, bool isImpersonation, string? idpSessionId = null);
}

public interface IPkceService
{
    Task<bool> ValidateVerifierAsync(string codeChallenge, string codeVerifier, string? codeChallengeMethod);
    string GenerateRandomCode(int length);
}

public interface IDiscoveryService
{
    /// <summary>Null when the tenant in the request is unknown.</summary>
    Task<Contracts.DiscoveryMetadata?> GetMetadataAsync();
    /// <summary>Null when the tenant in the request is unknown.</summary>
    Task<Contracts.OAuthAuthorizationServerMetadata?> GetAuthorizationServerMetadataAsync();
}

public interface IJwksService
{
    Task<Contracts.JwksResponse> GetKeysAsync();
}

public sealed class OidcSigningKeyMaterial
{
    public OidcSigningKeyMaterial()
    {
        var rsa = RSA.Create(2048);
        Rsa = rsa;
        SecurityKey = new RsaSecurityKey(rsa)
        {
            KeyId = Guid.NewGuid().ToString("n")
        };
        SigningCredentials = new SigningCredentials(SecurityKey, SecurityAlgorithms.RsaSha256);
    }

    public RSA Rsa { get; }
    public RsaSecurityKey SecurityKey { get; }
    public SigningCredentials SigningCredentials { get; }
}

    public sealed class TokenGenerationService : ITokenGenerationService
    {
        private readonly OidcSigningKeyMaterial _keyMaterial;
        private readonly ITenants _tenants;
        private readonly ICacheClient _cacheClient;
        private readonly UnifiedTokenSessionService _unifiedTokenSessionService;
        private readonly ICryptoService _cryptoService;
        private readonly ICertificateProviderFactory _certificateProviderFactory;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IAuthenticationRepository _authenticationRepository;

        public TokenGenerationService(
            OidcSigningKeyMaterial keyMaterial,
            ITenants tenants,
            ICacheClient cacheClient,
            UnifiedTokenSessionService unifiedTokenSessionService,
            ICryptoService cryptoService,
            ICertificateProviderFactory certificateProviderFactory,
            IHttpContextAccessor httpContextAccessor,
            IAuthenticationRepository authenticationRepository)
        {
            _keyMaterial = keyMaterial;
            _tenants = tenants;
            _cacheClient = cacheClient;
            _unifiedTokenSessionService = unifiedTokenSessionService;
            _cryptoService = cryptoService;
            _certificateProviderFactory = certificateProviderFactory;
            _httpContextAccessor = httpContextAccessor;
            _authenticationRepository = authenticationRepository;
        }

    public Task<string> GenerateIdTokenAsync(Contracts.OidcClaims claims, string issuer, int expiresInSeconds)
    {
        return GenerateTokenAsync(claims, issuer, expiresInSeconds, includeNonce: true);
    }

    public Task<string> GenerateAccessTokenAsync(Contracts.OidcClaims claims, string issuer, int expiresInSeconds)
    {
        return GenerateTokenAsync(claims, issuer, expiresInSeconds, includeNonce: false);
    }

        public async Task<RefreshTokenModel> GenerateRefreshTokenAsync(Contracts.OidcClaims claims, string issuer, bool isImpersonation, string? idpSessionId = null)
        {
            // UnifiedTokenSessionService handles all logic. This method is now a thin adapter only.
            var authConfiguration = await _authenticationRepository.GetAuthenticationConfigurationAsync();
            var tenant = _tenants.GetTenantByID(claims.TenantId);
            var user = new User { ItemId = claims.Sub, OrganizationIds = claims.OrgId != null ? new List<string> { claims.OrgId } : new List<string>(), TokenVersion = 1 };
            var tokenRequest = new Authentication.DomainService.OAuth.RequestModel.TokenRequest
            {
                ClientId = claims.ClientId,
                OrganizationId = claims.OrgId,
                Scope = claims.Scope,
                GrantType = "authorization_code",
                Request = _httpContextAccessor.HttpContext?.Request,
                IdpSessionId = idpSessionId,
                IsLinkAuthentication = claims.IsLinkAuthentication,
                RestrictedRoles = claims.RestrictedRoles?.ToList() ?? [],
                RestrictedPermissions = claims.RestrictedPermissions?.ToList() ?? [],
                Amr = claims.Amr?.ToList() ?? [],
                Audience = claims.Audience,
                SignInUserAgent = claims.SignInUserAgent
            };
            // A code is usually redeemed by a server: when the claims carry the browser that signed in,
            // the refresh token records that browser instead of the redeeming request.
            var signInIpAddress = string.IsNullOrWhiteSpace(claims.SignInIpAddress)
                || string.Equals(claims.SignInIpAddress, "unknown", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : claims.SignInIpAddress;
            var visitorsIpAddresses = new List<string> { signInIpAddress ?? _httpContextAccessor.HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? string.Empty };
            var userAgent = !string.IsNullOrWhiteSpace(claims.SignInUserAgent)
                ? claims.SignInUserAgent
                : _httpContextAccessor.HttpContext?.Request?.Headers?["User-Agent"].ToString() ?? string.Empty;
            var (refreshToken, slidingExpiry, absoluteExpiry, refreshTokenSessionId) = await _unifiedTokenSessionService.CreateOrRotateRefreshToken(
                RefreshTokenPredecessor.None,
                tokenRequest,
                authConfiguration,
                tenant,
                user,
                visitorsIpAddresses,
                isImpersonation
            );
            return new RefreshTokenModel
            {
                TokenId = refreshToken,
                UserId = claims.Sub,
                TenantId = claims.TenantId,
                OrganizationId = claims.OrgId,
                ClientId = claims.ClientId,
                SessionId = idpSessionId,
                RefreshTokenSessionId = refreshTokenSessionId,
                Audience = claims.Audience,
                Scope = claims.Scope,
                GrantType = "authorization_code",
                IssuedUtc = DateTime.UtcNow,
                SlidingExpiry = slidingExpiry,
                AbsoluteExpiry = absoluteExpiry,
                IpAddress = visitorsIpAddresses.FirstOrDefault() ?? string.Empty,
                UserAgent = userAgent
            };
        }

    // Only the all-disabled "no-org" sign-in carries org_status (spec #668 §6.4); every other token omits it.
    private static void AddOrganizationStatus(List<Claim> jwtClaims, Contracts.OidcClaims claims)
    {
        if (!string.IsNullOrWhiteSpace(claims.OrganizationStatus))
        {
            jwtClaims.Add(new Claim(JwtAccessTokenProvider.OrganizationStatusClaim, claims.OrganizationStatus));
        }
    }

    private async Task<string> GenerateTokenAsync(Contracts.OidcClaims claims, string issuer, int expiresInSeconds, bool includeNonce)
    {
        var now = DateTime.UtcNow;
        var tenant = ResolveTenant(claims.TenantId);
        var resolvedIssuer = !string.IsNullOrWhiteSpace(tenant?.JwtTokenParameters?.Issuer)
            ? tenant.JwtTokenParameters.Issuer
            : issuer;
        var signingCredentials = await ResolveSigningCredentialsAsync(tenant) ?? _keyMaterial.SigningCredentials;

        var jwtClaims = new List<Claim>
        {
            new(BlocksContext.SUBJECT_CLAIM, claims.Sub),
            new(BlocksContext.USER_ID_CLAIM, ExtractUserId(claims.Sub)),
            new(BlocksContext.TENANT_ID_CLAIM, claims.TenantId),
            new(BlocksContext.ISSUED_AT_TIME_CLAIM, claims.Iat.ToString(), ClaimValueTypes.Integer64),
            new("auth_time", claims.AuthTime.ToString(), ClaimValueTypes.Integer64),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("n"))
        };

        // Always emitted. This used to be conditional, so a user who belonged to no organization
        // got a token with no organization claim at all -- and a blank organization is read as
        // "default", the tenant-wide scope, by Genesis's endpoint authorization. A blank value
        // here now falls to the explicit "no-org" sentinel rather than being omitted; the only
        // way to reach that branch is an authorization code issued before this change and still
        // inside its ten-minute window.
        jwtClaims.Add(new Claim(
            BlocksContext.ORGANIZATION_ID_CLAIM,
            string.IsNullOrWhiteSpace(claims.OrgId) ? IdpConstants.NoOrganizationId : claims.OrgId));

        AddOrganizationStatus(jwtClaims, claims);

        if (!string.IsNullOrWhiteSpace(claims.ClientId))
        {
            jwtClaims.Add(new Claim("client_id", claims.ClientId));
        }

        if (includeNonce && !string.IsNullOrWhiteSpace(claims.Nonce))
        {
            jwtClaims.Add(new Claim(JwtRegisteredClaimNames.Nonce, claims.Nonce));
        }

        if (claims.Amr is { Count: > 0 })
        {
            foreach (var amr in claims.Amr.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                jwtClaims.Add(new Claim("amr", amr));
            }
        }

        if (includeNonce)
        {
            if (!string.IsNullOrWhiteSpace(claims.Email))
            {
                jwtClaims.Add(new Claim(BlocksContext.EMAIL_CLAIM, claims.Email));
            }
            if (!string.IsNullOrWhiteSpace(claims.Name))
            {
                jwtClaims.Add(new Claim(BlocksContext.DISPLAY_NAME_CLAIM, claims.Name));
            }
            if (!string.IsNullOrWhiteSpace(claims.UserName))
            {
                jwtClaims.Add(new Claim(BlocksContext.USER_NAME_CLAIM, claims.UserName));
            }
        }

        // The IdP session. Omitted when absent: a consumer cannot tell an empty claim from
        // "this token has no session", and blank would read as a valid session id downstream.
        if (!string.IsNullOrWhiteSpace(claims.Sid))
        {
            // Literal rather than BlocksContext.SESSION_ID_CLAIM: that constant lands in the next
            // Genesis release, and IAM still builds against the published 4.2.0. Same claim name.
            jwtClaims.Add(new Claim("sid", claims.Sid));
        }

        // Add token_use claim to distinguish id_token from access_token
        jwtClaims.Add(new Claim("token_use", includeNonce ? "id_token" : "access_token"));

        // Authorization claims (roles, resources, permissions) should only be in access_token, not id_token
        if (!includeNonce)
        {
            foreach (var role in claims.Roles)
            {
                jwtClaims.Add(new Claim(BlocksContext.ROLES_CLAIM, role));
            }

            foreach (var permission in claims.Permissions)
            {
                jwtClaims.Add(new Claim(BlocksContext.PERMISSION_CLAIM, permission));
            }

            AddVersionClaims(jwtClaims, claims);
        }

        var token = new JwtSecurityToken(
            issuer: resolvedIssuer,
            audience: includeNonce ? (claims.ClientId ?? claims.Audience) : (claims.Audience ?? claims.ClientId),
            claims: jwtClaims,
            notBefore: now,
            expires: now.AddSeconds(expiresInSeconds),
            signingCredentials: signingCredentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    // Same names and values as JwtAccessTokenProvider, so Genesis can attach a delegation grant
    // for work queued from an OIDC-authenticated request. Both or neither.
    private static void AddVersionClaims(List<Claim> jwtClaims, Contracts.OidcClaims claims)
    {
        if (claims.TokenVersion is not { } tokenVersion)
        {
            return;
        }

        jwtClaims.Add(new Claim("token_version", tokenVersion.ToString(), ClaimValueTypes.Integer32));
        jwtClaims.Add(new Claim("security_stamp", claims.SecurityStamp ?? string.Empty));
    }

    private static string ExtractUserId(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return string.Empty;
        }

        const string prefix = "blocks|";
        return subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? subject[prefix.Length..]
            : subject;
    }

    private Tenant? ResolveTenant(string? tenantId)
    {
        var resolvedTenantId = !string.IsNullOrWhiteSpace(tenantId)
            ? tenantId
            : ResolveTenantIdFromContext();

        return string.IsNullOrWhiteSpace(resolvedTenantId)
            ? null
            : _tenants.GetTenantByID(resolvedTenantId);
    }

    private string? ResolveTenantIdFromContext()
    {
        var request = _httpContextAccessor.HttpContext?.Request;
        var queryTenantId = request?.Query["tenant_id"].ToString();
        if (!string.IsNullOrWhiteSpace(queryTenantId))
        {
            return queryTenantId;
        }

        var headerTenantId = request?.Headers["X-Blocks-Key"].ToString();
        if (!string.IsNullOrWhiteSpace(headerTenantId))
        {
            return headerTenantId;
        }

        return BlocksContext.GetContext()?.TenantId;
    }

    private async Task<SigningCredentials?> ResolveSigningCredentialsAsync(Tenant? tenant)
    {
        if (tenant?.JwtTokenParameters == null)
        {
            return null;
        }

        var certificateBytes = await GetOrRetrievePrivateCertificateAsync(tenant);
        if (certificateBytes == null || certificateBytes.Length == 0)
        {
            return null;
        }

        var certificate = LoadCertificate(certificateBytes, tenant.JwtTokenParameters.PrivateCertificatePassword);
        var rsa = certificate.GetRSAPrivateKey();
        if (rsa == null)
        {
            return null;
        }

        var securityKey = new RsaSecurityKey(rsa)
        {
            KeyId = ResolveKeyId(certificate)
        };

        return new SigningCredentials(securityKey, SecurityAlgorithms.RsaSha256);
    }

    private async Task<byte[]?> GetOrRetrievePrivateCertificateAsync(Tenant tenant)
    {
        var key = _cryptoService.Hash(Encoding.UTF8.GetBytes($"{tenant.TenantId}::{tenant.ItemId}"));
        var cachedCertificate = _cacheClient.CacheDatabase().StringGet(key);
        if (cachedCertificate.HasValue)
        {
            return cachedCertificate!;
        }

        var provider = _certificateProviderFactory.GetProvider(tenant.JwtTokenParameters?.CertificateStorageType ?? CertificateStorageType.Azure);
        var certificate = await provider.GetCertificateAsync(key);

        if (certificate.Length > 0)
        {
            _cacheClient.CacheDatabase().StringSet(key, certificate, ResolveCacheLifetime(tenant));
        }

        return certificate;
    }

    private static TimeSpan ResolveCacheLifetime(Tenant tenant)
    {
        var tokenParameters = tenant.JwtTokenParameters;
        var expirationDays = tokenParameters?.CertificateValidForNumberOfDays - (DateTime.UtcNow - tokenParameters?.IssueDate)?.Days - 1;
        return TimeSpan.FromDays(Math.Max(expirationDays ?? 0, 0));
    }

    private static X509Certificate2 LoadCertificate(byte[] certificateBytes, string? password)
    {
        try
        {
            return X509CertificateLoader.LoadPkcs12(certificateBytes, password, X509KeyStorageFlags.Exportable);
        }
        catch (CryptographicException)
        {
            return X509CertificateLoader.LoadCertificate(certificateBytes);
        }
    }

    private static string ResolveKeyId(X509Certificate2 certificate)
    {
        return Base64UrlEncoder.Encode(certificate.Thumbprint ?? string.Empty);
    }
}

public sealed class PkceService : IPkceService
{
    public Task<bool> ValidateVerifierAsync(string codeChallenge, string codeVerifier, string? codeChallengeMethod)
    {
        if (!string.Equals(codeChallengeMethod, IdpConstants.PkceMethodS256, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(false);
        }

        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(Encoding.ASCII.GetBytes(codeVerifier));
        var encoded = Base64UrlEncoder.Encode(hash);
        return Task.FromResult(string.Equals(encoded, codeChallenge, StringComparison.Ordinal));
    }

    public string GenerateRandomCode(int length)
    {
        byte[] buffer = new byte[length];
        RandomNumberGenerator.Fill(buffer);
        return Convert.ToBase64String(buffer).Replace("/", "_").Replace("+", "-").Substring(0, 43);
    }
}

public sealed class DiscoveryService : IDiscoveryService
{
    // v2: entries cached before the issuer fix carried a null issuer.
    private const string DiscoveryCachePrefix = "oidcdiscovery:v2::";
    private const string OAuthCachePrefix = "oidcoauth:v2::";
    private static readonly TimeSpan DiscoveryCacheTtl = TimeSpan.FromMinutes(5);

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IConfiguration _configuration;
    private readonly ITenants _tenants;
    private readonly ICacheClient _cacheClient;

    public DiscoveryService(IHttpContextAccessor httpContextAccessor, IConfiguration configuration, ITenants tenants, ICacheClient cacheClient)
    {
        _httpContextAccessor = httpContextAccessor;
        _configuration = configuration;
        _tenants = tenants;
        _cacheClient = cacheClient;
    }

    public async Task<Contracts.DiscoveryMetadata?> GetMetadataAsync()
    {
        var tenantId = ResolveTenantId();
        var tenant = ResolveTenant(tenantId);
        if (tenant == null)
        {
            // No metadata, and nothing cached, for a tenant that does not exist.
            return null;
        }

        var apiBase = ResolveApiBase();
        var cacheKey = $"{DiscoveryCachePrefix}{tenantId}::{apiBase}";

        var cached = await _cacheClient.CacheDatabase().StringGetAsync(cacheKey);
        if (cached.HasValue)
        {
            return JsonSerializer.Deserialize<Contracts.DiscoveryMetadata>((string)cached!)!;
        }

        var endpoints = ResolveEndpoints(tenantId!, tenant, apiBase);
        var metadata = new Contracts.DiscoveryMetadata
        {
            Issuer = endpoints.Issuer,
            AuthorizationEndpoint = endpoints.AuthorizationEndpoint,
            TokenEndpoint = endpoints.TokenEndpoint,
            UserInfoEndpoint = endpoints.UserInfoEndpoint,
            RevocationEndpoint = endpoints.RevocationEndpoint,
            IntrospectionEndpoint = endpoints.IntrospectionEndpoint,
            DeviceAuthorizationEndpoint = endpoints.DeviceAuthorizationEndpoint,
            JwksUri = endpoints.JwksUri
        };

        await _cacheClient.CacheDatabase().StringSetAsync(cacheKey, JsonSerializer.Serialize(metadata), DiscoveryCacheTtl);
        return metadata;
    }

    public async Task<Contracts.OAuthAuthorizationServerMetadata?> GetAuthorizationServerMetadataAsync()
    {
        var tenantId = ResolveTenantId();
        var tenant = ResolveTenant(tenantId);
        if (tenant == null)
        {
            return null;
        }

        var apiBase = ResolveApiBase();
        var cacheKey = $"{OAuthCachePrefix}{tenantId}::{apiBase}";

        var cached = await _cacheClient.CacheDatabase().StringGetAsync(cacheKey);
        if (cached.HasValue)
        {
            return JsonSerializer.Deserialize<Contracts.OAuthAuthorizationServerMetadata>((string)cached!)!;
        }

        var endpoints = ResolveEndpoints(tenantId!, tenant, apiBase);
        var metadata = new Contracts.OAuthAuthorizationServerMetadata
        {
            Issuer = endpoints.Issuer,
            AuthorizationEndpoint = endpoints.AuthorizationEndpoint,
            TokenEndpoint = endpoints.TokenEndpoint,
            RevocationEndpoint = endpoints.RevocationEndpoint,
            IntrospectionEndpoint = endpoints.IntrospectionEndpoint,
            DeviceAuthorizationEndpoint = endpoints.DeviceAuthorizationEndpoint,
            JwksUri = endpoints.JwksUri
        };

        await _cacheClient.CacheDatabase().StringSetAsync(cacheKey, JsonSerializer.Serialize(metadata), DiscoveryCacheTtl);
        return metadata;
    }

    private ResolvedOidcEndpoints ResolveEndpoints(string tenantId, Tenant tenant, string apiBase)
    {
        var apiPrefix = ApplicationConfigurations.NormalizeApiRoutePrefixValue(_configuration["ApiRouting:Prefix"]);

        // The issuer the tokens carry (OIDC Discovery 4.3: it must match their iss exactly). It used
        // to be read from the tenant alone, so a tenant without a configured issuer published null.
        var issuer = DomainResolver.GetIssuer(tenant);

        var jwksUri = BuildUrl(apiBase, tenantId, ".well-known", "jwks.json");

        var tenantQuery = $"?tenant_id={Uri.EscapeDataString(tenantId)}";
        var authorizationEndpoint = BuildUrl(apiBase, [apiPrefix, "oidc", "authorize"]) + tenantQuery;
        var tokenEndpoint = BuildUrl(apiBase, [apiPrefix, "oidc", "token"]) + tenantQuery;
        var userInfoEndpoint = BuildUrl(apiBase, [apiPrefix, "auth", "userinfo"]) + tenantQuery;
        var revocationEndpoint = BuildUrl(apiBase, [apiPrefix, "oidc", "revoke"]) + tenantQuery;
        var introspectionEndpoint = BuildUrl(apiBase, [apiPrefix, "oidc", "introspect"]) + tenantQuery;
        var deviceAuthorizationEndpoint = BuildUrl(apiBase, [apiPrefix, "oidc", "device_authorization"]) + tenantQuery;

        return new ResolvedOidcEndpoints
        {
            Issuer = issuer,
            AuthorizationEndpoint = authorizationEndpoint,
            TokenEndpoint = tokenEndpoint,
            UserInfoEndpoint = userInfoEndpoint,
            RevocationEndpoint = revocationEndpoint,
            IntrospectionEndpoint = introspectionEndpoint,
            DeviceAuthorizationEndpoint = deviceAuthorizationEndpoint,
            JwksUri = jwksUri
        };
    }

    private Tenant? ResolveTenant(string? tenantId)
    {
        return string.IsNullOrWhiteSpace(tenantId) ? null : _tenants.GetTenantByID(tenantId);
    }

    private string? ResolveTenantId()
    {
        var request = _httpContextAccessor.HttpContext?.Request;

        // Path-based: /{tenant_id}/.well-known/... (RFC 8414 compliant)
        var routeTenantId = request?.RouteValues["tenant_id"]?.ToString();
        if (!string.IsNullOrWhiteSpace(routeTenantId))
        {
            return routeTenantId;
        }

        var queryTenantId = request?.Query["tenant_id"].ToString();
        if (!string.IsNullOrWhiteSpace(queryTenantId))
        {
            return queryTenantId;
        }

        var headerTenantId = request?.Headers["X-Blocks-Key"].ToString();
        if (!string.IsNullOrWhiteSpace(headerTenantId))
        {
            return headerTenantId;
        }

        return BlocksContext.GetContext()?.TenantId;
    }

    /// <summary>
    /// The base of every published endpoint: this deployment's configured URL. The caller chooses the
    /// request's host, so it is used only when no URL is configured. The cached document is shared, so
    /// its key carries this base: a document built from one host is never served to another.
    /// </summary>
    private string ResolveApiBase()
    {
        var configuredBaseUrl = IamHelper.GetConfiguredIamBaseUrl(_configuration);
        if (!string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            return configuredBaseUrl;
        }

        var requestBaseUrl = IamHelper.GetOidcRequestBaseUrl(_httpContextAccessor);
        return string.IsNullOrWhiteSpace(requestBaseUrl) ? IdpConstants.FallbackIssuer : requestBaseUrl;
    }

    private static string BuildUrl(string issuer, params string[] segments)
    {
        var parts = segments
            .Where(segment => !string.IsNullOrWhiteSpace(segment))
            .Select(segment => segment.Trim('/'));

        var suffix = string.Join('/', parts);
        return string.IsNullOrWhiteSpace(suffix) ? issuer : $"{issuer}/{suffix}";
    }

    private sealed class ResolvedOidcEndpoints
    {
        public string Issuer { get; init; } = string.Empty;
        public string AuthorizationEndpoint { get; init; } = string.Empty;
        public string TokenEndpoint { get; init; } = string.Empty;
        public string UserInfoEndpoint { get; init; } = string.Empty;
        public string RevocationEndpoint { get; init; } = string.Empty;
        public string IntrospectionEndpoint { get; init; } = string.Empty;
        public string DeviceAuthorizationEndpoint { get; init; } = string.Empty;
        public string JwksUri { get; init; } = string.Empty;
    }
}

public sealed class JwksService : IJwksService
{
    private static readonly HttpClient PublicCertificateHttpClient = new();

    private readonly OidcSigningKeyMaterial _keyMaterial;
    private readonly ITenants _tenants;
    private readonly ICacheClient _cacheClient;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ICryptoService _cryptoService;
    private readonly ICertificateProviderFactory _certificateProviderFactory;

    public JwksService(
        OidcSigningKeyMaterial keyMaterial,
        ITenants tenants,
        ICacheClient cacheClient,
        IHttpContextAccessor httpContextAccessor,
        ICryptoService cryptoService,
        ICertificateProviderFactory certificateProviderFactory)
    {
        _keyMaterial = keyMaterial;
        _tenants = tenants;
        _cacheClient = cacheClient;
        _httpContextAccessor = httpContextAccessor;
        _cryptoService = cryptoService;
        _certificateProviderFactory = certificateProviderFactory;
    }

    public async Task<Contracts.JwksResponse> GetKeysAsync()
    {
        var tenant = ResolveTenant();
        var certificate = tenant == null ? null : await GetPreferredCertificateAsync(tenant);
        if (certificate == null)
        {
            var fallbackParameters = _keyMaterial.Rsa.ExportParameters(false);
            return new Contracts.JwksResponse
            {
                Keys =
                [
                    new Contracts.JwkKey
                    {
                        Kid = _keyMaterial.SecurityKey.KeyId ?? string.Empty,
                        N = Base64UrlEncoder.Encode(fallbackParameters.Modulus),
                        E = Base64UrlEncoder.Encode(fallbackParameters.Exponent)
                    }
                ]
            };
        }

        using var rsa = certificate.GetRSAPublicKey();
        if (rsa == null)
        {
            throw new InvalidOperationException("The resolved tenant certificate does not contain an RSA public key.");
        }

        var parameters = rsa.ExportParameters(false);
        return new Contracts.JwksResponse
        {
            Keys =
            [
                new Contracts.JwkKey
                {
                    Kid = ResolveKeyId(certificate),
                    N = Base64UrlEncoder.Encode(parameters.Modulus),
                    E = Base64UrlEncoder.Encode(parameters.Exponent)
                }
            ]
        };
    }

    private Tenant? ResolveTenant()
    {
        var request = _httpContextAccessor.HttpContext?.Request;

        // Path-based: /{tenant_id}/.well-known/... (RFC 8414 compliant)
        var tenantId = request?.RouteValues["tenant_id"]?.ToString();
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            tenantId = request?.Query["tenant_id"].ToString();
        }

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            tenantId = request?.Headers["X-Blocks-Key"].ToString();
        }

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            tenantId = BlocksContext.GetContext()?.TenantId;
        }

        return string.IsNullOrWhiteSpace(tenantId) ? null : _tenants.GetTenantByID(tenantId);
    }

    private async Task<X509Certificate2?> GetPreferredCertificateAsync(Tenant tenant)
    {
        var publicCertificate = await GetPublicCertificateAsync(tenant);
        if (publicCertificate != null)
        {
            return publicCertificate;
        }

        var privateCertificateBytes = await GetPrivateCertificateBytesAsync(tenant);
        if (privateCertificateBytes == null || privateCertificateBytes.Length == 0)
        {
            return null;
        }

        return LoadCertificate(privateCertificateBytes, tenant.JwtTokenParameters?.PrivateCertificatePassword);
    }

    private async Task<X509Certificate2?> GetPublicCertificateAsync(Tenant tenant)
    {
        if (tenant.JwtTokenParameters == null)
        {
            return null;
        }

        var cacheKey = $"{IdpConstants.TenantTokenPublicCertificateCachePrefix}{tenant.TenantId}";
        var cachedCertificate = await _cacheClient.CacheDatabase().StringGetAsync(cacheKey);
        if (cachedCertificate.HasValue)
        {
            return LoadCertificate(cachedCertificate!, tenant.JwtTokenParameters.PublicCertificatePassword);
        }

        var downloadedCertificate = await DownloadPublicCertificateAsync(tenant.JwtTokenParameters.PublicCertificatePath);
        if (downloadedCertificate.Length == 0)
        {
            return null;
        }

        _cacheClient.CacheDatabase().StringSet(cacheKey, downloadedCertificate, ResolveCacheLifetime(tenant));
        return LoadCertificate(downloadedCertificate, tenant.JwtTokenParameters.PublicCertificatePassword);
    }

    private async Task<byte[]> GetPrivateCertificateBytesAsync(Tenant tenant)
    {
        var key = _cryptoService.Hash(Encoding.UTF8.GetBytes($"{tenant.TenantId}::{tenant.ItemId}"));
        var cachedCertificate = _cacheClient.CacheDatabase().StringGet(key);
        if (cachedCertificate.HasValue)
        {
            return cachedCertificate!;
        }

        var provider = _certificateProviderFactory.GetProvider(tenant.JwtTokenParameters?.CertificateStorageType ?? CertificateStorageType.Azure);
        var certificate = await provider.GetCertificateAsync(key);
        if (certificate.Length > 0)
        {
            _cacheClient.CacheDatabase().StringSet(key, certificate, ResolveCacheLifetime(tenant));
        }

        return certificate;
    }

    private static async Task<byte[]> DownloadPublicCertificateAsync(string? publicCertificatePath)
    {
        if (string.IsNullOrWhiteSpace(publicCertificatePath))
        {
            return Array.Empty<byte>();
        }

        if (Uri.TryCreate(publicCertificatePath, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile && File.Exists(uri.LocalPath))
            {
                return await File.ReadAllBytesAsync(uri.LocalPath);
            }

            if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return await DownloadOverHttpAsync(uri);
            }
        }

        if (File.Exists(publicCertificatePath))
        {
            return await File.ReadAllBytesAsync(publicCertificatePath);
        }

        return Array.Empty<byte>();
    }

    // Anonymous GET first (unchanged behaviour: public containers, nginx/CDN URLs, other providers).
    // Only when an Azure Blob URL refuses anonymous access (storage with public blob access disabled) retry once with
    // an Entra token for the pod's identity (Workload Identity / managed identity via DefaultAzureCredential, the same
    // credential the Key Vault provider uses). The identity needs a blob data role (e.g. Storage Blob Data Reader).
    private static async Task<byte[]> DownloadOverHttpAsync(Uri uri)
    {
        using var anonymous = await PublicCertificateHttpClient.GetAsync(uri);
        if (anonymous.IsSuccessStatusCode || !IsAzureBlobUri(uri) || !IsAccessRefused(anonymous.StatusCode))
        {
            anonymous.EnsureSuccessStatusCode();
            return await anonymous.Content.ReadAsByteArrayAsync();
        }

        var token = await BlobCredential.Value.GetTokenAsync(new TokenRequestContext([AzureStorageScope]), CancellationToken.None);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.Add("x-ms-version", AzureStorageApiVersion);
        using var authenticated = await PublicCertificateHttpClient.SendAsync(request);
        authenticated.EnsureSuccessStatusCode();
        return await authenticated.Content.ReadAsByteArrayAsync();
    }

    private const string AzureStorageScope = "https://storage.azure.com/.default";
    private const string AzureStorageApiVersion = "2023-11-03";
    private static readonly Lazy<TokenCredential> BlobCredential = new(() => new DefaultAzureCredential());

    // Public rather than internal: the test project has no InternalsVisibleTo.
    // *.blob.core.windows.net and the sovereign clouds (*.blob.core.chinacloudapi.cn, *.blob.core.usgovcloudapi.net)
    public static bool IsAzureBlobUri(Uri uri) =>
        uri.Host.Contains(".blob.core.", StringComparison.OrdinalIgnoreCase);

    // Azure Storage answers anonymous reads of a private container with 404 (ResourceNotFound) or, when the account
    // disallows public access, 409 (PublicAccessNotPermitted); 401/403 for denied credentials.
    public static bool IsAccessRefused(HttpStatusCode status) =>
        status is HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private static TimeSpan ResolveCacheLifetime(Tenant tenant)
    {
        var tokenParameters = tenant.JwtTokenParameters;
        var expirationDays = tokenParameters?.CertificateValidForNumberOfDays - (DateTime.UtcNow - tokenParameters?.IssueDate)?.Days - 1;
        return TimeSpan.FromDays(Math.Max(expirationDays ?? 0, 0));
    }

    private static X509Certificate2 LoadCertificate(byte[] certificateBytes, string? password)
    {
        try
        {
            return X509CertificateLoader.LoadPkcs12(certificateBytes, password, X509KeyStorageFlags.Exportable);
        }
        catch (CryptographicException)
        {
            return X509CertificateLoader.LoadCertificate(certificateBytes);
        }
    }

    private static string ResolveKeyId(X509Certificate2 certificate)
    {
        return Base64UrlEncoder.Encode(certificate.Thumbprint ?? string.Empty);
    }
}
