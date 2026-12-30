using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.RequestModel;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.RequestModel;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using FluentValidation;
using Moq;
using System.Net.Http;
using System.Text.Json;

namespace XUnitTest.Auth.Shared
{
    /// <summary>
    /// <see cref="AuthenticationDomainService.SaveOIDCClientAsync"/> with the real
    /// <see cref="SaveOIDCClientRequestValidator"/>: what is stored for allowedResponseTypes when the
    /// caller leaves it out, sends it empty or sends "code" (#764 D). The requests are read from JSON,
    /// because "left out" only exists on the wire.
    /// </summary>
    public class SaveOidcClientResponseTypesTests : IDisposable
    {
        private const string ClientId = "client-1";

        private readonly Mock<IAuthenticationRepository> _repo = new();
        private OidcClientRegistration? _saved;

        public SaveOidcClientResponseTypesTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: "actor-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ReturnsAsync((OidcClientRegistration)null!);
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync((IdentityProvider)null!);
            _repo.Setup(r => r.SaveOidcClientRegistrationAsync(It.IsAny<OidcClientRegistration>()))
                .Callback<OidcClientRegistration>(credential => _saved = credential)
                .Returns(Task.CompletedTask);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private AuthenticationDomainService Create() =>
            new(new Mock<IMessageClient>().Object, _repo.Object,
                new AuthenticationRequestValidators(new SaveOIDCClientRequestValidator(),
                    new Mock<IValidator<SaveOidcUiTemplateRequest>>().Object,
                    new Mock<IValidator<SaveIdentityProviderRequest>>().Object,
                    new Mock<IValidator<UpdateIdentityProviderRequest>>().Object),
                new Mock<IHttpClientFactory>().Object,
                TestDoubles.IdentityProviderSecretTestDoubles.Resolver(),
                TestDoubles.ClientCredentialSecretTestDoubles.Resolver(),
                TestDoubles.OidcClientSecretTestDoubles.Resolver(TestDoubles.OidcClientSecretTestDoubles.AcceptingStore()));

        private static SaveOIDCClientRequest Read(string json) =>
            JsonSerializer.Deserialize<SaveOIDCClientRequest>(json, JsonSerializerOptions.Web)!;

        [Theory]
        [InlineData("""{ "isDeviceFlowClient": true }""")]
        [InlineData("""{ "isDeviceFlowClient": true, "allowedResponseTypes": [] }""")]
        public async Task Save_DeviceClientWithoutResponseTypes_StoresNone(string json)
        {
            var result = await Create().SaveOIDCClientAsync(Read(json));

            result.IsSuccess.Should().BeTrue();
            _saved!.IsDeviceFlowClient.Should().BeTrue();
            _saved.AllowedResponseTypes.Should().BeEmpty();
        }

        [Fact]
        public async Task Save_DeviceClientThatSendsCode_IsRejectedAndWritesNothing()
        {
            var result = await Create().SaveOIDCClientAsync(
                Read("""{ "isDeviceFlowClient": true, "allowedResponseTypes": ["code"] }"""));

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().Equal(new Dictionary<string, string>
            {
                ["AllowedResponseTypes"] = "A device-flow client must have no response types (allowedResponseTypes: [])."
            });
            _repo.Verify(r => r.SaveOidcClientRegistrationAsync(It.IsAny<OidcClientRegistration>()), Times.Never);
        }

        [Theory]
        [InlineData("""{ "redirectUris": ["https://app.example.com/cb"] }""")]
        [InlineData("""{ "redirectUris": ["https://app.example.com/cb"], "allowedResponseTypes": [] }""")]
        public async Task Create_NormalClientWithoutResponseTypes_StoresCode(string json)
        {
            var result = await Create().SaveOIDCClientAsync(Read(json));

            result.IsSuccess.Should().BeTrue();
            _saved!.AllowedResponseTypes.Should().Equal("code");
        }

        [Theory]
        [InlineData("""{ "itemId": "client-1", "redirectUris": ["https://app.example.com/cb"] }""")]
        [InlineData("""{ "itemId": "client-1", "redirectUris": ["https://app.example.com/cb"], "allowedResponseTypes": [] }""")]
        public async Task Edit_NormalClientWithoutResponseTypes_StoresCode(string json)
        {
            var stored = new OidcClientRegistration { ItemId = ClientId, ClientId = ClientId, AllowedResponseTypes = ["code"] };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(ClientId)).ReturnsAsync(stored);

            var result = await Create().SaveOIDCClientAsync(Read(json));

            result.IsSuccess.Should().BeTrue();
            _saved.Should().BeSameAs(stored);
            _saved!.AllowedResponseTypes.Should().Equal("code");
        }
    }
}
