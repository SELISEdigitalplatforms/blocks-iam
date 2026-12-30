using Authentication.DomainService.Entities;
using Authentication.DomainService.RequestModel;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.Services;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Entities;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using XUnitTest.TestSupport;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth.Shared
{
    /// <summary>
    /// Unit tests for <see cref="AuthenticationRepository"/>. The repository resolves collections through
    /// <see cref="IDbContextProvider"/>, mocked here to hand back in-memory <see cref="IMongoCollection{T}"/>
    /// instances so filter construction, lockout backoff logic and result mapping are covered without MongoDB.
    /// </summary>
    public sealed class AuthenticationRepositoryTests : IDisposable
    {
        private readonly Mock<IDbContextProvider> _db = new();
        private readonly Mock<IHttpClientFactory> _httpFactory = new();
        private readonly Mock<IKeyValueStore> _keyValueStore = new();

        public AuthenticationRepositoryTests()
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

        private AuthenticationRepository Sut() =>
            new(_db.Object, new OidcDiscoveryClient(_httpFactory.Object), _keyValueStore.Object, new XUnitTest.TestDoubles.PassThroughIamDataAccess());

        private Mock<IMongoCollection<T>> Register<T>(IEnumerable<T>? items = null)
        {
            var col = MongoMock.Collection(items);
            _db.Setup(d => d.GetCollection<T>(It.IsAny<string>())).Returns(col.Object);
            _db.Setup(d => d.GetCollection<T>(It.IsAny<string>(), It.IsAny<string>())).Returns(col.Object);
            return col;
        }

        private static IdentityProvider Idp(string id = "idp1", string provider = "custom",
            string providerType = "custom", string clientId = "c1", string? wellKnown = null) =>
            new()
            {
                ItemId = id,
                Provider = provider,
                ProviderType = providerType,
                ClientId = clientId,
                ClientSecret = "secret",
                TokenEndpointAuthMethod = "client_secret_post",
                WellKnownUrl = wellKnown,
                RedirectUris = new List<string> { "https://app/callback" }
            };

        private static User MakeUser(string id = "u1") => new() { ItemId = id, Email = "user@x.com", UserName = "user" };

        [Theory]
        [InlineData(null, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task GetConfirmSsoSignUpAsync_UsesProjectChoice(bool? stored, bool expected)
        {
            Register(new[] { new Iam.DomainService.Dtos.IamConfiguration { ConfirmSsoSignUp = stored } });

            (await Sut().GetConfirmSsoSignUpAsync()).Should().Be(expected);
        }

        [Fact]
        public async Task GetUserByEmailAsync_NormalizesAndReturnsMatch()
        {
            Register(new[] { MakeUser() });
            (await Sut().GetUserByEmailAsync("  USER@X.com ")).ItemId.Should().Be("u1");
        }

        [Fact]
        public async Task GetUserByUsernameAsync_WithOrganization_ReturnsMatch()
        {
            Register(new[] { MakeUser() });
            (await Sut().GetUserByUsernameAsync("USER", "org1")).ItemId.Should().Be("u1");
        }

        [Fact]
        public async Task GetUserByUsernameAsync_DefaultOrg_SkipsOrgFilter()
        {
            Register(new[] { MakeUser() });
            (await Sut().GetUserByUsernameAsync("user", "default")).ItemId.Should().Be("u1");
        }

        [Fact]
        public async Task GetUserByIdAsync_ReturnsMatch()
        {
            Register(new[] { MakeUser() });
            (await Sut().GetUserByIdAsync("u1")).ItemId.Should().Be("u1");
        }

        [Fact]
        public async Task GetIdentityProvidersAsync_ReturnsList()
        {
            Register(new[] { Idp() });
            (await Sut().GetIdentityProvidersAsync()).Should().HaveCount(1);
        }

        [Fact]
        public async Task GetIdentityProviderByProvider_ReturnsMatch()
        {
            Register(new[] { Idp() });
            (await Sut().GetIdentityProviderAsync("custom"))!.ItemId.Should().Be("idp1");
        }

        [Fact]
        public async Task GetIdentityProviderByProviderAndType_ReturnsMatch()
        {
            Register(new[] { Idp() });
            (await Sut().GetIdentityProviderAsync("custom", "custom"))!.ItemId.Should().Be("idp1");
        }

        [Fact]
        public async Task GetIdentityProviderByClientId_ReturnsMatch()
        {
            Register(new[] { Idp() });
            (await Sut().GetIdentityProviderByClientIdAsync("c1"))!.ItemId.Should().Be("idp1");
        }

        [Fact]
        public async Task GetIdentityProviderByClientIdAndRedirectUri_ReturnsMatch()
        {
            Register(new[] { Idp() });
            (await Sut().GetIdentityProviderByClientIdAndRedirectUriAsync("c1", "https://app/callback"))!.ItemId.Should().Be("idp1");
        }

        [Fact]
        public async Task GetIdentityProviderById_ReturnsMatch()
        {
            Register(new[] { Idp() });
            (await Sut().GetIdentityProviderByIdAsync("idp1"))!.ItemId.Should().Be("idp1");
        }

        [Fact]
        public async Task CreateIdentityProviderAsync_SocialProvider_PopulatesSocialMetadata()
        {
            var col = Register<IdentityProvider>();
            var provider = Idp(provider: "google");
            var result = await Sut().CreateIdentityProviderAsync(provider);
            result.ItemId.Should().NotBeNullOrEmpty();
            result.TokenUrl.Should().Contain("googleapis.com");
            col.Verify(c => c.InsertOneAsync(It.IsAny<IdentityProvider>(), It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task CreateIdentityProviderAsync_UnknownSocial_LeavesEndpointsNull()
        {
            Register<IdentityProvider>();
            var result = await Sut().CreateIdentityProviderAsync(Idp(provider: "unknown"));
            result.TokenUrl.Should().BeNull();
        }

        /// <summary>Google, Microsoft and an own provider, without a discovery URL: what was sent is added to the login scopes.</summary>
        [Theory]
        [InlineData("google", "social")]
        [InlineData("microsoft", "social")]
        [InlineData("google-staff", "social")]
        [InlineData("okta", "byos")]
        [InlineData("my-client", "blocks-oidc")]
        public async Task CreateIdentityProviderAsync_WithoutDiscovery_KeepsTheExtraScopes(string name, string type)
        {
            Register<IdentityProvider>();
            var expected = new Dictionary<string, string>
            {
                ["openid bft.extra"] = "openid profile email bft.extra",
                ["bft.extra openid  email bft.extra\tbft.more"] = "openid profile email bft.extra bft.more",
                ["openid,bft.extra"] = "openid profile email bft.extra",
                ["openid"] = "openid profile email",
                ["openid profile email"] = "openid profile email",
                [""] = "openid profile email"
            };

            foreach (var (sent, stored) in expected)
            {
                var provider = Idp(provider: name, providerType: type);
                provider.Scope = sent;
                (await Sut().CreateIdentityProviderAsync(provider)).Scope.Should().Be(stored);
            }

            (await Sut().CreateIdentityProviderAsync(Idp(provider: name, providerType: type))).Scope.Should().Be("openid profile email");
        }

        [Theory]
        [InlineData("google", "https://accounts.google.com/.well-known/openid-configuration")]
        [InlineData("microsoft", "https://login.microsoftonline.com/contoso.com/v2.0/.well-known/openid-configuration")]
        public async Task CreateIdentityProviderAsync_BuiltInWithDiscovery_KeepsTheExtraScopes(string name, string wellKnown)
        {
            Register<IdentityProvider>();
            var provider = Idp(provider: name, providerType: "social", wellKnown: wellKnown);
            provider.Scope = "openid bft.extra";

            (await Sut().CreateIdentityProviderAsync(provider)).Scope.Should().Be("openid profile email bft.extra");
        }

        [Theory]
        [InlineData("okta")]
        [InlineData("google-workspace")]
        public async Task CreateIdentityProviderAsync_ByosWithoutDiscovery_KeepsItsOwnEndpoints(string name)
        {
            Register<IdentityProvider>();

            var result = await Sut().CreateIdentityProviderAsync(WithEndpoints(Idp(provider: name, providerType: "byos")));

            result.AuthorizationUrl.Should().Be("https://own/auth");
            result.TokenUrl.Should().Be("https://own/token");
            result.UserInfoUrl.Should().Be("https://own/userinfo");
            result.WellKnownUrl.Should().BeNull();
        }

        [Fact]
        public async Task CreateIdentityProviderAsync_ByosWithOneOwnEndpoint_GetsNoneOfGoogles()
        {
            Register<IdentityProvider>();
            var provider = Idp(provider: "google-workspace", providerType: "byos");
            provider.AuthorizationUrl = "https://own/auth";

            var result = await Sut().CreateIdentityProviderAsync(provider);

            result.AuthorizationUrl.Should().Be("https://own/auth");
            result.TokenUrl.Should().BeNull();
            result.UserInfoUrl.Should().BeNull();
        }

        [Fact]
        public async Task CreateIdentityProviderAsync_ByosNamedLikeGoogle_WithoutEndpoints_StillGetsGoogles()
        {
            Register<IdentityProvider>();

            (await Sut().CreateIdentityProviderAsync(Idp(provider: "google-workspace", providerType: "byos"))).TokenUrl.Should().Contain("googleapis.com");
        }

        [Fact]
        public async Task CreateIdentityProviderAsync_Social_IgnoresEndpointsOfTheRequest()
        {
            Register<IdentityProvider>();

            (await Sut().CreateIdentityProviderAsync(WithEndpoints(Idp(provider: "google", providerType: "social")))).TokenUrl.Should().Contain("googleapis.com");
            (await Sut().CreateIdentityProviderAsync(WithEndpoints(Idp(provider: "unknown", providerType: "social")))).TokenUrl.Should().BeNull();
        }

        [Fact]
        public async Task CreateIdentityProviderAsync_ByosWithDiscovery_TakesItsEndpoints_AndKeepsTheScopesAsSent()
        {
            var handler = new StubHandler(
                "{\"issuer\":\"https://idp/\",\"authorization_endpoint\":\"https://idp/auth\",\"token_endpoint\":\"https://idp/token\"}");
            _httpFactory.Setup(f => f.CreateClient(OidcDiscoveryClient.HttpClientName))
                .Returns(new HttpClient(handler) { BaseAddress = new Uri("https://idp/") });
            Register<IdentityProvider>();
            var provider = WithEndpoints(Idp(provider: "okta", providerType: "byos", wellKnown: "https://idp/.well-known/openid-configuration"));
            provider.Scope = "openid bft.extra";

            var result = await Sut().CreateIdentityProviderAsync(provider);

            result.Scope.Should().Be("openid bft.extra");
            result.AuthorizationUrl.Should().Be("https://idp/auth");
            result.TokenUrl.Should().Be("https://idp/token");
        }

        private static IdentityProvider WithEndpoints(IdentityProvider provider)
        {
            provider.AuthorizationUrl = "https://own/auth";
            provider.TokenUrl = "https://own/token";
            provider.UserInfoUrl = "https://own/userinfo";
            return provider;
        }

        [Fact]
        public async Task CreateIdentityProviderAsync_WellKnownUrl_PopulatesFromDiscovery()
        {
            var handler = new StubHandler(
                "{\"issuer\":\"https://idp/\",\"authorization_endpoint\":\"https://idp/auth\",\"token_endpoint\":\"https://idp/token\"}");
            _httpFactory.Setup(f => f.CreateClient(OidcDiscoveryClient.HttpClientName))
                .Returns(new HttpClient(handler) { BaseAddress = new Uri("https://idp/") });
            Register<IdentityProvider>();
            var result = await Sut().CreateIdentityProviderAsync(Idp(wellKnown: "https://idp/.well-known/openid-configuration"));
            result.TokenUrl.Should().Be("https://idp/token");
            result.Issuer.Should().Be("https://idp/");
        }

        [Fact]
        public async Task UpdateIdentityProviderAsync_SetsAuditFieldsAndReplaces()
        {
            var col = Register<IdentityProvider>();
            var result = await Sut().UpdateIdentityProviderAsync(Idp());
            result.LastUpdatedBy.Should().Be("actor-1");
            col.Verify(c => c.ReplaceOneAsync(
                It.IsAny<FilterDefinition<IdentityProvider>>(), It.IsAny<IdentityProvider>(),
                It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task DeleteIdentityProviderAsync_DeletesOne()
        {
            var col = Register<IdentityProvider>();
            await Sut().DeleteIdentityProviderAsync("idp1");
            col.Verify(c => c.DeleteOneAsync(It.IsAny<FilterDefinition<IdentityProvider>>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task UpdatePartialAsync_DefaultCollection_UpdatesOne()
        {
            var col = Register<User>();
            await Sut().UpdatePartialAsync<User>("u1", new Dictionary<string, object> { { "Email", "z@x.com" } });
            _db.Verify(d => d.GetCollection<User>("Users"), Times.Once);
            _db.Verify(d => d.GetCollection<User>(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            col.Verify(c => c.UpdateOneAsync(
                It.IsAny<FilterDefinition<User>>(), It.IsAny<UpdateDefinition<User>>(),
                It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task UpdatePartialAsync_NamedCollection_UpdatesOne()
        {
            var col = Register<User>();
            await Sut().UpdatePartialAsync<User>("u1", new Dictionary<string, object> { { "Email", "z@x.com" } }, "Users");
            _db.Verify(d => d.GetCollection<User>("Users"), Times.Once);
            _db.Verify(d => d.GetCollection<User>(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            col.Verify(c => c.UpdateOneAsync(
                It.IsAny<FilterDefinition<User>>(), It.IsAny<UpdateDefinition<User>>(),
                It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task GetAuthenticationConfigurationAsync_ReturnsMatch()
        {
            var id = ObjectId.GenerateNewId();
            Register(new[] { new IdentityConfiguration { ItemId = id } });
            (await Sut().GetAuthenticationConfigurationAsync()).ItemId.Should().Be(id);
        }

        [Fact]
        public async Task UpdateAuthenticationConfigurationAsync_SetsTheMappedFields_NeverReplaces()
        {
            UpdateDefinition<IdentityConfiguration>? captured = null;
            var col = Register<IdentityConfiguration>();
            col.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<IdentityConfiguration>>(), It.IsAny<UpdateDefinition<IdentityConfiguration>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                .Callback<FilterDefinition<IdentityConfiguration>, UpdateDefinition<IdentityConfiguration>, UpdateOptions, CancellationToken>((_, u, _, _) => captured = u)
                .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

            await Sut().UpdateAuthenticationConfigurationAsync(new IdentityConfiguration { ItemId = ObjectId.GenerateNewId(), RefreshTokenValidForNumberMinutes = 99 });

            col.Verify(c => c.ReplaceOneAsync(
                It.IsAny<FilterDefinition<IdentityConfiguration>>(), It.IsAny<IdentityConfiguration>(),
                It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()), Times.Never);
            var registry = MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry;
            var rendered = captured!.Render(new RenderArgs<IdentityConfiguration>(registry.GetSerializer<IdentityConfiguration>(), registry)).AsBsonDocument;
            var set = rendered["$set"].AsBsonDocument;
            set.Contains("_id").Should().BeFalse();
            set["RefreshTokenValidForNumberMinutes"].AsInt32.Should().Be(99);
            set.Contains("TenantConfiguration").Should().BeFalse();
        }

        [Fact]
        public async Task GetOidcClientRegistrationAsync_ReturnsMatch()
        {
            Register(new[] { new OidcClientRegistration { ItemId = "oc1" } });
            (await Sut().GetOidcClientRegistrationAsync("oc1")).ItemId.Should().Be("oc1");
        }

        [Fact]
        public async Task SaveOidcClientRegistrationAsync_Upserts()
        {
            var col = Register<OidcClientRegistration>();
            await Sut().SaveOidcClientRegistrationAsync(new OidcClientRegistration { ItemId = "oc1" });
            col.Verify(c => c.ReplaceOneAsync(
                It.IsAny<FilterDefinition<OidcClientRegistration>>(), It.IsAny<OidcClientRegistration>(),
                It.Is<ReplaceOptions>(o => o.IsUpsert), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task GetOidcUiTemplateAsync_ReturnsStoredTemplate()
        {
            var stored = new OidcUiTemplate
            {
                Branding = new OidcUiTemplateBranding { BrandName = "Acme" }
            };
            _keyValueStore
                .Setup(s => s.GetAsync<OidcUiTemplate>(AuthenticationRepository.OidcUiTemplateStoreKey))
                .ReturnsAsync(stored);

            var result = await Sut().GetOidcUiTemplateAsync();

            result.Should().BeSameAs(stored);
            _keyValueStore.Verify(
                s => s.GetAsync<OidcUiTemplate>("oidcUiTemplate"),
                Times.Once);
        }

        [Theory]
        [InlineData("https://assets.example.com/legacy.svg", null, null, "https://assets.example.com/legacy.svg", "https://assets.example.com/legacy.svg")]
        [InlineData(null, "https://assets.example.com/light.svg", null, "https://assets.example.com/light.svg", "https://assets.example.com/light.svg")]
        [InlineData(null, null, "https://assets.example.com/dark.svg", "https://assets.example.com/dark.svg", "https://assets.example.com/dark.svg")]
        [InlineData("https://assets.example.com/legacy.svg", "https://assets.example.com/light.svg", "https://assets.example.com/dark.svg", "https://assets.example.com/light.svg", "https://assets.example.com/dark.svg")]
        [InlineData(null, null, null, null, null)]
        public async Task GetOidcUiTemplateAsync_ResolvesLightAndDarkLogoFallbacks(
            string? legacy,
            string? light,
            string? dark,
            string? expectedLight,
            string? expectedDark)
        {
            var stored = new OidcUiTemplate
            {
                Branding = new OidcUiTemplateBranding
                {
                    LogoUrl = legacy,
                    LogoUrlLight = light,
                    LogoUrlDark = dark
                }
            };
            _keyValueStore
                .Setup(s => s.GetAsync<OidcUiTemplate>(AuthenticationRepository.OidcUiTemplateStoreKey))
                .ReturnsAsync(stored);

            var result = await Sut().GetOidcUiTemplateAsync();

            result.Should().BeSameAs(stored);
            result!.Branding!.LogoUrlLight.Should().Be(expectedLight);
            result.Branding.LogoUrlDark.Should().Be(expectedDark);
        }

        [Fact]
        public void OidcUiThemePalette_DeserializedFromLegacyDocument_DefaultsButtonTextToWhite()
        {
            var palette = BsonSerializer.Deserialize<OidcUiThemePalette>(new BsonDocument());

            palette.ButtonText.Should().Be("#ffffff");
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task GetOidcUiTemplateAsync_NormalizesLayoutWithoutWriting(bool? value, bool expected)
        {
            var stored = new OidcUiTemplate { Layout = new OidcUiTemplateLayout { ShowAnimationPanel = value } };
            _keyValueStore.Setup(s => s.GetAsync<OidcUiTemplate>(AuthenticationRepository.OidcUiTemplateStoreKey))
                .ReturnsAsync(stored);

            var result = await Sut().GetOidcUiTemplateAsync();

            result!.Layout!.ShowAnimationPanel.Should().Be(expected);
            _keyValueStore.Verify(s => s.GetAsync<OidcUiTemplate>(AuthenticationRepository.OidcUiTemplateStoreKey), Times.Once);
            _keyValueStore.Verify(s => s.SetAsync(It.IsAny<string>(), It.IsAny<OidcUiTemplate>()), Times.Never);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(4)]
        public async Task GetOidcUiTemplateAsync_LegacyBsonAddsVisibleLayoutAndPreservesExistingFields(int version)
        {
            var stored = BsonSerializer.Deserialize<OidcUiTemplate>(new BsonDocument
            {
                { "SchemaVersion", version },
                { "Branding", new BsonDocument("BrandName", "Legacy tenant") },
                { "Pages", new BsonDocument("Login", new BsonDocument("Heading", "Legacy heading")) }
            });
            stored.Layout.Should().BeNull();
            _keyValueStore.Setup(s => s.GetAsync<OidcUiTemplate>(AuthenticationRepository.OidcUiTemplateStoreKey))
                .ReturnsAsync(stored);

            var result = await Sut().GetOidcUiTemplateAsync();

            result!.Layout!.ShowAnimationPanel.Should().BeTrue();
            result.SchemaVersion.Should().Be(version);
            result.Branding!.BrandName.Should().Be("Legacy tenant");
            result.Pages!.Login!.Heading.Should().Be("Legacy heading");
        }

        [Fact]
        public async Task GetOidcUiTemplateAsync_ReturnsNull_WhenStoreHasNoEntry()
        {
            _keyValueStore
                .Setup(s => s.GetAsync<OidcUiTemplate>(It.IsAny<string>()))
                .ReturnsAsync((OidcUiTemplate?)null);

            var result = await Sut().GetOidcUiTemplateAsync();

            result.Should().BeNull();
        }

        [Fact]
        public async Task GetOidcUiTemplateAsync_PropagatesStoreFailure()
        {
            _keyValueStore
                .Setup(s => s.GetAsync<OidcUiTemplate>(It.IsAny<string>()))
                .ThrowsAsync(new InvalidOperationException("store unavailable"));

            var action = () => Sut().GetOidcUiTemplateAsync();

            await action.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("store unavailable");
        }

        [Fact]
        public async Task SaveOidcUiTemplateAsync_UsesSingletonStoreKeyAndSetAsync()
        {
            var template = new OidcUiTemplate
            {
                Branding = new OidcUiTemplateBranding { BrandName = "Acme" }
            };

            await Sut().SaveOidcUiTemplateAsync(template);

            _keyValueStore.Verify(
                s => s.SetAsync("oidcUiTemplate", template),
                Times.Once);
        }

        [Fact]
        public async Task GetOIDCCredentialByIdAsync_ReturnsMatch()
        {
            Register(new[] { new OidcClientRegistration { ItemId = "oc1" } });
            (await Sut().GetOIDCCredentialByIdAsync("oc1")).ItemId.Should().Be("oc1");
        }

        [Fact]
        public async Task GetOIDCCredentialsByTenantAsync_ReturnsList()
        {
            Register(new[] { new OidcClientRegistration { ItemId = "oc1" } });
            (await Sut().GetOIDCCredentialsByTenantAsync()).Should().HaveCount(1);
        }

        [Fact]
        public async Task DeleteOidcClientAsync_DeletesOne()
        {
            var col = Register<OidcClientRegistration>();
            await Sut().DeleteOidcClientAsync(new DeleteOIDCClientRequest { ItemId = "oc1" });
            col.Verify(c => c.DeleteOneAsync(It.IsAny<FilterDefinition<OidcClientRegistration>>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task GetClientCredentialByIdAsync_ReturnsMatch()
        {
            Register(new[] { new ClientCredential { ItemId = "cc1" } });
            (await Sut().GetClientCredentialByIdAsync("cc1")).ItemId.Should().Be("cc1");
        }

        [Fact]
        public async Task AuthenticateBiometricCredentialAsync_ReturnsMatch()
        {
            Register(new[] { new BiometricCredential { ItemId = "b1", BiometricId = "bid", BiometricKey = "bkey" } });
            (await Sut().AuthenticateBiometricCredentialAsync("bid", "bkey")).ItemId.Should().Be("b1");
        }

        [Fact]
        public async Task GetBlocksClientAsync_ReturnsMatch()
        {
            Register(new[] { new BlocksClientConfig { ItemId = "bc1" } });
            (await Sut().GetBlocksClientAsync("bc1")).ItemId.Should().Be("bc1");
        }

        [Fact]
        public async Task SaveClientCredentialAsync_ReturnsSuccess()
        {
            Register<ClientCredential>();
            (await Sut().SaveClientCredentialAsync(new ClientCredential { ItemId = "cc1" })).IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task DeleteClientCredentialAsync_DeletesOne()
        {
            var col = Register<ClientCredential>();
            await Sut().DeleteClientCredentialAsync(new DeleteClientCredentialRequest { ItemId = "cc1" });
            col.Verify(c => c.DeleteOneAsync(It.IsAny<FilterDefinition<ClientCredential>>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task GetClientCredentialsAsync_ReturnsList()
        {
            Register(new[] { new ClientCredential { ItemId = "cc1" } });
            (await Sut().GetClientCredentialsAsync(null)).Should().HaveCount(1);
        }

        // The collection mock hands back its seeded items whatever the filter says, so a
        // seeded-document assertion would pass even with no organization clause at all. The
        // rendered filter is the only thing that actually proves the scoping reached the database.

        [Fact]
        public async Task GetClientCredentialsAsync_ScopedToOrganization_FiltersOnOrganizationId()
        {
            var col = Register(new[] { new ClientCredential { ItemId = "cc1", OrganizationId = "org-a" } });

            await Sut().GetClientCredentialsAsync("org-a");

            col.Verify(c => c.FindAsync(
                It.Is<FilterDefinition<ClientCredential>>(f => FiltersOnOrganization(f, "org-a")),
                It.IsAny<FindOptions<ClientCredential, ClientCredential>>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task GetClientCredentialsAsync_TenantWide_DoesNotFilterOnOrganization()
        {
            var col = Register(new[] { new ClientCredential { ItemId = "cc1", OrganizationId = "org-a" } });

            await Sut().GetClientCredentialsAsync(null);

            col.Verify(c => c.FindAsync(
                It.Is<FilterDefinition<ClientCredential>>(f => !RenderFilter(f).Contains("OrganizationId")),
                It.IsAny<FindOptions<ClientCredential, ClientCredential>>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        private static BsonDocument RenderFilter<T>(FilterDefinition<T> filter)
        {
            var registry = MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry;
            return filter.Render(new RenderArgs<T>(registry.GetSerializer<T>(), registry));
        }

        private static bool FiltersOnOrganization<T>(FilterDefinition<T> filter, string organizationId) =>
            RenderFilter(filter).TryGetValue("OrganizationId", out var value)
            && value.IsString
            && value.AsString == organizationId;

        [Fact]
        public async Task InsertImpersonationSessionAsync_ReturnsTrue()
        {
            var col = Register<ImpersonationSession>();
            (await Sut().InsertImpersonationSessionAsync(new ImpersonationSession { UserId = "u1" })).Should().BeTrue();
            col.Verify(c => c.InsertOneAsync(It.IsAny<ImpersonationSession>(), It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task InsertImpersonationSessionAsync_ReturnsFalse_OnError()
        {
            _db.Setup(d => d.GetCollection<ImpersonationSession>(It.IsAny<string>())).Throws(new InvalidOperationException("boom"));
            (await Sut().InsertImpersonationSessionAsync(new ImpersonationSession { UserId = "u1" })).Should().BeFalse();
        }

        [Fact]
        public async Task GetImpersonationSessionByIdAsync_ReturnsMatch()
        {
            Register(new[] { new ImpersonationSession { Id = "s1", UserId = "u1" } });
            (await Sut().GetImpersonationSessionByIdAsync("s1"))!.Id.Should().Be("s1");
        }

        [Fact]
        public async Task GetActiveImpersonationSessionsByUserIdAsync_ReturnsList()
        {
            Register(new[] { new ImpersonationSession { Id = "s1", UserId = "u1", Status = "active" } });
            (await Sut().GetActiveImpersonationSessionsByUserIdAsync("u1")).Should().HaveCount(1);
        }

        [Fact]
        public async Task UpdateImpersonationSessionAsync_ReturnsTrue_WhenModified()
        {
            Register<ImpersonationSession>();
            var result = await Sut().UpdateImpersonationSessionAsync("s1", new Dictionary<string, object> { { "Status", "ended_by_admin_stop" } });
            result.Should().BeTrue();
        }

        [Fact]
        public async Task UpdateImpersonationSessionAsync_ReturnsFalse_OnError()
        {
            _db.Setup(d => d.GetCollection<ImpersonationSession>(It.IsAny<string>())).Throws(new InvalidOperationException("boom"));
            (await Sut().UpdateImpersonationSessionAsync("s1", new Dictionary<string, object>())).Should().BeFalse();
        }

        // ---------- blocks-iam#753: IdentityProviderDomains and the EmailFirstSignIn switch (spec §6.1, §6.2, §6.7) ----------

        private AuthenticationRepository Sut(Iam.DomainService.Services.IIamDataAccess dataAccess) =>
            new(_db.Object, new OidcDiscoveryClient(_httpFactory.Object), _keyValueStore.Object, dataAccess);

        private static BsonDocument RenderDomains(FilterDefinition<IdentityProviderDomains> filter)
        {
            var registry = BsonSerializer.SerializerRegistry;
            return filter.Render(new RenderArgs<IdentityProviderDomains>(registry.GetSerializer<IdentityProviderDomains>(), registry));
        }

        private Mock<IMongoCollection<IdentityProviderDomains>> RegisterDomains(params IdentityProviderDomains[] records)
        {
            var col = MongoMock.Collection(records);
            _db.Setup(d => d.GetCollection<IdentityProviderDomains>("IdentityProviderDomains")).Returns(col.Object);
            return col;
        }

        private static IdentityProviderDomains DomainsRecord(string id, params string[] domains) => new() { ItemId = id, Domains = domains.ToList() };

        [Fact]
        public async Task IdentityProviderDomains_H1_Save_IsOneUpsertUpdateOne_OnTheCollection_WithTheNoSchemaSchema()
        {
            var access = new RecordingIamDataAccess();
            var col = RegisterDomains();
            FilterDefinition<IdentityProviderDomains>? filter = null;
            UpdateDefinition<IdentityProviderDomains>? update = null;
            UpdateOptions? options = null;
            col.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<UpdateDefinition<IdentityProviderDomains>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                .Callback<FilterDefinition<IdentityProviderDomains>, UpdateDefinition<IdentityProviderDomains>, UpdateOptions, CancellationToken>((f, u, o, _) => { filter = f; update = u; options = o; })
                .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

            await Sut(access).SaveIdentityProviderDomainsAsync("idp-1", new[] { "selisegroup.com", "example.com" });

            _db.Verify(d => d.GetCollection<IdentityProviderDomains>("IdentityProviderDomains"), Times.AtLeastOnce);
            col.Verify(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<UpdateDefinition<IdentityProviderDomains>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()), Times.Once);
            col.Verify(c => c.ReplaceOneAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<IdentityProviderDomains>(), It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()), Times.Never);
            col.Verify(c => c.InsertOneAsync(It.IsAny<IdentityProviderDomains>(), It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Never);
            options!.IsUpsert.Should().BeTrue();
            RenderDomains(filter!).Should().BeEquivalentTo(new BsonDocument("_id", "idp-1"));

            var registry = BsonSerializer.SerializerRegistry;
            var rendered = update!.Render(new RenderArgs<IdentityProviderDomains>(registry.GetSerializer<IdentityProviderDomains>(), registry)).AsBsonDocument;
            var set = rendered["$set"].AsBsonDocument;
            set["Domains"].AsBsonArray.Select(v => v.AsString).Should().Equal("selisegroup.com", "example.com");
            set["LastUpdatedBy"].AsString.Should().Be("actor-1");
            set.Contains("LastUpdatedDate").Should().BeTrue();
            set.Contains("_id").Should().BeFalse();
            var setOnInsert = rendered["$setOnInsert"].AsBsonDocument;
            setOnInsert["CreatedBy"].AsString.Should().Be("actor-1");
            setOnInsert.Contains("CreatedDate").Should().BeTrue();

            access.Calls.Should().NotBeEmpty().And.OnlyContain(c => c.Schema == Iam.DomainService.Services.IamSchemas.IdentityProviderDomains);
        }

        [Fact]
        public async Task IdentityProviderDomains_H3_H4_Delete_DeletesOneById_WithTheNoSchemaSchema()
        {
            var access = new RecordingIamDataAccess();
            var col = RegisterDomains();
            FilterDefinition<IdentityProviderDomains>? filter = null;
            col.Setup(c => c.DeleteOneAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<CancellationToken>()))
                .Callback<FilterDefinition<IdentityProviderDomains>, CancellationToken>((f, _) => filter = f)
                .ReturnsAsync(new DeleteResult.Acknowledged(1));

            await Sut(access).DeleteIdentityProviderDomainsAsync("idp-1");

            col.Verify(c => c.DeleteOneAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<CancellationToken>()), Times.Once);
            col.Verify(c => c.DeleteManyAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<CancellationToken>()), Times.Never);
            RenderDomains(filter!).Should().BeEquivalentTo(new BsonDocument("_id", "idp-1"));
            access.Calls.Should().ContainSingle().Which.Should().Be(("Delete", Iam.DomainService.Services.IamSchemas.IdentityProviderDomains));
        }

        [Fact]
        public async Task IdentityProviderDomains_H2_GetById_ReturnsStoredList_OrEmptyWithoutRecord()
        {
            var access = new RecordingIamDataAccess();
            var col = RegisterDomains(DomainsRecord("idp-1", "selisegroup.com", "example.com"));

            (await Sut(access).GetIdentityProviderDomainsAsync("idp-1")).Should().Equal("selisegroup.com", "example.com");
            col.Verify(c => c.FindAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<FindOptions<IdentityProviderDomains, IdentityProviderDomains>>(), It.IsAny<CancellationToken>()), Times.Once);
            access.Calls.Should().ContainSingle().Which.Should().Be(("Read", Iam.DomainService.Services.IamSchemas.IdentityProviderDomains));
            access.ReadFilters.Should().ContainSingle().Which.Should().BeEquivalentTo(new BsonDocument("_id", "idp-1"));

            RegisterDomains();
            (await Sut(access).GetIdentityProviderDomainsAsync("idp-2")).Should().NotBeNull().And.BeEmpty();
        }

        [Fact]
        public async Task IdentityProviderDomains_H2_P3_GetForSetOfIds_IsOneQuery_ById()
        {
            var access = new RecordingIamDataAccess();
            var col = RegisterDomains(DomainsRecord("idp-1", "selisegroup.com"), DomainsRecord("idp-3", "example.com", "a.com"));

            var result = await Sut(access).GetDomainsOfIdentityProvidersAsync(new[] { "idp-1", "idp-2", "idp-3" });

            col.Verify(c => c.FindAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<FindOptions<IdentityProviderDomains, IdentityProviderDomains>>(), It.IsAny<CancellationToken>()), Times.Once);
            result.Keys.Should().BeEquivalentTo("idp-1", "idp-3");
            result["idp-1"].Should().Equal("selisegroup.com");
            result["idp-3"].Should().Equal("example.com", "a.com");
            access.Calls.Should().ContainSingle().Which.Should().Be(("Read", Iam.DomainService.Services.IamSchemas.IdentityProviderDomains));
            access.ReadFilters.Single()["_id"]["$in"].AsBsonArray.Select(v => v.AsString).Should().Equal("idp-1", "idp-2", "idp-3");
        }

        [Fact]
        public async Task IdentityProviderDomains_P3_GetForEmptySetOfIds_MakesNoQuery()
        {
            var access = new RecordingIamDataAccess();
            var col = RegisterDomains(DomainsRecord("idp-1", "selisegroup.com"));

            (await Sut(access).GetDomainsOfIdentityProvidersAsync(Array.Empty<string>())).Should().BeEmpty();

            col.Invocations.Should().BeEmpty();
            access.Calls.Should().BeEmpty();
        }

        [Fact]
        public async Task IdentityProviderDomains_P1_IdsWithDomain_IsOneQuery_OnIdsAndDomain()
        {
            var access = new RecordingIamDataAccess();
            var col = RegisterDomains();
            MongoMock.SetupProjectedFind<IdentityProviderDomains, string>(col, new[] { "idp-1", "idp-3" });

            var result = await Sut(access).GetIdentityProviderIdsWithDomainAsync(new[] { "idp-1", "idp-2", "idp-3" }, "selisegroup.com");

            result.Should().BeEquivalentTo("idp-1", "idp-3");
            col.Verify(c => c.FindAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<FindOptions<IdentityProviderDomains, string>>(), It.IsAny<CancellationToken>()), Times.Once);
            access.Calls.Should().ContainSingle().Which.Should().Be(("Read", Iam.DomainService.Services.IamSchemas.IdentityProviderDomains));
            var rendered = access.ReadFilters.Single().ToString();
            rendered.Should().Contain("\"$in\"").And.Contain("idp-2").And.Contain("\"Domains\"").And.Contain("selisegroup.com");
        }

        [Fact]
        public async Task IdentityProviderDomains_P1_IdsWithDomain_EmptyIds_MakesNoQuery()
        {
            var access = new RecordingIamDataAccess();
            var col = RegisterDomains();

            (await Sut(access).GetIdentityProviderIdsWithDomainAsync(Array.Empty<string>(), "selisegroup.com")).Should().BeEmpty();

            col.Invocations.Should().BeEmpty();
            access.Calls.Should().BeEmpty();
        }

        [Fact]
        public async Task IdentityProviderDomains_P2_AnyHasDomains_IsOneQuery_AndEmptyIdsMakeNone()
        {
            var access = new RecordingIamDataAccess();
            var col = RegisterDomains(DomainsRecord("idp-1", "selisegroup.com"));

            (await Sut(access).AnyIdentityProviderHasDomainsAsync(new[] { "idp-1", "idp-2" })).Should().BeTrue();
            col.Verify(c => c.FindAsync(It.IsAny<FilterDefinition<IdentityProviderDomains>>(), It.IsAny<FindOptions<IdentityProviderDomains, IdentityProviderDomains>>(), It.IsAny<CancellationToken>()), Times.Once);
            access.Calls.Should().ContainSingle().Which.Should().Be(("Read", Iam.DomainService.Services.IamSchemas.IdentityProviderDomains));
            // SizeGt(Domains, 0) renders as "Domains.0" $exists: only a non-empty record counts.
            access.ReadFilters.Single().ToString().Should().Contain("\"Domains.0\"").And.Contain("$exists");

            var emptyAccess = new RecordingIamDataAccess();
            var emptyCol = RegisterDomains(DomainsRecord("idp-1", "selisegroup.com"));
            (await Sut(emptyAccess).AnyIdentityProviderHasDomainsAsync(Array.Empty<string>())).Should().BeFalse();
            emptyCol.Invocations.Should().BeEmpty();
            emptyAccess.Calls.Should().BeEmpty();
        }

        [Fact]
        public async Task IdentityProviderDomains_P2_AnyHasDomains_NoRecord_IsFalse()
        {
            RegisterDomains();

            (await Sut(new RecordingIamDataAccess()).AnyIdentityProviderHasDomainsAsync(new[] { "idp-1" })).Should().BeFalse();
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public async Task IdentityProviderDomains_C6_CanEdit_FollowsTheProviderEditFilter(bool denied, bool expected)
        {
            var access = new RecordingIamDataAccess { DenyEdit = denied };
            var col = RegisterDomains();

            (await Sut(access).CanEditIdentityProviderAsync("idp-1")).Should().Be(expected);

            access.Calls.Should().ContainSingle().Which.Should().Be(("Edit", Iam.DomainService.Services.IamSchemas.IdentityProvider));
            col.Invocations.Should().BeEmpty();
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task EmailFirstSignIn_H13_GetEmailFirstSignInAsync_NeverSavedReadsFalse(bool? stored, bool expected)
        {
            var access = new RecordingIamDataAccess();
            Register(new[] { new Iam.DomainService.Dtos.IamConfiguration { EmailFirstSignIn = stored, IsOidcEnabled = true } });

            (await Sut(access).GetEmailFirstSignInAsync()).Should().Be(expected);
            access.Calls.Should().ContainSingle().Which.Should().Be(("Read", Iam.DomainService.Services.IamSchemas.IdentityConfiguration));
        }

        [Fact]
        public async Task EmailFirstSignIn_H13_NoConfigurationDocument_ReadsFalse()
        {
            Register(Array.Empty<Iam.DomainService.Dtos.IamConfiguration>());

            (await Sut(new RecordingIamDataAccess()).GetEmailFirstSignInAsync()).Should().BeFalse();
            (await Sut(new RecordingIamDataAccess()).GetEmailFirstSignInStateAsync()).Should().Be(new EmailFirstSignInState(false, false));
        }

        [Theory]
        [InlineData(null, false, false, false)]
        [InlineData(true, false, true, false)]
        [InlineData(true, true, true, true)]
        [InlineData(false, true, false, true)]
        public async Task EmailFirstSignIn_P2_State_ReadsBothSwitchesInOneRead(bool? stored, bool oidc, bool expectedSwitch, bool expectedOidc)
        {
            var access = new RecordingIamDataAccess();
            var col = Register(new[] { new Iam.DomainService.Dtos.IamConfiguration { EmailFirstSignIn = stored, IsOidcEnabled = oidc } });

            (await Sut(access).GetEmailFirstSignInStateAsync()).Should().Be(new EmailFirstSignInState(expectedSwitch, expectedOidc));

            access.Calls.Should().ContainSingle().Which.Should().Be(("Read", Iam.DomainService.Services.IamSchemas.IdentityConfiguration));
            col.Verify(c => c.FindAsync(It.IsAny<FilterDefinition<Iam.DomainService.Dtos.IamConfiguration>>(), It.IsAny<FindOptions<Iam.DomainService.Dtos.IamConfiguration, Iam.DomainService.Dtos.IamConfiguration>>(), It.IsAny<CancellationToken>()), Times.Once);
            _db.Verify(d => d.GetCollection<Iam.DomainService.Dtos.IamConfiguration>("IdentityConfigurations"), Times.Once);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task EmailFirstSignIn_H13_Update_IsASingleFieldSet_NeverAReplace(bool value)
        {
            var access = new RecordingIamDataAccess();
            var col = Register<Iam.DomainService.Dtos.IamConfiguration>();
            UpdateDefinition<Iam.DomainService.Dtos.IamConfiguration>? captured = null;
            FilterDefinition<Iam.DomainService.Dtos.IamConfiguration>? filter = null;
            col.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Iam.DomainService.Dtos.IamConfiguration>>(), It.IsAny<UpdateDefinition<Iam.DomainService.Dtos.IamConfiguration>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                .Callback<FilterDefinition<Iam.DomainService.Dtos.IamConfiguration>, UpdateDefinition<Iam.DomainService.Dtos.IamConfiguration>, UpdateOptions, CancellationToken>((f, u, _, _) => { filter = f; captured = u; })
                .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
            var id = ObjectId.GenerateNewId();

            await Sut(access).UpdateEmailFirstSignInAsync(id, value);

            col.Verify(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Iam.DomainService.Dtos.IamConfiguration>>(), It.IsAny<UpdateDefinition<Iam.DomainService.Dtos.IamConfiguration>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()), Times.Once);
            col.Verify(c => c.ReplaceOneAsync(It.IsAny<FilterDefinition<Iam.DomainService.Dtos.IamConfiguration>>(), It.IsAny<Iam.DomainService.Dtos.IamConfiguration>(), It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()), Times.Never);
            var registry = BsonSerializer.SerializerRegistry;
            var serializer = registry.GetSerializer<Iam.DomainService.Dtos.IamConfiguration>();
            var rendered = captured!.Render(new RenderArgs<Iam.DomainService.Dtos.IamConfiguration>(serializer, registry)).AsBsonDocument;
            rendered.Should().BeEquivalentTo(new BsonDocument("$set", new BsonDocument("EmailFirstSignIn", value)));
            filter!.Render(new RenderArgs<Iam.DomainService.Dtos.IamConfiguration>(serializer, registry)).Should().BeEquivalentTo(new BsonDocument("_id", id));
            access.Calls.Should().OnlyContain(c => c.Schema == Iam.DomainService.Services.IamSchemas.IdentityConfiguration);
        }

        /// <summary>Records the schema of every data access call; allows everything unless told to deny.</summary>
        private sealed class RecordingIamDataAccess : Iam.DomainService.Services.IIamDataAccess
        {
            public List<(string Op, string Schema)> Calls { get; } = new();
            public List<BsonDocument> ReadFilters { get; } = new();
            public bool DenyRead { get; init; }
            public bool DenyEdit { get; init; }

            private static BsonDocument Render<T>(FilterDefinition<T> filter) =>
                filter.Render(new RenderArgs<T>(BsonSerializer.SerializerRegistry.GetSerializer<T>(), BsonSerializer.SerializerRegistry));

            public Task<Iam.DomainService.Services.ReadScope<T>> ReadAsync<T>(string schema, FilterDefinition<T> filter, string callSite, string? tenantId = null, bool useProjection = true)
            {
                Calls.Add(("Read", schema));
                ReadFilters.Add(Render(filter));
                return Task.FromResult(new Iam.DomainService.Services.ReadScope<T>(!DenyRead, filter, null));
            }

            public Task<FilterDefinition<T>?> EditFilterAsync<T>(string schema, FilterDefinition<T> filter, string callSite, string? tenantId = null)
            {
                Calls.Add(("Edit", schema));
                return Task.FromResult(DenyEdit ? null : filter);
            }

            public Task<FilterDefinition<T>?> DeleteFilterAsync<T>(string schema, FilterDefinition<T> filter, string callSite, string? tenantId = null)
            {
                Calls.Add(("Delete", schema));
                return Task.FromResult<FilterDefinition<T>?>(filter);
            }

            public Task<bool> InsertAllowedAsync(string schema, string callSite, string? tenantId = null)
            {
                Calls.Add(("Insert", schema));
                return Task.FromResult(true);
            }

            public Task<T> PrepareWriteAsync<T>(string schema, T entity, bool isInsert, string callSite, string? tenantId = null)
            {
                Calls.Add(("PrepareWrite", schema));
                return Task.FromResult(entity);
            }

            public Task<T> PrepareUpsertAsync<T>(string schema, T entity, IMongoCollection<T> collection, FilterDefinition<T> filter, string callSite, string? tenantId = null)
            {
                Calls.Add(("PrepareUpsert", schema));
                return Task.FromResult(entity);
            }

            public Task<T> PrepareReplaceAsync<T>(string schema, T entity, IMongoCollection<T> collection, FilterDefinition<T> filter, string callSite, string? tenantId = null)
            {
                Calls.Add(("PrepareReplace", schema));
                return Task.FromResult(entity);
            }

            public Task CheckUpdateAsync<T>(string schema, UpdateDefinition<T> update, string callSite, string? tenantId = null)
            {
                Calls.Add(("CheckUpdate", schema));
                return Task.CompletedTask;
            }
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            private readonly string _json;
            public StubHandler(string json) => _json = json;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(_json)
                });
        }
    }
}
