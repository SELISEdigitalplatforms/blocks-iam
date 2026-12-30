using Api.Controllers;
using Authentication.DomainService.Authentication;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Resources;
using Iam.DomainService.Resources.RequestModel;
using Iam.DomainService.Resources.ResponseModel;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Users.ResponseModel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using System.Reflection;

namespace XUnitTest.ApiTests
{
    /// <summary>
    /// Unit tests for <see cref="IamController"/>. Injected services are mocked; each test asserts
    /// the returned result type/value and verifies the delegated call.
    /// </summary>
    public class IamControllerTests : IDisposable
    {
        private const string ActorUserId = "actor-1";

        private readonly Mock<IAccountService> _accountService = new();
        private readonly Mock<IUserManagementQueryService> _userQuery = new();
        private readonly Mock<IUserManagementMutationService> _userMutation = new();
        private readonly Mock<IResourceMutationService> _resourceMutation = new();
        private readonly Mock<IResourceQueryService> _resourceQuery = new();
        private readonly Mock<IAuthenticationService> _authService = new();
        private readonly Mock<IOrganizationNameResolver> _organizationNameResolver = new();

        public IamControllerTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: ActorUserId, impersonated: false,
                isAuthenticated: true, requestUri: "https://test/iam", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private IamController CreateController()
        {
            var controller = new IamController(
                _accountService.Object,
                _resourceMutation.Object,
                _resourceQuery.Object,
                _userQuery.Object,
                _userMutation.Object,
                _authService.Object,
                _organizationNameResolver.Object);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            };
            return controller;
        }

        // ---------- Permissions ----------

