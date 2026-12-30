using Blocks.Genesis;
using Blocks.Secrets;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Authentication.DomainService.Entities;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Blocks.Api.Controllers;
using FluentAssertions;
using Iam.DomainService.Services;
using Idp.DomainService.Oidc.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.ApiTests
{
    /// <summary>
    /// Unit tests for <see cref="TokenManagementController"/> (RFC 7009 revoke / RFC 7662 introspect).
    /// The client authentication and revocation services are mocked; each test asserts the resulting
    /// <see cref="IActionResult"/> for the branch under test.
    /// </summary>
    public class TokenManagementControllerTests
    {
        private const string ClientId = "cid";
        private const string ClientSecret = "sec";
        private readonly Mock<ISecretService> _oidcSecrets = new(MockBehavior.Strict);

        private readonly Mock<ITokenRevocationService> _revocation = new();
        private readonly Mock<IAuthenticationRepository> _authRepo = new();
        private readonly Mock<IAuthenticationDomainService> _domainService = new();
        private readonly Mock<IUserActivityDispatcher> _dispatcher = new();

        public TokenManagementControllerTests()
        {
            // PublishTimelineAsync joins this enumerable, so it must never be null.
            _domainService.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>()))
                .Returns(new List<string> { "127.0.0.1" });
        }

        private TokenManagementController CreateController(ClaimsPrincipal? user = null, string? authHeader = null, ITokenRevocationService? revocation = null)
        {
            var controller = new TokenManagementController(
                revocation ?? _revocation.Object,
                _authRepo.Object,
                _domainService.Object,
                XUnitTest.TestDoubles.OidcClientSecretTestDoubles.Resolver(_oidcSecrets),
                _dispatcher.Object,
                NullLogger<TokenManagementController>.Instance);

            var httpContext = new DefaultHttpContext();
            if (user != null)
            {
                httpContext.User = user;
            }
            if (authHeader != null)
            {
                httpContext.Request.Headers.Authorization = authHeader;
            }
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return controller;
        }

        private void SetupValidClient()
        {
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(ClientId))
                .ReturnsAsync(new OidcClientRegistration { ClientId = ClientId, ClientSecret = ClientSecret, IsActive = true });
        }

        private static ClaimsPrincipal PrincipalWithSub()
        {
            return new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("sub", "user-1"),
                new Claim("tenant_id", "tenant-1")
            }, "test"));
        }

        // ---------- RevokeToken ----------

        [Fact]
        public async Task RevokeToken_MissingToken_ReturnsBadRequest()
        {
            var result = await CreateController().RevokeToken("", null, ClientId, ClientSecret);

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task RevokeToken_ClientAuthFails_ReturnsUnauthorized()
        {
            // Repository returns null -> AuthenticateClientAsync returns null.
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync((OidcClientRegistration)null);

            var result = await CreateController().RevokeToken("tok", null, ClientId, ClientSecret);

            result.Should().BeOfType<UnauthorizedObjectResult>();
        }

        [Fact]
        public async Task RevokeToken_ServiceReturnsInvalidClient_ReturnsUnauthorized()
        {
            SetupValidClient();
            _revocation.Setup(r => r.RevokeTokenAsync("tok", It.IsAny<string>(), ClientId))
                .ReturnsAsync(new TokenRevocationResult { Success = false, Error = "invalid_client" });

            var result = await CreateController().RevokeToken("tok", null, ClientId, ClientSecret);

            result.Should().BeOfType<UnauthorizedObjectResult>();
        }

        [Fact]
        public async Task RevokeToken_ServiceFailsOtherError_ReturnsBadRequest()
        {
            SetupValidClient();
            _revocation.Setup(r => r.RevokeTokenAsync("tok", It.IsAny<string>(), ClientId))
                .ReturnsAsync(new TokenRevocationResult { Success = false, Error = "invalid_request" });

            var result = await CreateController().RevokeToken("tok", null, ClientId, ClientSecret);

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task RevokeToken_Success_NoSubClaim_ReturnsOkWithoutDispatch()
        {
            SetupValidClient();
            _revocation.Setup(r => r.RevokeTokenAsync("tok", It.IsAny<string>(), ClientId))
                .ReturnsAsync(new TokenRevocationResult { Success = true });

            var result = await CreateController().RevokeToken("tok", "refresh_token", ClientId, ClientSecret);

            result.Should().BeOfType<OkResult>();
            // Without a "sub" claim the timeline is skipped for revocation.
            _dispatcher.Verify(d => d.SendUserActivityAsync(It.IsAny<Iam.DomainService.Dtos.UserActivityEvent>()), Times.Never);
        }

        [Fact]
        public async Task RevokeToken_Success_WithSubClaim_DispatchesTimeline()
        {
            SetupValidClient();
            _revocation.Setup(r => r.RevokeTokenAsync("tok", It.IsAny<string>(), ClientId))
                .ReturnsAsync(new TokenRevocationResult { Success = true });

            var result = await CreateController(user: PrincipalWithSub())
                .RevokeToken("tok", "access_token", ClientId, ClientSecret);

            result.Should().BeOfType<OkResult>();
            _dispatcher.Verify(d => d.SendUserActivityAsync(It.IsAny<Iam.DomainService.Dtos.UserActivityEvent>()), Times.Once);
        }

        [Fact]
        public async Task RevokeToken_BasicAuthHeader_AuthenticatesAndReturnsOk()
        {
            SetupValidClient();
            _revocation.Setup(r => r.RevokeTokenAsync("tok", It.IsAny<string>(), ClientId))
                .ReturnsAsync(new TokenRevocationResult { Success = true });

            var basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ClientId}:{ClientSecret}"));
            var result = await CreateController(authHeader: basic).RevokeToken("tok", null, null, null);

            result.Should().BeOfType<OkResult>();
        }

        // ---------- RevokeToken: public clients (#752) ----------

        private readonly Mock<IRefreshTokenRepository> _refreshTokens = new();

        private void SetupPublicClient(bool isActive = true, bool deviceFlow = false, string? secret = null) =>
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(ClientId))
                .ReturnsAsync(new OidcClientRegistration
                {
                    ClientId = ClientId, ClientType = deviceFlow ? "confidential" : "Public", IsDeviceFlowClient = deviceFlow,
                    ClientSecret = secret, IsActive = isActive
                });

        /// <summary>The real revocation service over a stored refresh token, so its owner check runs.</summary>
        private TokenRevocationService RealRevocation(string tokenOwner)
        {
            _refreshTokens.Setup(r => r.GetByTokenIdAsync("rt-1")).ReturnsAsync(new RefreshTokenModel { TokenId = "rt-1", ClientId = tokenOwner });
            _refreshTokens.Setup(r => r.RevokeByTokenIdAsync("rt-1", It.IsAny<string>())).ReturnsAsync(true);
            return new TokenRevocationService(Mock.Of<ITokenRevocationRepository>(), _refreshTokens.Object, _authRepo.Object,
                Mock.Of<ICacheClient>(), NullLogger<TokenRevocationService>.Instance);
        }

        [Theory]
        [InlineData(false, "refresh_token")]
        [InlineData(false, null)]
        [InlineData(true, "refresh_token")]
        public async Task RevokeToken_PublicClient_RevokesItsOwnRefreshToken_ByClientIdAlone(bool deviceFlow, string? hint)
        {
            SetupPublicClient(deviceFlow: deviceFlow);

            var result = await CreateController(revocation: RealRevocation(tokenOwner: ClientId)).RevokeToken("rt-1", hint, ClientId, null);

            result.Should().BeOfType<OkResult>();
            _refreshTokens.Verify(r => r.RevokeByTokenIdAsync("rt-1", It.IsAny<string>()), Times.Once);
        }

        [Theory]
        [InlineData("refresh_token")]
        [InlineData(null)]
        public async Task RevokeToken_PublicClient_AnotherClientsToken_IsRefused(string? hint)
        {
            SetupPublicClient();

            var result = await CreateController(revocation: RealRevocation(tokenOwner: "other-client")).RevokeToken("rt-1", hint, ClientId, null);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            _refreshTokens.Verify(r => r.RevokeByTokenIdAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task RevokeToken_PublicClient_AnotherClientsToken_WithTheAccessTokenHint_IsNotRevoked()
        {
            SetupPublicClient();

            await CreateController(revocation: RealRevocation(tokenOwner: "other-client")).RevokeToken("rt-1", "access_token", ClientId, null);

            _refreshTokens.Verify(r => r.RevokeByTokenIdAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Theory]
        [InlineData("access_token")]
        [InlineData("refresh_token")]
        [InlineData(null)]
        public async Task RevokeToken_PublicClient_ByIdAlone_AccessToken_IsUnsupported(string? hint)
        {
            SetupPublicClient();
            var jwt = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(audience: ClientId));

            var result = await CreateController().RevokeToken(jwt, hint, ClientId, null);

            var body = result.Should().BeOfType<BadRequestObjectResult>().Subject.Value!;
            body.GetType().GetProperty("error")!.GetValue(body).Should().Be("unsupported_token_type");
            _revocation.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task RevokeToken_ConfidentialClient_WithoutASecret_IsRefused()
        {
            SetupValidClient();

            var result = await CreateController().RevokeToken("rt-1", "refresh_token", ClientId, null);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            _revocation.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task RevokeToken_InactivePublicClient_IsRefused()
        {
            SetupPublicClient(isActive: false);

            var result = await CreateController().RevokeToken("rt-1", "refresh_token", ClientId, null);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            _revocation.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("stored")]
        public async Task RevokeToken_PublicClient_ThatSendsAWrongSecret_IsRefused(string? storedSecret)
        {
            SetupPublicClient(secret: storedSecret);

            var result = await CreateController().RevokeToken("rt-1", "refresh_token", ClientId, "wrong");

            result.Should().BeOfType<UnauthorizedObjectResult>();
            _revocation.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task IntrospectToken_PublicClient_ByClientIdAlone_IsRefused()
        {
            SetupPublicClient();

            var result = await CreateController().IntrospectToken("rt-1", "refresh_token", ClientId, null);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            _revocation.VerifyNoOtherCalls();
        }

        // ---------- IntrospectToken ----------

        [Fact]
        public async Task IntrospectToken_MissingToken_ReturnsBadRequest()
        {
            var result = await CreateController().IntrospectToken("", null, ClientId, ClientSecret);

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task IntrospectToken_ClientAuthFails_ReturnsUnauthorized()
        {
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()))
                .ReturnsAsync((OidcClientRegistration)null);

            var result = await CreateController().IntrospectToken("tok", null, ClientId, ClientSecret);

            result.Should().BeOfType<UnauthorizedObjectResult>();
        }

        [Fact]
        public async Task IntrospectToken_UnreadableReferencedSecret_Returns503_WithoutIntrospecting()
        {
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(ClientId))
                .ReturnsAsync(new OidcClientRegistration { ClientId = ClientId, ClientSecret = string.Empty, ClientSecretReference = "oidc-ref", IsActive = true });
            _oidcSecrets.Setup(s => s.GetValueAsync("oidc-ref", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new SecretVaultException("down", "get", "oidc-ref"));

            IActionResult result;
            BlocksContext.IsTestMode = true;
            try
            {
                BlocksContext.SetContext(XUnitTest.TestDoubles.IdentityProviderSecretTestDoubles.AnonymousContext("t1"), false);
                result = await CreateController().IntrospectToken("tok", null, ClientId, ClientSecret);
            }
            finally
            {
                BlocksContext.SetContext(null, false);
                BlocksContext.IsTestMode = false;
            }

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
            _revocation.Verify(r => r.IntrospectTokenAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task IntrospectToken_ActiveToken_ReturnsOkAndDispatches()
        {
            SetupValidClient();
            _revocation.Setup(r => r.IntrospectTokenAsync("tok", It.IsAny<string>(), ClientId))
                .ReturnsAsync(new TokenIntrospectionResult { Active = true, ClientId = ClientId, Sub = "user-1" });

            var result = await CreateController().IntrospectToken("tok", "access_token", ClientId, ClientSecret);

            result.Should().BeOfType<OkObjectResult>();
            // actorId falls back to the authenticated client id, so the timeline is published.
            _dispatcher.Verify(d => d.SendUserActivityAsync(It.IsAny<Iam.DomainService.Dtos.UserActivityEvent>()), Times.Once);
        }

        [Fact]
        public async Task IntrospectToken_InactiveToken_ReturnsOk()
        {
            SetupValidClient();
            _revocation.Setup(r => r.IntrospectTokenAsync("tok", It.IsAny<string>(), ClientId))
                .ReturnsAsync(new TokenIntrospectionResult { Active = false });

            var result = await CreateController().IntrospectToken("tok", null, ClientId, ClientSecret);

            result.Should().BeOfType<OkObjectResult>();
        }
    }
}
