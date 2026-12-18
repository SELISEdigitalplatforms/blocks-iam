using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Utilities;

namespace Iam.DomainService.AccessGrant
{
    /// <summary>Who is asking, as the access grant rules see it.</summary>
    /// <param name="UserId">The caller's user id; empty for a call with no user (workers, system).</param>
    /// <param name="OrganizationId">The caller's effective organization; blank reads as <c>default</c>.</param>
    /// <param name="IsSystem">
    /// True for the system user: a platform call with no user and no client (workers, signup, SSO),
    /// a worker replaying a request, or a project's console call (impersonated into the project's
    /// <c>default</c> organization). No rule applies to it.
    /// </param>
    /// <param name="ClientId">
    /// The client credential behind a client-credentials token with no user; empty for a user or
    /// the system user.
    /// </param>
    public sealed record GrantCaller(string UserId, string OrganizationId, bool IsSystem, string ClientId = "")
    {
        /// <summary>
        /// Prefix that marks an id as a client credential rather than a user, wherever a client caller
        /// has to be named in a user-id slot (logs, R3, a record's <c>CreatedBy</c>).
        /// </summary>
        public const string ClientCallerPrefix = "client:";

        /// <summary>True when the caller is a client credential, not a user.</summary>
        public bool IsClient => !string.IsNullOrWhiteSpace(ClientId);

        /// <summary>
        /// True for a caller that acts tenant-wide and still follows the rules: a signed-in user or a
        /// client credential of the <c>default</c> organization, in the root tenant or in a project,
        /// as a live API request or replayed by a worker from one. Without it every such caller would
        /// be the system user and no rule would apply: any member holding a user-management permission
        /// could give itself any role (pentest 2026-12-16 for root, 2026-12-17 for projects). It follows
        /// the rules like any organization member, and only a top user among them stands in for the
        /// system user on the tenant-wide actions (R6, R10).
        /// </summary>
        public bool IsTenantWideCaller =>
            !IsSystem && string.Equals(OrganizationId, IdpConstants.DefaultOrganizationId, StringComparison.Ordinal);

        /// <summary>
        /// The id logs and the self rule (R3) see: the user id, or <c>client:&lt;id&gt;</c> for a
        /// client, which never equals a user id.
        /// </summary>
        public string CallerId => IsClient ? ClientCallerPrefix + ClientId : UserId;
    }

    /// <summary>Why a rule would refuse. Server log only; the caller only ever sees the generic error.</summary>
    /// <param name="Rule">The rule that refused (R1-R12).</param>
    /// <param name="Target">What the rule was applied to: a role slug, permission, user id or endpoint.</param>
    /// <param name="Reason">A short, fixed reason code.</param>
    public sealed record GrantDenial(string Rule, string Target, string Reason);

    /// <summary>
    /// The caller's power in one organization, read from the database, never from the token.
    /// </summary>
    /// <remarks>
    /// Built once per request (or once per bulk chunk) and then asked many in-memory questions, so
    /// a check costs no further reads. The organization's role and permission catalog is held
    /// alongside the caller's power because almost every rule needs <c>Permissions(R)</c>.
    /// </remarks>
    public sealed class GrantScope
    {
        private static readonly IReadOnlySet<string> Empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, Role> _roles;
        private readonly Dictionary<string, HashSet<string>> _rolePermissions;
        private readonly Dictionary<string, string> _permissionResourcesById;
        private readonly HashSet<string> _catalogResources;
        private readonly Dictionary<string, HashSet<string>> _callerAccessAttributes;

        private GrantScope(
            GrantCaller caller,
            Dictionary<string, Role> roles,
            Dictionary<string, HashSet<string>> rolePermissions,
            Dictionary<string, string> permissionResourcesById,
            HashSet<string> catalogResources,
            Dictionary<string, HashSet<string>> callerAccessAttributes)
        {
            Caller = caller;
            _roles = roles;
            _rolePermissions = rolePermissions;
            _permissionResourcesById = permissionResourcesById;
            _catalogResources = catalogResources;
            _callerAccessAttributes = callerAccessAttributes;
            HeldRoles = Empty;
            PowerRoles = Empty;
            ManagedRoles = Empty;
            HeldPermissions = Empty;
            OwnPermissions = Empty;
        }

