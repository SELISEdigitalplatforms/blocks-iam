using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace XUnitTest.Auth.OAuth
{
    /// <summary>
    /// RS256 id_tokens shaped like Microsoft's (tenant-specific v2.0 issuer, tid, oid), signed with a test key, and a
    /// stand-in for Microsoft's published signing keys, so tests run the real <see cref="MicrosoftIdTokenValidator"/>.
    /// </summary>
    internal static class MicrosoftTestTokens
    {
        public const string OrgTenantId = "11111111-2222-3333-4444-555555555555";
        public const string OtherTenantId = "99999999-8888-7777-6666-555555555555";
        public const string ConsumerTenantId = SocialProviderEndpoints.MicrosoftConsumerTenantId;

        private static readonly RSA SigningRsa = RSA.Create(2048);
        private static readonly RSA OtherRsa = RSA.Create(2048);

        /// <summary>The key Microsoft's metadata publishes in these tests.</summary>
        public static readonly RsaSecurityKey SigningKey = new(SigningRsa) { KeyId = "test-kid" };

        /// <summary>A key Microsoft never published: a token signed with it must be refused.</summary>
        public static readonly RsaSecurityKey OtherKey = new(OtherRsa) { KeyId = "other-kid" };

        /// <summary>The public half of <see cref="SigningKey"/>, as the metadata provider hands it out.</summary>
        public static SecurityKey PublishedKey(RsaSecurityKey key) =>
            new RsaSecurityKey(key.Rsa.ExportParameters(includePrivateParameters: false)) { KeyId = key.KeyId };

        public static string IssuerFor(string tenantId) => $"https://login.microsoftonline.com/{tenantId}/v2.0";

        public static string Issue(
            string audience,
            IEnumerable<(string Key, string Value)>? claims = null,
            string tenantId = OrgTenantId,
            string? objectId = "oid-1",
            string? issuer = null,
            DateTime? expires = null,
            RsaSecurityKey? signingKey = null,
            bool includeTenantClaim = true,
            IEnumerable<Claim>? typedClaims = null)
        {
            var jwtClaims = new List<Claim>();
            if (includeTenantClaim)
            {
                jwtClaims.Add(new Claim("tid", tenantId));
            }

            if (objectId != null)
            {
                jwtClaims.Add(new Claim("oid", objectId));
            }

            jwtClaims.AddRange((claims ?? []).Select(c => new Claim(c.Key, c.Value)));

            // Claims with a JSON type (a boolean xms_edov is written as true/false, not as a string).
            jwtClaims.AddRange(typedClaims ?? []);

            var expiry = expires ?? DateTime.UtcNow.AddHours(1);
            var token = new JwtSecurityToken(
                issuer: issuer ?? IssuerFor(tenantId),
                audience: audience,
                claims: jwtClaims,
                notBefore: expiry.AddHours(-2),
                expires: expiry,
                signingCredentials: new SigningCredentials(signingKey ?? SigningKey, SecurityAlgorithms.RsaSha256));
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        /// <summary>Metadata that publishes the test key (and, for a domain entry, names its owning directory).</summary>
        public static Mock<IMicrosoftOpenIdMetadataProvider> Metadata(string? discoveryIssuer = null, params SecurityKey[] keys)
        {
            var published = keys.Length == 0 ? new[] { PublishedKey(SigningKey) } : keys;
            var metadata = new Mock<IMicrosoftOpenIdMetadataProvider>();
            metadata
                .Setup(m => m.GetAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MicrosoftOpenIdMetadata(discoveryIssuer, published));
            return metadata;
        }

        public static MicrosoftIdTokenValidator Validator(Mock<IMicrosoftOpenIdMetadataProvider>? metadata = null) =>
            new((metadata ?? Metadata()).Object, NullLogger<MicrosoftIdTokenValidator>.Instance);
    }
}
