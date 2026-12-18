using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Dtos;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.IamTests.AccessGrant
{
    /// <summary>
    /// A customer project in single-organization mode has only the <c>default</c> organization, so every
    /// signed-in member used to be the system user there and no rule applied. A plain member whose role
    /// held a user-management permission gave itself the project's top role through
    /// <c>POST iam/users/access</c> (pentest 2026-12-17, #321/#323). A signed-in user or client calling a
    /// project over the API now follows the same rules as the root tenant: the role tree decides who may
    /// give what, nobody changes its own access or edits a role it holds, and only a top user stands in
    /// for the system user. The console acting on the project (impersonated) and workers are unchanged.
    /// </summary>
    public sealed class ProjectDefaultOrganizationGrantTests : IDisposable
    {
        private const string Default = IdpConstants.DefaultOrganizationId;
        private const string User = "user";
        private const string Admin = "admin";
        private const string SuperAdmin = "superadmin";
        private const string SecretRead = "blocks-os::secret::get-value";

        private readonly AccessGrantTestKit _kit = new();

        public ProjectDefaultOrganizationGrantTests()
        {
            // The tenant is not the root tenant: the kit's ITenants answers null for it.
            _kit.Http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        }

        public void Dispose()
        {
            if (_kit.Http is not null)
            {
                _kit.Http.HttpContext = null;
            }

            AccessGrantTestKit.SignOut();
        }

        /// <summary>
        /// The shape of the tested project: three standalone roles (no Managed by), and the plain
        /// <c>user</c> role carries user and role management, so every holder of it is a top user.
        /// </summary>
        private void UseStandaloneRolesWithAnOverPrivilegedUserRole()
        {
            _kit.WithRole(User, organizationId: Default)
                .WithRole(Admin, organizationId: Default)
                .WithRole(SuperAdmin, organizationId: Default)
                .WithPermission("read", Default, User, Admin, SuperAdmin)
                .WithPermission(UserPermissions.ManageUserRoles, Default, User, Admin, SuperAdmin)
                .WithPermission(AccessGrantRules.MutateRolesPermission, Default, User, SuperAdmin)
                .WithPermission(SecretRead, Default, SuperAdmin);

            _kit.WithUser("user-1", [User], organizationId: Default);
            _kit.WithUser("user-2", [User], organizationId: Default);
        }

        /// <summary>A real tree: superadmin &gt; admin &gt; user; superadmin and admin manage, user does not.</summary>
        private void UseTree()
        {
            _kit.WithRole(SuperAdmin, organizationId: Default)
                .WithRole(Admin, SuperAdmin, Default)
                .WithRole(User, Admin, Default)
                .WithPermission("read", Default, User, Admin, SuperAdmin)
                .WithPermission(UserPermissions.ManageUserRoles, Default, Admin, SuperAdmin)
                .WithPermission(AccessGrantRules.MutateRolesPermission, Default, Admin, SuperAdmin)
                .WithPermission(SecretRead, Default, SuperAdmin);

            _kit.WithUser("owner-1", [SuperAdmin], organizationId: Default);
            _kit.WithUser("admin-1", [Admin], organizationId: Default, attributes: Access("eu"));
            _kit.WithUser("user-1", [User], organizationId: Default);
            _kit.WithUser("newcomer", [], organizationId: Default);
        }

        private static void SignIn(string userId, bool impersonated = false) =>
            AccessGrantTestKit.SignIn(userId, Default, impersonated);

        private Task<bool> MayChangeAccessAsync(string targetId, params string[] roles)
        {
            var target = _kit.FindUser(targetId)!;
            return _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckAccessChange(scope, target, roles, null));
        }

        private Task<bool> MaySetAccessAttributesAsync(string targetId, Dictionary<string, object> after)
        {
            var target = _kit.FindUser(targetId)!;
            return _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckAccessAttributes(scope, targetId, target.Attributes, after));
        }

        private static Dictionary<string, object> Access(params string[] regions) =>
            new()
            {
                [AccessAttributes.Key] = new Dictionary<string, object>
                {
                    [Default] = new Dictionary<string, object> { ["region"] = regions.Cast<object>().ToList() }
                }
            };

        // ---------- who follows the rules ----------

        [Fact]
        public void AProjectMemberCallingOverTheApiIsNotTheSystemUser()
        {
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            SignIn("user-1");

            var caller = _kit.Service().CurrentCaller();

            caller.IsSystem.Should().BeFalse();
            caller.IsTenantWideCaller.Should().BeTrue();
            caller.UserId.Should().Be("user-1");
            caller.OrganizationId.Should().Be(Default);
        }

        [Fact]
        public void TheConsoleActingOnTheProjectIsStillTheSystemUser()
        {
            // Impersonated: the console user is not a member of the project, so it keeps the system user.
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            SignIn("console-user", impersonated: true);

            var caller = _kit.Service().CurrentCaller();

            caller.IsSystem.Should().BeTrue();
            caller.IsTenantWideCaller.Should().BeFalse();
        }

        [Fact]
        public void AWorkerReplayingAProjectMembersContextIsStillTheSystemUser()
        {
            _kit.Http = null;
            SignIn("user-1");

            _kit.Service().CurrentCaller().IsSystem.Should().BeTrue();
        }

        [Fact]
        public void ABlankOrganizationReadsAsTheDefaultOrganization()
        {
            AccessGrantTestKit.SignIn("user-1", organizationId: null);

            var caller = _kit.Service().CurrentCaller();

            caller.IsSystem.Should().BeFalse();
            caller.OrganizationId.Should().Be(Default);
        }

        // ---------- the pentest: a plain member gives itself the top role ----------

        [Fact]
        public async Task APlainMemberCannotGiveThemselvesTheTopRole()
        {
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            SignIn("user-1");

            (await MayChangeAccessAsync("user-1", User, SuperAdmin)).Should().BeFalse();
            _kit.Logged("cannot_manage_self").Should().BeTrue();
        }

        [Fact]
        public async Task APlainMemberCannotGiveThemselvesADirectPermission()
        {
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            SignIn("user-1");
            var self = _kit.FindUser("user-1")!;

            (await _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckAccessChange(scope, self, null, [SecretRead]))).Should().BeFalse();
        }

        [Fact]
        public async Task APlainMemberCannotAddAPermissionToTheirOwnRole()
        {
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            SignIn("user-1");
            var ownRole = _kit.RolesOf(Default).Single(r => r.Slug == User);

            (await _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckEditRole(scope, ownRole, addedPermissions: [SecretRead]))).Should().BeFalse();
            _kit.Logged("cannot_edit_own_role").Should().BeTrue();
        }

        [Fact]
        public async Task StandaloneRolesWithManagePowerStillMakeEveryHolderAnOwner()
        {
            // Without a tree the rules cannot rank the roles: a standalone role that manages users is
            // the owner's role, so its holders may promote each other -- unless the role is one every
            // member gets (a base role, see below). The tree, or taking the manage permissions off the
            // plain role, is what stops this for any other role.
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            SignIn("user-1");

            (await MayChangeAccessAsync("user-2", User, SuperAdmin)).Should().BeTrue();
            (await _kit.Service().GetGrantScopeAsync()).IsTopUser.Should().BeTrue();
        }

        // ---------- base roles: the role every member gets never makes an owner ----------

        /// <summary>The tenant's sign-up roles: every member of <c>default</c> holds them.</summary>
        private void UseSignUpRoles(params string[] slugs) =>
            _kit.Repository.Setup(r => r.GetBaseRoleSlugsAsync(Default))
                .ReturnsAsync(new HashSet<string>(slugs, StringComparer.OrdinalIgnoreCase));

        [Fact]
        public async Task ABaseRoleWithManagePowerDoesNotMakeItsHolderAnOwner()
        {
            // The tested project: "user" is every member's sign-up role and carries manage-user-roles.
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            UseSignUpRoles(User);
            SignIn("user-1");

            (await _kit.Service().GetGrantScopeAsync()).IsTopUser.Should().BeFalse();
        }

        [Fact]
        public async Task APlainMemberCannotPromoteAnotherMemberThroughTheBaseRole()
        {
            // #346/#347/#371: with "user" as a base role, user-1 is no owner, and user-2 holds a role
            // that carries manage power, so user-2 is not below user-1.
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            UseSignUpRoles(User);
            SignIn("user-1");

            (await MayChangeAccessAsync("user-2", User, SuperAdmin)).Should().BeFalse();
            (await MayChangeAccessAsync("user-2")).Should().BeFalse();
        }

        [Fact]
        public async Task APlainMemberCannotGiveAnotherMemberADirectPermissionThroughTheBaseRole()
        {
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            UseSignUpRoles(User);
            SignIn("user-1");
            var other = _kit.FindUser("user-2")!;

            (await _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckAccessChange(scope, other, null, [SecretRead]))).Should().BeFalse();
        }

        [Fact]
        public async Task TheOwnersOwnStandaloneRoleStillMakesThemTopBesideABaseRole()
        {
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            UseSignUpRoles(User);
            _kit.WithUser("owner-1", [User, SuperAdmin], organizationId: Default);
            SignIn("owner-1");

            (await _kit.Service().GetGrantScopeAsync()).IsTopUser.Should().BeTrue();
            (await MayChangeAccessAsync("user-2", User, Admin)).Should().BeTrue();
        }

        [Fact]
        public async Task ABaseRoleNeverMakesAClientCredentialTopEither()
        {
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            UseSignUpRoles(User);
            _kit.Repository.Setup(r => r.GetClientCredentialAsync("client-1")).ReturnsAsync(new ClientCredential
            {
                ItemId = "client-1",
                IsActive = true,
                OrganizationId = Default,
                Roles = [User]
            });
            AccessGrantTestKit.SignInClient("client-1", Default);

            (await _kit.Service().GetGrantScopeAsync()).IsTopUser.Should().BeFalse();
        }

        // ---------- R2: a direct permission comes from the organization's catalog ----------

        [Fact]
        public async Task TheOwnerCannotGiveAPermissionOutsideTheCatalog()
        {
            // #332: a platform permission the project does not define is not the project's to give.
            UseTree();
            SignIn("owner-1");
            var target = _kit.FindUser("user-1")!;

            (await _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckAccessChange(scope, target, null, ["blocks-cloud::platform::manage-tenants"])))
                .Should().BeFalse();
            _kit.Logged("permission_not_in_catalog").Should().BeTrue();
        }

        [Fact]
        public async Task TheOwnerMayGiveAPermissionFromTheCatalog()
        {
            UseTree();
            SignIn("owner-1");
            var target = _kit.FindUser("user-1")!;

            (await _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckAccessChange(scope, target, null, [SecretRead]))).Should().BeTrue();
        }

        [Fact]
        public async Task TheOwnerMayStillTakeAwayAPermissionTheCatalogNoLongerHas()
        {
            UseTree();
            var target = _kit.WithUser("stray-1", [User], ["blocks-cloud::platform::manage-tenants"], organizationId: Default);
            SignIn("owner-1");

            (await _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckAccessChange(scope, target, null, [], emptyListClears: true))).Should().BeTrue();
        }

        [Fact]
        public async Task TheCatalogAlsoBoundsTheGrantRulesOnCreate()
        {
            UseTree();
            SignIn("owner-1");

            (await _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckGrant(scope, [User], ["not-a-permission"]))).Should().BeFalse();
        }

        // ---------- with a tree ----------

        [Fact]
        public async Task AnAdminMayGiveTheRolesBelowIt()
        {
            UseTree();
            SignIn("admin-1");

            (await MayChangeAccessAsync("newcomer", User)).Should().BeTrue();
        }

        [Fact]
        public async Task AnAdminCannotGiveTheTopRole()
        {
            UseTree();
            SignIn("admin-1");

            (await MayChangeAccessAsync("newcomer", SuperAdmin)).Should().BeFalse();
            _kit.Logged("role_not_below_caller").Should().BeTrue();
        }

        [Fact]
        public async Task AnAdminCannotChangeTheOwnersAccess()
        {
            UseTree();
            SignIn("admin-1");

            (await MayChangeAccessAsync("owner-1", Admin)).Should().BeFalse();
        }

        [Fact]
        public async Task AnAdminCannotGiveThemselvesTheTopRole()
        {
            UseTree();
            SignIn("admin-1");

            (await MayChangeAccessAsync("admin-1", Admin, SuperAdmin)).Should().BeFalse();
        }

        [Fact]
        public async Task AssignableRolesOfAnAdminAreOnlyTheRolesBelowOrHeld()
        {
            UseTree();
            SignIn("admin-1");

            var response = await _kit.Service().GetGrantScopeAsync();

            response.IsSystemUser.Should().BeFalse();
            response.IsTopUser.Should().BeFalse();
            response.AssignableRoles.Should().BeEquivalentTo([Admin, User]);
        }

        [Fact]
        public async Task AnAdminLosesTheSystemOnlyActions()
        {
            UseTree();
            SignIn("admin-1");
            var service = _kit.Service();

            (await service.AuthorizeSystemOnlyAsync("permissions/update")).Should().BeFalse();
            (await service.AuthorizeAccountStatusChangeAsync("user-1")).Should().BeFalse();
        }

        [Fact]
        public async Task TheOwnerKeepsTheSystemOnlyActionsButNeverOnItself()
        {
            UseTree();
            SignIn("owner-1");
            var service = _kit.Service();

            (await service.AuthorizeSystemOnlyAsync("permissions/update")).Should().BeTrue();
            (await service.AuthorizeAccountStatusChangeAsync("user-1")).Should().BeTrue();
            (await service.AuthorizeAccountStatusChangeAsync("owner-1")).Should().BeFalse();
            (await MayChangeAccessAsync("admin-1", SuperAdmin)).Should().BeTrue();
        }

        [Fact]
        public async Task TheOwnerCannotArchiveTheProjectsLastManagePermission()
        {
            // The keep-a-top-user guard now covers projects too: the owner may not strip its own
            // role of the last permission that makes it the owner.
            UseTree();
            _kit.PermissionsOf(Default).Remove(_kit.PermissionsOf(Default).Single(p => p.Resource == AccessGrantRules.MutateRolesPermission));
            SignIn("owner-1");
            var lastManage = _kit.PermissionsOf(Default).Single(p => p.Resource == UserPermissions.ManageUserRoles);

            (await _kit.Service().AuthorizePermissionChangeAsync(lastManage, archived: true)).Should().BeFalse();
            _kit.Logged("would_remove_last_top_power").Should().BeTrue();
        }

        // ---------- client credentials ----------

        [Fact]
        public async Task AnAdminsCredentialCannotGiveTheTopRole()
        {
            UseTree();
            _kit.WithClient("admin-credential", [Admin], organizationId: Default);
            AccessGrantTestKit.SignInClient("admin-credential", Default);

            (await MayChangeAccessAsync("admin-1", Admin, SuperAdmin)).Should().BeFalse();
        }

        [Fact]
        public async Task ACredentialWithABlankOrganizationReadsAsDefault()
        {
            UseTree();
            _kit.WithClient("legacy-credential", [SuperAdmin], organizationId: string.Empty);
            AccessGrantTestKit.SignInClient("legacy-credential", Default);

            (await MayChangeAccessAsync("user-1", User, Admin)).Should().BeTrue();
        }

        // ---------- access attributes (R10) ----------

        [Fact]
        public async Task TheOwnerMaySetAnyAccessValue()
        {
            UseTree();
            SignIn("owner-1");

            (await MaySetAccessAttributesAsync("user-1", Access("us"))).Should().BeTrue();
        }

        [Theory]
        [InlineData("eu", true)]
        [InlineData("us", false)]
        public async Task AnAdminMaySetOnlyAccessValuesItHolds(string region, bool allowed)
        {
            UseTree();
            SignIn("admin-1");

            (await MaySetAccessAttributesAsync("user-1", Access(region))).Should().Be(allowed);
        }

        [Fact]
        public async Task AMalformedAccessBagIsRefusedEvenForTheOwner()
        {
            UseTree();
            SignIn("owner-1");
            var malformed = new Dictionary<string, object> { [AccessAttributes.Key] = "not-a-map" };

            (await MaySetAccessAttributesAsync("user-1", malformed)).Should().BeFalse();
        }

        // ---------- end to end: POST iam/users/access ----------

        [Fact]
        public async Task UsersAccessRefusesTheSelfGrantFromThePentestAndWritesNothing()
        {
            UseStandaloneRolesWithAnOverPrivilegedUserRole();
            SignIn("user-1");
            var users = new Mock<IUserRepository>();
            users.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((string id) => _kit.FindUser(id)!);

            var result = await CreateUserService(users).UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "user-1",
                Roles = [User, SuperAdmin],
                Permissions = [User, SuperAdmin],
                OrganizationId = Default,
                NotifyUser = false
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey(AccessGrantErrors.GrantNotAllowed);
            users.Verify(r => r.UpdateUserAsync(It.IsAny<User>()), Times.Never);
            _kit.FindUser("user-1")!.Roles[Default].Should().Equal(User);
        }

        [Fact]
        public async Task UsersAccessStillLetsTheOwnerChangeAMembersRoles()
        {
            UseTree();
            SignIn("owner-1");
            var users = new Mock<IUserRepository>();
            users.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((string id) => _kit.FindUser(id)!);
            users.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);

            var result = await CreateUserService(users).UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "user-1",
                Roles = [Admin],
                OrganizationId = Default,
                NotifyUser = false
            });

            result.IsSuccess.Should().BeTrue();
            users.Verify(r => r.UpdateUserAsync(It.Is<User>(u => u.Roles[Default].Contains(Admin))), Times.Once);
        }

        private UserManagementMutationService CreateUserService(Mock<IUserRepository> users)
        {
            var createValidator = new Mock<IValidator<CreateUserRequest>>();
            var updateValidator = new Mock<IValidator<UpdateUserRequest>>();
            var myAccountValidator = new Mock<IValidator<UpdateMyAccountRequest>>();
            createValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateUserRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
            updateValidator.Setup(v => v.Validate(It.IsAny<UpdateUserRequest>())).Returns(new ValidationResult());
            myAccountValidator.Setup(v => v.Validate(It.IsAny<UpdateMyAccountRequest>())).Returns(new ValidationResult());
            var resources = new Mock<IResourceRepository>();
            resources.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = false });

            return new UserManagementMutationService(
                NullLogger<UserManagementMutationService>.Instance, createValidator.Object, updateValidator.Object,
                myAccountValidator.Object, Mock.Of<IIdentityAccessManagementService>(), users.Object, Mock.Of<IMessageClient>(),
                Mock.Of<ICacheClient>(), Mock.Of<ITenants>(), Mock.Of<IUserActivityDispatcher>(), null, resources.Object,
                accessGrant: _kit.Service());
        }
    }
}
