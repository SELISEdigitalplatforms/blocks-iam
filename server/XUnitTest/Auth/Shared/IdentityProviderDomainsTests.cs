using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.RequestModel;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.ResponseModel;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Blocks.Secrets;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.Extensions.Logging;
using Moq;
using System.Net.Http;
using XUnitTest.TestDoubles;

namespace XUnitTest.Auth.Shared
{
    /// <summary>
    /// blocks-iam#753 spec §6.2: identity-provider domains through <see cref="AuthenticationDomainService"/>
    /// (H1-H4, C1, C4-C6, P3, P4). Validators are mocked (their rules are in IdentityProviderDomainsValidatorTests).
    /// </summary>
    public sealed class IdentityProviderDomainsTests : IDisposable
    {
        private const string NotSocial = "Only social identity providers can have domains.";

        private readonly Mock<IMessageClient> _message = new();
        private readonly Mock<IAuthenticationRepository> _repo = new();
        private readonly Mock<IValidator<SaveOIDCClientRequest>> _oidcValidator = new();
        private readonly Mock<IValidator<SaveOidcUiTemplateRequest>> _oidcUiTemplateValidator = new();
        private readonly Mock<IValidator<SaveIdentityProviderRequest>> _saveIdpValidator = new();
        private readonly Mock<IValidator<UpdateIdentityProviderRequest>> _updateIdpValidator = new();
        private readonly Mock<IHttpClientFactory> _httpFactory = new();
        private readonly Mock<ISecretService> _secrets = new(MockBehavior.Strict);
        private readonly CapturingLogger<AuthenticationDomainService> _logger = new();
        private readonly List<string> _calls = new();

