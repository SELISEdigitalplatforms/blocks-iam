using Blocks.Genesis;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Iam.DomainService.Entities;
using Iam.DomainService.GrantExistence;
using Iam.DomainService.Services;
using Iam.DomainService.SignupLinks;
using Moq;
using Blocks.Genesis.Entities.Iam;
using XUnitTest.TestDoubles;

namespace XUnitTest.IamTests.SignupLinks;

public class SignupLinkConfigurationServiceTests : IDisposable
{
    private readonly Mock<ISignupLinkConfigurationRepository> _repo = new();
    private readonly Mock<IOidcClientRegistrationLookup> _oidc = new();
    private readonly InMemoryGrantExistenceRepository _grants = new();
    private readonly Mock<IValidator<CreateSignupLinkConfigurationRequest>> _createValidator = new();
    private readonly Mock<IValidator<UpdateSignupLinkConfigurationRequest>> _updateValidator = new();
    private readonly Mock<IValidator<QuerySignupLinkConfigurationsRequest>> _queryValidator = new();

    private const string TenantId = "tenant-1";
    private const string ActorId = "actor-1";

    public SignupLinkConfigurationServiceTests()
    {
        BlocksContext.IsTestMode = true;
        InstallContext();
        _createValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateSignupLinkConfigurationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());
        _updateValidator.Setup(v => v.ValidateAsync(It.IsAny<UpdateSignupLinkConfigurationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());
        _queryValidator.Setup(v => v.ValidateAsync(It.IsAny<QuerySignupLinkConfigurationsRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());
        _oidc.Setup(o => o.GetByClientIdAsync("construct-web"))
            .ReturnsAsync(new OidcClientRegistrationInfo(
                "construct-web",
                ["https://construct.example.com/callback"],
                true,
                IdentityProvider: OidcIdentityProviderState.Active));
        _grants.WithRole("site-manager");
        _repo.Setup(r => r.FindByNameAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((SignupLinkConfiguration?)null);
        _repo.Setup(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>())).Returns(Task.CompletedTask);
        _repo.Setup(r => r.ReplaceAsync(It.IsAny<SignupLinkConfiguration>())).ReturnsAsync(true);
    }

    public void Dispose()
    {
        BlocksContext.SetContext(null!);
        BlocksContext.IsTestMode = false;
        GC.SuppressFinalize(this);
    }

    private static void InstallContext(string tenantId = TenantId) =>
        BlocksContext.SetContext(BlocksContext.Create(
            tenantId: tenantId, roles: null, userId: ActorId, impersonated: false,
            isAuthenticated: true, requestUri: "https://test", organizationId: "default",
            permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
            userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
            originalTenantId: tenantId, impersonationSessionId: null, applicationDomain: "test"));

    private SignupLinkConfigurationService Sut() => new(
        _repo.Object, _oidc.Object, new GrantExistenceCheck(_grants),
        _createValidator.Object, _updateValidator.Object, _queryValidator.Object);

    private static CreateSignupLinkConfigurationRequest ValidCreate(Action<CreateSignupLinkConfigurationRequest>? tweak = null)
    {
        var req = new CreateSignupLinkConfigurationRequest
        {
            Name = "Construct Site Manager",
            DefaultRoles = ["site-manager"],
            DefaultPermissions = [],
            ClientId = "construct-web",
            RedirectUri = "https://construct.example.com/callback",
            DefaultForwardedTo = "/projects",
            CredentialMode = SignupLinkCredentialMode.PasswordRequired,
            DefaultLifetimeMinutes = 1440
        };
        tweak?.Invoke(req);
        return req;
    }

    [Fact]
    public async Task H1_Create_PersistsActiveAndReturnsItemId()
    {
        SignupLinkConfiguration? saved = null;
        _repo.Setup(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()))
            .Callback<SignupLinkConfiguration>(e => saved = e)
            .Returns(Task.CompletedTask);

        var result = await Sut().CreateAsync(ValidCreate());

        result.IsSuccess.Should().BeTrue();
        result.ItemId.Should().NotBeNullOrWhiteSpace();
        saved.Should().NotBeNull();
        saved!.IsActive.Should().BeTrue();
        saved.TenantId.Should().Be(TenantId);
        saved.Name.Should().Be("Construct Site Manager");
        saved.CredentialMode.Should().Be(SignupLinkCredentialMode.PasswordRequired);
    }

