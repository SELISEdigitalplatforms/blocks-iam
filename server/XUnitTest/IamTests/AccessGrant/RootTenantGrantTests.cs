using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Users;
using Microsoft.AspNetCore.Http;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.IamTests.AccessGrant
{
    /// <summary>
    /// The root tenant (Blocks Cloud) has only the <c>default</c> organization, so every signed-in
    /// console user used to be the system user there and no rule applied: any console user could
    /// give themselves the platform admin role. A signed-in user or a client credential calling root
    /// over the API now follows the rules, and only a top user (or top credential) stands in for the
    /// system user. Workers and platform calls are unchanged. Customer projects follow the same rules
    /// since 2026-12-17 (<see cref="ProjectDefaultOrganizationGrantTests"/>), except the console acting
    /// on a project.
    /// </summary>
    /// <remarks>
    /// The tree is the one Blocks Cloud uses: <c>platformadmin</c> at the top, <c>consoleuser</c>
    /// managed by it, both carrying every user and role management permission.
    /// </remarks>
    public sealed class RootTenantGrantTests : IDisposable
    {
        private const string Default = "default";
        private const string Admin = "platformadmin";
        private const string ConsoleUser = "consoleuser";
        private const string Permission = "blocks-iam::iam::mutate-permissions";

        private readonly AccessGrantTestKit _kit = new();

        public RootTenantGrantTests()
        {
            _kit.WithRole(Admin, organizationId: Default)
                .WithRole(ConsoleUser, Admin, Default)
                .WithPermission(UserPermissions.ManageUserRoles, Default, Admin, ConsoleUser)
                .WithPermission(AccessGrantRules.MutateRolesPermission, Default, Admin, ConsoleUser)
                .WithPermission(Permission, Default, Admin, ConsoleUser);

            _kit.WithUser("admin-1", [Admin, ConsoleUser], organizationId: Default);
            _kit.WithUser("admin-2", [Admin, ConsoleUser], organizationId: Default);
            _kit.WithUser("user-1", [ConsoleUser], organizationId: Default);
            _kit.WithUser("user-2", [ConsoleUser], organizationId: Default);
            _kit.WithUser("newcomer", [], organizationId: Default);

            UseRootTenant(true);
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

        private void UseRootTenant(bool isRoot) =>
            _kit.Tenants.Setup(t => t.GetTenantByID(AccessGrantTestKit.Tenant)).Returns(new Tenant
            {
                TenantId = AccessGrantTestKit.Tenant,
                IsRootTenant = isRoot,
                DbConnectionString = string.Empty,
                JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow }
            });

        private static void SignIn(string userId, bool impersonated = false) =>
            AccessGrantTestKit.SignIn(userId, Default, impersonated);

        private Task<bool> MayChangeAccessAsync(string targetId, params string[] roles)
        {
            var target = _kit.FindUser(targetId)!;
            return _kit.Service().AuthorizeCurrentCallerAsync(scope =>
                AccessGrantRules.CheckAccessChange(scope, target, roles, null));
        }

        // ---------- who is a root-tenant user ----------

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // impersonated into the root project
        public void SignedInUserCallingRootOverTheApiIsNotTheSystemUser(bool impersonated)
        {
            SignIn("user-1", impersonated);

            var caller = _kit.Service().CurrentCaller();

            caller.IsSystem.Should().BeFalse();
            caller.IsTenantWideCaller.Should().BeTrue();
            caller.UserId.Should().Be("user-1");
            caller.OrganizationId.Should().Be(Default);
        }

        [Fact]
        public async Task ARealConsoleLoginTokenWithItsOidcClientIdIsARootTenantUser()
        {
            // A console login token carries the OIDC client's client_id next to the user. It is a
            // user, not a client credential, and must not slip back to the system user.
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: AccessGrantTestKit.Tenant, roles: null, userId: "user-1", isAuthenticated: true,
                requestUri: "https://test", organizationId: Default, expireOn: DateTime.UtcNow.AddHours(1),
                email: "a@b.com", permissions: null, userName: "tester", phoneNumber: null, displayName: "T",
                oauthToken: null, originalTenantId: AccessGrantTestKit.Tenant, applicationDomain: "test",
                clientId: "console-oidc-client"));
            var service = _kit.Service();

            var caller = service.CurrentCaller();

            caller.IsSystem.Should().BeFalse();
            caller.IsTenantWideCaller.Should().BeTrue();
            caller.ClientId.Should().BeEmpty();
            (await MayChangeAccessAsync("user-1", ConsoleUser, Admin)).Should().BeFalse();
        }

        [Fact]
        public void AWorkerRebuildingARootUsersContextIsStillTheSystemUser()
        {
            _kit.Http = null;
            SignIn("user-1");

            var caller = _kit.Service().CurrentCaller();

            caller.IsSystem.Should().BeTrue();
            caller.IsTenantWideCaller.Should().BeFalse();
        }

        [Fact]
        public void AWorkerHostWithAnAccessorButNoRequestIsStillTheSystemUser()
        {
            // The accessor is registered in the host but no request is in flight, as in a worker.
            _kit.Http!.HttpContext = null;
            SignIn("user-1");

            _kit.Service().CurrentCaller().IsSystem.Should().BeTrue();
        }

        [Fact]
        public void TheConsoleActingOnACustomerProjectIsStillTheSystemUser()
        {
            UseRootTenant(false);
            SignIn("user-1", impersonated: true);

            var caller = _kit.Service().CurrentCaller();

            caller.IsSystem.Should().BeTrue();
            caller.IsTenantWideCaller.Should().BeFalse();
        }

        [Fact]
        public void AnUnauthenticatedRootCallIsStillTheSystemUser()
        {
            AccessGrantTestKit.SignIn("user-1", Default, authenticated: false);

            _kit.Service().CurrentCaller().IsSystem.Should().BeTrue();
        }

        // ---------- client credentials calling root (pentest 2026-12-16) ----------

        // A console user may always mint a credential carrying a role it holds. As the system user
        // that credential skipped every rule and gave its owner the platform admin role.

        private const string ConsoleCredential = "console-credential";
        private const string AdminCredential = "admin-credential";

        private void SignInConsoleCredential()
        {
            _kit.WithClient(ConsoleCredential, [ConsoleUser], organizationId: Default);
            AccessGrantTestKit.SignInClient(ConsoleCredential, Default);
        }

        private void SignInAdminCredential()
        {
            _kit.WithClient(AdminCredential, [Admin, ConsoleUser], organizationId: Default);
            AccessGrantTestKit.SignInClient(AdminCredential, Default);
        }

        [Fact]
        public void ARootClientCredentialIsNotTheSystemUser()
        {
            AccessGrantTestKit.SignInClient("client-1", Default);

            var caller = _kit.Service().CurrentCaller();

            caller.IsSystem.Should().BeFalse();
            caller.IsTenantWideCaller.Should().BeTrue();
            caller.ClientId.Should().Be("client-1");
            caller.UserId.Should().BeEmpty();
        }

        [Fact]
        public void AWorkerRebuildingARootClientsContextIsStillTheSystemUser()
        {
            _kit.Http = null;
            AccessGrantTestKit.SignInClient("client-1", Default);

            _kit.Service().CurrentCaller().IsSystem.Should().BeTrue();
        }

        [Fact]
        public void ACustomerProjectsDefaultOrganizationClientFollowsTheRulesToo()
        {
            UseRootTenant(false);
            AccessGrantTestKit.SignInClient("client-1", Default);

            var caller = _kit.Service().CurrentCaller();

            caller.IsSystem.Should().BeFalse();
            caller.IsTenantWideCaller.Should().BeTrue();
        }

        [Theory]
        [InlineData("user-1")]   // the credential's own creator, or any console user
        [InlineData("newcomer")] // an account with no roles
        public async Task AConsoleUsersCredentialCannotGiveThePlatformAdminRole(string targetId)
        {
            SignInConsoleCredential();

            (await MayChangeAccessAsync(targetId, ConsoleUser, Admin)).Should().BeFalse();
        }

        [Fact]
        public async Task AConsoleUsersCredentialCannotTakeThePlatformAdminRoleAwayFromAnAdmin()
        {
            SignInConsoleCredential();

            (await MayChangeAccessAsync("admin-1", ConsoleUser)).Should().BeFalse();
        }

        [Fact]
        public async Task AConsoleUsersCredentialLosesTheSystemOnlyActionsAndAccountStatus()
        {
            SignInConsoleCredential();
            var service = _kit.Service();

            (await service.AuthorizeSystemOnlyAsync("permissions/update")).Should().BeFalse();
            (await service.AuthorizeAccountStatusChangeAsync("admin-1")).Should().BeFalse();
            (await service.AuthorizePermissionChangeAsync(StoredPermission(Permission), archived: true)).Should().BeFalse();
        }

        [Fact]
        public async Task GrantScopeDoesNotOfferThePlatformAdminRoleToAConsoleUsersCredential()
        {
            SignInConsoleCredential();

            var response = await _kit.Service().GetGrantScopeAsync();

            response.IsSystemUser.Should().BeFalse();
            response.IsTopUser.Should().BeFalse();
            response.HeldRoles.Should().Equal(ConsoleUser);
            response.AssignableRoles.Should().NotContain(Admin);
        }

        [Fact]
        public async Task AnInactiveRootCredentialHoldsNothing()
        {
            _kit.WithClient(AdminCredential, [Admin, ConsoleUser], organizationId: Default, isActive: false);
            AccessGrantTestKit.SignInClient(AdminCredential, Default);

            (await MayChangeAccessAsync("newcomer", ConsoleUser)).Should().BeFalse();
            (await _kit.Service().AuthorizeSystemOnlyAsync("signup-settings")).Should().BeFalse();
        }

        [Fact]
        public async Task APlatformAdminCredentialKeepsWhatThePlatformAdminMayDo()
        {
            SignInAdminCredential();
            var service = _kit.Service();

            (await MayChangeAccessAsync("user-1", ConsoleUser, Admin)).Should().BeTrue();
            (await service.AuthorizeSystemOnlyAsync("signup-settings")).Should().BeTrue();
            (await service.AuthorizeAccountStatusChangeAsync("user-1")).Should().BeTrue();
            (await service.GetGrantScopeAsync()).IsTopUser.Should().BeTrue();
        }

        [Fact]
        public async Task APlatformAdminCredentialCannotArchiveItsLastManagePermission()
        {
            RemovePermission(AccessGrantRules.MutateRolesPermission);
            SignInAdminCredential();

            (await _kit.Service().AuthorizePermissionChangeAsync(StoredPermission(UserPermissions.ManageUserRoles), archived: true))
                .Should().BeFalse();
            _kit.Logged("would_remove_last_top_power").Should().BeTrue();
            _kit.Repository.Verify(r => r.GetUserAsync(It.IsAny<string>()), Times.Never);
        }

        // ---------- granting the platform admin role ----------

        [Fact]
        public async Task AConsoleUserCannotGiveThemselvesThePlatformAdminRole()
        {
            SignIn("user-1");

            (await MayChangeAccessAsync("user-1", ConsoleUser, Admin)).Should().BeFalse();
            _kit.Logged("cannot_manage_self").Should().BeTrue();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AConsoleUserCannotGiveThePlatformAdminRoleToAnotherConsoleUser(bool impersonated)
        {
            SignIn("user-1", impersonated);

            (await MayChangeAccessAsync("user-2", ConsoleUser, Admin)).Should().BeFalse();
        }

        [Fact]
        public async Task AConsoleUserCannotGiveThePlatformAdminRoleToAnAccountWithNoRoles()
        {
            SignIn("user-1");

            (await MayChangeAccessAsync("newcomer", Admin)).Should().BeFalse();
            _kit.Logged("role_not_below_caller").Should().BeTrue();
        }

        [Fact]
        public async Task AConsoleUserCannotTakeThePlatformAdminRoleAwayFromAnAdmin()
        {
            SignIn("user-1");

            (await MayChangeAccessAsync("admin-1", ConsoleUser)).Should().BeFalse();
        }

        [Fact]
        public async Task ThePlatformAdminGivesThePlatformAdminRoleToAnotherUser()
        {
            SignIn("admin-1", impersonated: true);

            (await MayChangeAccessAsync("user-1", ConsoleUser, Admin)).Should().BeTrue();
        }

        [Fact]
        public async Task ThePlatformAdminCannotRemoveItsOwnPlatformAdminRole()
        {
            SignIn("admin-1", impersonated: true);

            (await MayChangeAccessAsync("admin-1", ConsoleUser)).Should().BeFalse();
            _kit.Logged("cannot_manage_self").Should().BeTrue();
        }

        [Fact]
        public async Task AConsoleUserCannotEditThePlatformAdminRoleOrTheirOwnRole()
        {
            SignIn("user-1");
            var service = _kit.Service();
            var roles = _kit.RolesOf(Default);

            (await service.AuthorizeCurrentCallerAsync(s => AccessGrantRules.CheckEditRole(s, roles.Single(r => r.Slug == Admin)))).Should().BeFalse();
            (await service.AuthorizeCurrentCallerAsync(s => AccessGrantRules.CheckEditRole(s, roles.Single(r => r.Slug == ConsoleUser)))).Should().BeFalse();
        }

        [Fact]
        public async Task GrantScopeShowsThePlatformAdminAsATopUserNotTheSystemUser()
        {
            SignIn("admin-1", impersonated: true);

            var response = await _kit.Service().GetGrantScopeAsync();

            response.IsSystemUser.Should().BeFalse();
            response.IsTopUser.Should().BeTrue();
            response.AssignableRoles.Should().Contain([Admin, ConsoleUser]);
        }

        [Fact]
        public async Task GrantScopeDoesNotOfferThePlatformAdminRoleToAConsoleUser()
        {
            SignIn("user-1");

            var response = await _kit.Service().GetGrantScopeAsync();

            response.IsSystemUser.Should().BeFalse();
            response.IsTopUser.Should().BeFalse();
            response.AssignableRoles.Should().NotContain(Admin);
        }

        // ---------- system-only actions (R6) ----------

        [Theory]
        [InlineData("permissions/create")]
        [InlineData("permissions/update")]
        [InlineData("permissions/delete")]
        [InlineData("signup-settings")]
        [InlineData("login-policy")]
        [InlineData("organizations/config")]
        public async Task ThePlatformAdminKeepsTheSystemOnlyActions(string target)
        {
            SignIn("admin-1", impersonated: true);

            (await _kit.Service().AuthorizeSystemOnlyAsync(target)).Should().BeTrue();
        }

        [Theory]
        [InlineData("permissions/update")]
        [InlineData("signup-settings")]
        [InlineData("login-policy")]
        public async Task AConsoleUserLosesTheSystemOnlyActions(string target)
        {
            SignIn("user-1");

            (await _kit.Service().AuthorizeSystemOnlyAsync(target)).Should().BeFalse();
            _kit.Logged("system_user_only").Should().BeTrue();
        }

        [Fact]
        public async Task APlatformAdminRoleThatIsNotAtTheTopDoesNotGetTheSystemOnlyActions()
        {
            // Bad data: the platform admin role parked under another role is a descendant, not a top user.
            var adminRole = _kit.RolesOf(Default).Single(r => r.Slug == Admin);
            adminRole.ParentRoleSlug = ConsoleUser;
            adminRole.AncestorRoleSlugs = [ConsoleUser];
            SignIn("admin-1", impersonated: true);

            (await _kit.Service().AuthorizeSystemOnlyAsync("permissions/update")).Should().BeFalse();
        }

        [Fact]
        public async Task TheConsoleActingOnAProjectKeepsTheSystemOnlyActions()
        {
            // A project member calling over the API follows the rules since 2026-12-17
            // (ProjectDefaultOrganizationGrantTests); the console acting on the project is unchanged.
            UseRootTenant(false);
            SignIn("user-1", impersonated: true);

            (await _kit.Service().AuthorizeSystemOnlyAsync("signup-settings")).Should().BeTrue();
        }

        // ---------- account status ----------

        [Fact]
        public async Task ThePlatformAdminDeactivatesAnotherUser()
        {
            SignIn("admin-1", impersonated: true);

            (await _kit.Service().AuthorizeAccountStatusChangeAsync("user-1")).Should().BeTrue();
        }

        [Fact]
        public async Task ThePlatformAdminCannotDeactivateItself()
        {
            SignIn("admin-1", impersonated: true);

            (await _kit.Service().AuthorizeAccountStatusChangeAsync("admin-1")).Should().BeFalse();
        }

        [Fact]
        public async Task AConsoleUserCannotDeactivateAnyone()
        {
            SignIn("user-1");

            (await _kit.Service().AuthorizeAccountStatusChangeAsync("admin-1")).Should().BeFalse();
            (await _kit.Service().AuthorizeAccountStatusChangeAsync("user-2")).Should().BeFalse();
        }

        [Fact]
        public async Task TheConsoleActingOnAProjectKeepsAccountStatus()
        {
            UseRootTenant(false);
            SignIn("user-1", impersonated: true);

            (await _kit.Service().AuthorizeAccountStatusChangeAsync("user-2")).Should().BeTrue();
        }

        // ---------- never leave root without a top user ----------

        private void RemovePermission(string resource) =>
            _kit.PermissionsOf(Default).Remove(StoredPermission(resource));

        private Permission StoredPermission(string resource) =>
            _kit.PermissionsOf(Default).Single(p => p.Resource == resource);

        private static Permission Renamed(Permission permission, string resource) => new()
        {
            ItemId = permission.ItemId,
            Resource = resource,
            Name = permission.Name,
            OrganizationId = permission.OrganizationId,
            Roles = permission.Roles.ToList()
        };

        [Fact]
        public async Task ThePlatformAdminCannotArchiveItsLastManagePermission()
        {
            RemovePermission(AccessGrantRules.MutateRolesPermission);
            SignIn("admin-1", impersonated: true);

            (await _kit.Service().AuthorizePermissionChangeAsync(StoredPermission(UserPermissions.ManageUserRoles), archived: true))
                .Should().BeFalse();
            _kit.Logged("would_remove_last_top_power").Should().BeTrue();
        }

        [Fact]
        public async Task ThePlatformAdminCannotRenameItsLastManagePermissionAway()
        {
            RemovePermission(AccessGrantRules.MutateRolesPermission);
            SignIn("admin-1", impersonated: true);
            var renamed = Renamed(StoredPermission(UserPermissions.ManageUserRoles), "blocks-iam::iam::something-else");

            (await _kit.Service().AuthorizePermissionChangeAsync(renamed, archived: false)).Should().BeFalse();
        }

        [Fact]
        public async Task ThePlatformAdminArchivesAManagePermissionWhileAnotherKeepsItAtTheTop()
        {
            SignIn("admin-1", impersonated: true);

            (await _kit.Service().AuthorizePermissionChangeAsync(StoredPermission(UserPermissions.ManageUserRoles), archived: true))
                .Should().BeTrue();
        }

        [Fact]
        public async Task ThePlatformAdminEditsAnOrdinaryPermission()
        {
            SignIn("admin-1", impersonated: true);

            (await _kit.Service().AuthorizePermissionChangeAsync(StoredPermission(Permission), archived: true)).Should().BeTrue();
        }

        [Fact]
        public async Task ThePermissionGuardDoesNothingForTheConsoleActingOnAProject()
        {
            RemovePermission(AccessGrantRules.MutateRolesPermission);
            UseRootTenant(false);
            SignIn("admin-1", impersonated: true);

            (await _kit.Service().AuthorizePermissionChangeAsync(StoredPermission(UserPermissions.ManageUserRoles), archived: true))
                .Should().BeTrue();
            _kit.Repository.Verify(r => r.GetUserAsync(It.IsAny<string>()), Times.Never);
        }
    }
}