        public GrantCaller Caller { get; }

        public bool IsSystem => Caller.IsSystem;

        public string CallerId => Caller.CallerId;

        public string OrganizationId => Caller.OrganizationId;

        /// <summary><c>User.Roles[O]</c> minus unknown and archived slugs.</summary>
        public IReadOnlySet<string> HeldRoles { get; private init; }

        /// <summary>
        /// Roles in O whose <c>AncestorRoleSlugs</c> contains a held role that gives the power to
        /// manage. A base role everybody holds (no manage power) makes nothing "below" its holders,
        /// so a role parked under it is not shared by every peer.
        /// </summary>
        public IReadOnlySet<string> ManagedRoles { get; private init; }

        /// <summary>Permissions of every held and managed role, plus the caller's direct permissions in O.</summary>
        public IReadOnlySet<string> HeldPermissions { get; private init; }

        /// <summary>Permissions of the held roles only, plus the caller's direct permissions in O: the cap on what a descendant may put on a role.</summary>
        public IReadOnlySet<string> OwnPermissions { get; private init; }

        /// <summary>
        /// True for a top user: its power to manage roles or users comes from a standalone held role
        /// (no Managed by) or from a direct permission. A top user acts as the organization's owner.
        /// A non-system caller that is not a top user is a descendant and acts only below its roles.
        /// A base role (one every member gets, see <see cref="Build"/>) never makes its holder top,
        /// even when it is standalone and carries a manage permission: otherwise every member would be
        /// an owner and could change every other member's access (pentest 2026-12-17, #346/#371).
        /// </summary>
        public bool IsTop { get; private init; }

        /// <summary>The held roles that give the power to manage roles or users.</summary>
        public IReadOnlySet<string> PowerRoles { get; private init; }

        /// <summary>Every non-archived role in O, by slug.</summary>
        public IEnumerable<Role> Roles => _roles.Values;

        /// <summary>
        /// A scope that holds nothing and made no reads: the system user's (no rule applies to it),
        /// or a non-system caller's for a check that needs only who the caller is (R6).
        /// </summary>
        public static GrantScope WithoutPower(GrantCaller caller) =>
            new(caller, new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase),
                new(StringComparer.Ordinal), new(StringComparer.OrdinalIgnoreCase), new(StringComparer.Ordinal));

        /// <summary>
        /// Computes a user caller's power in <see cref="GrantCaller.OrganizationId"/>.
        /// </summary>
        /// <param name="caller">The caller; must not be the system user.</param>
        /// <param name="callerUser">The caller's user document, or null when it no longer exists (holds nothing).</param>
        /// <param name="roles">Non-archived roles of the organization.</param>
        /// <param name="permissions">Non-archived permissions of the organization.</param>
        /// <param name="baseRoles">
        /// The organization's base roles, the ones every member gets (the tenant's sign-up roles in
        /// <c>default</c>, the organization's default member roles elsewhere). They never make a holder top.
        /// </param>
        public static GrantScope Build(
            GrantCaller caller,
            User? callerUser,
            IEnumerable<Role> roles,
            IEnumerable<Permission> permissions,
            IEnumerable<string>? baseRoles = null)
        {
            ArgumentNullException.ThrowIfNull(caller);

            var organizationId = caller.OrganizationId;
            var callerAccess = AccessAttributes.Read(callerUser?.Attributes)
                .TryGetValue(organizationId, out var ownValues)
                    ? ownValues
                    : new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            return BuildCore(
                caller,
                AccessGrantRules.GrantsIn(callerUser?.Roles, organizationId),
                AccessGrantRules.GrantsIn(callerUser?.Permissions, organizationId),
                callerAccess,
                roles,
                permissions,
                baseRoles);
        }