        [Fact]
        public async Task CreatePermission_Success_ReturnsOk()
        {
            _resourceMutation.Setup(s => s.CreatePermissionAsync(It.IsAny<CreatePermissionRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            var result = await CreateController().CreatePermission(new CreatePermissionRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task CreatePermission_Failure_ReturnsBadRequest()
        {
            _resourceMutation.Setup(s => s.CreatePermissionAsync(It.IsAny<CreatePermissionRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false });

            var result = await CreateController().CreatePermission(new CreatePermissionRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task UpdatePermission_Success_SetsItemIdAndReturnsOk()
        {
            _resourceMutation.Setup(s => s.UpdatePermissionAsync("p-1", It.Is<UpdatePermissionRequest>(c => c.ItemId == "p-1")))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            var result = await CreateController().UpdatePermission("p-1", new UpdatePermissionRequest());

            result.Should().BeOfType<OkObjectResult>();
            _resourceMutation.Verify(s => s.UpdatePermissionAsync("p-1", It.Is<UpdatePermissionRequest>(c => c.ItemId == "p-1")), Times.Once);
        }

        [Fact]
        public async Task UpdatePermission_Failure_ReturnsBadRequest()
        {
            _resourceMutation.Setup(s => s.UpdatePermissionAsync(It.IsAny<string>(), It.IsAny<UpdatePermissionRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false });

            var result = await CreateController().UpdatePermission("p-1", new UpdatePermissionRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task ArchivePermission_Success_ReturnsOk()
        {
            _resourceMutation.Setup(s => s.ArchivePermissionAsync("p-1"))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "p-1" });

            var result = await CreateController().ArchivePermission("p-1");

            result.Should().BeOfType<OkObjectResult>();
            _resourceMutation.Verify(s => s.ArchivePermissionAsync("p-1"), Times.Once);
        }

        [Fact]
        public async Task ArchivePermission_Failure_ReturnsBadRequest()
        {
            _resourceMutation.Setup(s => s.ArchivePermissionAsync(It.IsAny<string>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false });

            var result = await CreateController().ArchivePermission("p-1");

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        /// <summary>
        /// Covers C7. Calling the action directly never exercises routing or authorization, so the
        /// two things that actually define this endpoint -- the permission string it is guarded by
        /// and the verb/template it answers on -- are asserted by reflection instead.
        /// </summary>
        [Fact]
        public void ArchivePermission_IsGuardedByMutatePermissionsOnDeleteRoute()
        {
            var method = typeof(IamController).GetMethod(nameof(IamController.ArchivePermission));
            method.Should().NotBeNull();

            var guard = method!.GetCustomAttribute<ProtectedEndPointAttribute>();
            guard.Should().NotBeNull("the archive route must be protected by the same permission as create/update");
            guard!.ResourceName.Should().Be("blocks-iam::iam::mutate-permissions");

            var route = method.GetCustomAttribute<HttpDeleteAttribute>();
            route.Should().NotBeNull("the spec defines the archive route as DELETE");
            route!.Template.Should().Be("permissions/{id}");
        }

        [Fact]
        public void ArchivePermission_UsesTheSamePermissionStringAsCreateAndUpdate()
        {
            static string? PermissionOf(string methodName) =>
                typeof(IamController).GetMethod(methodName)!
                    .GetCustomAttribute<ProtectedEndPointAttribute>()?.ResourceName;

            PermissionOf(nameof(IamController.ArchivePermission))
                .Should().Be(PermissionOf(nameof(IamController.CreatePermission)))
                .And.Be(PermissionOf(nameof(IamController.UpdatePermission)));
        }

        /// <summary>
        /// The consent flag is a defaulted query parameter, so an existing client that omits it
        /// keeps exactly today's behavior. Asserted by reflection because binding is the whole
        /// contract here: a flag bound from the body instead would change the request shape for
        /// every caller.
        /// </summary>
        [Theory]
        [InlineData(nameof(IamController.ArchiveRole))]
        [InlineData(nameof(IamController.ArchivePermission))]
        public void Archive_TakesConsentAsAnOptionalQueryParameterDefaultingToFalse(string methodName)
        {
            var parameter = typeof(IamController).GetMethod(methodName)!
                .GetParameters().SingleOrDefault(p => p.Name == "confirmRevokeFromUsers");

            parameter.Should().NotBeNull("archive must accept explicit consent");
            parameter!.ParameterType.Should().Be(typeof(bool));
            parameter.HasDefaultValue.Should().BeTrue();
            parameter.DefaultValue.Should().Be(false, "omitting the flag must preserve the pre-consent behavior");
            parameter.GetCustomAttribute<FromQueryAttribute>()
                .Should().NotBeNull("the flag is a query parameter, not a body field");
        }

        [Fact]
        public async Task ArchiveRole_ForwardsConsentToTheService()
        {
            _resourceMutation.Setup(s => s.ArchiveRoleAsync("r-1", true))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "r-1" });

            await CreateController().ArchiveRole("r-1", confirmRevokeFromUsers: true);

            _resourceMutation.Verify(s => s.ArchiveRoleAsync("r-1", true), Times.Once);
        }

        [Fact]
        public async Task ArchivePermission_ForwardsConsentToTheService()
        {
            _resourceMutation.Setup(s => s.ArchivePermissionAsync("p-1", true))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "p-1" });

            await CreateController().ArchivePermission("p-1", confirmRevokeFromUsers: true);

            _resourceMutation.Verify(s => s.ArchivePermissionAsync("p-1", true), Times.Once);
        }

        /// <summary>
        /// The impact preview discloses counts about roles and permissions, so it must be guarded
        /// by the same READ permission as the corresponding get endpoint -- not by the mutate one,
        /// which would deny it to callers who are allowed to see the resource, and not by nothing,
        /// which would leak organization and user counts to any authenticated caller.
        /// </summary>
        [Theory]
        [InlineData(nameof(IamController.GetRoleArchiveImpact), nameof(IamController.GetRole), "blocks-iam::iam::roles", "roles/{id}/archive-impact")]
        [InlineData(nameof(IamController.GetPermissionArchiveImpact), nameof(IamController.GetPermission), "blocks-iam::iam::permissions", "permissions/{id}/archive-impact")]
        public void ArchiveImpact_IsGuardedByTheSameReadPermissionOnGetRoute(
            string methodName, string readMethodName, string expectedPermission, string expectedTemplate)
        {
            var method = typeof(IamController).GetMethod(methodName);
            method.Should().NotBeNull();

            var guard = method!.GetCustomAttribute<ProtectedEndPointAttribute>();
            guard.Should().NotBeNull("the impact preview discloses counts and must be protected");
            guard!.ResourceName.Should().Be(expectedPermission);

            // Same string as the plain read endpoint: no new permission resource is introduced,
            // so nothing has to be seeded or propagated for this to work.
            typeof(IamController).GetMethod(readMethodName)!
                .GetCustomAttribute<ProtectedEndPointAttribute>()!.ResourceName
                .Should().Be(expectedPermission);

            var route = method.GetCustomAttribute<HttpGetAttribute>();
            route.Should().NotBeNull("the impact preview is a read");
            route!.Template.Should().Be(expectedTemplate);
        }

        [Fact]
        public async Task ArchiveRole_Success_ReturnsOk()
        {
            _resourceMutation.Setup(s => s.ArchiveRoleAsync("r-1"))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "r-1" });

            var result = await CreateController().ArchiveRole("r-1");

            result.Should().BeOfType<OkObjectResult>();
            _resourceMutation.Verify(s => s.ArchiveRoleAsync("r-1"), Times.Once);
        }

        [Fact]
        public async Task ArchiveRole_Failure_ReturnsBadRequest()
        {
            _resourceMutation.Setup(s => s.ArchiveRoleAsync(It.IsAny<string>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false });

            var result = await CreateController().ArchiveRole("r-1");

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        /// <summary>
        /// Covers C8. Invoking the action directly exercises neither routing nor authorization, so
        /// the permission string and the verb/template are asserted by reflection instead — the
        /// same pair used for ArchivePermission.
        /// </summary>
        [Fact]
        public void ArchiveRole_IsGuardedByMutateRolesOnDeleteRoute()
        {
            var method = typeof(IamController).GetMethod(nameof(IamController.ArchiveRole));
            method.Should().NotBeNull();

            var guard = method!.GetCustomAttribute<ProtectedEndPointAttribute>();
            guard.Should().NotBeNull("the archive route must be protected by the same permission as create/update");
            guard!.ResourceName.Should().Be("blocks-iam::iam::mutate-roles");

            var route = method.GetCustomAttribute<HttpDeleteAttribute>();
            route.Should().NotBeNull("the spec defines the archive route as DELETE");
            route!.Template.Should().Be("roles/{id}");
        }

        [Fact]
        public void ArchiveRole_UsesTheSamePermissionStringAsCreateAndUpdate()
        {
            static string? PermissionOf(string methodName) =>
                typeof(IamController).GetMethod(methodName)!
                    .GetCustomAttribute<ProtectedEndPointAttribute>()?.ResourceName;

            PermissionOf(nameof(IamController.ArchiveRole))
                .Should().Be(PermissionOf(nameof(IamController.CreateRole)))
                .And.Be(PermissionOf(nameof(IamController.UpdateRole)));
        }

        [Fact]
        public async Task GetPermissions_DelegatesToQueryService()
        {
            var response = new GetPermissionsResponse();
            _resourceQuery.Setup(s => s.GetPermissionsAsync(It.IsAny<GetPermissionsRequest>())).ReturnsAsync(response);

            var result = await CreateController().GetPermissions(new GetPermissionsRequest());

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetPermission_DelegatesToQueryService()
        {
            var response = new GetPermissionResponse();
            _resourceQuery.Setup(s => s.GetPermissionAsync("p-1")).ReturnsAsync(response);

            var result = await CreateController().GetPermission("p-1");

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetPermissionsGroupBySeverity_DelegatesToQueryService()
        {
            var response = new List<PermissionGroupBySeverityResponse>();
            _resourceQuery.Setup(s => s.GetPermissionsGroupBySeverityAsync()).ReturnsAsync(response);

            var result = await CreateController().GetPermissionsGroupBySeverity();

            result.Should().BeSameAs(response);
        }

        // ---------- Roles ----------

        [Fact]
        public async Task CreateRole_Success_ReturnsOk()
        {
            _resourceMutation.Setup(s => s.CreateRoleAsync(It.IsAny<CreateRoleRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            var result = await CreateController().CreateRole(new CreateRoleRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task CreateRole_Failure_ReturnsBadRequest()
        {
            _resourceMutation.Setup(s => s.CreateRoleAsync(It.IsAny<CreateRoleRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false });

            var result = await CreateController().CreateRole(new CreateRoleRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task UpdateRole_Success_ReturnsOk()
        {
            _resourceMutation.Setup(s => s.UpdateRoleAsync(It.IsAny<UpdateRoleRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            var result = await CreateController().UpdateRole(new UpdateRoleRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task GetRoles_DelegatesToQueryService()
        {
            var response = new GetRolesResponse();
            _resourceQuery.Setup(s => s.GetRolesAsync(It.IsAny<GetRolesRequest>())).ReturnsAsync(response);

            var result = await CreateController().GetRoles(new GetRolesRequest());

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetRole_DelegatesToQueryService()
        {
            var response = new GetRoleResponse();
            _resourceQuery.Setup(s => s.GetRoleAsync("r-1")).ReturnsAsync(response);

            var result = await CreateController().GetRole("r-1");

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task SetRoles_Success_ReturnsOk()
        {
            _resourceMutation.Setup(s => s.SetRolesAsync(It.IsAny<SetRolesRequest>()))
                .ReturnsAsync(new SetRolesResponse { Success = true });

            var result = await CreateController().AssignRolePermissions(new SetRolesRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task SetRoles_Failure_ReturnsBadRequest()
        {
            _resourceMutation.Setup(s => s.SetRolesAsync(It.IsAny<SetRolesRequest>()))
                .ReturnsAsync(new SetRolesResponse { Success = false });

            var result = await CreateController().AssignRolePermissions(new SetRolesRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task GetAssignableRoles_DelegatesToQueryService()
        {
            var response = new GetAssignableRolesResponse();
            _resourceQuery.Setup(s => s.GetAssignableRolesAsync()).ReturnsAsync(response);

            var result = await CreateController().GetAssignableRoles();

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetResourceGroups_DelegatesToQueryService()
        {
            var response = new List<GetResourceGroupResponse>();
            _resourceQuery.Setup(s => s.GetResourceGroupsAsync()).ReturnsAsync(response);

            var result = await CreateController().GetResourceGroups();

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetFeResourceFeatures_DelegatesToQueryService()
        {
            var response = new List<GetFeResourceFeatureResponse>();
            _resourceQuery.Setup(s => s.GetFeResourceFeaturesAsync(It.IsAny<GetFeResourceFeatureRequest>())).ReturnsAsync(response);

            var result = await CreateController().GetFeResourceFeatures(new GetFeResourceFeatureRequest());

            result.Should().BeSameAs(response);
        }

        // ---------- Users ----------

        [Fact]
        public async Task Create_Success_ReturnsOk()
        {
            _userMutation.Setup(s => s.CreateUserByAdminAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            var result = await CreateController().CreateUser(new CreateUserRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task Create_Failure_ReturnsBadRequest()
        {
            _userMutation.Setup(s => s.CreateUserByAdminAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false });

            var result = await CreateController().CreateUser(new CreateUserRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task Create_ForwardsMailFlagsUntouched()
        {
            _userMutation.Setup(s => s.CreateUserByAdminAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            await CreateController().CreateUser(new CreateUserRequest { SendMail = false, NotifyUser = false });

            _userMutation.Verify(s => s.CreateUserByAdminAsync(
                It.Is<CreateUserRequest>(c => !c.SendMail && !c.NotifyUser)), Times.Once);
        }

        /// <summary>
        /// Every user-management endpoint has its own permission; mutate-users guards none of them.
        /// </summary>
        [Theory]
        [InlineData(nameof(IamController.CreateUser), UserPermissions.CreateUsers)]
        [InlineData(nameof(IamController.UpdateUser), UserPermissions.UpdateUserProfiles)]
        [InlineData(nameof(IamController.UpdateUserAccessControl), UserPermissions.ManageUserRoles)]
        [InlineData(nameof(IamController.PreviewBulkRoleChange), UserPermissions.ManageUserRoles)]
        [InlineData(nameof(IamController.SubmitBulkRoleChange), UserPermissions.ManageUserRoles)]
        [InlineData(nameof(IamController.RevokeUserAccessControl), UserPermissions.RevokeUserAccess)]
        [InlineData(nameof(IamController.DeactivateUser), UserPermissions.DeactivateUsers)]
        [InlineData(nameof(IamController.ActivateUser), UserPermissions.ActivateUsers)]
        public void UserEndpoints_AreGuardedByTheirOwnPermission(string methodName, string expectedPermission)
        {
            var guard = typeof(IamController).GetMethod(methodName)!.GetCustomAttribute<ProtectedEndPointAttribute>();

            guard.Should().NotBeNull();
            guard!.ResourceName.Should().Be(expectedPermission);
        }

        [Fact]
        public void NoIamEndpoint_IsGuardedByMutateUsersAnyMore()
        {
            typeof(IamController).GetMethods()
                .Select(m => m.GetCustomAttribute<ProtectedEndPointAttribute>()?.ResourceName)
                .Should().NotContain(AccessGrantRules.MutateUsersPermission);
        }

        [Fact]
        public async Task UpdateUserAccessControl_ForwardsNotifyUserUntouched()
        {
            _userMutation.Setup(s => s.UpdateUserAccessControlByAdminAsync(It.IsAny<UpdateUserAccessControlRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            await CreateController().UpdateUserAccessControl(
                new UpdateUserAccessControlRequest { UserId = "u-1", NotifyUser = false });

            _userMutation.Verify(s => s.UpdateUserAccessControlByAdminAsync(
                It.Is<UpdateUserAccessControlRequest>(c => !c.NotifyUser)), Times.Once);
        }

        [Fact]
        public async Task RevokeUserAccessControl_ForwardsNotifyUserUntouched()
        {
            _userMutation.Setup(s => s.RevokeUserAccessControlAsync(It.IsAny<RevokeUserAccessControlRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            await CreateController().RevokeUserAccessControl(
                new RevokeUserAccessControlRequest { UserId = "u-1", NotifyUser = false });

            _userMutation.Verify(s => s.RevokeUserAccessControlAsync(
                It.Is<RevokeUserAccessControlRequest>(c => !c.NotifyUser)), Times.Once);
        }

        [Fact]
        public async Task Update_Success_SetsItemIdAndReturnsOk()
        {
            _userMutation.Setup(s => s.UpdateUserAsync(It.Is<UpdateUserRequest>(c => c.ItemId == "u-1")))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            var result = await CreateController().UpdateUser("u-1", new UpdateUserRequest());

            result.Should().BeOfType<OkObjectResult>();
            _userMutation.Verify(s => s.UpdateUserAsync(It.Is<UpdateUserRequest>(c => c.ItemId == "u-1")), Times.Once);
        }

        [Fact]
        public async Task Deactivate_Success_ReturnsOk()
        {
            _userMutation.Setup(s => s.DeactivateUserAsync(It.IsAny<DeactivateUserRequest>()))
                .ReturnsAsync(new BaseResponse { IsSuccess = true });

            var result = await CreateController().DeactivateUser(new DeactivateUserRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task Deactivate_Failure_ReturnsBadRequest()
        {
            _userMutation.Setup(s => s.DeactivateUserAsync(It.IsAny<DeactivateUserRequest>()))
                .ReturnsAsync(new BaseResponse { IsSuccess = false });

            var result = await CreateController().DeactivateUser(new DeactivateUserRequest());

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task Activate_Success_ReturnsOk()
        {
            _userMutation.Setup(s => s.ActivateUserAsync(It.IsAny<ActivateUserByAdminRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            var result = await CreateController().ActivateUser(new ActivateUserByAdminRequest { UserId = "u-1", Reason = "test" });

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task GetUsers_DelegatesToQueryService()
        {
            var response = new GetUsersResponse();
            _userQuery.Setup(s => s.GetUsersAsync(It.IsAny<GetUsersRequest>())).ReturnsAsync(response);

            var result = await CreateController().GetUsers(new GetUsersRequest());

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetUser_DelegatesToQueryService()
        {
            var response = new GetUserResponse();
            _userQuery.Setup(s => s.GetUserAsync("u-1", "org-1")).ReturnsAsync(response);

            var result = await CreateController().GetUser("u-1", "org-1");

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetMyAccount_DelegatesToQueryService()
        {
            var response = new GetUserResponse();
            _userQuery.Setup(s => s.GetAccountAsync()).ReturnsAsync(response);

            var result = await CreateController().GetMyAccount();

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task UpdateMyAccount_Success_RoutesToSelfServiceAndReturnsOk()
        {
            // The controller no longer copies an ItemId onto the command: UpdateMyAccountRequest has
            // no such field, so the subject can only come from the authenticated context.
            _userMutation.Setup(s => s.UpdateMyAccountAsync(It.IsAny<UpdateMyAccountRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            var result = await CreateController().UpdateMyAccount(new UpdateMyAccountRequest());

            result.Should().BeOfType<OkObjectResult>();
            _userMutation.Verify(s => s.UpdateMyAccountAsync(It.IsAny<UpdateMyAccountRequest>()), Times.Once);
            _userMutation.Verify(s => s.UpdateUserAsync(It.IsAny<UpdateUserRequest>()), Times.Never);
        }

        [Fact]
        public async Task UpdateUserAccessControl_Success_ReturnsOk()
        {
            _userMutation.Setup(s => s.UpdateUserAccessControlByAdminAsync(It.IsAny<UpdateUserAccessControlRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true });

            var result = await CreateController().UpdateUserAccessControl(new UpdateUserAccessControlRequest { UserId = "u-1" });

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task PreviewBulkRoleChange_Success_ReturnsOk()
        {
            _userMutation.Setup(s => s.PreviewBulkRoleChangeAsync(It.IsAny<BulkRoleChangeRequest>()))
                .ReturnsAsync(new BulkRoleChangePreviewResponse
                {
                    IsSuccess = true,
                    MatchedCount = 312,
                    AffectedCount = 309,
                    UnchangedCount = 3
                });

            var result = await CreateController().PreviewBulkRoleChange(new BulkRoleChangeRequest
            {
                OrganizationId = "org_acme",
                AddRoles = ["viewer"],
                Target = new BulkRoleTarget { UserIds = ["u-1"] }
            });

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task PreviewBulkRoleChange_ValidationErrors_ReturnsBadRequest()
        {
            _userMutation.Setup(s => s.PreviewBulkRoleChangeAsync(It.IsAny<BulkRoleChangeRequest>()))
                .ReturnsAsync(new BulkRoleChangePreviewResponse
                {
                    Errors = new Dictionary<string, string> { { "Target", "Exactly one of userIds or filter is required" } }
                });

            var result = await CreateController().PreviewBulkRoleChange(new BulkRoleChangeRequest { OrganizationId = "org_acme" });

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task SubmitBulkRoleChange_Success_ReturnsAcceptedNotOk()
        {
            // 202 is the only place the contract can say "this has not happened yet" -- the write is
            // queued to a worker that reports nothing back, and the console's copy depends on that
            // distinction being real.
            _userMutation.Setup(s => s.SubmitBulkRoleChangeAsync(It.IsAny<BulkRoleChangeRequest>()))
                .ReturnsAsync(new BulkRoleChangeSubmitResponse { IsSuccess = true, BatchId = "b_1", MatchedCount = 312 });

            var result = await CreateController().SubmitBulkRoleChange(new BulkRoleChangeRequest
            {
                OrganizationId = "org_acme",
                AddRoles = ["viewer"],
                Target = new BulkRoleTarget { UserIds = ["u-1"] }
            });

            result.Should().BeOfType<AcceptedResult>();
        }

        [Fact]
        public async Task SubmitBulkRoleChange_ValidationErrors_ReturnsBadRequest()
        {
            _userMutation.Setup(s => s.SubmitBulkRoleChangeAsync(It.IsAny<BulkRoleChangeRequest>()))
                .ReturnsAsync(new BulkRoleChangeSubmitResponse
                {
                    Errors = new Dictionary<string, string> { { "Roles", "At least one role to add or remove is required" } }
                });

            var result = await CreateController().SubmitBulkRoleChange(new BulkRoleChangeRequest { OrganizationId = "org_acme" });

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task RevokeUserAccessControl_Failure_ReturnsBadRequest()
        {
            _userMutation.Setup(s => s.RevokeUserAccessControlAsync(It.IsAny<RevokeUserAccessControlRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false });

            var result = await CreateController().RevokeUserAccessControl(new RevokeUserAccessControlRequest { UserId = "u-1" });

            result.Should().BeOfType<BadRequestObjectResult>();
        }


        // ---------- Organizations ----------

        [Fact]
        public async Task IsOrganizationNameAvailable_FreeName_ReturnsAvailableWithNoSuggestions()
        {
            _organizationNameResolver.Setup(r => r.CheckAvailabilityAsync("Acme", It.IsAny<int>()))
                .ReturnsAsync(new OrganizationNameAvailability { MultiOrgEnabled = true, IsAvailable = true });

            var result = await CreateController().IsOrganizationNameAvailable(
                new IsOrganizationNameAvailableRequest { Name = "Acme" });

            var payload = result.Should().BeOfType<OkObjectResult>().Subject
                .Value.Should().BeOfType<IsOrganizationNameAvailableResponse>().Subject;

            payload.IsSuccess.Should().BeTrue();
            payload.IsAvailable.Should().BeTrue();
            payload.Suggestions.Should().BeEmpty();
        }

        [Fact]
        public async Task IsOrganizationNameAvailable_TakenName_ReturnsSuggestions()
        {
            _organizationNameResolver.Setup(r => r.CheckAvailabilityAsync("Acme", It.IsAny<int>()))
                .ReturnsAsync(new OrganizationNameAvailability
                {
                    MultiOrgEnabled = true,
                    IsAvailable = false,
                    Suggestions = new List<string> { "Acme 4821", "Acme 7204" }
                });

            var result = await CreateController().IsOrganizationNameAvailable(
                new IsOrganizationNameAvailableRequest { Name = "Acme" });

            var payload = result.Should().BeOfType<OkObjectResult>().Subject
                .Value.Should().BeOfType<IsOrganizationNameAvailableResponse>().Subject;

            payload.IsAvailable.Should().BeFalse();
            payload.Suggestions.Should().Equal("Acme 4821", "Acme 7204");
        }

        [Fact]
        public async Task IsOrganizationNameAvailable_ReportsWhetherTheTenantEnforcesUniqueness()
        {
            _organizationNameResolver.Setup(r => r.CheckAvailabilityAsync("Acme", It.IsAny<int>()))
                .ReturnsAsync(new OrganizationNameAvailability
                {
                    MultiOrgEnabled = true,
                    UniquenessEnforced = false,
                    IsAvailable = true
                });

            var result = await CreateController().IsOrganizationNameAvailable(
                new IsOrganizationNameAvailableRequest { Name = "Acme" });

            var payload = result.Should().BeOfType<OkObjectResult>().Subject
                .Value.Should().BeOfType<IsOrganizationNameAvailableResponse>().Subject;

            payload.IsAvailable.Should().BeTrue();
            payload.IsUniquenessEnforced.Should().BeFalse(
                "a caller must be able to tell 'free' from 'no uniqueness rule applies here'");
        }

        [Fact]
        public async Task IsOrganizationNameAvailable_MultiOrgDisabled_RefusesToAnswer()
        {
            _organizationNameResolver.Setup(r => r.CheckAvailabilityAsync(It.IsAny<string>(), It.IsAny<int>()))
                .ReturnsAsync(new OrganizationNameAvailability { MultiOrgEnabled = false });

            var result = await CreateController().IsOrganizationNameAvailable(
                new IsOrganizationNameAvailableRequest { Name = "Acme" });

            var payload = result.Should().BeOfType<BadRequestObjectResult>().Subject
                .Value.Should().BeOfType<IsOrganizationNameAvailableResponse>().Subject;

            payload.IsSuccess.Should().BeFalse();
            payload.Errors.Should().ContainKey("multi_org_disabled");
            payload.Suggestions.Should().BeEmpty();
        }

        [Fact]
        public async Task CreateOrganization_DelegatesToMutationService()
        {
            var response = new BaseMutationResponse { ItemId = "org-1" };
            _resourceMutation.Setup(s => s.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string>()))
                .ReturnsAsync(response);

            var result = await CreateController().CreateOrganization(new CreateOrganizationRequest { Name = "Acme" });

            result.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task UpdateOrganization_DelegatesToMutationService()
        {
            var response = new BaseResponse { IsSuccess = true };
            _resourceMutation.Setup(s => s.UpdateOrganizationAsync("org-1", It.IsAny<SaveOrganizationRequest>()))
                .ReturnsAsync(response);

            var result = await CreateController().UpdateOrganization("org-1", new SaveOrganizationRequest());

            result.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task UnknownRoleOrPermission_Is400_OnTheEndpointsThatAnswerOtherFailuresWith200()
        {
            var unknown = new Dictionary<string, string> { ["DefaultRoleForMembers"] = "Unknown role: ghost" };
            _resourceMutation.Setup(s => s.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string>()))
                .ReturnsAsync(new BaseMutationResponse { Errors = unknown });
            _resourceMutation.Setup(s => s.UpdateOrganizationAsync("org-1", It.IsAny<SaveOrganizationRequest>()))
                .ReturnsAsync(new BaseResponse { Errors = unknown });
            _accountService.Setup(s => s.SaveSignUpSettingAsync(It.IsAny<SaveSignUpSettingRequest>()))
                .ReturnsAsync(new SaveSignUpSettingResponse { Errors = unknown });
            var controller = CreateController();

            (await controller.CreateOrganization(new CreateOrganizationRequest { Name = "Acme" })).Result.Should().BeOfType<BadRequestObjectResult>();
            (await controller.UpdateOrganization("org-1", new SaveOrganizationRequest())).Result.Should().BeOfType<BadRequestObjectResult>();
            (await controller.SaveSignUpSetting(new SaveSignUpSettingRequest())).Result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task UpdateOrganization_OtherFailures_KeepAnsweringInTheBody()
        {
            var response = new BaseResponse { Errors = new Dictionary<string, string> { ["not_found"] = "Organization not found" } };
            _resourceMutation.Setup(s => s.UpdateOrganizationAsync("org-1", It.IsAny<SaveOrganizationRequest>())).ReturnsAsync(response);

            (await CreateController().UpdateOrganization("org-1", new SaveOrganizationRequest())).Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task UnknownRoleOrPermission_Is400_OnUsersRolesAndPermissions()
        {
            var unknown = new Dictionary<string, string> { ["Roles"] = "Unknown role: ghost" };
            _userMutation.Setup(s => s.CreateUserByAdminAsync(It.IsAny<CreateUserRequest>())).ReturnsAsync(new BaseMutationResponse { Errors = unknown });
            _userMutation.Setup(s => s.UpdateUserAccessControlByAdminAsync(It.IsAny<UpdateUserAccessControlRequest>())).ReturnsAsync(new BaseMutationResponse { Errors = unknown });
            _userMutation.Setup(s => s.PreviewBulkRoleChangeAsync(It.IsAny<BulkRoleChangeRequest>())).ReturnsAsync(new BulkRoleChangePreviewResponse { Errors = unknown });
            _userMutation.Setup(s => s.SubmitBulkRoleChangeAsync(It.IsAny<BulkRoleChangeRequest>())).ReturnsAsync(new BulkRoleChangeSubmitResponse { Errors = unknown });
            _resourceMutation.Setup(s => s.SetRolesAsync(It.IsAny<SetRolesRequest>())).ReturnsAsync(new SetRolesResponse { Errors = unknown });
            _resourceMutation.Setup(s => s.CreatePermissionAsync(It.IsAny<CreatePermissionRequest>())).ReturnsAsync(new BaseMutationResponse { Errors = unknown });
            _resourceMutation.Setup(s => s.UpdatePermissionAsync("p1", It.IsAny<UpdatePermissionRequest>())).ReturnsAsync(new BaseMutationResponse { Errors = unknown });
            var controller = CreateController();

            var answers = new[]
            {
                await controller.CreateUser(new CreateUserRequest()),
                await controller.UpdateUserAccessControl(new UpdateUserAccessControlRequest { UserId = "u-1" }),
                await controller.PreviewBulkRoleChange(new BulkRoleChangeRequest()),
                await controller.SubmitBulkRoleChange(new BulkRoleChangeRequest()),
                await controller.AssignRolePermissions(new SetRolesRequest { Slug = "r" }),
                await controller.CreatePermission(new CreatePermissionRequest()),
                await controller.UpdatePermission("p1", new UpdatePermissionRequest())
            };

            answers.Should().AllBeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task GetOrganizations_DelegatesToMutationService()
        {
            var response = new GetOrganizationsResponse();
            _resourceMutation.Setup(s => s.GetOrganizationsAsync(It.IsAny<GetOrganizationsRequest>())).ReturnsAsync(response);

            var result = await CreateController().GetOrganizations(new GetOrganizationsRequest());

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetOrganization_DelegatesToMutationService()
        {
            var response = new GetOrganizationResponse();
            _resourceMutation.Setup(s => s.GetOrganizationAsync("org-1")).ReturnsAsync(response);

            var result = await CreateController().GetOrganization("org-1");

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetMyOrganization_DelegatesToMutationService()
        {
            var response = new GetMyOrganizationsResponse();
            _resourceMutation.Setup(s => s.GetMyOrganizationAsync()).ReturnsAsync(response);

            var result = await CreateController().GetMyOrganization();

            result.Should().BeSameAs(response);
        }

        // ---------- Config ----------

        [Fact]
        public async Task SaveOrganizationConfig_DelegatesToMutationService()
        {
            var response = new BaseResponse { IsSuccess = true };
            _resourceMutation.Setup(s => s.SaveOrganizationConfigAsync(It.IsAny<SaveOrganizationConfigRequest>())).ReturnsAsync(response);

            var result = await CreateController().SaveOrganizationConfig(new SaveOrganizationConfigRequest());

            result.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetOrganizationConfig_DelegatesToMutationService()
        {
            var response = new Dictionary<string, object> { { "k", "v" } };
            _resourceMutation.Setup(s => s.GetOrganizationConfigAsync()).ReturnsAsync(response);

            var result = await CreateController().GetOrganizationConfig();

            result.Should().BeSameAs(response);
        }

        [Fact]
        public async Task SaveSignUpSetting_DelegatesToAccountService()
        {
            var response = new SaveSignUpSettingResponse();
            _accountService.Setup(s => s.SaveSignUpSettingAsync(It.IsAny<SaveSignUpSettingRequest>())).ReturnsAsync(response);

            var result = await CreateController().SaveSignUpSetting(new SaveSignUpSettingRequest());

            result.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task GetSignUpSetting_NoPrincipal_DelegatesToAccountService()
        {
            _authService.Setup(s => s.GetPrincipalFromTokenAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), false))
                .ReturnsAsync((System.Security.Claims.ClaimsPrincipal)null);
            var response = new Dictionary<string, object> { { "signup", true } };
            _accountService.Setup(s => s.GetSignUpSettingAsync()).ReturnsAsync(response);

            var result = await CreateController().GetSignUpSetting();

            result.Should().BeSameAs(response);
        }

        // ---------------------------------------------------------------------------------
        // Portal reads are split from the anonymous ones: without a valid token the anonymous
        // routes answer for the X-Blocks-Key (root) tenant, so the portal reads through routes
        // that 401 instead. The anonymous routes stay exactly as they are for OIDC login/signup.
        // ---------------------------------------------------------------------------------

        [Fact]
        public void GetAdminOrganizationConfig_RequiresSignInButNoExtraPermission()
        {
            var method = typeof(IamController).GetMethod(nameof(IamController.GetAdminOrganizationConfig))!;

            method.GetCustomAttribute<HttpGetAttribute>()!.Template.Should().Be("organizations/config/admin");
            method.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Should().NotBeNull();
            method.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>().Should().BeNull();
            // Read by the users, roles, invite and credential screens, not only settings, so a
            // settings permission here would lock those screens out.
            method.GetCustomAttribute<ProtectedEndPointAttribute>().Should().BeNull();
        }

        [Fact]
        public void GetAdminSignUpSetting_ReusesTheSavePermission()
        {
            var method = typeof(IamController).GetMethod(nameof(IamController.GetAdminSignUpSetting))!;

            method.GetCustomAttribute<HttpGetAttribute>()!.Template.Should().Be("signup-settings/admin");
            method.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>().Should().BeNull();
            method.GetCustomAttribute<ProtectedEndPointAttribute>()!.ResourceName
                .Should().Be("blocks-iam::iam::mutate-tenant-configs");
        }

        [Theory]
        [InlineData(nameof(IamController.GetOrganizationConfig), "organizations/config")]
        [InlineData(nameof(IamController.GetSignUpSetting), "signup-settings")]
        public void AnonymousConfigReads_StayAnonymousForOidcLoginAndSignup(string action, string template)
        {
            var method = typeof(IamController).GetMethod(action)!;

            method.GetCustomAttribute<HttpGetAttribute>()!.Template.Should().Be(template);
            method.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>().Should().NotBeNull();
        }

        [Fact]
        public async Task GetAdminOrganizationConfig_DelegatesWithoutReResolvingTheTenant()
        {
            var response = new Dictionary<string, object> { { "isMultiOrgEnabled", true } };
            // H3/C5: the admin read now has its own service call, the only one that carries the
            // sign-up auto-join target, so the delegation is asserted against that call.
            _resourceMutation.Setup(s => s.GetAdminOrganizationConfigAsync()).ReturnsAsync(response);

            var result = await CreateController().GetAdminOrganizationConfig();

            result.Should().BeSameAs(response);
            // The middleware already scoped the request to the token's tenant; nothing to re-resolve.
            _authService.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task H3_C5_OrganizationConfigReads_AnonymousAndAdminUseSeparateServiceCalls()
        {
            _authService.Setup(s => s.GetPrincipalFromTokenAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), false))
                .ReturnsAsync((System.Security.Claims.ClaimsPrincipal)null!);
            _resourceMutation.Setup(s => s.GetOrganizationConfigAsync())
                .ReturnsAsync(new Dictionary<string, object> { { "isSignupAutoJoinEnabled", true } });
            _resourceMutation.Setup(s => s.GetAdminOrganizationConfigAsync())
                .ReturnsAsync(new Dictionary<string, object> { { "isSignupAutoJoinEnabled", true }, { "signupAutoJoinOrganizationId", "org-sales" } });

            var anonymous = await CreateController().GetOrganizationConfig();
            var admin = await CreateController().GetAdminOrganizationConfig();

            anonymous.Should().NotContainKey("signupAutoJoinOrganizationId");
            admin["signupAutoJoinOrganizationId"].Should().Be("org-sales");
            _resourceMutation.Verify(s => s.GetOrganizationConfigAsync(), Times.Once);
            _resourceMutation.Verify(s => s.GetAdminOrganizationConfigAsync(), Times.Once);
        }

        [Fact]
        public async Task GetAdminSignUpSetting_DelegatesToAccountService()
        {
            var response = new Dictionary<string, object> { { "isSignUpEnable", true } };
            _accountService.Setup(s => s.GetSignUpSettingAsync()).ReturnsAsync(response);

            var result = await CreateController().GetAdminSignUpSetting();

            result.Should().BeSameAs(response);
            _authService.VerifyNoOtherCalls();
        }

        // ---------------------------------------------------------------------------------
        // #427 — C3: this phase must not change or weaken the existing authorization.
        // ---------------------------------------------------------------------------------

        [Theory]
        [InlineData(nameof(IamController.GetUsers))]
        [InlineData(nameof(IamController.GetUser))]
        public void UsersEndpoints_StillRequireTheIamUsersPermission(string action)
        {
            // The two endpoints #427 touches must keep the permission they had. Adding response
            // fields cannot weaken authz by itself, but the attribute is one careless edit away from
            // the mapper work, and C3 is explicit that authorization is unchanged.
            //
            // Stated limit: this proves the ATTRIBUTE survived, not that an unauthorised caller gets
            // the same status and body - that needs an HTTP boundary, which these tests do not have.
            var method = typeof(IamController).GetMethod(action)!;

            var attribute = method.GetCustomAttributes(typeof(ProtectedEndPointAttribute), true)
                                  .Cast<ProtectedEndPointAttribute>()
                                  .SingleOrDefault();

            attribute.Should().NotBeNull($"{action} must stay behind an explicit permission");
            attribute!.ResourceName.Should().Be("blocks-iam::iam::users");
        }

        // ---------------------------------------------------------------------------------
        // Creating an organization is a tenant-level act; updating one is scoped to the
        // caller's own organization. They must not share a permission string.
        // ---------------------------------------------------------------------------------

        [Fact]
        public void CreateOrganization_IsGuardedByItsOwnCreatePermission()
        {
            var guard = typeof(IamController).GetMethod(nameof(IamController.CreateOrganization))!
                .GetCustomAttribute<ProtectedEndPointAttribute>();

            guard.Should().NotBeNull("organization creation must stay behind an explicit permission");
            guard!.ResourceName.Should().Be("blocks-iam::iam::create-organizations");
        }

        [Fact]
        public void UpdateOrganization_KeepsTheMutatePermission()
        {
            var guard = typeof(IamController).GetMethod(nameof(IamController.UpdateOrganization))!
                .GetCustomAttribute<ProtectedEndPointAttribute>();

            guard!.ResourceName.Should().Be("blocks-iam::iam::mutate-organizations");
        }

        [Fact]
        public void CreateAndUpdateOrganization_DoNotShareAPermission()
        {
            // The whole point of the split: granting an organization administrator the right to
            // edit its own organization must not also grant the right to create new ones.
            static string? PermissionOf(string methodName) =>
                typeof(IamController).GetMethod(methodName)!
                    .GetCustomAttribute<ProtectedEndPointAttribute>()?.ResourceName;

            PermissionOf(nameof(IamController.CreateOrganization))
                .Should().NotBe(PermissionOf(nameof(IamController.UpdateOrganization)));
        }

        [Fact]
        public void GetMyOrganization_StaysOnPlainAuthorization()
        {
            // The switcher list is membership-driven and must remain reachable by any authenticated
            // member -- it is the one organization endpoint with no permission and no scope guard.
            var method = typeof(IamController).GetMethod(nameof(IamController.GetMyOrganization))!;

            method.GetCustomAttribute<ProtectedEndPointAttribute>()
                .Should().BeNull("organizations/my must not require an administrative permission");
        }

        [Fact]
        public void GetPermissionsGroupBySeverity_IsProtectedByPermissionsRead()
        {
            // Same read permission as POST permissions and GET permissions/{id} (owner decision 2026-10-14).
            var method = typeof(IamController).GetMethod(nameof(IamController.GetPermissionsGroupBySeverity))!;

            var guard = method.GetCustomAttribute<ProtectedEndPointAttribute>();
            guard.Should().NotBeNull();
            guard!.ResourceName.Should().Be("blocks-iam::iam::permissions");
            method.GetCustomAttribute<HttpGetAttribute>()!.Template.Should().Be("permissions/by-severity");
        }
    }
}
