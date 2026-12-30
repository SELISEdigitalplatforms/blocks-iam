using Authentication.DomainService.OAuth;
using Authentication.DomainService.RequestModel;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.RequestModel;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Blocks.Secrets;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Iam.DomainService.GrantExistence;
using Moq;
using XUnitTest.TestDoubles;

namespace XUnitTest.Auth.GrantExistence
{
    /// <summary>
    /// auth/client-credentials checks its roles and permissions in the credential's organization;
    /// auth/identity-providers checks its initial ones anywhere in the project.
    /// </summary>
    public sealed class CredentialAndProviderGrantExistenceTests : IDisposable
    {
        private const string Org = "org-acme";

        private readonly Mock<IAuthenticationRepository> _repo = new();
        private readonly Mock<ISecretService> _secrets = new();
        private readonly Mock<IValidator<SaveIdentityProviderRequest>> _saveValidator = new();
        private readonly Mock<IValidator<UpdateIdentityProviderRequest>> _updateValidator = new();
        private readonly InMemoryGrantExistenceRepository _grants = InMemoryGrantExistenceRepository.Standard(Org);
        private readonly List<ClientCredential> _savedCredentials = [];
        private readonly List<IdentityProvider> _savedProviders = [];

        public CredentialAndProviderGrantExistenceTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: "actor-1", impersonated: true,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "root", impersonationSessionId: null, applicationDomain: "test"));

            _secrets.Setup(s => s.SetAsync(It.IsAny<SetSecretRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync("ref-1");
            _saveValidator.Setup(v => v.ValidateAsync(It.IsAny<SaveIdentityProviderRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
            _updateValidator.Setup(v => v.ValidateAsync(It.IsAny<UpdateIdentityProviderRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
            _repo.Setup(r => r.SaveClientCredentialAsync(It.IsAny<ClientCredential>())).Callback<ClientCredential>(_savedCredentials.Add)
                .ReturnsAsync(new BaseResponse { IsSuccess = true });
            _repo.Setup(r => r.GetIdentityProvidersAsync()).ReturnsAsync([]);
            _repo.Setup(r => r.CreateIdentityProviderAsync(It.IsAny<IdentityProvider>())).Callback<IdentityProvider>(_savedProviders.Add)
                .ReturnsAsync((IdentityProvider p) => p);
            _repo.Setup(r => r.UpdateIdentityProviderAsync(It.IsAny<IdentityProvider>())).Callback<IdentityProvider>(_savedProviders.Add)
                .ReturnsAsync((IdentityProvider p) => p);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private AuthenticationDomainService Create() =>
            new(Mock.Of<IMessageClient>(), _repo.Object,
                new AuthenticationRequestValidators(Mock.Of<IValidator<SaveOIDCClientRequest>>(), Mock.Of<IValidator<SaveOidcUiTemplateRequest>>(),
                    _saveValidator.Object, _updateValidator.Object),
                Mock.Of<IHttpClientFactory>(), IdentityProviderSecretTestDoubles.Resolver(_secrets),
                ClientCredentialSecretTestDoubles.Resolver(_secrets), OidcClientSecretTestDoubles.Resolver(_secrets),
                grantExistence: new GrantExistenceCheck(_grants));

        // ---------- client credentials ----------

        private void StoredCredential(List<string> roles, List<string> permissions) =>
            _repo.Setup(r => r.GetClientCredentialByIdAsync("cc-1")).ReturnsAsync(new ClientCredential
            {
                ItemId = "cc-1", Name = "svc", OrganizationId = Org, ClientSecretReference = "ref-0", IsActive = true, Roles = roles, Permissions = permissions
            });

        private static SaveClientCredentialRequest Credential(List<string> roles, List<string>? permissions = null, string? id = null) =>
            new() { ItemId = id, Name = "svc", OrganizationId = id is null ? Org : null, Roles = roles, Permissions = permissions ?? [] };

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        [InlineData("elsewhere")]
        public async Task Credential_UnknownRoleOrPermission_IsRefusedOnCreateAndUpdate_AndNothingIsSaved(string value)
        {
            StoredCredential(["known"], []);
            var role = new Dictionary<string, string> { ["Roles"] = "Unknown role: " + value };
            var permission = new Dictionary<string, string> { ["Permissions"] = "Unknown permission: " + value };

            (await Create().SaveClientCredentialAsync(Credential([value]))).Errors.Should().Equal(role);
            (await Create().SaveClientCredentialAsync(Credential([], [value]))).Errors.Should().Equal(permission);
            (await Create().SaveClientCredentialAsync(Credential(["known", value], id: "cc-1"))).Errors.Should().Equal(role);
            (await Create().SaveClientCredentialAsync(Credential(["known"], [value], "cc-1"))).Errors.Should().Equal(permission);

            _savedCredentials.Should().BeEmpty();
            _secrets.Verify(s => s.SetAsync(It.IsAny<SetSecretRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task Credential_ValidValues_AreSaved()
        {
            var result = await Create().SaveClientCredentialAsync(Credential(["known"], ["known"]));

            result.IsSuccess.Should().BeTrue();
            _savedCredentials.Should().ContainSingle().Which.OrganizationId.Should().Be(Org);
            _grants.LiveReads.Should().BeEquivalentTo([(GrantKind.Role, Org), (GrantKind.Permission, Org)]);
        }

        [Fact]
        public async Task Credential_AnOldBadValue_DoesNotBlockARenameAndCanBeRemoved()
        {
            StoredCredential(["ghost", "known"], ["ghost"]);

            var rename = Credential(["ghost", "known"], ["ghost"], "cc-1");
            rename.Name = "renamed";
            (await Create().SaveClientCredentialAsync(rename)).IsSuccess.Should().BeTrue();
            (await Create().SaveClientCredentialAsync(Credential(["known"], [], "cc-1"))).IsSuccess.Should().BeTrue();

            _savedCredentials[^1].Roles.Should().Equal("known");
            _savedCredentials[^1].Permissions.Should().BeEmpty();
        }

        // ---------- identity providers ----------

        private void StoredProvider(List<string> roles, List<string> permissions) =>
            _repo.Setup(r => r.GetIdentityProviderByIdAsync("idp-1")).ReturnsAsync(new IdentityProvider
            {
                ItemId = "idp-1", Provider = "google", ProviderType = "social", Protocol = "oidc", ClientId = "cid", ClientSecret = string.Empty,
                TokenEndpointAuthMethod = "client_secret_post", DisplayName = "Google", InitialRoles = roles, InitialPermissions = permissions
            });

        private static SaveIdentityProviderRequest Provider(List<string>? roles, List<string>? permissions = null) =>
            new() { Provider = "google", ProviderType = "social", Protocol = "oidc", ClientId = "cid", ClientSecret = "secret", InitialRoles = roles, InitialPermissions = permissions };

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        public async Task Provider_UnknownInitialRoleOrPermission_IsRefusedOnCreateAndUpdate_AndNothingIsSaved(string value)
        {
            StoredProvider(["known"], []);
            var role = new Dictionary<string, string> { ["InitialRoles"] = "Unknown role: " + value };
            var permission = new Dictionary<string, string> { ["InitialPermissions"] = "Unknown permission: " + value };

            (await Create().CreateIdentityProviderAsync(Provider([value]))).Errors.Should().Equal(role);
            (await Create().CreateIdentityProviderAsync(Provider(null, [value]))).Errors.Should().Equal(permission);
            (await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { InitialRoles = [value], ClientSecret = "new" })).Errors.Should().Equal(role);
            (await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { InitialPermissions = [value] })).Errors.Should().Equal(permission);

            _savedProviders.Should().BeEmpty();
            _secrets.Verify(s => s.SetAsync(It.IsAny<SetSecretRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task Provider_ValuesOfAnyOrganization_AreSaved()
        {
            StoredProvider([], []);

            (await Create().CreateIdentityProviderAsync(Provider(["known", "elsewhere"], ["elsewhere"]))).IsSuccess.Should().BeTrue();
            (await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { InitialRoles = ["elsewhere"] })).IsSuccess.Should().BeTrue();

            _savedProviders.Should().HaveCount(2).And.OnlyContain(p => p.InitialRoles!.Contains("elsewhere"));
        }

        [Fact]
        public async Task Provider_AnOldBadValue_DoesNotBlockAnEditAndCanBeRemoved()
        {
            StoredProvider(["ghost"], ["ghost"]);

            (await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { DisplayName = "Renamed" })).IsSuccess.Should().BeTrue();
            (await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { InitialRoles = ["ghost", "known"] })).IsSuccess.Should().BeTrue();
            (await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { InitialRoles = [], InitialPermissions = [] })).IsSuccess.Should().BeTrue();

            _savedProviders[^1].InitialRoles.Should().BeEmpty();
        }
    }
}