    [Fact]
    public async Task Create_SignInAfterActivation_PersistsOnPasswordRequired()
    {
        SignupLinkConfiguration? saved = null;
        _repo.Setup(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()))
            .Callback<SignupLinkConfiguration>(e => saved = e)
            .Returns(Task.CompletedTask);

        var result = await Sut().CreateAsync(ValidCreate(r => r.SignInAfterActivation = true));

        result.IsSuccess.Should().BeTrue();
        saved!.SignInAfterActivation.Should().BeTrue();
    }

    [Fact]
    public async Task Create_SignInAfterActivation_IsRejectedOnPasswordless()
    {
        // Passwordless never mints an activation key, so there is no activation for the flag
        // to act on. Refused rather than stored and silently ignored.
        var result = await Sut().CreateAsync(ValidCreate(r =>
        {
            r.CredentialMode = SignupLinkCredentialMode.Passwordless;
            r.SignInAfterActivation = true;
        }));

        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().ContainKey("SignInAfterActivation");
    }

    [Fact]
    public async Task Create_DefaultsSignInAfterActivationToFalse()
    {
        SignupLinkConfiguration? saved = null;
        _repo.Setup(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()))
            .Callback<SignupLinkConfiguration>(e => saved = e)
            .Returns(Task.CompletedTask);

        await Sut().CreateAsync(ValidCreate());

        // Day one is a no-op everywhere: an omitted flag means today's behaviour.
        saved!.SignInAfterActivation.Should().BeFalse();
    }

    [Fact]
    public async Task H2_Create_AppliesDefaultTtlAndNullMaxRedemptions()
    {
        SignupLinkConfiguration? saved = null;
        _repo.Setup(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()))
            .Callback<SignupLinkConfiguration>(e => saved = e)
            .Returns(Task.CompletedTask);

        var result = await Sut().CreateAsync(ValidCreate(r =>
        {
            r.DefaultLifetimeMinutes = null;
            r.DefaultMaxRedemptions = null;
        }));

        result.IsSuccess.Should().BeTrue();
        saved!.DefaultLifetimeMinutes.Should().Be(1440);
        saved.DefaultMaxRedemptions.Should().BeNull();
    }

    [Fact]
    public async Task H3_Patch_OnlySuppliedFieldsAndTouchesLastUpdated()
    {
        var existing = Stored();
        var originalRoles = existing.DefaultRoles.ToList();
        var originalUpdated = existing.LastUpdatedDate;
        _repo.Setup(r => r.GetByIdAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);
        _repo.Setup(r => r.GetByIdForViewAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);

        var result = await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest
        {
            Description = "patched only"
        });

        result.IsSuccess.Should().BeTrue();
        existing.Description.Should().Be("patched only");
        existing.DefaultRoles.Should().Equal(originalRoles);
        existing.ClientId.Should().Be("construct-web");
        existing.LastUpdatedDate.Should().BeAfter(originalUpdated);
        existing.LastUpdatedBy.Should().Be(ActorId);
        _repo.Verify(r => r.ReplaceAsync(existing), Times.Once);
    }

    [Fact]
    public async Task H4_Archive_SoftDeletesAndQueryExcludesUnlessIncludeInactive()
    {
        var existing = Stored();
        _repo.Setup(r => r.GetByIdAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);
        _repo.Setup(r => r.GetByIdForViewAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);

        var archive = await Sut().ArchiveAsync(existing.ItemId);
        archive.IsSuccess.Should().BeTrue();
        existing.IsActive.Should().BeFalse();

        _repo.Setup(r => r.QueryAsync(TenantId, It.Is<QuerySignupLinkConfigurationsRequest>(q => !q.IncludeInactive)))
            .ReturnsAsync((new List<SignupLinkConfiguration>(), 0L));
        _repo.Setup(r => r.QueryAsync(TenantId, It.Is<QuerySignupLinkConfigurationsRequest>(q => q.IncludeInactive)))
            .ReturnsAsync((new List<SignupLinkConfiguration> { existing }, 1L));

        var (activeOnly, _) = await Sut().QueryAsync(new QuerySignupLinkConfigurationsRequest { Page = 0, PageSize = 20 });
        activeOnly!.TotalCount.Should().Be(0);

        var (withInactive, _) = await Sut().QueryAsync(new QuerySignupLinkConfigurationsRequest
        {
            Page = 0, PageSize = 20, IncludeInactive = true
        });
        withInactive!.TotalCount.Should().Be(1);
        withInactive.Items[0].IsActive.Should().BeFalse();

        var (byId, notFound) = await Sut().GetByIdAsync(existing.ItemId);
        notFound.Should().BeFalse();
        byId!.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task H5_Query_ReturnsTenantPagedTotalCount()
    {
        var items = Enumerable.Range(0, 2).Select(i => Stored(name: $"Cfg {i}")).ToList();
        _repo.Setup(r => r.QueryAsync(TenantId, It.IsAny<QuerySignupLinkConfigurationsRequest>()))
            .ReturnsAsync((items, 5L));

        var (response, errors) = await Sut().QueryAsync(new QuerySignupLinkConfigurationsRequest { Page = 0, PageSize = 2 });

        errors.Should().BeNull();
        response!.Items.Should().HaveCount(2);
        response.TotalCount.Should().Be(5);
        _repo.Verify(r => r.QueryAsync(TenantId, It.IsAny<QuerySignupLinkConfigurationsRequest>()), Times.Once);
    }

    [Fact]
    public async Task C1_InactiveOrMissingClient_Rejected()
    {
        _oidc.Setup(o => o.GetByClientIdAsync("construct-web")).ReturnsAsync((OidcClientRegistrationInfo?)null);
        var missing = await Sut().CreateAsync(ValidCreate());
        missing.IsSuccess.Should().BeFalse();
        missing.Errors!["ClientId"].Should().Be("The OIDC client 'construct-web' does not exist. Choose an existing client.");
        _repo.Verify(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()), Times.Never);

        _oidc.Setup(o => o.GetByClientIdAsync("construct-web"))
            .ReturnsAsync(new OidcClientRegistrationInfo("construct-web", ["https://construct.example.com/callback"], false));
        var inactive = await Sut().CreateAsync(ValidCreate());
        inactive.Errors!["ClientId"].Should().Be("The OIDC client 'construct-web' is disabled. Enable it or choose another client.");
    }

    [Theory]
    [InlineData(OidcIdentityProviderState.None,
        "The OIDC client 'construct-web' is not registered as a Blocks OIDC identity provider. Register it or choose another client.")]
    [InlineData(OidcIdentityProviderState.Inactive,
        "The Blocks OIDC identity provider for client 'construct-web' is inactive. Activate it or choose another client.")]
    public async Task ClientWithoutActiveIdentityProvider_RejectedOnCreate(OidcIdentityProviderState state, string message)
    {
        // Redemption ends at /idp/callback, which needs the provider; without one every link
        // from this configuration would only ever answer invalid_link.
        _oidc.Setup(o => o.GetByClientIdAsync("construct-web"))
            .ReturnsAsync(new OidcClientRegistrationInfo("construct-web", ["https://construct.example.com/callback"], true, IdentityProvider: state));

        var result = await Sut().CreateAsync(ValidCreate());

        result.IsSuccess.Should().BeFalse();
        result.Errors!["ClientId"].Should().Be(message);
        _repo.Verify(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()), Times.Never);
    }

    [Fact]
    public async Task ClientWithoutIdentityProvider_RejectedOnPatch()
    {
        var existing = Stored();
        _repo.Setup(r => r.GetByIdAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);
        _oidc.Setup(o => o.GetByClientIdAsync("construct-web"))
            .ReturnsAsync(new OidcClientRegistrationInfo("construct-web", ["https://construct.example.com/callback"], true));

        // The console sends the mode on every PATCH, which is what makes the client re-checked.
        var result = await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest
        {
            Mode = SignupLinkMode.Oidc,
            Name = "Renamed"
        });

        result.IsSuccess.Should().BeFalse();
        result.Errors!["ClientId"].Should().Be(
            "The OIDC client 'construct-web' is not registered as a Blocks OIDC identity provider. Register it or update the signup link configuration.");
        _repo.Verify(r => r.ReplaceAsync(It.IsAny<SignupLinkConfiguration>()), Times.Never);
    }

    [Fact]
    public async Task Rename_WhenTheStoredClientWasDeleted_IsRefused_AndSaysWhatToFix()
    {
        var existing = Stored();
        _repo.Setup(r => r.GetByIdAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);
        _oidc.Setup(o => o.GetByClientIdAsync("construct-web")).ReturnsAsync((OidcClientRegistrationInfo?)null);

        // Decision D6: an unrelated edit still re-checks the stored client, so a configuration
        // that can no longer produce working links is fixed on its next save.
        var result = await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest
        {
            Mode = SignupLinkMode.Oidc,
            Name = "Renamed"
        });

        result.IsSuccess.Should().BeFalse();
        result.Errors!["ClientId"].Should().Be(
            "The OIDC client 'construct-web' no longer exists. Update the signup link configuration to use an existing client.");
        _repo.Verify(r => r.ReplaceAsync(It.IsAny<SignupLinkConfiguration>()), Times.Never);
    }

    [Fact]
    public async Task C2_UnregisteredRedirect_RejectedOnCreateAndPatch()
    {
        var create = await Sut().CreateAsync(ValidCreate(r => r.RedirectUri = "https://attacker.example.com/callback"));
        create.IsSuccess.Should().BeFalse();
        create.Errors!["RedirectUri"].Should().Be(
            "The redirect URI 'https://attacker.example.com/callback' is not registered on OIDC client 'construct-web'. Choose one of its registered redirect URIs.");
        _repo.Verify(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()), Times.Never);

        var existing = Stored();
        _repo.Setup(r => r.GetByIdAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);
        _repo.Setup(r => r.GetByIdForViewAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);
        var patch = await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest
        {
            RedirectUri = "https://attacker.example.com/callback"
        });
        patch.Errors!["RedirectUri"].Should().Be(
            "The redirect URI 'https://attacker.example.com/callback' is not registered on OIDC client 'construct-web'. Choose one of its registered redirect URIs.");
        _repo.Verify(r => r.ReplaceAsync(It.IsAny<SignupLinkConfiguration>()), Times.Never);
    }

    [Fact]
    public async Task C3_UnknownOrArchivedRole_Rejected()
    {
        var result = await Sut().CreateAsync(ValidCreate(r => r.DefaultRoles = ["missing-role"]));
        result.IsSuccess.Should().BeFalse();
        result.Errors!["DefaultRoles"].Should().Be("Unknown role: missing-role");
        _repo.Verify(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()), Times.Never);
    }

    [Theory]
    [InlineData("ghost")]
    [InlineData("archived")]
    public async Task UnknownRoleOrPermission_RejectedOnCreateAndPatch(string value)
    {
        _grants.WithRole("archived", archived: true).WithPermission("archived", archived: true);
        var existing = StoredForPatch();

        (await Sut().CreateAsync(ValidCreate(r => r.DefaultPermissions = [value]))).Errors!["DefaultPermissions"].Should().Be("Unknown permission: " + value);
        (await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest { DefaultRoles = [value] }))
            .Errors!["DefaultRoles"].Should().Be("Unknown role: " + value);
        (await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest { DefaultPermissions = [value] }))
            .Errors!["DefaultPermissions"].Should().Be("Unknown permission: " + value);

        _repo.Verify(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()), Times.Never);
        _repo.Verify(r => r.ReplaceAsync(It.IsAny<SignupLinkConfiguration>()), Times.Never);
    }

    [Fact]
    public async Task RoleAndPermissionOfAnyOrganization_AreSaved()
    {
        _grants.WithRole("elsewhere", "org-b").WithPermission("read", "org-b");

        (await Sut().CreateAsync(ValidCreate(r =>
        {
            r.DefaultRoles = ["elsewhere"];
            r.DefaultPermissions = ["read"];
        }))).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task AnOldBadValue_DoesNotBlockAPatch_AndCanBeRemoved()
    {
        var existing = StoredForPatch();
        existing.DefaultRoles = ["ghost", "site-manager"];
        existing.DefaultPermissions = ["ghost"];

        (await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest
        {
            Description = "edited", DefaultRoles = ["ghost", "site-manager"], DefaultPermissions = ["ghost"]
        })).IsSuccess.Should().BeTrue();
        (await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest
        {
            DefaultRoles = ["site-manager"], DefaultPermissions = []
        })).IsSuccess.Should().BeTrue();

        existing.DefaultRoles.Should().Equal("site-manager");
        existing.DefaultPermissions.Should().BeEmpty();
    }

    private SignupLinkConfiguration StoredForPatch()
    {
        var existing = Stored();
        _repo.Setup(r => r.GetByIdAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);
        _repo.Setup(r => r.GetByIdForViewAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);
        return existing;
    }

    [Fact]
    public async Task C4_ProtocolRelativeForwardedTo_RejectedByValidatorErrors()
    {
        _createValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateSignupLinkConfigurationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult([
                new ValidationFailure("DefaultForwardedTo", "ForwardedTo must be a relative path")
            ]));

        var result = await Sut().CreateAsync(ValidCreate(r => r.DefaultForwardedTo = "//evil.example.com"));
        result.IsSuccess.Should().BeFalse();
        result.Errors!["DefaultForwardedTo"].Should().Be("ForwardedTo must be a relative path");
    }

    [Fact]
    public async Task C5_OtherTenantId_ReturnsNotFound()
    {
        _repo.Setup(r => r.GetByIdAsync("other-id", TenantId)).ReturnsAsync((SignupLinkConfiguration?)null);
        _repo.Setup(r => r.GetByIdForViewAsync("other-id", TenantId)).ReturnsAsync((SignupLinkConfiguration?)null);

        var (response, notFound) = await Sut().GetByIdAsync("other-id");
        notFound.Should().BeTrue();
        response.Should().BeNull();

        var patch = await Sut().UpdateAsync("other-id", new UpdateSignupLinkConfigurationRequest { Description = "x" });
        patch.IsSuccess.Should().BeFalse();
        patch.Errors!["ItemId"].Should().Be("Not found");
    }

    [Fact]
    public async Task Create_DuplicateName_Rejected()
    {
        _repo.Setup(r => r.FindByNameAsync(TenantId, "Construct Site Manager", null))
            .ReturnsAsync(Stored());

        var result = await Sut().CreateAsync(ValidCreate());
        result.Errors!["Name"].Should().Be("A configuration with this name already exists");
    }

    // ---- #593 RequireExistingUserPassword ----

    [Fact]
    public async Task H1_593_Create_WithoutRequireExistingUserPassword_StoresAndReturnsTrue()
    {
        SignupLinkConfiguration? saved = null;
        _repo.Setup(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()))
            .Callback<SignupLinkConfiguration>(e => saved = e)
            .Returns(Task.CompletedTask);

        await Sut().CreateAsync(ValidCreate());

        saved!.RequireExistingUserPassword.Should().BeTrue();
        _repo.Setup(r => r.GetByIdAsync(saved.ItemId, TenantId)).ReturnsAsync(saved);
        _repo.Setup(r => r.GetByIdForViewAsync(saved.ItemId, TenantId)).ReturnsAsync(saved);
        var (response, _) = await Sut().GetByIdAsync(saved.ItemId);
        response!.RequireExistingUserPassword.Should().BeTrue();
    }

    [Fact]
    public async Task H2_593_Create_WithFalse_StoresAndReturnsFalse()
    {
        SignupLinkConfiguration? saved = null;
        _repo.Setup(r => r.InsertAsync(It.IsAny<SignupLinkConfiguration>()))
            .Callback<SignupLinkConfiguration>(e => saved = e)
            .Returns(Task.CompletedTask);

        await Sut().CreateAsync(ValidCreate(r => r.RequireExistingUserPassword = false));

        saved!.RequireExistingUserPassword.Should().BeFalse();
        _repo.Setup(r => r.GetByIdAsync(saved.ItemId, TenantId)).ReturnsAsync(saved);
        _repo.Setup(r => r.GetByIdForViewAsync(saved.ItemId, TenantId)).ReturnsAsync(saved);
        var (response, _) = await Sut().GetByIdAsync(saved.ItemId);
        response!.RequireExistingUserPassword.Should().BeFalse();
    }

    [Fact]
    public async Task H4_593_Patch_ChangesOnlyRequireExistingUserPassword_WhenSupplied()
    {
        var existing = Stored();
        existing.RequireExistingUserPassword = false;
        _repo.Setup(r => r.GetByIdAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);
        _repo.Setup(r => r.GetByIdForViewAsync(existing.ItemId, TenantId)).ReturnsAsync(existing);

        // Omitted: unchanged.
        var rename = await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest { Name = "Renamed" });
        rename.IsSuccess.Should().BeTrue();
        existing.RequireExistingUserPassword.Should().BeFalse();

        // Supplied: only that value changes.
        var patch = await Sut().UpdateAsync(existing.ItemId, new UpdateSignupLinkConfigurationRequest { RequireExistingUserPassword = true });
        patch.IsSuccess.Should().BeTrue();
        existing.RequireExistingUserPassword.Should().BeTrue();
        existing.Name.Should().Be("Renamed");
        existing.SignInAfterActivation.Should().BeFalse();

        var (response, _) = await Sut().GetByIdAsync(existing.ItemId);
        response!.RequireExistingUserPassword.Should().BeTrue();
    }

    [Fact]
    public async Task H3_593_Query_MapsTheFlag()
    {
        var on = Stored("on");
        var off = Stored("off");
        off.RequireExistingUserPassword = false;
        _repo.Setup(r => r.QueryAsync(TenantId, It.IsAny<QuerySignupLinkConfigurationsRequest>()))
            .ReturnsAsync((new List<SignupLinkConfiguration> { on, off }, 2L));

        var (response, _) = await Sut().QueryAsync(new QuerySignupLinkConfigurationsRequest { Page = 0, PageSize = 20 });

        response!.Items.Select(i => i.RequireExistingUserPassword).Should().Equal(true, false);
    }

    [Fact]
    public void H3_593_LegacyDocumentWithoutTheElement_ReadsAsTrue()
    {
        var document = new MongoDB.Bson.BsonDocument
        {
            { "_id", Guid.NewGuid().ToString() },
            { "TenantId", TenantId },
            { "Name", "legacy" },
            { "CredentialMode", 0 },
            { "SignInAfterActivation", false }
        };

        var configuration = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<SignupLinkConfiguration>(document);
        configuration.RequireExistingUserPassword.Should().BeTrue();

        document["RequireExistingUserPassword"] = false;
        MongoDB.Bson.Serialization.BsonSerializer.Deserialize<SignupLinkConfiguration>(document)
            .RequireExistingUserPassword.Should().BeFalse();
    }

    [Fact]
    public void H3_593_LegacyLinkWithoutTheElement_ReadsAsTrue()
    {
        var document = new MongoDB.Bson.BsonDocument
        {
            { "_id", Guid.NewGuid().ToString() },
            { "TenantId", TenantId },
            { "Email", "jo@acme.io" }
        };

        MongoDB.Bson.Serialization.BsonSerializer.Deserialize<SignupLink>(document)
            .RequireExistingUserPassword.Should().BeTrue();
    }

    private static SignupLinkConfiguration Stored(string? name = null) => new()
    {
        ItemId = Guid.NewGuid().ToString(),
        TenantId = TenantId,
        Name = name ?? "Construct Site Manager",
        DefaultRoles = ["site-manager"],
        DefaultPermissions = [],
        ClientId = "construct-web",
        RedirectUri = "https://construct.example.com/callback",
        DefaultForwardedTo = "/projects",
        CredentialMode = SignupLinkCredentialMode.PasswordRequired,
        DefaultLifetimeMinutes = 1440,
        IsActive = true,
        CreatedDate = DateTime.UtcNow.AddMinutes(-5),
        LastUpdatedDate = DateTime.UtcNow.AddMinutes(-5),
        CreatedBy = ActorId,
        LastUpdatedBy = ActorId
    };
}
