using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Dtos;
using Iam.DomainService.Resources.ResponseModel;
using Iam.DomainService.Services;
using Iam.DomainService.SignupLinks;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Iam.DomainService.AccessGrant
{
    /// <inheritdoc cref="IAccessGrantService"/>
    public sealed partial class AccessGrantService : IAccessGrantService
    {
        private readonly IAccessGrantRepository _repository;
        private readonly ITenants _tenants;
        private readonly IIdentityAccessManagementService _identityAccessManagementService;
        private readonly ILogger<AccessGrantService> _logger;
        private readonly IGrantAuthorizationService _systemGrantAuthorization;
        private readonly IUserSessionTerminator? _userSessionTerminator;
        private readonly IAccessStampWriter? _accessStampWriter;
        private readonly IHttpContextAccessor? _httpContextAccessor;

        public AccessGrantService( // NOSONAR S107 - the last three are optional, host-provided collaborators resolved by DI
            IAccessGrantRepository repository,
            ITenants tenants,
            IIdentityAccessManagementService identityAccessManagementService,
            ILogger<AccessGrantService> logger,
            IGrantAuthorizationService systemGrantAuthorization,
            // Optional: registered by RegisterAllServices (Api and Worker) but not by the iam-only
            // registration. Without it R12 falls back to the logout-all queue.
            IUserSessionTerminator? userSessionTerminator = null,
            // Optional for the same reason. Without it a removal waits for the access token to expire.
            IAccessStampWriter? accessStampWriter = null,
            // Optional: present in the API host, where it tells a live request from a worker that
            // rebuilt a user's context from a message. Without it nothing changes for the root tenant.
            IHttpContextAccessor? httpContextAccessor = null)
        {
            _repository = repository;
            _tenants = tenants;
            _identityAccessManagementService = identityAccessManagementService;
            _logger = logger;
            _systemGrantAuthorization = systemGrantAuthorization;
            _userSessionTerminator = userSessionTerminator;
            _accessStampWriter = accessStampWriter;
            _httpContextAccessor = httpContextAccessor;
        }

        public GrantCaller CurrentCaller()
        {
            var context = BlocksContext.GetContext();
            var organizationId = string.IsNullOrWhiteSpace(context?.OrganizationId)
                ? IdpConstants.DefaultOrganizationId
                : context.OrganizationId;

            // Blank collapses to "default" here on purpose, unlike the write-scope resolvers: every
            // caller the platform itself makes -- workers, signup, SSO provisioning -- carries no
            // organization, and those are the system user. An impersonated or root-tenant call is
            // NOT the system user by that alone: it acts in its token's organization like anybody
            // else (owner rule, 2026-10-25).
            if (context is null
                || !context.IsAuthenticated
                || string.Equals(organizationId, IdpConstants.DefaultOrganizationId, StringComparison.Ordinal))
            {
                // Every single-organization tenant -- the root tenant (Blocks Cloud) and every
                // project -- has only "default", so if "default" meant the system user, any member
                // holding a user-management permission could give itself any role. A signed-in user
                // or a client credential calling over the API follows the rules instead; workers,
                // platform calls and the console acting on a project keep the system user.
                return TenantWideCaller(context, organizationId)
                    ?? new GrantCaller(context?.UserId ?? string.Empty, organizationId, true);
            }

            if (!string.IsNullOrWhiteSpace(context.UserId))
            {
                return new GrantCaller(context.UserId, organizationId, false);
            }

            // A client-credentials token carries a client id and no user: it holds only the
            // client's own power. No user and no client is a platform call (workers, signup, SSO).
            return string.IsNullOrWhiteSpace(context.ClientId)
                ? new GrantCaller(string.Empty, organizationId, true)
                : new GrantCaller(string.Empty, organizationId, false, context.ClientId);
        }

        public bool IsConsoleCaller()
        {
            var context = BlocksContext.GetContext();
            return context is { IsAuthenticated: true }
                && (context.Impersonated || IsRootTenant(context.TenantId));
        }

        public Task<GrantScope> GetScopeAsync() => GetScopeAsync(CurrentCaller());

        public Task<GrantScope> GetScopeAsync(GrantCaller caller)
        {
            ArgumentNullException.ThrowIfNull(caller);
            return caller.IsSystem ? Task.FromResult(GrantScope.WithoutPower(caller)) : BuildScopeAsync(caller);
        }

        public bool Authorize(GrantScope scope, GrantDenial? denial)
        {
            ArgumentNullException.ThrowIfNull(scope);
            if (denial is null || scope.IsSystem)
            {
                return true;
            }

            LogDenied(_logger, denial.Rule, scope.CallerId, scope.OrganizationId, denial.Target, denial.Reason);
            return false;
        }

        public async Task<bool> AuthorizeSystemOnlyAsync(string target)
        {
            var caller = CurrentCaller();

            // Only a tenant-wide caller can pass R6 without being the system user, and only as a top
            // user or credential, so only that caller needs its power read.
            var scope = caller.IsTenantWideCaller
                ? await GetScopeAsync(caller).ConfigureAwait(false)
                : GrantScope.WithoutPower(caller);
            return Authorize(scope, AccessGrantRules.CheckSystemOnly(scope, target));
        }

        public async Task<bool> AuthorizeAccountStatusChangeAsync(string userId)
        {
            var caller = CurrentCaller();
            if (caller.IsSystem)
            {
                return true;
            }

            if (!caller.IsTenantWideCaller)
            {
                return false;
            }

            // A tenant-wide top user switches accounts on and off for the system user, but only for
            // users it may manage: never itself.
            var scope = await GetScopeAsync(caller).ConfigureAwait(false);
            if (!Authorize(scope, AccessGrantRules.CheckSystemOnly(scope, "users/account-status")))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(userId))
            {
                return true;
            }

            var user = await _repository.GetUserAsync(userId).ConfigureAwait(false);
            return user is null || Authorize(scope, AccessGrantRules.CheckManageUser(scope, user, requireMembership: false));
        }

        public async Task<bool> AuthorizePermissionChangeAsync(Permission changed, bool archived)
        {
            ArgumentNullException.ThrowIfNull(changed);
            var caller = CurrentCaller();
            if (!caller.IsTenantWideCaller)
            {
                return true;
            }

            var buildScope = await ReadPowerSourceAsync(caller).ConfigureAwait(false);
            var (roles, permissions) = await GetCatalogAsync(caller.OrganizationId).ConfigureAwait(false);
            var before = buildScope(roles, permissions);

            var changedPermissions = permissions
                .Where(p => !string.Equals(p.ItemId, changed.ItemId, StringComparison.Ordinal))
                .ToList();
            if (!archived)
            {
                changedPermissions.Add(changed);
            }

            var after = buildScope(roles, changedPermissions);
            return Authorize(before, AccessGrantRules.CheckKeepsTopPower(before, after, changed.Resource));
        }

        public async Task<bool> AuthorizeCurrentCallerAsync(Func<GrantScope, GrantDenial?> check)
        {
            ArgumentNullException.ThrowIfNull(check);
            var scope = await GetScopeAsync().ConfigureAwait(false);
            return scope.IsSystem || Authorize(scope, check(scope));
        }

        public async Task<bool> AuthorizeManageUserAsync(string userId)
        {
            var scope = await GetScopeAsync().ConfigureAwait(false);
            if (scope.IsSystem || string.IsNullOrWhiteSpace(userId))
            {
                return true;
            }

            var user = await _repository.GetUserAsync(userId).ConfigureAwait(false);
            return user is null || Authorize(scope, AccessGrantRules.CheckManageUser(scope, user));
        }

        public async Task<bool?> AuthorizeRevokeAllSessionsAsync(string userId)
        {
            var user = await _repository.GetUserAsync(userId).ConfigureAwait(false);
            if (user is null)
            {
                return null;
            }

            if (!await AuthorizeManageUserAsync(userId).ConfigureAwait(false))
            {
                return false;
            }

            return !AccessGrantRules.IsMemberOfAnotherOrganization(user, CurrentCaller().OrganizationId)
                || await AuthorizeSystemOnlyAsync(AccessGrantRules.RevokeAllSessionsTarget).ConfigureAwait(false);
        }

        public async Task<bool> AuthorizeGrantAsync(GrantScope scope, IEnumerable<string>? roles, IEnumerable<string>? permissions, string? rule = null)
        {
            ArgumentNullException.ThrowIfNull(scope);
            if (scope.IsSystem)
            {
                return true;
            }

            var roleList = roles?.ToList() ?? [];
            await WarnOnPolicyPowerAsync(scope, roleList).ConfigureAwait(false);
            return Authorize(scope, AccessGrantRules.CheckGrant(scope, roleList, permissions, rule));
        }

        public async Task WarnOnPolicyPowerAsync(GrantScope scope, IEnumerable<string>? roles)
        {
            ArgumentNullException.ThrowIfNull(scope);
            if (scope.IsSystem)
            {
                return;
            }

            var unheld = (roles ?? [])
                .Where(slug => !string.IsNullOrWhiteSpace(slug) && !scope.HoldsOrManages(slug))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (unheld.Count == 0)
            {
                return;
            }

            try
            {
                var policyRoles = await _repository.GetPolicyRoleSlugsAsync().ConfigureAwait(false);
                foreach (var slug in unheld.Where(policyRoles.Contains))
                {
                    LogRoleCarriesPolicyPower(_logger, slug, scope.CallerId, scope.OrganizationId);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Warn-only by definition: a policy store that cannot be read must never fail a grant.
                LogPolicyReadFailed(_logger, ex, scope.OrganizationId);
            }
        }

        public async Task<IReadOnlyList<string>> GetRoleHoldersAsync(GrantScope scope, string slug, string organizationId)
        {
            ArgumentNullException.ThrowIfNull(scope);
            return await _repository.GetUserIdsWithRoleAsync(slug, organizationId).ConfigureAwait(false);
        }

        public async Task EndSessionsAfterRemovalAsync(GrantScope scope, IEnumerable<string> userIds, string reason)
        {
            ArgumentNullException.ThrowIfNull(scope);
            ArgumentNullException.ThrowIfNull(userIds);
            var distinctUserIds = userIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();

            // Every removal, the system's too: the user's current access tokens stop on their next
            // request, and the refresh hands out what the user still holds.
            if (_accessStampWriter != null)
            {
                foreach (var userId in distinctUserIds)
                {
                    await _accessStampWriter.StampUserAsync(userId).ConfigureAwait(false);
                }
            }

            if (scope.IsSystem)
            {
                return;
            }

            foreach (var userId in distinctUserIds)
            {
                await EndSessionsAsync(userId, reason).ConfigureAwait(false);
            }
        }

        public async Task<GetAssignableRolesResponse> GetAssignableRolesAsync()
        {
            var scope = await GetScopeAsync().ConfigureAwait(false);
            return await BuildAssignableRolesAsync(scope).ConfigureAwait(false);
        }

        public async Task<GrantScopeResponse> GetGrantScopeAsync()
        {
            var scope = await GetScopeAsync().ConfigureAwait(false);
            var assignable = await BuildAssignableRolesAsync(scope).ConfigureAwait(false);

            return new GrantScopeResponse
            {
                IsSystemUser = scope.IsSystem,
                IsTopUser = !scope.IsSystem && scope.IsTop,
                HeldRoles = Sorted(scope.HeldRoles),
                PowerRoles = Sorted(scope.PowerRoles),
                ManagedRoles = Sorted(scope.ManagedRoles),
                AssignableRoles = Sorted(assignable.Hierarchy.Concat(assignable.Standalone).Select(r => r.Slug)),
                HeldPermissions = Sorted(scope.HeldPermissions),
                OwnPermissions = Sorted(scope.OwnPermissions)
            };
        }

        private async Task<GetAssignableRolesResponse> BuildAssignableRolesAsync(GrantScope scope)
        {
            // The system user keeps the picker it always had (its token roles' CanCreateOwn trees
            // plus standalone roles): workers and the console acting on a project, where R1 must
            // not loosen what they could hand out before. Everyone else sees what R1 lets it assign.
            if (scope.IsSystem)
            {
                return await _systemGrantAuthorization.GetAssignableRolesAsync().ConfigureAwait(false);
            }

            var roles = scope.Roles.ToList();

            var referencedAncestorSlugs = roles
                .SelectMany(x => x.AncestorRoleSlugs ?? [])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var response = new GetAssignableRolesResponse();
            foreach (var role in roles.Where(r => AccessGrantRules.CheckAssignRole(scope, r.Slug) is null))
            {
                // The split the picker has always shown: a role outside every tree is standalone.
                var isStandalone = !role.CanCreateOwn
                    && string.IsNullOrWhiteSpace(role.ParentRoleSlug)
                    && (role.AncestorRoleSlugs ?? []).Count == 0
                    && !referencedAncestorSlugs.Contains(role.Slug);

                var assignable = new AssignableRole { Slug = role.Slug, Name = role.Name };
                if (isStandalone)
                {
                    response.Standalone.Add(assignable);
                }
                else
                {
                    response.Hierarchy.Add(assignable);
                }
            }

            return response;
        }

        private async Task<GrantScope> BuildScopeAsync(GrantCaller caller)
        {
            var buildScope = await ReadPowerSourceAsync(caller).ConfigureAwait(false);
            var (roles, permissions) = await GetCatalogAsync(caller.OrganizationId).ConfigureAwait(false);
            return buildScope(roles, permissions);
        }

        /// <summary>
        /// Reads what the caller's power comes from -- its client credential, or its user document --
        /// once, and returns how to build its scope over a catalog, so a check can compare the scope
        /// before and after a catalog change without reading the holder twice.
        /// </summary>
        private async Task<Func<IEnumerable<Role>, IEnumerable<Permission>, GrantScope>> ReadPowerSourceAsync(GrantCaller caller)
        {
            if (caller.IsClient)
            {
                var client = await _repository.GetClientCredentialAsync(caller.ClientId).ConfigureAwait(false);
                return (roles, permissions) => GrantScope.BuildForClient(caller, client, roles, permissions);
            }

            var callerUser = await _repository.GetUserAsync(caller.UserId).ConfigureAwait(false);
            return (roles, permissions) => GrantScope.Build(caller, callerUser, roles, permissions);
        }

        private async Task<(List<Role> Roles, List<Permission> Permissions)> GetCatalogAsync(string organizationId)
        {
            var roles = await _repository.GetRolesAsync(organizationId).ConfigureAwait(false);
            var permissions = await _repository.GetPermissionsAsync(organizationId).ConfigureAwait(false);
            return (roles, permissions);
        }

        // Same order as the user-mutation path: inline first, so the sessions are dead before the
        // response goes out, and the logout-all queue only as the backup.
        private async Task EndSessionsAsync(string userId, string reason)
        {
            if (_userSessionTerminator != null)
            {
                try
                {
                    await _userSessionTerminator.EndAllSessionsAsync(userId, reason).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogEndSessionsInlineFailed(_logger, ex, userId);
                }
            }

            try
            {
                await _identityAccessManagementService
                    .SendToQueueAsync(IdpConstants.AuthenticationQueue, new LogoutAllEvent { UserId = userId })
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The removal is already saved, and a refresh re-reads the user, so a lost
                // logout-all leaves a session that loses the access at its next refresh.
                LogEndSessionsQueueFailed(_logger, ex, userId);
            }
        }

        /// <summary>
        /// The caller for a live API request in a tenant's <c>default</c> organization, or null when
        /// the request is not one (a worker, a platform call, the console acting on a project). A
        /// worker rebuilds the sender's context from the message, so without the request check a
        /// background job started by a user would change behaviour too.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A user's login token also carries the OIDC client's <c>client_id</c>, so a user id decides
        /// it is a user. A token with a client id and no user is a client credential: it holds only
        /// the credential's own roles and permissions. As the system user it skipped every rule, so
        /// any member could mint a credential (one carrying a role it holds is always allowed) and
        /// use it to give itself a higher role (pentest 2026-12-16 in root, 2026-12-17 in a project).
        /// </para>
        /// <para>
        /// An impersonated call into a project is the Blocks OS console acting for the project's
        /// owner: its user is a console user, not a member of the project, so the rules would find
        /// no power and refuse every change. It stays the system user, as before. In the root tenant
        /// the console user is a member, so an impersonated call there follows the rules.
        /// </para>
        /// </remarks>
        private GrantCaller? TenantWideCaller(BlocksContext? context, string organizationId)
        {
            if (context is not { IsAuthenticated: true }
                || _httpContextAccessor?.HttpContext is null
                || (context.Impersonated && !IsRootTenant(context.TenantId)))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(context.UserId))
            {
                return new GrantCaller(context.UserId, organizationId, false);
            }

            return string.IsNullOrWhiteSpace(context.ClientId)
                ? null
                : new GrantCaller(string.Empty, organizationId, false, context.ClientId);
        }

        private bool IsRootTenant(string? tenantId) =>
            !string.IsNullOrWhiteSpace(tenantId) && (_tenants.GetTenantByID(tenantId)?.IsRootTenant ?? false);

        private static List<string> Sorted(IEnumerable<string> values) =>
            values.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();

        [LoggerMessage(EventId = 9102, Level = LogLevel.Warning,
            Message = "AccessGrant denied {Rule} {CallerId} {OrgId} {Target} {Reason}")]
        private static partial void LogDenied(ILogger logger, string rule, string callerId, string orgId, string target, string reason);

        [LoggerMessage(EventId = 9103, Level = LogLevel.Warning,
            Message = "AccessGrant.RoleCarriesPolicyPower {Role} {CallerId} {OrgId}: a data-access policy names this role and the caller neither holds it nor a role above it")]
        private static partial void LogRoleCarriesPolicyPower(ILogger logger, string role, string callerId, string orgId);

        [LoggerMessage(EventId = 9104, Level = LogLevel.Warning,
            Message = "AccessGrant could not read data-access policies for organization {OrgId}; the policy-power warning was skipped")]
        private static partial void LogPolicyReadFailed(ILogger logger, Exception exception, string orgId);

        [LoggerMessage(EventId = 9106, Level = LogLevel.Error,
            Message = "AccessGrant: ending sessions inline failed for user {UserId}; queueing logout-all")]
        private static partial void LogEndSessionsInlineFailed(ILogger logger, Exception exception, string userId);

        [LoggerMessage(EventId = 9107, Level = LogLevel.Error,
            Message = "AccessGrant: queueing logout-all failed for user {UserId}")]
        private static partial void LogEndSessionsQueueFailed(ILogger logger, Exception exception, string userId);
    }
}
