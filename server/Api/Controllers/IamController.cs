using Authentication.DomainService.Authentication;
using Authentication.DomainService.Utilities;
using Iam.DomainService.Utilities;
using Blocks.Genesis;
using Iam.DomainService.Accounts;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Entities;
using Iam.DomainService.GrantExistence;
using Iam.DomainService.Resources;
using Iam.DomainService.Resources.RequestModel;
using Iam.DomainService.Resources.ResponseModel;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Users.ResponseModel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers
{
    [ApiController]
    [Route("iam")]

    public class IamController : ControllerBase // NOSONAR S6960 — legacy aggregate IAM surface; split tracked separately
    {
        private readonly IAccountService _accountService;
        private readonly IUserManagementQueryService _userManagementQueryService;
        private readonly IUserManagementMutationService _userManagementMutationService;
        private readonly IResourceMutationService _resourceMutationService;
        private readonly IResourceQueryService _resourceQueryService;
        private readonly IAuthenticationService _authenticationService;
        private readonly IOrganizationNameResolver _organizationNameResolver;

        public IamController(IAccountService accountService,
                             IResourceMutationService resourceMutationService,
                             IResourceQueryService resourceQueryService,
                             IUserManagementQueryService userManagementQueryService,
                             IUserManagementMutationService userManagementMutationService,
                             IAuthenticationService authenticationService,
                             IOrganizationNameResolver organizationNameResolver)
        {
            _resourceMutationService = resourceMutationService;
            _resourceQueryService = resourceQueryService;
            _userManagementQueryService = userManagementQueryService;
            _userManagementMutationService = userManagementMutationService;
            _accountService = accountService;
            _authenticationService = authenticationService;
            _organizationNameResolver = organizationNameResolver;
        }



        #region Resource

        [HttpPost("permissions/create", Name = "iam.permission.create")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-permissions")]
        public async Task<IActionResult> CreatePermission([FromBody] CreatePermissionRequest command)
        {
            var result = await _resourceMutationService.CreatePermissionAsync(command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpPost("permissions/{id}", Name = "iam.permission.update")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-permissions")]
        public async Task<IActionResult> UpdatePermission([FromRoute] string id, [FromBody] UpdatePermissionRequest command)
        {
            command.ItemId = id;
            var result = await _resourceMutationService.UpdatePermissionAsync(id, command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpDelete("permissions/{id}", Name = "iam.permission.archive")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-permissions")]
        public async Task<IActionResult> ArchivePermission([FromRoute] string id, [FromQuery] bool confirmRevokeFromUsers = false)
        {
            var result = await _resourceMutationService.ArchivePermissionAsync(id, confirmRevokeFromUsers);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpPost("roles/create")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-roles")]
        public async Task<IActionResult> CreateRole([FromBody] CreateRoleRequest command)
        {
            var result = await _resourceMutationService.CreateRoleAsync(command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpPost("roles/update", Name = "iam.role.update")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-roles")]
        public async Task<IActionResult> UpdateRole([FromBody] UpdateRoleRequest command)
        {
            var result = await _resourceMutationService.UpdateRoleAsync(command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpDelete("roles/{id}", Name = "iam.role.archive")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-roles")]
        public async Task<IActionResult> ArchiveRole([FromRoute] string id, [FromQuery] bool confirmRevokeFromUsers = false)
        {
            var result = await _resourceMutationService.ArchiveRoleAsync(id, confirmRevokeFromUsers);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpPost("permissions")]
        [ProtectedEndPoint("blocks-iam::iam::permissions")]
        public async Task<GetPermissionsResponse> GetPermissions([FromBody] GetPermissionsRequest query)
        {
            return await _resourceQueryService.GetPermissionsAsync(query);
        }

        [HttpGet("permissions/by-severity")]
        [ProtectedEndPoint("blocks-iam::iam::permissions")]
        public async Task<List<PermissionGroupBySeverityResponse>> GetPermissionsGroupBySeverity()
        {
            return await _resourceQueryService.GetPermissionsGroupBySeverityAsync();
        }

        [HttpGet("permissions/{id}")]
        [ProtectedEndPoint("blocks-iam::iam::permissions")]
        public async Task<GetPermissionResponse> GetPermission([FromRoute] string id)
        {
            return await _resourceQueryService.GetPermissionAsync(id);
        }

        [HttpPost("roles")]
        [ProtectedEndPoint("blocks-iam::iam::roles")]
        public async Task<GetRolesResponse> GetRoles([FromBody] GetRolesRequest query)
        {
            return await _resourceQueryService.GetRolesAsync(query);
        }

        [HttpGet("roles/{id}")]
        [ProtectedEndPoint("blocks-iam::iam::roles")]
        public async Task<GetRoleResponse> GetRole([FromRoute] string id)
        {
            return await _resourceQueryService.GetRoleAsync(id);
        }

        [HttpGet("roles/{id}/archive-impact")]
        [ProtectedEndPoint("blocks-iam::iam::roles")]
        public async Task<IActionResult> GetRoleArchiveImpact([FromRoute] string id)
        {
            var result = await _resourceQueryService.GetRoleArchiveImpactAsync(id);
            return result.IsSuccess ? Ok(result) : BadRequest(result);
        }

        [HttpGet("permissions/{id}/archive-impact")]
        [ProtectedEndPoint("blocks-iam::iam::permissions")]
        public async Task<IActionResult> GetPermissionArchiveImpact([FromRoute] string id)
        {
            var result = await _resourceQueryService.GetPermissionArchiveImpactAsync(id);
            return result.IsSuccess ? Ok(result) : BadRequest(result);
        }

        /// <summary>
        /// Previews what assigning or unassigning the given permissions would do, before the
        /// caller commits to it.
        /// </summary>
        /// <remarks>
        /// POST despite being a read: the diff is two id lists, which do not survive a query string
        /// at realistic sizes. Guarded by the roles read permission, not mutate-roles -- it changes
        /// nothing, and a reader who can open the role should be able to see the consequence of a
        /// change before deciding to ask someone else to make it.
        /// </remarks>
        [HttpPost("roles/permission-change-impact")]
        [ProtectedEndPoint("blocks-iam::iam::roles")]
        public async Task<IActionResult> GetRolePermissionChangeImpact([FromBody] RolePermissionChangeImpactRequest command)
        {
            var result = await _resourceQueryService.GetRolePermissionChangeImpactAsync(command);
            return result.IsSuccess ? Ok(result) : BadRequest(result);
        }

        [HttpPost("roles/assign-permissions")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-roles")]
        public async Task<IActionResult> AssignRolePermissions([FromBody] SetRolesRequest command)
        {
            var result = await _resourceMutationService.SetRolesAsync(command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpGet("roles/assignable")]
        [ProtectedEndPoint("blocks-iam::iam::roles")]
        public async Task<GetAssignableRolesResponse> GetAssignableRoles()
        {
            return await _resourceQueryService.GetAssignableRolesAsync();
        }

        /// <summary>
        /// What the caller may administer in its token organization (access grant):
        /// whether it is the system user, the mode, the roles it holds and manages, the roles it may
        /// assign, and the permissions it holds. Read from the database, never from the token.
        /// </summary>
        /// <remarks>
        /// Guarded by the roles read permission, like <c>roles/assignable</c>: every screen that
        /// uses it already lists roles. The service is taken per action so the controller's
        /// constructor does not grow.
        /// </remarks>
        [HttpGet("grant-scope")]
        [ProtectedEndPoint("blocks-iam::iam::roles")]
        public async Task<GrantScopeResponse> GetGrantScope([FromServices] IAccessGrantService accessGrant)
        {
            ArgumentNullException.ThrowIfNull(accessGrant);
            return await accessGrant.GetGrantScopeAsync().ConfigureAwait(false);
        }

        [HttpGet("resource-groups")]
        [ProtectedEndPoint("blocks-iam::iam::permissions")]
        public async Task<List<GetResourceGroupResponse>> GetResourceGroups()
        {
            return await _resourceQueryService.GetResourceGroupsAsync();
        }

        [HttpGet("resource/features")]
        [Authorize]
        public async Task<List<GetFeResourceFeatureResponse>> GetFeResourceFeatures([FromQuery] GetFeResourceFeatureRequest request)
        {
            return await _resourceQueryService.GetFeResourceFeaturesAsync(request);
        }

        #endregion

        #region User

        [HttpPost("users/create", Name = "iam.user.create")]
        [ProtectedEndPoint(UserPermissions.CreateUsers)]
        public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest command)
        {
            var result = await _userManagementMutationService.CreateUserByAdminAsync(command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpPost("users/{id}", Name = "iam.user.update")]
        [ProtectedEndPoint(UserPermissions.UpdateUserProfiles)]
        public async Task<IActionResult> UpdateUser([FromRoute] string id, [FromBody] UpdateUserRequest command)
        {
            command.ItemId = id;
            var result = await _userManagementMutationService.UpdateUserAsync(command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpPost("users/deactivate", Name = "iam.user.deactivate")]
        [ProtectedEndPoint(UserPermissions.DeactivateUsers)]
        public async Task<IActionResult> DeactivateUser([FromBody] DeactivateUserRequest request)
        {
            var result = await _userManagementMutationService.DeactivateUserAsync(request);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpPost("users/activate", Name = "iam.user.activate")]
        [ProtectedEndPoint(UserPermissions.ActivateUsers)]
        public async Task<IActionResult> ActivateUser([FromBody] ActivateUserByAdminRequest request)
        {
            var result = await _userManagementMutationService.ActivateUserAsync(request);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpPost("users", Name = "iam.user.list")]
        [ProtectedEndPoint("blocks-iam::iam::users")]
        public async Task<GetUsersResponse> GetUsers([FromBody] GetUsersRequest query)
        {
            return await _userManagementQueryService.GetUsersAsync(query);
        }

        [HttpGet("users/{id}")]
        [ProtectedEndPoint("blocks-iam::iam::users")]
        public async Task<GetUserResponse> GetUser([FromRoute] string id, [FromQuery] string? organizationId)
        {
            return await _userManagementQueryService.GetUserAsync(id, organizationId);
        }

        [HttpGet("me")]
        [Authorize]
        [RootConsoleApi]
        public async Task<GetUserResponse> GetMyAccount()
        {
            DomainResolver.ResetToOriginalBlocksContextForImpersonation();
            return await _userManagementQueryService.GetAccountAsync();
        }

        [HttpPost("me", Name = "iam.my-account.update")]
        [Authorize]
        [RootConsoleApi]
        public async Task<IActionResult> UpdateMyAccount([FromBody] UpdateMyAccountRequest command)
        {
            DomainResolver.ResetToOriginalBlocksContextForImpersonation();
            var result = await _userManagementMutationService.UpdateMyAccountAsync(command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        [HttpPost("users/access", Name = "iam.user-access.update")]
        [ProtectedEndPoint(UserPermissions.ManageUserRoles)]
        public async Task<IActionResult> UpdateUserAccessControl(UpdateUserAccessControlRequest command)
        {
            var result = await _userManagementMutationService.UpdateUserAccessControlByAdminAsync(command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        /// <summary>
        /// Dry-run a bulk role delta. Writes nothing; answers how many users would change.
        /// </summary>
        [HttpPost("users/roles/bulk/preview")]
        [ProtectedEndPoint(UserPermissions.ManageUserRoles)]
        public async Task<IActionResult> PreviewBulkRoleChange(BulkRoleChangeRequest command)
        {
            var result = await _userManagementMutationService.PreviewBulkRoleChangeAsync(command);
            if (AccessGrantErrors.IsGrantNotAllowed(result.Errors))
            {
                return GrantNotAllowed(result);
            }

            return result.Errors is { Count: > 0 } ? BadRequest(result) : Ok(result);
        }

        /// <summary>
        /// Queue a bulk role delta. 202 rather than 200: the status code is the only place the
        /// contract can say the change has not happened yet.
        /// </summary>
        [HttpPost("users/roles/bulk", Name = "iam.user-roles.change")]
        [ProtectedEndPoint(UserPermissions.ManageUserRoles)]
        public async Task<IActionResult> SubmitBulkRoleChange(BulkRoleChangeRequest command)
        {
            var result = await _userManagementMutationService.SubmitBulkRoleChangeAsync(command);
            if (AccessGrantErrors.IsGrantNotAllowed(result.Errors))
            {
                return GrantNotAllowed(result);
            }

            return result.Errors is { Count: > 0 } ? BadRequest(result) : Accepted(result);
        }

        [HttpPost("users/revoke-access", Name = "iam.user-access.revoke")]
        [ProtectedEndPoint(UserPermissions.RevokeUserAccess)]
        public async Task<IActionResult> RevokeUserAccessControl(RevokeUserAccessControlRequest command)
        {
            var result = await _userManagementMutationService.RevokeUserAccessControlAsync(command);
            return MutationResult(result, result.IsSuccess, result.Errors);
        }

        // Email availability / existence endpoints live in EmailAvailabilityController
        // (POST bodies keep addresses out of URLs — ZAP 10024 / CWE-598).

        #endregion

        #region Organization

        /// <summary>
        /// Whether an organization name is free, with alternatives when it is not.
        /// <para>
        /// Anonymous because it exists for the signup flow, which is itself anonymous: a
        /// multi-step signup can check the name on the organization step instead of failing the
        /// user at final submit. This matches the posture of <c>GET iam/email/available</c>.
        /// </para>
        /// <para>
        /// Advisory only — nothing is reserved, so a name reported available can still be taken
        /// by the time signup runs. The authoritative check stays in
        /// <c>CreateOrganizationAsync</c>, and the signup response carries suggestions of its own
        /// for exactly that race.
        /// </para>
        /// <para>
        /// Gated on multi-organization mode, like every other organization operation: a tenant
        /// that cannot create organizations gets <c>multi_org_disabled</c> rather than an answer.
        /// </para>
        /// </summary>
        [HttpGet("organizations/name/available")]
        [AllowAnonymous]
        public async Task<IActionResult> IsOrganizationNameAvailable([FromQuery] IsOrganizationNameAvailableRequest query)
        {
            var availability = await _organizationNameResolver.CheckAvailabilityAsync(query.Name);

            if (!availability.MultiOrgEnabled)
            {
                return BadRequest(new IsOrganizationNameAvailableResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "multi_org_disabled", "Organization creation is disabled because multi-organization mode is off." }
                    }
                });
            }

            return Ok(new IsOrganizationNameAvailableResponse
            {
                IsAvailable = availability.IsAvailable,
                IsUniquenessEnforced = availability.UniquenessEnforced,
                Suggestions = availability.Suggestions
            });
        }

        /// <summary>
        /// Creating an organization is a tenant-level act -- the new organization is a sibling at
        /// the top level, belonging to no one -- so it carries its own permission rather than
        /// sharing <c>mutate-organizations</c> with the update below. Sharing meant that granting
        /// an organization administrator the right to edit its own organization also granted the
        /// right to create new ones. Unlike the update, this endpoint has no organization scope to
        /// apply: the permission is the whole gate.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>createdFrom</b> names the surface the request came from. It is sent as a
        /// <b>number</b> — the enum names are not accepted — and it decides which tenant
        /// configuration flag gates the call. Omitting it means <c>1</c>.
        /// </para>
        /// <list type="bullet">
        /// <item><description>
        /// <c>1</c> — Cloud: the blocks-os portal. Gated by <c>allowOrgCreationFromCloud</c>.
        /// The caller is not added to the new organization.
        /// </description></item>
        /// <item><description>
        /// <c>2</c> — ConstructSignup: set by the signup and SSO provisioning flows themselves.
        /// Clients should not send it. Gated by <c>allowOrgCreationFromSignup</c>.
        /// </description></item>
        /// <item><description>
        /// <c>3</c> — ConstructPortal: the Construct portal. Gated by
        /// <c>allowOrgCreationFromPortal</c>. The caller is added to the new organization as its
        /// first member — see below.
        /// </description></item>
        /// </list>
        /// <para>
        /// The three flags are independent, so moving from <c>1</c> to <c>3</c> needs
        /// <c>allowOrgCreationFromPortal</c> enabled first (<c>POST iam/organizations/config</c>);
        /// until then the call returns <c>org_creation_disabled</c>. Every value additionally
        /// requires multi-organization mode, or the call returns <c>multi_org_disabled</c>.
        /// </para>
        /// <para>
        /// With <c>createdFrom: 3</c> the caller is granted membership of the organization they
        /// just created, taking <c>defaultRoleForMembers</c> and <c>defaultPermissionsForMembers</c>
        /// when supplied and falling back to the caller's own roles and permissions in the
        /// organization they are currently scoped to. The grant is skipped for an impersonated
        /// token, whose identity belongs to the root tenant rather than to the tenant being
        /// written to; the organization is still created.
        /// </para>
        /// </remarks>
        [HttpPost("organizations/create", Name = "iam.organization.create")]
        [ProtectedEndPoint("blocks-iam::iam::create-organizations")]
        public async Task<ActionResult<BaseMutationResponse>> CreateOrganization([FromBody] CreateOrganizationRequest request)
        {
            var result = await _resourceMutationService.CreateOrganizationAsync(request);
            if (AccessGrantErrors.IsGrantNotAllowed(result.Errors))
            {
                return GrantNotAllowed(result);
            }

            // The other failures keep answering 200 with isSuccess false, which existing callers read.
            return GrantExistenceErrors.IsUnknownGrant(result.Errors) ? BadRequest(result) : result;
        }

        [HttpPost("organizations/{id}", Name = "iam.organization.update")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-organizations")]
        public async Task<ActionResult<BaseResponse>> UpdateOrganization([FromRoute] string id, [FromBody] SaveOrganizationRequest request)
        {
            var result = await _resourceMutationService.UpdateOrganizationAsync(id, request);

            // The other failures keep answering 200 with isSuccess false, which existing callers read.
            return GrantExistenceErrors.IsUnknownGrant(result.Errors) ? BadRequest(result) : result;
        }

        [HttpGet("organizations")]
        [ProtectedEndPoint("blocks-iam::iam::organizations")]
        public async Task<GetOrganizationsResponse> GetOrganizations([FromQuery] GetOrganizationsRequest request)
        {
            return await _resourceMutationService.GetOrganizationsAsync(request);
        }

        [HttpGet("organizations/{id}")]
        [ProtectedEndPoint("blocks-iam::iam::organizations")]
        public async Task<GetOrganizationResponse> GetOrganization([FromRoute] string id)
        {
            return await _resourceMutationService.GetOrganizationAsync(id);
        }

        [HttpGet("organizations/my")]
        [Authorize]
        [RootConsoleApi]
        public async Task<GetMyOrganizationsResponse> GetMyOrganization()
        {
            return await _resourceMutationService.GetMyOrganizationAsync();
        }
        #endregion

        #region Config

        [HttpPost("organizations/config")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-tenant-configs")]
        public async Task<ActionResult<BaseResponse>> SaveOrganizationConfig([FromBody] SaveOrganizationConfigRequest request)
        {
            var result = await _resourceMutationService.SaveOrganizationConfigAsync(request);
            if (AccessGrantErrors.IsGrantNotAllowed(result.Errors))
            {
                return GrantNotAllowed(result);
            }

            return result;
        }

        /// <summary>
        /// Anonymous: the public signup page reads this before rendering, to decide
        /// whether to ask for an organization name. Tenant is resolved from the
        /// X-Blocks-Key header, as with the signup-settings endpoint below.
        /// </summary>
        [HttpGet("organizations/config")]
        [AllowAnonymous]
        public async Task<Dictionary<string, object>> GetOrganizationConfig()
        {
            var userPrincipal = await _authenticationService.GetPrincipalFromTokenAsync(Request, BlocksContext.GetContext()?.TenantId ?? "", IsUserInfoGetRequest: false);

            if (userPrincipal != null)
            {
                bool.TryParse(userPrincipal?.FindFirst("impersonated")?.Value, out bool impersonated);

                if(impersonated)
                {
                    var claimUserId = userPrincipal?.FindFirst("user_id")?.Value;
                    var claimTenantId = userPrincipal?.FindFirst("tenant_id")?.Value;
                    BlocksContext.SetContext(BlocksContext.Create(claimTenantId, [], claimUserId, true, string.Empty, string.Empty, DateTime.MinValue, string.Empty, [], string.Empty, string.Empty, string.Empty, string.Empty, string.Empty));
                }
            }
            return await _resourceMutationService.GetOrganizationConfigAsync();
        }

        /// <summary>
        /// Authenticated read of the organization config, for portals such as Blocks OS.
        /// <para>
        /// The anonymous <c>GET organizations/config</c> above resolves its tenant from
        /// X-Blocks-Key, which in a portal names the root tenant. With no or an expired token it
        /// therefore answers 200 with the root tenant's config instead of the project's. Here the
        /// tenant comes from the token, and a missing or expired one is a 401 the client refreshes
        /// on. Any signed-in caller may read it -- the portal's users, roles, invite and
        /// credential screens all branch on it -- so it takes no permission beyond sign-in.
        /// </para>
        /// </summary>
        [HttpGet("organizations/config/admin")]
        [Authorize]
        public async Task<Dictionary<string, object>> GetAdminOrganizationConfig()
        {
            // The admin read alone carries the sign-up auto-join target; the anonymous read above must never.
            return await _resourceMutationService.GetAdminOrganizationConfigAsync();
        }

        [HttpPost("signup-settings")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-tenant-configs")]
        public async Task<ActionResult<SaveSignUpSettingResponse>> SaveSignUpSetting([FromBody] SaveSignUpSettingRequest request)
        {
            var result = await _accountService.SaveSignUpSettingAsync(request);
            if (AccessGrantErrors.IsGrantNotAllowed(result.Errors))
            {
                return GrantNotAllowed(result);
            }

            // The other failures keep answering 200 with isSuccess false, which existing callers read.
            return GrantExistenceErrors.IsUnknownGrant(result.Errors) ? BadRequest(result) : result;
        }

        [HttpGet("signup-settings")]
        [AllowAnonymous]
        public async Task<Dictionary<string, object>> GetSignUpSetting()
        {
            var userPrincipal = await _authenticationService.GetPrincipalFromTokenAsync(Request, BlocksContext.GetContext()?.TenantId ?? "", IsUserInfoGetRequest: false);

            if (userPrincipal != null)
            {
                bool.TryParse(userPrincipal?.FindFirst("impersonated")?.Value, out bool impersonated);

                if(impersonated)
                {
                    var claimUserId = userPrincipal?.FindFirst("user_id")?.Value;
                    var claimTenantId = userPrincipal?.FindFirst("tenant_id")?.Value;
                    BlocksContext.SetContext(BlocksContext.Create(claimTenantId, [], claimUserId, true, string.Empty, string.Empty, DateTime.MinValue, string.Empty, [], string.Empty, string.Empty, string.Empty, string.Empty, string.Empty));
                }
            }
            return await _accountService.GetSignUpSettingAsync();
        }

        /// <summary>
        /// Authenticated read of the signup settings, for the portal's settings editor.
        /// <para>
        /// Same reason as <see cref="GetAdminOrganizationConfig"/>: the anonymous read falls
        /// back to the X-Blocks-Key (root) tenant without a valid token, and the editor would then
        /// load -- and on save write -- the root tenant's settings into the project. Guarded by the
        /// permission that already guards saving them, so no new permission has to be seeded.
        /// </para>
        /// </summary>
        [HttpGet("signup-settings/admin")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-tenant-configs")]
        public async Task<Dictionary<string, object>> GetAdminSignUpSetting()
        {
            return await _accountService.GetSignUpSettingAsync();
        }

        #endregion

        /// <summary>
        /// The answer every mutation endpoint gives: 200 on success, 403 for a access grant
        /// refusal (<c>Access_Grant_Not_Allowed</c>), 400 for any other failure.
        /// </summary>
        private IActionResult MutationResult(object result, bool isSuccess, IDictionary<string, string>? errors)
        {
            if (isSuccess)
            {
                return Ok(result);
            }

            if (AccessGrantErrors.IsForbidden(errors))
            {
                return GrantNotAllowed(result);
            }

            return BadRequest(result);
        }

        private ObjectResult GrantNotAllowed(object result) => StatusCode(StatusCodes.Status403Forbidden, result);
    }
}
