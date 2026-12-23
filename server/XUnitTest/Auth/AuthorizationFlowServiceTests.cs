using XUnitTest.TestSupport;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace XUnitTest.Auth
{
    /// <summary>
    /// AuthorizationFlowService is a thin orchestrator that forwards to three endpoint services.
    /// These tests drive delegation through each forwarded method using paths that return early
    /// (before any heavy dependency is touched), proving the call is wired to the right endpoint.
    /// </summary>
    public class AuthorizationFlowServiceTests : IDisposable
    {
        public AuthorizationFlowServiceTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: "actor-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        [Fact]
        public async Task TokenAsync_DelegatesToTokenEndpoint_UnsupportedGrant()
        {
            // Real OidcTokenEndpoint; the unsupported-grant branch never touches the inner issuers.
            var tokenEndpoint = new OidcTokenEndpoint(null!, null!, null!, null!, null!, NullLogger<OidcTokenEndpoint>.Instance);
            var flow = new AuthorizationFlowService(null!, null!, tokenEndpoint);

            var result = await flow.TokenAsync("totally_unsupported_grant", new DefaultHttpContext().Request);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            System.Text.Json.JsonSerializer.Serialize(bad.Value).Should().Contain("unsupported_grant_type");
        }

        [Fact]
        public async Task AuthorizeAsync_DelegatesToAuthorizationEndpoint_InvalidRequest()
        {
            // Real OidcAuthorizationEndpoint; invalid inputs fail validation before any dependency is used.
            var authorizationEndpoint = new OidcAuthorizationEndpoint(
                new OidcAuthorizationSessionStores(null!, null!, null!, null!, null!),
                new OidcAuthorizationIdentityStores(null!, null!, null!, null!, null!, null!, null!),
                NullLogger<OidcAuthorizationEndpoint>.Instance);
            var flow = new AuthorizationFlowService(null!, authorizationEndpoint, null!);

            var result = await flow.AuthorizeAsync(
                client_id: "",
                response_type: "",
                redirect_uri: "",
                scope: "",
                state: "",
                nonce: "",
                code_challenge: "",
                code_challenge_method: "",
                prompt: null,
                tenant_id: null,
                request: new DefaultHttpContext().Request,
                response: new DefaultHttpContext().Response,
                blocksUserId: null,
                returnRedirectResponse: false,
                mfaCompleted: false);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            System.Text.Json.JsonSerializer.Serialize(bad.Value).Should().Contain("invalid_request");
        }

        [Fact]
        public async Task ExecuteOidcLoginAsync_DelegatesToLoginOrchestrator_SocialLogin()
        {
            var cache = new Mock<ICacheClient>();
            cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            var authService = new Mock<IAuthenticationService>();
            var sentinel = new OkObjectResult(new { redirect = "https://provider/authorize" });
            authService.Setup(s => s.GetOidcSocialAuthorizationUrlAsync("provider-1", It.IsAny<string>(), "https://cb"))
                .ReturnsAsync(sentinel);

            // Real OidcLoginOrchestrator; the social path uses the client registration (client check),
            // the cache and the auth service.
            var authRepo = new Mock<IAuthenticationRepository>();
            authRepo.Setup(r => r.GetOidcClientRegistrationAsync("client-1")).ReturnsAsync(new Blocks.Genesis.Entities.Iam.OidcClientRegistration
            {
                ClientId = "client-1",
                IsActive = true,
                RedirectUris = ["https://app.example.com/callback"]
            });
            var orchestrator = new OidcLoginOrchestrator(
                authRepo.Object, null!, authService.Object, null!, cache.Object, null!, null!, null!, null!, null!,
                NullLogger<OidcLoginOrchestrator>.Instance, new FakeLoginPolicy());
            var flow = new AuthorizationFlowService(orchestrator, null!, null!);

            var request = new OidcLoginRequest { ClientId = "client-1", RedirectUri = "https://app.example.com/callback", ProviderClientId = "provider-1", ProviderRedirectUri = "https://cb" };
            var result = await flow.ExecuteOidcLoginAsync(request, new DefaultHttpContext().Request, new DefaultHttpContext().Response);

            result.Should().BeSameAs(sentinel);
            authService.Verify(s => s.GetOidcSocialAuthorizationUrlAsync("provider-1", It.IsAny<string>(), "https://cb"), Times.Once);
            cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Once);
        }

        [Fact]
        public async Task H12_AuthorizeAsync_ForwardsTheLoginHint_ToTheAuthorizationEndpoint()
        {
            // Real OidcAuthorizationEndpoint on the unauthenticated branch: the hint can only reach the
            // login page URL if the flow service passed it on.
            var authRepo = new Mock<IAuthenticationRepository>();
            authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ReturnsAsync(new Blocks.Genesis.Entities.Iam.OidcClientRegistration
            {
                ClientId = "client-1",
                RedirectUris = new List<string> { "https://app.example.com/cb" },
                RequirePkce = false
            });
            var cache = new Mock<ICacheClient>();
            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string)null!);
            var resources = new Mock<Iam.DomainService.Resources.IResourceRepository>();
            XUnitTest.TestDoubles.OrganizationStatusTestDoubles.WithActiveOrganizations(resources);
            var authorizationEndpoint = new OidcAuthorizationEndpoint(
                new OidcAuthorizationSessionStores(
                    new Mock<Authentication.DomainService.Oidc.Repositories.IAuthorizationCodeRepository>().Object,
                    new Mock<Authentication.DomainService.Oidc.Repositories.IIdpSessionRepository>().Object,
                    new Mock<Authentication.DomainService.Oidc.Services.IIdpSessionService>().Object,
                    new Mock<Idp.DomainService.Oidc.Services.IPkceService>().Object,
                    new Mock<Authentication.DomainService.Oidc.Repositories.ILinkSessionRepository>().Object),
                new OidcAuthorizationIdentityStores(
                    new Mock<Iam.DomainService.Users.IUserRepository>().Object,
                    authRepo.Object,
                    new Mock<IAuthenticationService>().Object,
                    new Mock<ITenants>().Object,
                    cache.Object,
                    resources.Object,
                    new FakeLoginPolicy()),
                NullLogger<OidcAuthorizationEndpoint>.Instance);
            var flow = new AuthorizationFlowService(null!, authorizationEndpoint, null!);
            var http = new DefaultHttpContext();

            var result = await flow.AuthorizeAsync(
                client_id: "client-1",
                response_type: "code",
                redirect_uri: "https://app.example.com/cb",
                scope: "openid profile",
                state: "st",
                nonce: "n-1",
                code_challenge: "",
                code_challenge_method: "",
                prompt: null,
                tenant_id: "proj-1",
                request: http.Request,
                response: http.Response,
                loginHint: "jdoe@selisegroup.com");

            result.Should().BeOfType<RedirectResult>().Subject.Url
                .Should().StartWith("/oidc/login?")
                .And.EndWith("&tenant_id=proj-1&login_hint=jdoe%40selisegroup.com");
        }
    }
}
