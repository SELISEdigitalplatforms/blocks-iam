using System.IdentityModel.Tokens.Jwt;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using FluentAssertions;
using Idp.DomainService.Oidc;
using Idp.DomainService.Oidc.Contracts;
using Idp.DomainService.Oidc.Services;
using Microsoft.AspNetCore.Http;
using Moq;

namespace XUnitTest.Auth.Oidc
{
    /// <summary>
    /// C1, C2 (#819): the OIDC authorization code, device code and OIDC refresh tokens are minted by
    /// <see cref="TokenGenerationService"/> from <see cref="OidcClaims"/>, which has no way to carry the background
    /// mark. Whatever the caller puts in the scope or the client fields, the token has no mark.
    /// </summary>
    public class OidcTokenBackgroundMarkTests
    {
        private static TokenGenerationService CreateTokenSvc()
        {
            var tenants = new Mock<ITenants>();
            tenants.Setup(t => t.GetTenantByID(It.IsAny<string>())).Returns((Tenant)null!);
            return new TokenGenerationService(
                new OidcSigningKeyMaterial(),
                tenants.Object,
                new Mock<ICacheClient>().Object,
                null!,
                new Mock<ICryptoService>().Object,
                new Mock<ICertificateProviderFactory>().Object,
                new Mock<IHttpContextAccessor>().Object,
                new Mock<IAuthenticationRepository>().Object);
        }

        [Fact]
        public void OidcClaims_has_no_property_for_the_mark()
        {
            typeof(OidcClaims).GetProperties()
                .Select(p => p.Name)
                .Should().NotContain(n => n.Contains("Background", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task Access_and_id_tokens_carry_no_mark_even_when_the_scope_and_client_name_it()
        {
            var claims = new OidcClaims
            {
                Sub = "user-1", TenantId = "tenant-1", ClientId = BlocksContext.BACKGROUND_CLAIM,
                Audience = BlocksContext.BACKGROUND_CLAIM, Nonce = "n-1",
                Roles = [BlocksContext.BACKGROUND_CLAIM], Permissions = ["read"],
                Iat = 1000, AuthTime = 900
            };

            var svc = CreateTokenSvc();
            foreach (var jwt in new[]
                     {
                         await svc.GenerateAccessTokenAsync(claims, "https://issuer", 3600),
                         await svc.GenerateIdTokenAsync(claims, "https://issuer", 3600)
                     })
            {
                new JwtSecurityTokenHandler().ReadJwtToken(jwt).Claims
                    .Should().NotContain(c => c.Type == BlocksContext.BACKGROUND_CLAIM);
            }
        }
    }
}
