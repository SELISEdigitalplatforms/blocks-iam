using Iam.DomainService.Utilities;

namespace Iam.DomainService.GrantExistence
{
    /// <summary>Where a role or permission has to exist to be saved.</summary>
    public sealed record GrantLookup
    {
        private GrantLookup(string? organizationId) => OrganizationId = organizationId;

        /// <summary>The organization to look in, or null for any organization of the project.</summary>
        public string? OrganizationId { get; }

        /// <summary>Any organization of the project: for settings that belong to no single organization.</summary>
        public static GrantLookup AnywhereInProject { get; } = new((string?)null);

        /// <summary>The organization that new organizations are copied from.</summary>
        public static GrantLookup InDefaultOrganization { get; } = new(IdpConstants.DefaultOrganizationId);

        /// <summary>One organization. Blank is the default organization, as everywhere a role is saved.</summary>
        public static GrantLookup InOrganization(string? organizationId) =>
            string.IsNullOrWhiteSpace(organizationId) ? InDefaultOrganization : new GrantLookup(organizationId);
    }

    public enum GrantKind
    {
        Role,
        Permission
    }

    /// <summary>
    /// One field of a request that names roles (by slug) or permissions (by resource), with what is stored for
    /// it now. Only values that are not stored yet are checked, so an old value that no longer exists never
    /// blocks an unrelated edit and can always be removed.
    /// </summary>
    public sealed record GrantField
    {
        private GrantField(GrantKind kind, string name, IEnumerable<string>? requested, IEnumerable<string>? stored)
        {
            Kind = kind;
            Name = name;
            // Compared exactly: slugs and resources are matched exactly where they are used, so another
            // spelling of a stored value is a new value.
            var known = (stored ?? []).ToHashSet(StringComparer.Ordinal);
            NewValues = (requested ?? [])
                .Select(value => value ?? string.Empty)
                .Where(value => !known.Contains(value))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        public GrantKind Kind { get; }

        /// <summary>The field name, used as the error key.</summary>
        public string Name { get; }

        /// <summary>The requested values that are not stored yet, in request order.</summary>
        public IReadOnlyList<string> NewValues { get; }

        public static GrantField Roles(string name, IEnumerable<string>? requested, IEnumerable<string>? stored = null) =>
            new(GrantKind.Role, name, requested, stored);

        public static GrantField Permissions(string name, IEnumerable<string>? requested, IEnumerable<string>? stored = null) =>
            new(GrantKind.Permission, name, requested, stored);
    }
}
