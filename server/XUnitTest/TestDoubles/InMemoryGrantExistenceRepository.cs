using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.GrantExistence;

namespace XUnitTest.TestDoubles
{
    /// <summary>
    /// The roles, permissions and organizations of a project in lists, read by the rules of
    /// <see cref="GrantExistenceRepository"/> (GrantExistenceRepositoryRealMongoTests pins those on a real Mongo).
    /// </summary>
    internal sealed class InMemoryGrantExistenceRepository : IGrantExistenceRepository
    {
        private const string DefaultOrganization = "default";

        /// <summary>Older than the window in which a copy may still be on its way.</summary>
        private static readonly DateTime LongAgo = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public List<Role> Roles { get; } = [];
        public List<Permission> Permissions { get; } = [];
        public List<Organization> Organizations { get; } = [];

        /// <summary>Every read of existing values: the kind and the organization (null: the whole project).</summary>
        public List<(GrantKind Kind, string? OrganizationId)> LiveReads { get; } = [];

        public InMemoryGrantExistenceRepository WithRole(
            string slug, string organizationId = DefaultOrganization, bool archived = false, DateTime? created = null)
        {
            Roles.Add(new Role
            {
                ItemId = $"role-id-{organizationId}-{slug}", Slug = slug, Name = slug, OrganizationId = organizationId,
                IsArchived = archived, CreatedDate = created ?? LongAgo
            });
            return this;
        }

        public InMemoryGrantExistenceRepository WithPermission(
            string resource, string organizationId = DefaultOrganization, bool archived = false, DateTime? created = null, params string[] roles)
        {
            Permissions.Add(new Permission
            {
                ItemId = $"permission-id-{organizationId}-{resource}", Resource = resource, Name = resource, OrganizationId = organizationId,
                IsArchived = archived, CreatedDate = created ?? LongAgo, Roles = [.. roles]
            });
            return this;
        }

        public InMemoryGrantExistenceRepository WithOrganization(string id, DateTime? created = null)
        {
            Organizations.Add(new Organization { ItemId = id, Name = id, CreatedDate = created ?? LongAgo });
            return this;
        }

        /// <summary>
        /// The cases every endpoint is tested with: "known" exists in <paramref name="organizationId"/>, "archived"
        /// is archived there, "elsewhere" exists in another organization only. The same for roles and permissions.
        /// </summary>
        public static InMemoryGrantExistenceRepository Standard(string organizationId) =>
            new InMemoryGrantExistenceRepository()
                .WithRole("known", organizationId)
                .WithRole("archived", organizationId, archived: true)
                .WithRole("elsewhere", "org-elsewhere")
                .WithPermission("known", organizationId)
                .WithPermission("archived", organizationId, archived: true)
                .WithPermission("elsewhere", "org-elsewhere");

        public Task<HashSet<string>> GetLiveAsync(GrantKind kind, IReadOnlyCollection<string> values, string? organizationId)
        {
            LiveReads.Add((kind, organizationId));
            return Task.FromResult(Entries(kind)
                .Where(e => !e.IsArchived && (organizationId is null || e.OrganizationId == organizationId) && values.Contains(e.Name))
                .Select(e => e.Name)
                .ToHashSet(StringComparer.Ordinal));
        }

        public Task<HashSet<string>> GetAwaitingCopyAsync(
            GrantKind kind, IReadOnlyCollection<string> values, string organizationId, DateTime createdSince)
        {
            var isNew = Organizations.Exists(o => o.ItemId == organizationId && o.CreatedDate >= createdSince);
            var copied = Entries(kind).Where(e => e.OrganizationId == organizationId).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            return Task.FromResult(Entries(kind)
                .Where(e => !e.IsArchived && e.OrganizationId == DefaultOrganization && values.Contains(e.Name))
                .Where(e => isNew || e.Created >= createdSince)
                .Select(e => e.Name)
                .Where(name => !copied.Contains(name))
                .ToHashSet(StringComparer.Ordinal));
        }

        public Task<HashSet<string>> GetAssignablePermissionIdsAsync(
            IReadOnlyCollection<string> permissionIds, string organizationId, string roleSlug) =>
            Task.FromResult(Permissions
                .Where(p => p.OrganizationId == organizationId && permissionIds.Contains(p.ItemId))
                .Where(p => !p.IsArchived || p.Roles.Contains(roleSlug))
                .Select(p => p.ItemId)
                .ToHashSet(StringComparer.Ordinal));

        private IEnumerable<(string Name, string? OrganizationId, bool IsArchived, DateTime Created)> Entries(GrantKind kind) =>
            kind == GrantKind.Role
                ? Roles.Select(r => (r.Slug, r.OrganizationId, r.IsArchived, r.CreatedDate))
                : Permissions.Select(p => (p.Resource, p.OrganizationId, p.IsArchived, p.CreatedDate));
    }
}