        /// <summary>
        /// Computes a client caller's power in <see cref="GrantCaller.OrganizationId"/>: the client's
        /// own roles and permissions. A client that is missing, inactive or of another organization
        /// holds nothing. A client has no access attributes.
        /// </summary>
        /// <param name="caller">The caller; must not be the system user.</param>
        /// <param name="client">The caller's client credential, or null when it no longer exists.</param>
        /// <param name="roles">Non-archived roles of the organization.</param>
        /// <param name="permissions">Non-archived permissions of the organization.</param>
        /// <param name="baseRoles">The organization's base roles; they never make a holder top.</param>
        public static GrantScope BuildForClient(
            GrantCaller caller,
            ClientCredential? client,
            IEnumerable<Role> roles,
            IEnumerable<Permission> permissions,
            IEnumerable<string>? baseRoles = null)
        {
            ArgumentNullException.ThrowIfNull(caller);

            // A blank organization on the credential reads as default, as it does for the caller.
            var clientOrganizationId = string.IsNullOrWhiteSpace(client?.OrganizationId)
                ? IdpConstants.DefaultOrganizationId
                : client.OrganizationId;
            var usable = client is { IsActive: true }
                && string.Equals(client.ItemId, caller.ClientId, StringComparison.Ordinal)
                && string.Equals(clientOrganizationId, caller.OrganizationId, StringComparison.Ordinal)
                    ? client
                    : null;

            return BuildCore(
                caller,
                AccessGrantRules.Clean(usable?.Roles),
                AccessGrantRules.Clean(usable?.Permissions),
                new Dictionary<string, HashSet<string>>(StringComparer.Ordinal),
                roles,
                permissions,
                baseRoles);
        }

        private static GrantScope BuildCore(
            GrantCaller caller,
            IEnumerable<string> grantedRoles,
            IEnumerable<string> directPermissions,
            Dictionary<string, HashSet<string>> callerAccess,
            IEnumerable<Role> roles,
            IEnumerable<Permission> permissions,
            IEnumerable<string>? baseRoles)
        {
            ArgumentNullException.ThrowIfNull(roles);
            ArgumentNullException.ThrowIfNull(permissions);

            var roleMap = new Dictionary<string, Role>(StringComparer.OrdinalIgnoreCase);
            foreach (var role in roles.Where(r => r is not null && !r.IsArchived && !string.IsNullOrWhiteSpace(r.Slug)))
            {
                roleMap[role.Slug] = role;
            }

            var (rolePermissions, resourcesById, catalogResources) = IndexPermissions(permissions);
            var baseRoleSet = new HashSet<string>(
                (baseRoles ?? []).Where(s => !string.IsNullOrWhiteSpace(s)),
                StringComparer.OrdinalIgnoreCase);

            var held = new HashSet<string>(grantedRoles.Where(roleMap.ContainsKey), StringComparer.OrdinalIgnoreCase);

            var direct = directPermissions.ToList();
            var powerRoles = held
                .Where(slug => (rolePermissions.GetValueOrDefault(slug) ?? []).Any(AccessGrantRules.IsManagePermission))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var managed = new HashSet<string>(
                roleMap.Values
                    .Where(r => (r.AncestorRoleSlugs ?? []).Any(powerRoles.Contains))
                    .Select(r => r.Slug),
                StringComparer.OrdinalIgnoreCase);

            var heldPermissions = new HashSet<string>(
                held.Concat(managed).SelectMany(slug => rolePermissions.GetValueOrDefault(slug) ?? []),
                StringComparer.OrdinalIgnoreCase);
            heldPermissions.UnionWith(direct);

            var ownPermissions = new HashSet<string>(
                held.SelectMany(slug => rolePermissions.GetValueOrDefault(slug) ?? []),
                StringComparer.OrdinalIgnoreCase);
            ownPermissions.UnionWith(direct);

            // A base role is held by every member, so it cannot mark anybody as the owner.
            var isTop = direct.Any(AccessGrantRules.IsManagePermission)
                || powerRoles.Any(slug => !baseRoleSet.Contains(slug) && IsStandalone(roleMap[slug]));

            return new GrantScope(caller, roleMap, rolePermissions, resourcesById, catalogResources, callerAccess)
            {
                HeldRoles = held,
                PowerRoles = powerRoles,
                ManagedRoles = managed,
                HeldPermissions = heldPermissions,
                OwnPermissions = ownPermissions,
                IsTop = isTop
            };
        }

