using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Resources;
using Iam.DomainService.Resources.TenantPropagation;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.IamTests.Resources
{
    /// <summary>
    /// access grant on the role, permission, organization and configuration paths:
    /// permissions (R6), roles/create, roles/update, DELETE roles/{id}, roles/assign-permissions (R5),
    /// organizations/create (R7), organizations/config (R6), and the always-on roles/update
    /// organization pin. The caller "caller" holds "admin" in org-acme over the standard tree.
    /// </summary>
    public sealed class ResourceMutationAccessGrantTests : IDisposable
    {
        private const string Org = AccessGrantTestKit.Org;

        private readonly AccessGrantTestKit _kit = new AccessGrantTestKit().WithStandardTree();
        private readonly Mock<IResourceRepository> _repo = new();
        private readonly Mock<IIdentityAccessManagementService> _iam = new();
        private readonly Mock<IValidator<CreateRoleRequest>> _roleValidator = new();
        private readonly Mock<IUserRepository> _users = new();
        private readonly List<Role> _inserted = [];
        private readonly List<Role> _bulkUpdated = [];

        public ResourceMutationAccessGrantTests()
        {
            _kit.WithUser("caller", ["admin"]);
            AccessGrantTestKit.SignIn("caller");

            _roleValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateRoleRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
            _repo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration
            {
                IsMultiOrgEnabled = true,
                AllowOrgCreationFromPortal = true,
                AllowOrgCreationFromCloud = true
            });
            _repo.Setup(r => r.GetOrganizationById(It.IsAny<string>())).ReturnsAsync((string id) => new Organization { ItemId = id, Name = id });
            _repo.Setup(r => r.GetRoleByIdAsync(It.IsAny<string>()))
                .ReturnsAsync((string id) => AllRoles().FirstOrDefault(r => r.ItemId == id)!);
            _repo.Setup(r => r.GetRoleBySlugAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((string slug, string? org) => _kit.RolesOf(string.IsNullOrWhiteSpace(org) ? Org : org).FirstOrDefault(r => r.Slug == slug)!);
            _repo.Setup(r => r.GetRolesByOrgAsync(It.IsAny<string>())).ReturnsAsync((string org) => _kit.RolesOf(org).ToList());
            _repo.Setup(r => r.GetRolesBySlugAsync(It.IsAny<string>())).ReturnsAsync([]);
            _repo.Setup(r => r.InsertRoleAsync(It.IsAny<Role>())).Callback<Role>(_inserted.Add).ReturnsAsync(true);
            _repo.Setup(r => r.UpdateRoleAsync(It.IsAny<Role>())).ReturnsAsync(true);
            _repo.Setup(r => r.UpdateRolesAsync(It.IsAny<List<Role>>())).Callback<List<Role>>(_bulkUpdated.AddRange).ReturnsAsync(true);
            _repo.Setup(r => r.RemoveRoleFromAllPermissionsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
            _repo.Setup(r => r.RemoveRoleFromAllUsersAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
            _repo.Setup(r => r.RemoveRoleFromSignUpDefaultsAsync(It.IsAny<string>())).ReturnsAsync(true);
            _repo.Setup(r => r.UpdateRolePermissionByIdsAsync(It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<string>())).ReturnsAsync(true);
            _repo.Setup(r => r.RemoveRolePermissionByIdsAsync(It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<string>())).ReturnsAsync(true);
            _iam.Setup(i => i.SendToQueueAsync(It.IsAny<string>(), It.IsAny<object>())).Returns(Task.CompletedTask);
        }

        public void Dispose()
        {
            if (_kit.Http is not null)
            {
                _kit.Http.HttpContext = null;
            }

            AccessGrantTestKit.SignOut();
        }

        private IEnumerable<Role> AllRoles() => _kit.RolesOf(Org).Concat(_kit.RolesOf("org-other")).Concat(_kit.RolesOf("default"));

        private Role RoleNamed(string slug, string org = Org) => _kit.RolesOf(org).Single(r => r.Slug == slug);

        private ResourceMutationService Create(bool wired = true) =>
            new(NullLogger<ResourceMutationService>.Instance, _repo.Object, _iam.Object,
                Mock.Of<IValidator<CreatePermissionRequest>>(), Mock.Of<IValidator<UpdatePermissionRequest>>(), _roleValidator.Object,
                Mock.Of<ITenantPermissionPropagator>(), Mock.Of<IUserActivityDispatcher>(), _users.Object,
                accessGrant: wired ? _kit.Service() : null);

        /// <summary>The caller holds "manager": a descendant, below admin, above viewer.</summary>
        private void BeDescendant() => _kit.WithUser("caller", ["manager"]);

        private Role WithDefaultCopy(string slug)
        {
            var copy = new Role { ItemId = "role-" + slug, Slug = slug, Name = slug, OrganizationId = Org, CreatedFromDefault = true };
            _kit.RolesOf().Add(copy);
            return copy;
        }

        private static void ShouldBeRefused(BaseResponse result) =>
            result.Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);

        // ---------- R6 permissions ----------

        [Fact]
        public async Task PermissionWritesBelongToTheSystemUser()
        {
            var service = Create();

            ShouldBeRefused(await service.CreatePermissionAsync(new CreatePermissionRequest { Name = "x", Resource = "x" }));
            ShouldBeRefused(await service.UpdatePermissionAsync("p1", new UpdatePermissionRequest { Name = "x" }));
            ShouldBeRefused(await service.ArchivePermissionAsync("p1"));
        }

        // ---------- R5 roles/create ----------

        [Theory]
        [InlineData(null, true)]
        [InlineData("admin", true)]
        [InlineData("viewer", true)]
        [InlineData("owner", true)]
        public async Task TopUserCreatesARoleStandaloneOrUnderAnyRole(string? parent, bool allowed)
        {
            var result = await Create().CreateRoleAsync(new CreateRoleRequest { Name = "Team", Slug = "team", ParentRoleSlug = parent });

            result.IsSuccess.Should().Be(allowed);
            _inserted.Should().ContainSingle();
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("manager", true)]
        [InlineData("viewer", true)]
        [InlineData("owner", false)]
        [InlineData("admin", false)]
        public async Task DescendantCreatesARoleOnlyBelowItsOwnRole(string? parent, bool allowed)
        {
            BeDescendant();

            var result = await Create().CreateRoleAsync(new CreateRoleRequest { Name = "Team", Slug = "team", ParentRoleSlug = parent });

            if (allowed)
            {
                result.IsSuccess.Should().BeTrue();
                _inserted.Should().ContainSingle();
            }
            else
            {
                ShouldBeRefused(result);
                _inserted.Should().BeEmpty();
            }
        }

        // ---------- roles/update ----------

        [Fact]
        public async Task UpdateRoleOfAnotherOrganizationIsAlwaysRefused()
        {
            _kit.WithRole("theirs", organizationId: "org-other");

            var result = await Create(wired: false).UpdateRoleAsync(new UpdateRoleRequest { ItemId = RoleNamed("theirs", "org-other").ItemId, Name = "Mine now" });

            result.Errors.Should().ContainKey("forbidden");
            result.Errors!["forbidden"].Should().Be("Not_Allowed_To_Update_Role_From_Another_Organization");
            _repo.Verify(r => r.UpdateRoleAsync(It.IsAny<Role>()), Times.Never);
        }

        [Fact]
        public async Task UpdateRoleOfAnotherOrganizationStaysOpenToTheTenantWideCaller()
        {
            AccessGrantTestKit.SignIn("caller", "default");
            _kit.WithRole("theirs", organizationId: "org-other");

            var result = await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = RoleNamed("theirs", "org-other").ItemId, Name = "Renamed" });

            result.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task TopUserUpdatesEveryRoleButItsOwn()
        {
            ShouldBeRefused(await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-admin", Name = "Admin" }));
            (await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-owner", Name = "Owner" })).IsSuccess.Should().BeTrue();
            (await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-viewer", Name = "Viewer", ParentRoleSlug = "auditor" }))
                .IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task DescendantUpdatesOnlyRolesBelowIt()
        {
            BeDescendant();

            ShouldBeRefused(await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-manager", Name = "Lead", ParentRoleSlug = "admin" }));
            ShouldBeRefused(await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-admin", Name = "Admin" }));
            ShouldBeRefused(await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-owner", Name = "Owner" }));
            (await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-viewer", Name = "Viewer", ParentRoleSlug = "manager" }))
                .IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task DescendantMovingARoleOutOfItsTreeIsRefused()
        {
            BeDescendant();

            ShouldBeRefused(await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-viewer", Name = "Viewer", ParentRoleSlug = "auditor" }));
            ShouldBeRefused(await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-viewer", Name = "Viewer", ParentRoleSlug = null }));
        }

        [Fact]
        public async Task ACopyFromDefaultIsReadOnlyForEveryOrganizationUser()
        {
            WithDefaultCopy("member");

            var update = await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-member", Name = "Member" });
            var assign = await Create().SetRolesAsync(new SetRolesRequest { Slug = "member", AddPermissions = ["perm-read"] });
            var archive = await Create().ArchiveRoleAsync("role-member");

            update.Errors.Should().ContainKey("forbidden");
            assign.Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);
            archive.Errors.Should().ContainKey("forbidden");
            _repo.Verify(r => r.UpdateRolePermissionByIdsAsync("member", It.IsAny<List<string>>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task MovingARoleBelowItsOwnDescendantIsACycle()
        {
            _kit.WithStandardTree("default");
            AccessGrantTestKit.SignIn("caller", "default");
            _repo.Setup(r => r.GetRoleBySlugAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((string slug, string? _) => _kit.RolesOf("default").FirstOrDefault(r => r.Slug == slug)!);
            var admin = RoleNamed("admin", "default");

            var result = await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = admin.ItemId, Name = "Admin", ParentRoleSlug = "viewer" });

            result.Errors!["ParentRoleSlug"].Should().Be("Role_Hierarchy_Cycle_Detected");
            _repo.Verify(r => r.UpdateRoleAsync(It.IsAny<Role>()), Times.Never);
        }

        [Fact]
        public async Task MovingARoleRebuildsTheAncestorsOfEveryRoleBelowIt()
        {
            _kit.WithRole("lead", organizationId: Org); // a new top-level role the caller will hold
            _kit.WithUser("caller", ["admin", "lead"]);

            var result = await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-manager", Name = "Manager", ParentRoleSlug = "lead" });

            result.IsSuccess.Should().BeTrue();
            RoleNamed("manager").AncestorRoleSlugs.Should().Equal("lead");
            _bulkUpdated.Should().ContainSingle(r => r.Slug == "viewer")
                .Which.AncestorRoleSlugs.Should().Equal("manager", "lead");
        }

        [Fact]
        public async Task MovingARoleToTheTopClearsItsAncestors()
        {
            var result = await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-manager", Name = "Manager", ParentRoleSlug = null });

            result.IsSuccess.Should().BeTrue();
            RoleNamed("manager").AncestorRoleSlugs.Should().BeEmpty();
            _bulkUpdated.Should().ContainSingle(r => r.Slug == "viewer").Which.AncestorRoleSlugs.Should().Equal("manager");
        }

        // ---------- DELETE roles/{id} ----------

        [Fact]
        public async Task ArchivingOwnRoleOrARoleAboveTheCallerIsRefused()
        {
            BeDescendant();

            ShouldBeRefused(await Create().ArchiveRoleAsync("role-manager"));
            ShouldBeRefused(await Create().ArchiveRoleAsync("role-admin"));
            ShouldBeRefused(await Create().ArchiveRoleAsync("role-owner"));
            _repo.Verify(r => r.RemoveRoleFromAllUsersAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ArchivingARoleEndsTheSessionsOfItsHolders()
        {
            _kit.WithUser("member", ["auditor"]);

            var result = await Create().ArchiveRoleAsync("role-auditor", confirmRevokeFromUsers: true);

            result.IsSuccess.Should().BeTrue();
            _kit.Terminator.Verify(t => t.EndAllSessionsAsync("member", "role_archived"), Times.Once);
        }

        // ---------- roles/assign-permissions ----------

        [Fact]
        public async Task DescendantAddsOnlyPermissionsItsOwnRolesCarry()
        {
            BeDescendant();
            var service = Create();

            var refused = await service.SetRolesAsync(new SetRolesRequest { Slug = "viewer", AddPermissions = ["perm-billing"] });
            var allowed = await service.SetRolesAsync(new SetRolesRequest { Slug = "viewer", AddPermissions = ["perm-write"], RemovePermissions = ["perm-read"] });

            refused.Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);
            allowed.Success.Should().BeTrue();
            _repo.Verify(r => r.UpdateRolePermissionByIdsAsync("viewer", It.Is<List<string>>(l => l.Contains("perm-billing")), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task TopUserPutsAnyPermissionOnARoleOfTheOrganization()
        {
            var result = await Create().SetRolesAsync(new SetRolesRequest { Slug = "viewer", AddPermissions = ["perm-billing"] });

            result.Success.Should().BeTrue();
        }

        [Fact]
        public async Task ChangingPermissionsOfOwnRoleIsRefused()
        {
            var result = await Create().SetRolesAsync(new SetRolesRequest { Slug = "admin", RemovePermissions = ["perm-read"] });

            result.Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);
        }

        // ---------- roles/assign-permissions on an organization's copy, called from default ----------

        private const string Service = "svc-1";

        /// <summary>
        /// A live API request from the <c>default</c> organization, which has the standard tree of its
        /// own, against the "member" copy that org-acme holds.
        /// </summary>
        private void CallFromDefault()
        {
            _kit.Http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            _kit.WithStandardTree("default").WithRole("member", organizationId: "default");
            WithDefaultCopy("member");
        }

        private void BeDefaultClient(string[]? roles = null, string[]? permissions = null, bool isActive = true)
        {
            CallFromDefault();
            _kit.WithClient(Service, roles, permissions, "default", isActive);
            AccessGrantTestKit.SignInClient(Service, "default");
        }

        private Task<SetRolesResponse> ChangeTheCopyAsync() =>
            Create().SetRolesAsync(new SetRolesRequest
            {
                Slug = "member",
                OrganizationId = Org,
                AddPermissions = ["perm-write"],
                RemovePermissions = ["perm-read"]
            });

        private void VerifyCopyWrites(Times times)
        {
            _repo.Verify(r => r.UpdateRolePermissionByIdsAsync("member", It.IsAny<List<string>>(), It.IsAny<string>()), times);
            _repo.Verify(r => r.RemoveRolePermissionByIdsAsync("member", It.IsAny<List<string>>(), It.IsAny<string>()), times);
        }

        [Theory]
        [InlineData("admin", null)]
        [InlineData(null, AccessGrantRules.MutateRolesPermission)]
        public async Task ATopClientOfDefaultChangesTheCopyOfTheNamedOrganizationOnly(string? role, string? permission)
        {
            BeDefaultClient(role is null ? null : [role], permission is null ? null : [permission]);

            var result = await ChangeTheCopyAsync();

            result.Success.Should().BeTrue();
            _repo.Verify(r => r.UpdateRolePermissionByIdsAsync("member", It.Is<List<string>>(l => l.Single() == "perm-write"), Org), Times.Once);
            _repo.Verify(r => r.RemoveRolePermissionByIdsAsync("member", It.Is<List<string>>(l => l.Single() == "perm-read"), Org), Times.Once);
            VerifyCopyWrites(Times.Once());
        }

        [Fact]
        public async Task AClientOfDefaultThatIsNotTopCannotChangeACopy()
        {
            BeDefaultClient(["manager"]);

            (await ChangeTheCopyAsync()).Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);

            _kit.Logged("default_copy_is_read_only").Should().BeTrue();
            VerifyCopyWrites(Times.Never());
        }

        [Fact]
        public async Task AnInactiveClientOfDefaultCannotChangeACopy()
        {
            BeDefaultClient(["admin"], isActive: false);

            (await ChangeTheCopyAsync()).Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);

            VerifyCopyWrites(Times.Never());
        }

        [Fact]
        public async Task ATopClientOfDefaultCannotChangeTheCopyOfARoleItHolds()
        {
            BeDefaultClient(["admin", "member"]);

            (await ChangeTheCopyAsync()).Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);

            _kit.Logged("cannot_edit_own_role").Should().BeTrue();
            VerifyCopyWrites(Times.Never());
        }

        [Fact]
        public async Task ATopUserOfDefaultCannotChangeACopy()
        {
            CallFromDefault();
            _kit.WithUser("caller", ["admin"], organizationId: "default");
            AccessGrantTestKit.SignIn("caller", "default");

            (await ChangeTheCopyAsync()).Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);

            _kit.Logged("default_copy_is_read_only").Should().BeTrue();
            VerifyCopyWrites(Times.Never());
        }

        [Fact]
        public async Task ATopClientOfTheOrganizationCannotChangeItsCopy()
        {
            CallFromDefault();
            _kit.WithClient(Service, ["admin"]);
            AccessGrantTestKit.SignInClient(Service);

            (await ChangeTheCopyAsync()).Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);

            _kit.Logged("default_copy_is_read_only").Should().BeTrue();
            VerifyCopyWrites(Times.Never());
        }

        [Fact]
        public async Task ATopClientOfDefaultStillCannotRenameOrArchiveACopy()
        {
            BeDefaultClient(["admin"]);

            var update = await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = "role-member", Name = "Renamed" });
            var archive = await Create().ArchiveRoleAsync("role-member");

            update.Errors.Should().ContainKey("forbidden");
            archive.Errors.Should().ContainKey("forbidden");
            _repo.Verify(r => r.UpdateRoleAsync(It.IsAny<Role>()), Times.Never);
        }

        // ---------- organizations/create (R7) ----------

        [Theory]
        [InlineData("admin")]
        [InlineData("owner")]
        public async Task CreatorMayOnlyBeGivenRolesTheCallerCouldAssign(string requestedRole)
        {
            BeDescendant();
            var refused = await Create().CreateOrganizationAsync(new CreateOrganizationRequest
            {
                Name = "New",
                CreatedFrom = CreatedFrom.ConstructPortal,
                DefaultRoleForMembers = [requestedRole]
            });

            ShouldBeRefused(refused);
            _repo.Verify(r => r.SaveOrganizationAsync(It.IsAny<Organization>()), Times.Never);
        }

        [Theory]
        [InlineData("manager")]
        [InlineData(null)]
        public async Task DescendantCreatorReceivesItsOwnRoleExplicitlyOrByDefault(string? requestedRole)
        {
            BeDescendant();
            var caller = _kit.FindUser("caller")!;
            _users.Setup(u => u.GetUserByIdAsync("caller")).ReturnsAsync(caller);
            _users.Setup(u => u.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);

            var result = await Create().CreateOrganizationAsync(new CreateOrganizationRequest
            {
                Name = "New",
                CreatedFrom = CreatedFrom.ConstructPortal,
                DefaultRoleForMembers = requestedRole is null ? [] : [requestedRole]
            });

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.SaveOrganizationAsync(It.Is<Organization>(o => o.ItemId == result.ItemId)), Times.Once);
            caller.OrganizationIds.Should().Contain(result.ItemId);
            caller.Roles[result.ItemId].Should().Equal("manager");
            _users.Verify(u => u.UpdateUserAsync(caller), Times.Once);
        }

        [Fact]
        public async Task CreatorGrantWithinTheCallersPowerCreatesTheOrganization()
        {
            _users.Setup(u => u.GetUserByIdAsync("caller")).ReturnsAsync(_kit.FindUser("caller")!);
            _users.Setup(u => u.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);

            var result = await Create().CreateOrganizationAsync(new CreateOrganizationRequest
            {
                Name = "New",
                CreatedFrom = CreatedFrom.ConstructPortal,
                DefaultRoleForMembers = ["manager"]
            });

            result.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task CloudOrganizationCreationGrantsNothingAndIsNotChecked()
        {
            var result = await Create().CreateOrganizationAsync(new CreateOrganizationRequest
            {
                Name = "New",
                CreatedFrom = CreatedFrom.Cloud,
                DefaultRoleForMembers = ["owner"]
            });

            result.IsSuccess.Should().BeTrue();
        }

        // ---------- organizations/config (R6) ----------

        [Fact]
        public async Task OrganizationConfigBelongsToTheSystemUser()
        {
            ShouldBeRefused(await Create().SaveOrganizationConfigAsync(new SaveOrganizationConfigRequest()));
            _repo.Verify(r => r.SaveOrganizationConfig(It.IsAny<IamTenantConfiguration>()), Times.Never);

            AccessGrantTestKit.SignIn("caller", "default");
            _repo.Setup(r => r.SaveOrganizationConfig(It.IsAny<IamTenantConfiguration>())).Returns(Task.CompletedTask);
            (await Create().SaveOrganizationConfigAsync(new SaveOrganizationConfigRequest())).IsSuccess.Should().BeTrue();
        }

        // ---------- single-organization / system user: unchanged ----------

        [Fact]
        public async Task SystemUserRoleEditsAreUnchanged()
        {
            _kit.WithStandardTree("default");
            AccessGrantTestKit.SignIn("caller", "default");
            _repo.Setup(r => r.GetRoleBySlugAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((string slug, string? _) => _kit.RolesOf("default").FirstOrDefault(r => r.Slug == slug)!);

            var update = await Create().UpdateRoleAsync(new UpdateRoleRequest { ItemId = RoleNamed("owner", "default").ItemId, Name = "Owner", ParentRoleSlug = null });
            var assign = await Create().SetRolesAsync(new SetRolesRequest { Slug = "owner", AddPermissions = ["anything"] });

            update.IsSuccess.Should().BeTrue();
            assign.Success.Should().BeTrue();
            _kit.Repository.Verify(r => r.GetUserAsync(It.IsAny<string>()), Times.Never);
        }
    }
}