        public IdentityProviderDomainsTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: "actor-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "admin@example.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
            _saveIdpValidator.Setup(v => v.ValidateAsync(It.IsAny<SaveIdentityProviderRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
            _updateIdpValidator.Setup(v => v.ValidateAsync(It.IsAny<UpdateIdentityProviderRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
            _repo.Setup(r => r.GetIdentityProvidersAsync()).ReturnsAsync(new List<IdentityProvider>());

            // Every write the domains flow cares about is recorded in call order.
            _repo.Setup(r => r.CreateIdentityProviderAsync(It.IsAny<IdentityProvider>()))
                .Callback<IdentityProvider>(_ => _calls.Add("create-provider"))
                .ReturnsAsync((IdentityProvider p) => p);
            _repo.Setup(r => r.UpdateIdentityProviderAsync(It.IsAny<IdentityProvider>()))
                .Callback<IdentityProvider>(_ => _calls.Add("replace-provider"))
                .ReturnsAsync((IdentityProvider p) => p);
            _repo.Setup(r => r.DeleteIdentityProviderAsync(It.IsAny<string>()))
                .Callback<string>(_ => _calls.Add("delete-provider"))
                .Returns(Task.CompletedTask);
            _repo.Setup(r => r.CanEditIdentityProviderAsync(It.IsAny<string>()))
                .Callback<string>(_ => _calls.Add("can-edit"))
                .ReturnsAsync(true);
            _repo.Setup(r => r.SaveIdentityProviderDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .Callback<string, IReadOnlyList<string>>((_, _) => _calls.Add("save-domains"))
                .Returns(Task.CompletedTask);
            _repo.Setup(r => r.DeleteIdentityProviderDomainsAsync(It.IsAny<string>()))
                .Callback<string>(_ => _calls.Add("delete-domains"))
                .Returns(Task.CompletedTask);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private AuthenticationDomainService Create() =>
            new(_message.Object, _repo.Object,
                new AuthenticationRequestValidators(_oidcValidator.Object, _oidcUiTemplateValidator.Object, _saveIdpValidator.Object,
                    _updateIdpValidator.Object), _httpFactory.Object, IdentityProviderSecretTestDoubles.Resolver(_secrets),
                ClientCredentialSecretTestDoubles.Resolver(_secrets), OidcClientSecretTestDoubles.Resolver(_secrets), _logger);

        private static IdentityProvider Idp(string id = "idp-1", string providerType = "social", string provider = "microsoft", string clientId = "cid") => new()
        {
            ItemId = id, Provider = provider, ProviderType = providerType, ClientId = clientId,
            ClientSecret = "secret", TokenEndpointAuthMethod = "client_secret_post", Protocol = "oidc", DisplayName = "Selise HQ"
        };

        private static SaveIdentityProviderRequest SaveReq(List<string>? domains) => new()
        {
            Provider = "microsoft", ProviderType = "social", Protocol = "oidc", ClientId = "cid", DisplayName = "Selise HQ", Domains = domains
        };

        private IdentityProvider Stored(string providerType = "social")
        {
            var existing = Idp(providerType: providerType);
            _repo.Setup(r => r.GetIdentityProviderByIdAsync("idp-1")).ReturnsAsync(existing);
            return existing;
        }

        private void VerifyNoDomainsWrite()
        {
            _repo.Verify(r => r.SaveIdentityProviderDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);
            _repo.Verify(r => r.DeleteIdentityProviderDomainsAsync(It.IsAny<string>()), Times.Never);
        }

        private void VerifyNoDomainsCall()
        {
            VerifyNoDomainsWrite();
            _repo.Verify(r => r.CanEditIdentityProviderAsync(It.IsAny<string>()), Times.Never);
            _repo.Verify(r => r.GetIdentityProviderDomainsAsync(It.IsAny<string>()), Times.Never);
            _repo.Verify(r => r.GetDomainsOfIdentityProvidersAsync(It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
        }

        // ---------- H1: create ----------

        [Fact]
        public async Task H1_Create_WritesNormalisedDomains_UnderTheNewProviderId_AfterTheInsert()
        {
            string? insertedId = null;
            _repo.Setup(r => r.CreateIdentityProviderAsync(It.IsAny<IdentityProvider>()))
                .Callback<IdentityProvider>(p => { insertedId = p.ItemId; _calls.Add("create-provider"); })
                .ReturnsAsync((IdentityProvider p) => p);
            IReadOnlyList<string>? written = null;
            string? writtenId = null;
            _repo.Setup(r => r.SaveIdentityProviderDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .Callback<string, IReadOnlyList<string>>((id, d) => { writtenId = id; written = d; _calls.Add("save-domains"); })
                .Returns(Task.CompletedTask);

            var result = await Create().CreateIdentityProviderAsync(
                SaveReq(["  SeliseGroup.COM ", "müller.de", "example.com.", "A.com", "a.com"]));

            result.IsSuccess.Should().BeTrue();
            _calls.Should().Equal("create-provider", "save-domains");
            writtenId.Should().NotBeNullOrEmpty().And.Be(insertedId);
            written.Should().Equal("selisegroup.com", "xn--mller-kva.de", "example.com", "a.com");
            _repo.Verify(r => r.SaveIdentityProviderDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Once);
            _repo.Verify(r => r.DeleteIdentityProviderDomainsAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task H1_P4_Create_NeedsNoDataAccessCheck_TheInsertIsTheGate()
        {
            await Create().CreateIdentityProviderAsync(SaveReq(["example.com"]));

            _repo.Verify(r => r.CanEditIdentityProviderAsync(It.IsAny<string>()), Times.Never);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task H1_Create_WithoutDomains_WritesNothing(bool emptyList)
        {
            var result = await Create().CreateIdentityProviderAsync(SaveReq(emptyList ? [] : null));

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.CreateIdentityProviderAsync(It.IsAny<IdentityProvider>()), Times.Once);
            VerifyNoDomainsCall();
        }

        [Fact]
        public async Task C1_C2_Create_ValidatorRefusal_WritesNeitherProviderNorDomains()
        {
            _saveIdpValidator.Setup(v => v.ValidateAsync(It.IsAny<SaveIdentityProviderRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult(new[] { new ValidationFailure("Domains", NotSocial) }));

            var result = await Create().CreateIdentityProviderAsync(SaveReq(["example.com"]));

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().Equal(new Dictionary<string, string> { ["Domains"] = NotSocial });
            _repo.Verify(r => r.CreateIdentityProviderAsync(It.IsAny<IdentityProvider>()), Times.Never);
            VerifyNoDomainsCall();
        }

        [Fact]
        public async Task C5_Create_DomainsWriteThrows_Propagates_AfterTheProviderWasInsertedOnce()
        {
            _repo.Setup(r => r.SaveIdentityProviderDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .ThrowsAsync(new TimeoutException("store down"));

            var act = () => Create().CreateIdentityProviderAsync(SaveReq(["example.com"]));

            await act.Should().ThrowAsync<TimeoutException>();
            _repo.Verify(r => r.CreateIdentityProviderAsync(It.IsAny<IdentityProvider>()), Times.Once);
            _repo.Verify(r => r.DeleteIdentityProviderAsync(It.IsAny<string>()), Times.Never);
        }

        // ---------- H3: update ----------

        [Fact]
        public async Task H3_Update_DomainsOmitted_MakesNoDomainsCallAtAll()
        {
            Stored();

            var result = await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { DisplayName = "New" });

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.UpdateIdentityProviderAsync(It.IsAny<IdentityProvider>()), Times.Once);
            VerifyNoDomainsCall();
        }

        [Fact]
        public async Task H3_Update_DomainsNull_MakesNoDomainsCallAtAll()
        {
            Stored();

            var result = await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { Domains = null });

            result.IsSuccess.Should().BeTrue();
            VerifyNoDomainsCall();
        }

        [Fact]
        public async Task H3_Update_EmptyList_DeletesTheRecord_AfterTheReplace()
        {
            Stored();

            var result = await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { Domains = [] });

            result.IsSuccess.Should().BeTrue();
            _calls.Should().Equal("replace-provider", "can-edit", "delete-domains");
            _repo.Verify(r => r.DeleteIdentityProviderDomainsAsync("idp-1"), Times.Once);
            _repo.Verify(r => r.SaveIdentityProviderDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);
        }

        [Fact]
        public async Task H3_Update_List_ReplacesTheRecordNormalised_AfterTheReplace()
        {
            Stored();
            IReadOnlyList<string>? written = null;
            _repo.Setup(r => r.SaveIdentityProviderDomainsAsync("idp-1", It.IsAny<IReadOnlyList<string>>()))
                .Callback<string, IReadOnlyList<string>>((_, d) => { written = d; _calls.Add("save-domains"); })
                .Returns(Task.CompletedTask);

            var result = await Create().UpdateIdentityProviderAsync("idp-1",
                new UpdateIdentityProviderRequest { Domains = [" B.com ", "a.com.", "b.com", "MÜLLER.de"] });

            result.IsSuccess.Should().BeTrue();
            _calls.Should().Equal("replace-provider", "can-edit", "save-domains");
            written.Should().Equal("b.com", "a.com", "xn--mller-kva.de");
            _repo.Verify(r => r.CanEditIdentityProviderAsync("idp-1"), Times.Once);
            _repo.Verify(r => r.DeleteIdentityProviderDomainsAsync(It.IsAny<string>()), Times.Never);
        }

        [Theory]
        [InlineData("byos")]
        [InlineData("blocks-oidc")]
        public async Task C1_Update_EmptyListOnNonSocial_IsAccepted(string providerType)
        {
            Stored(providerType);

            var result = await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { Domains = [] });

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.UpdateIdentityProviderAsync(It.IsAny<IdentityProvider>()), Times.Once);
            _repo.Verify(r => r.SaveIdentityProviderDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);
        }

        // ---------- C1: update on a stored non-social provider ----------

        [Theory]
        [InlineData("byos")]
        [InlineData("blocks-oidc")]
        public async Task C1_Update_DomainsOnStoredNonSocial_IsRefused_AndNothingIsWritten(string providerType)
        {
            Stored(providerType);

            // A secret in the same request must not be written either (the strict secret mock would also throw).
            var result = await Create().UpdateIdentityProviderAsync("idp-1",
                new UpdateIdentityProviderRequest { Domains = ["example.com"], ClientSecret = "new-s", DisplayName = "New" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().Equal(new Dictionary<string, string> { ["Domains"] = NotSocial });
            _repo.Verify(r => r.UpdateIdentityProviderAsync(It.IsAny<IdentityProvider>()), Times.Never);
            VerifyNoDomainsCall();
            _secrets.VerifyNoOtherCalls();
            _calls.Should().BeEmpty();
        }

        [Fact]
        public async Task C1_Update_StoredSocialTypeInOtherCase_AcceptsDomains()
        {
            Stored("Social");

            var result = await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { Domains = ["example.com"] });

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.SaveIdentityProviderDomainsAsync("idp-1", It.IsAny<IReadOnlyList<string>>()), Times.Once);
        }

        [Fact]
        public async Task C1_Update_NotFound_IsReportedBeforeTheDomainsCheck()
        {
            _repo.Setup(r => r.GetIdentityProviderByIdAsync("idp-1")).ReturnsAsync((IdentityProvider)null!);

            var result = await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { Domains = ["example.com"] });

            result.Errors.Should().ContainKey("not_found").And.NotContainKey("Domains");
            VerifyNoDomainsCall();
        }

        [Fact]
        public async Task C1_Update_ImmutabilityCheck_RunsBeforeTheDomainsCheck()
        {
            Stored("byos");

            var result = await Create().UpdateIdentityProviderAsync("idp-1",
                new UpdateIdentityProviderRequest { Provider = "other", Domains = ["example.com"] });

            result.Errors.Should().ContainKey("immutable_field").And.NotContainKey("Domains");
            _repo.Verify(r => r.UpdateIdentityProviderAsync(It.IsAny<IdentityProvider>()), Times.Never);
            VerifyNoDomainsCall();
        }

        // ---------- C4: ProviderType change ----------

        [Theory]
        [InlineData("social", "byos")]
        [InlineData("byos", "social")]
        public async Task C4_Update_ProviderTypeChange_IsImmutableField_WhateverDomainsHolds_NothingWritten(string stored, string requested)
        {
            Stored(stored);

            foreach (var domains in new List<string>?[] { null, [], ["example.com"] })
            {
                var result = await Create().UpdateIdentityProviderAsync("idp-1",
                    new UpdateIdentityProviderRequest { ProviderType = requested, Domains = domains });

                result.IsSuccess.Should().BeFalse();
                result.Errors.Should().ContainSingle().Which.Key.Should().Be("immutable_field");
            }

            _repo.Verify(r => r.UpdateIdentityProviderAsync(It.IsAny<IdentityProvider>()), Times.Never);
            VerifyNoDomainsCall();
            _calls.Should().BeEmpty();
        }

        // ---------- C5: domains write fails after the replace ----------

        [Fact]
        public async Task C5_Update_DomainsWriteThrows_Propagates_AfterOneProviderReplace()
        {
            Stored();
            _repo.Setup(r => r.SaveIdentityProviderDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .Callback<string, IReadOnlyList<string>>((_, _) => _calls.Add("save-domains"))
                .ThrowsAsync(new TimeoutException("store down"));

            var act = () => Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest { Domains = ["example.com"], DisplayName = "New" });

            await act.Should().ThrowAsync<TimeoutException>();
            _calls.Should().Equal("replace-provider", "can-edit", "save-domains");
            _repo.Verify(r => r.UpdateIdentityProviderAsync(It.Is<IdentityProvider>(p => p.DisplayName == "New")), Times.Once);
        }

        [Fact]
        public async Task C5_Update_RepeatedAfterAFailedDomainsWrite_StoresTheDomains()
        {
            Stored();
            _repo.SetupSequence(r => r.SaveIdentityProviderDomainsAsync("idp-1", It.IsAny<IReadOnlyList<string>>()))
                .ThrowsAsync(new TimeoutException("store down"))
                .Returns(Task.CompletedTask);
            var request = new UpdateIdentityProviderRequest { Domains = ["example.com"] };

            await Create().Invoking(s => s.UpdateIdentityProviderAsync("idp-1", request)).Should().ThrowAsync<TimeoutException>();
            var retry = await Create().UpdateIdentityProviderAsync("idp-1", request);

            retry.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.SaveIdentityProviderDomainsAsync("idp-1", It.Is<IReadOnlyList<string>>(d => d.SequenceEqual(new[] { "example.com" }))), Times.Exactly(2));
        }

        // ---------- C6: data access denial ----------

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task C6_Update_EditDenied_WritesNoDomains_AndStillSucceeds(bool emptyList)
        {
            Stored();
            _repo.Setup(r => r.CanEditIdentityProviderAsync("idp-1")).ReturnsAsync(false);

            var result = await Create().UpdateIdentityProviderAsync("idp-1",
                new UpdateIdentityProviderRequest { Domains = emptyList ? [] : ["example.com"] });

            result.IsSuccess.Should().BeTrue();
            result.Errors.Should().BeNullOrEmpty();
            _repo.Verify(r => r.CanEditIdentityProviderAsync("idp-1"), Times.Once);
            VerifyNoDomainsWrite();
        }

        // ---------- H2: reads ----------

        [Fact]
        public async Task H2_GetById_ReturnsDomains_AndHidesSecrets()
        {
            var provider = Idp();
            provider.ClientSecretReference = "cs-ref";
            provider.PrivateKey = "PEM";
            _repo.Setup(r => r.GetIdentityProviderByIdForViewAsync("idp-1")).ReturnsAsync(provider);
            _repo.Setup(r => r.GetIdentityProviderDomainsAsync("idp-1")).ReturnsAsync(new List<string> { "selisegroup.com", "example.com" });

            var result = await Create().GetIdentityProviderByIdAsync("idp-1");

            result.Should().NotBeNull().And.BeOfType<IdentityProviderResponse>();
            result!.Domains.Should().Equal("selisegroup.com", "example.com");
            result.ItemId.Should().Be("idp-1");
            result.Provider.Should().Be("microsoft");
            result.DisplayName.Should().Be("Selise HQ");
            result.ClientId.Should().Be("cid");
            result.ClientSecret.Should().BeEmpty();
            result.ClientSecretReference.Should().BeNull();
            result.PrivateKey.Should().BeNull();
            _repo.Verify(r => r.GetIdentityProviderDomainsAsync("idp-1"), Times.Once);
            _repo.Verify(r => r.GetDomainsOfIdentityProvidersAsync(It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
        }

        [Fact]
        public async Task H2_GetById_WithoutRecord_ReturnsEmptyDomains()
        {
            _repo.Setup(r => r.GetIdentityProviderByIdForViewAsync("idp-1")).ReturnsAsync(Idp());
            _repo.Setup(r => r.GetIdentityProviderDomainsAsync("idp-1")).ReturnsAsync(new List<string>());

            var result = await Create().GetIdentityProviderByIdAsync("idp-1");

            result!.Domains.Should().NotBeNull().And.BeEmpty();
        }

        [Fact]
        public async Task H2_GetById_Unknown_ReturnsNull_WithoutADomainsQuery()
        {
            _repo.Setup(r => r.GetIdentityProviderByIdForViewAsync("idp-x")).ReturnsAsync((IdentityProvider?)null);

            (await Create().GetIdentityProviderByIdAsync("idp-x")).Should().BeNull();
            VerifyNoDomainsCall();
        }

        [Fact]
        public async Task H2_P3_GetAll_MakesOneDomainsQueryWithEveryId_AndFillsEmptyListsForProvidersWithoutRecord()
        {
            var providers = new List<IdentityProvider> { Idp("idp-1"), Idp("idp-2", clientId: "c2"), Idp("idp-3", "byos", "okta", "c3") };
            providers[0].ClientSecretReference = "cs-ref";
            _repo.Setup(r => r.GetIdentityProvidersForViewAsync()).ReturnsAsync(providers);
            IReadOnlyCollection<string>? askedIds = null;
            _repo.Setup(r => r.GetDomainsOfIdentityProvidersAsync(It.IsAny<IReadOnlyCollection<string>>()))
                .Callback<IReadOnlyCollection<string>>(ids => askedIds = ids.ToList())
                .ReturnsAsync(new Dictionary<string, List<string>> { ["idp-1"] = ["selisegroup.com"], ["idp-2"] = ["example.com", "a.com"] });

            var result = await Create().GetAllIdentityProvidersAsync();

            _repo.Verify(r => r.GetDomainsOfIdentityProvidersAsync(It.IsAny<IReadOnlyCollection<string>>()), Times.Once);
            _repo.Verify(r => r.GetIdentityProviderDomainsAsync(It.IsAny<string>()), Times.Never);
            askedIds.Should().BeEquivalentTo("idp-1", "idp-2", "idp-3");
            result.Select(p => p.ItemId).Should().Equal("idp-1", "idp-2", "idp-3");
            result[0].Domains.Should().Equal("selisegroup.com");
            result[1].Domains.Should().Equal("example.com", "a.com");
            result[2].Domains.Should().NotBeNull().And.BeEmpty();
            result.Should().OnlyContain(p => p.ClientSecret == string.Empty && p.ClientSecretReference == null);
        }

        [Fact]
        public async Task H2_P3_GetAll_EmptyList_MakesNoDomainsQuery()
        {
            _repo.Setup(r => r.GetIdentityProvidersForViewAsync()).ReturnsAsync(new List<IdentityProvider>());

            (await Create().GetAllIdentityProvidersAsync()).Should().BeEmpty();
            VerifyNoDomainsCall();
        }

        // ---------- H4: delete and status toggle ----------

        [Fact]
        public async Task H4_Delete_ProviderGoneOnReRead_DeletesItsDomainsRecord()
        {
            _repo.SetupSequence(r => r.GetIdentityProviderByIdAsync("idp-1"))
                .ReturnsAsync(Idp())
                .ReturnsAsync((IdentityProvider)null!);

            var result = await Create().DeleteIdentityProviderAsync("idp-1");

            result.IsSuccess.Should().BeTrue();
            _calls.Should().Equal("delete-provider", "delete-domains");
            _repo.Verify(r => r.DeleteIdentityProviderDomainsAsync("idp-1"), Times.Once);
        }

        [Fact]
        public async Task C6_Delete_ProviderStillPresent_KeepsItsDomainsRecord()
        {
            // A denied delete is a silent no-op: the re-read still finds the provider.
            Stored();

            var result = await Create().DeleteIdentityProviderAsync("idp-1");

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.DeleteIdentityProviderAsync("idp-1"), Times.Once);
            _repo.Verify(r => r.DeleteIdentityProviderDomainsAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task H4_Delete_RecordDeleteThrows_StillSucceeds_AndLogsAWarningWithTheProviderIdOnly()
        {
            _repo.SetupSequence(r => r.GetIdentityProviderByIdAsync("idp-1"))
                .ReturnsAsync(Idp())
                .ReturnsAsync((IdentityProvider)null!);
            _repo.Setup(r => r.DeleteIdentityProviderDomainsAsync("idp-1"))
                .ThrowsAsync(new TimeoutException("selisegroup.com example.com"));

            var result = await Create().DeleteIdentityProviderAsync("idp-1");

            result.IsSuccess.Should().BeTrue();
            var warning = _logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
            warning.AllText.Should().Contain("idp-1")
                .And.NotContain("selisegroup.com")
                .And.NotContain("example.com");
        }

        [Fact]
        public async Task H4_Delete_ReReadThrows_StillSucceeds_AndKeepsTheRecord()
        {
            _repo.SetupSequence(r => r.GetIdentityProviderByIdAsync("idp-1"))
                .ReturnsAsync(Idp())
                .ThrowsAsync(new TimeoutException("down"));

            var result = await Create().DeleteIdentityProviderAsync("idp-1");

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.DeleteIdentityProviderDomainsAsync(It.IsAny<string>()), Times.Never);
            _logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.AllText.Contains("idp-1"));
        }

        [Fact]
        public async Task C6_Delete_WithSecrets_ReReadsOnce_AndKeepsTheRecordOfAProviderStillPresent()
        {
            // P4: the secrets step and the domains step share one re-read after the delete.
            var withSecret = Idp();
            withSecret.ClientSecretReference = "cs-ref";
            _repo.SetupSequence(r => r.GetIdentityProviderByIdAsync("idp-1"))
                .ReturnsAsync(withSecret)
                .ReturnsAsync(withSecret);

            var result = await Create().DeleteIdentityProviderAsync("idp-1");

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.GetIdentityProviderByIdAsync("idp-1"), Times.Exactly(2));
            _repo.Verify(r => r.DeleteIdentityProviderDomainsAsync(It.IsAny<string>()), Times.Never);
            _secrets.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task H4_StatusToggle_MakesNoDomainsCall(bool isActive)
        {
            Stored();

            var result = await Create().UpdateIdentityProviderStatusAsync("idp-1", isActive);

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.UpdateIdentityProviderAsync(It.Is<IdentityProvider>(p => p.IsActive == isActive)), Times.Once);
            VerifyNoDomainsCall();
        }
    }
}