        /// <summary>Role slug → resources it grants, permission item id → resource, and every resource, over live permissions.</summary>
        private static (Dictionary<string, HashSet<string>> RolePermissions, Dictionary<string, string> ResourcesById, HashSet<string> Catalog) IndexPermissions(
            IEnumerable<Permission> permissions)
        {
            var rolePermissions = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var resourcesById = new Dictionary<string, string>(StringComparer.Ordinal);
            var catalog = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var permission in permissions.Where(p => p is not null && !p.IsArchived && !string.IsNullOrWhiteSpace(p.Resource)))
            {
                catalog.Add(permission.Resource);

                if (!string.IsNullOrWhiteSpace(permission.ItemId))
                {
                    resourcesById[permission.ItemId] = permission.Resource;
                }

                foreach (var slug in (permission.Roles ?? []).Where(s => !string.IsNullOrWhiteSpace(s)))
                {
                    if (!rolePermissions.TryGetValue(slug, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        rolePermissions[slug] = set;
                    }

                    set.Add(permission.Resource);
                }
            }

            return (rolePermissions, resourcesById, catalog);
        }

        /// <summary>The non-archived role in O with this slug, or null (unknown or archived).</summary>
        public Role? FindRole(string? slug) =>
            !string.IsNullOrWhiteSpace(slug) && _roles.TryGetValue(slug, out var role) ? role : null;

        /// <summary><c>Permissions(R)</c>: the resource of every non-archived permission in O naming the role.</summary>
        public IReadOnlySet<string> PermissionsOf(string slug) =>
            _rolePermissions.TryGetValue(slug, out var set) ? set : Empty;

        /// <summary>The resource of a non-archived permission in O by its item id, or null.</summary>
        public string? ResourceOfPermissionId(string? itemId) =>
            !string.IsNullOrWhiteSpace(itemId) && _permissionResourcesById.TryGetValue(itemId, out var resource) ? resource : null;

        /// <summary>True when <paramref name="resource"/> is a live permission of O: the catalog a grant may draw from.</summary>
        public bool IsInCatalog(string? resource) =>
            !string.IsNullOrWhiteSpace(resource) && _catalogResources.Contains(resource);

        /// <summary>The caller's own access-attribute values for <paramref name="name"/> in O.</summary>
        public IReadOnlySet<string> CallerAccessValues(string name) =>
            _callerAccessAttributes.TryGetValue(name, out var values) ? values : Empty;

        /// <summary>True when the role has no Managed by: no parent and no ancestors.</summary>
        public static bool IsStandalone(Role role)
        {
            ArgumentNullException.ThrowIfNull(role);
            return string.IsNullOrWhiteSpace(role.ParentRoleSlug) && (role.AncestorRoleSlugs ?? []).Count == 0;
        }

        /// <summary>True when the role grants the power to manage roles or users in O.</summary>
        public bool CarriesManagePower(string slug) => PermissionsOf(slug).Any(AccessGrantRules.IsManagePermission);

        /// <summary>True when a descendant may hang a role under <paramref name="slug"/>: one of its power roles or a role below them.</summary>
        public bool MayParent(string slug) => PowerRoles.Contains(slug) || ManagedRoles.Contains(slug);

        /// <summary>True when <paramref name="slug"/> is held by the caller or is below a held role.</summary>
        public bool HoldsOrManages(string slug) => HeldRoles.Contains(slug) || ManagedRoles.Contains(slug);
    }
}
