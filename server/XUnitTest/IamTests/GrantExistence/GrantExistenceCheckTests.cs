using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.GrantExistence;
using XUnitTest.TestDoubles;

namespace XUnitTest.IamTests.GrantExistence
{
    /// <summary>The shared check: what counts as new, where it looks, and what it answers.</summary>
    public sealed class GrantExistenceCheckTests
    {
        private const string Org = "org-acme";
        private static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

        private readonly InMemoryGrantExistenceRepository _repository = InMemoryGrantExistenceRepository.Standard(Org);

        private GrantExistenceCheck Create() => new(_repository) { UtcNow = () => Now };

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        [InlineData("elsewhere")]
        [InlineData("role-id-org-acme-known")]
        [InlineData("KNOWN")]
        [InlineData("")]
        public async Task AValueThatIsNoLiveNameInTheOrganizationIsNamedInTheError(string value)
        {
            var errors = await Create().CheckAsync(
                GrantLookup.InOrganization(Org),
                GrantField.Roles("Roles", ["known", value]),
                GrantField.Permissions("Permissions", ["known", value]));

            errors.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["Roles"] = "Unknown role: " + value,
                ["Permissions"] = "Unknown permission: " + value
            });
            GrantExistenceErrors.IsUnknownGrant(errors).Should().BeTrue();
        }

        [Fact]
        public async Task ARoleIsNotAPermissionAndAPermissionIsNotARole()
        {
            _repository.WithRole("only-role", Org).WithPermission("only-permission", Org);

            var errors = await Create().CheckAsync(
                GrantLookup.InOrganization(Org),
                GrantField.Roles("Roles", ["only-permission"]),
                GrantField.Permissions("Permissions", ["only-role"]));

            errors.Should().ContainKeys("Roles", "Permissions");
        }

        [Fact]
        public async Task ExistingValuesPass() =>
            (await Create().CheckAsync(
                GrantLookup.InOrganization(Org),
                GrantField.Roles("Roles", ["known", "known"]),
                GrantField.Permissions("Permissions", ["known"]))).Should().BeNull();

        [Fact]
        public async Task StoredValuesAreNotCheckedAndNothingIsReadForThem()
        {
            var errors = await Create().CheckAsync(
                GrantLookup.InOrganization(Org),
                GrantField.Roles("Roles", ["ghost", "archived"], stored: ["archived", "ghost", "gone"]),
                GrantField.Permissions("Permissions", null, stored: ["ghost"]));

            errors.Should().BeNull();
            _repository.LiveReads.Should().BeEmpty();
        }

        [Fact]
        public async Task ANewUnknownValueNextToAnOldOneIsStillRefused() =>
            (await Create().CheckAsync(
                GrantLookup.InOrganization(Org),
                GrantField.Roles("Roles", ["old-ghost", "new-ghost"], stored: ["old-ghost"])))
            .Should().Contain("Roles", "Unknown role: new-ghost");

        [Fact]
        public async Task AnywhereInTheProjectFindsEveryOrganizationsRoles()
        {
            (await Create().CheckAsync(GrantLookup.AnywhereInProject, GrantField.Roles("Roles", ["known", "elsewhere"]))).Should().BeNull();
            (await Create().CheckAsync(GrantLookup.AnywhereInProject, GrantField.Roles("Roles", ["archived"])))
                .Should().Contain("Roles", "Unknown role: archived");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("default")]
        public async Task NoOrganizationIsTheDefaultOrganization(string? organizationId)
        {
            _repository.WithRole("base");

            (await Create().CheckAsync(GrantLookup.InOrganization(organizationId), GrantField.Roles("Roles", ["base"]))).Should().BeNull();
            _repository.LiveReads.Should().Equal((GrantKind.Role, "default"));
        }

        // ---------- the copies a new organization gets from "default" are made in the background ----------

        [Fact]
        public async Task ANewOrganizationsRolesCountBeforeTheWorkerHasCopiedThem()
        {
            _repository.WithOrganization("org-new", Now.AddMinutes(-1)).WithRole("base").WithPermission("read").WithRole("retired", archived: true);

            (await Create().CheckAsync(
                GrantLookup.InOrganization("org-new"),
                GrantField.Roles("Roles", ["base"]),
                GrantField.Permissions("Permissions", ["read"]))).Should().BeNull();

            (await Create().CheckAsync(GrantLookup.InOrganization("org-new"), GrantField.Roles("Roles", ["ghost"]))).Should().ContainKey("Roles");
            (await Create().CheckAsync(GrantLookup.InOrganization("org-new"), GrantField.Roles("Roles", ["retired"]))).Should().ContainKey("Roles");
        }

        [Fact]
        public async Task ANewOrganizationsArchivedCopyIsNotReplacedByTheOriginal()
        {
            _repository.WithOrganization("org-new", Now.AddMinutes(-1)).WithRole("base").WithRole("base", "org-new", archived: true);

            (await Create().CheckAsync(GrantLookup.InOrganization("org-new"), GrantField.Roles("Roles", ["base"])))
                .Should().Contain("Roles", "Unknown role: base");
        }

        [Fact]
        public async Task ARoleJustCreatedInDefaultCountsInTheOrganizationsItIsBeingCopiedTo()
        {
            _repository.WithOrganization(Org).WithRole("fresh", created: Now.AddMinutes(-1)).WithRole("old");

            (await Create().CheckAsync(GrantLookup.InOrganization(Org), GrantField.Roles("Roles", ["fresh"]))).Should().BeNull();
            (await Create().CheckAsync(GrantLookup.InOrganization(Org), GrantField.Roles("Roles", ["old"]))).Should().ContainKey("Roles");
        }

        [Fact]
        public async Task AnOldOrganizationWithoutTheRoleIsNotWaitingForACopy()
        {
            _repository.WithOrganization(Org, Now - GrantExistenceCheck.CopyWindow - TimeSpan.FromSeconds(1)).WithRole("base");

            (await Create().CheckAsync(GrantLookup.InOrganization(Org), GrantField.Roles("Roles", ["base"]))).Should().ContainKey("Roles");
        }

        // ---------- permission ids (roles/assign-permissions) ----------

        [Theory]
        [InlineData("permission-id-org-acme-known", null)]
        [InlineData("permission-id-org-acme-archived", "permission-id-org-acme-archived")]
        [InlineData("permission-id-org-elsewhere-elsewhere", "permission-id-org-elsewhere-elsewhere")]
        [InlineData("known", "known")]
        public async Task APermissionIdMustBeOneOfTheRolesOrganization(string id, string? refused)
        {
            var errors = await Create().CheckPermissionIdsAsync("AddPermissions", [id], Org, "known");

            if (refused is null)
            {
                errors.Should().BeNull();
            }
            else
            {
                errors.Should().Equal(new Dictionary<string, string> { ["AddPermissions"] = "Unknown permission: " + refused });
            }
        }

        [Fact]
        public async Task AnArchivedPermissionTheRoleAlreadyHasIsNotNew()
        {
            _repository.WithPermission("retired", Org, archived: true, roles: "known");

            (await Create().CheckPermissionIdsAsync("AddPermissions", ["permission-id-org-acme-retired"], Org, "known")).Should().BeNull();
            (await Create().CheckPermissionIdsAsync("AddPermissions", ["permission-id-org-acme-retired"], Org, "other")).Should().NotBeNull();
        }

        [Fact]
        public void OnlyTheseErrorsAreMarkedAsUnknownGrant()
        {
            GrantExistenceErrors.IsUnknownGrant(null).Should().BeFalse();
            GrantExistenceErrors.IsUnknownGrant(new Dictionary<string, string> { ["multi_org_disabled"] = "Multi organization is disabled" }).Should().BeFalse();
        }

        [Fact]
        public async Task AServiceWithoutTheCheckBehavesAsBefore()
        {
            IGrantExistenceCheck? none = null;

            (await none.CheckIfWiredAsync(GrantLookup.AnywhereInProject, GrantField.Roles("Roles", ["ghost"]))).Should().BeNull();
            (await none.CheckPermissionIdsIfWiredAsync("AddPermissions", ["ghost"], Org, "known")).Should().BeNull();
        }
    }
}
