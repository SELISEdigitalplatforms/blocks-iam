using System.Linq.Expressions;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Services;
using Iam.DomainService.Utilities;
using MongoDB.Driver;

namespace Iam.DomainService.GrantExistence
{
    /// <summary>The reads behind <see cref="IGrantExistenceCheck"/>.</summary>
    public interface IGrantExistenceRepository
    {
        /// <summary>
        /// The values that name a role (by slug) or permission (by resource) that is not archived, in one
        /// organization or, with null, in any organization of the project.
        /// </summary>
        Task<HashSet<string>> GetLiveAsync(GrantKind kind, IReadOnlyCollection<string> values, string? organizationId);

        /// <summary>
        /// The values the organization has no copy of yet but is about to get: they exist in the default
        /// organization, and either the organization or that role or permission was created since
        /// <paramref name="createdSince"/>. An archived copy is a copy, so its value is not returned.
        /// </summary>
        Task<HashSet<string>> GetAwaitingCopyAsync(
            GrantKind kind, IReadOnlyCollection<string> values, string organizationId, DateTime createdSince);

        /// <summary>
        /// The ids that name a permission of the organization that is not archived, or one the role already has.
        /// </summary>
        Task<HashSet<string>> GetAssignablePermissionIdsAsync(
            IReadOnlyCollection<string> permissionIds, string organizationId, string roleSlug);
    }

    /// <summary>
    /// Reads the collections directly, without the caller's row rules: a rule that hides a role from the caller
    /// must not turn it into one that does not exist. Only the names the caller sent are ever matched, and none
    /// of the documents is returned.
    /// </summary>
    public sealed class GrantExistenceRepository : IGrantExistenceRepository
    {
        private readonly IIdentityAccessManagementRepository _repository;

        public GrantExistenceRepository(IIdentityAccessManagementRepository repository)
        {
            _repository = repository;
        }

        public Task<HashSet<string>> GetLiveAsync(GrantKind kind, IReadOnlyCollection<string> values, string? organizationId) =>
            kind == GrantKind.Role
                ? FindNamesAsync<Role>(role => role.Slug, values, Live<Role>(role => role.IsArchived) & In<Role>(role => role.OrganizationId, organizationId))
                : FindNamesAsync<Permission>(permission => permission.Resource, values, Live<Permission>(permission => permission.IsArchived) & In<Permission>(permission => permission.OrganizationId, organizationId));

        public async Task<HashSet<string>> GetAwaitingCopyAsync(
            GrantKind kind, IReadOnlyCollection<string> values, string organizationId, DateTime createdSince)
        {
            var organization = Builders<Organization>.Filter.Eq(x => x.ItemId, organizationId)
                & Builders<Organization>.Filter.Gte(x => x.CreatedDate, createdSince);
            var isNewOrganization = await _repository.GetCollection<Organization>()
                .Find(organization)
                .Limit(1)
                .CountDocumentsAsync()
                .ConfigureAwait(false) > 0;

            var awaiting = kind == GrantKind.Role
                ? await FindNamesAsync<Role>(
                    role => role.Slug,
                    values,
                    Live<Role>(role => role.IsArchived)
                        & In<Role>(role => role.OrganizationId, IdpConstants.DefaultOrganizationId)
                        & CreatedSince<Role>(role => role.CreatedDate, isNewOrganization ? null : createdSince)).ConfigureAwait(false)
                : await FindNamesAsync<Permission>(
                    permission => permission.Resource,
                    values,
                    Live<Permission>(permission => permission.IsArchived)
                        & In<Permission>(permission => permission.OrganizationId, IdpConstants.DefaultOrganizationId)
                        & CreatedSince<Permission>(permission => permission.CreatedDate, isNewOrganization ? null : createdSince)).ConfigureAwait(false);
            if (awaiting.Count == 0)
            {
                return awaiting;
            }

            awaiting.ExceptWith(kind == GrantKind.Role
                ? await FindNamesAsync<Role>(role => role.Slug, awaiting, In<Role>(role => role.OrganizationId, organizationId)).ConfigureAwait(false)
                : await FindNamesAsync<Permission>(permission => permission.Resource, awaiting, In<Permission>(permission => permission.OrganizationId, organizationId)).ConfigureAwait(false));
            return awaiting;
        }

        public Task<HashSet<string>> GetAssignablePermissionIdsAsync(
            IReadOnlyCollection<string> permissionIds, string organizationId, string roleSlug) =>
            FindNamesAsync<Permission>(
                permission => permission.ItemId,
                permissionIds,
                In<Permission>(permission => permission.OrganizationId, organizationId)
                    & (Live<Permission>(permission => permission.IsArchived)
                        | Builders<Permission>.Filter.AnyEq(permission => permission.Roles, roleSlug)));

        /// <summary>
        /// Ne(..., true), not Eq(..., false): a document written before IsArchived existed has no such field and
        /// is live.
        /// </summary>
        private static FilterDefinition<T> Live<T>(Expression<Func<T, bool>> isArchived) =>
            Builders<T>.Filter.Ne(isArchived, true);

        private static FilterDefinition<T> In<T>(Expression<Func<T, string?>> organizationOf, string? organizationId) =>
            organizationId is null ? Builders<T>.Filter.Empty : Builders<T>.Filter.Eq(organizationOf, organizationId);

        private static FilterDefinition<T> CreatedSince<T>(Expression<Func<T, DateTime>> createdDate, DateTime? since) =>
            since is null ? Builders<T>.Filter.Empty : Builders<T>.Filter.Gte(createdDate, since.Value);

        private async Task<HashSet<string>> FindNamesAsync<T>(
            Expression<Func<T, string>> name, IReadOnlyCollection<string> values, FilterDefinition<T> filter)
        {
            var names = await _repository.GetCollection<T>()
                .Find(Builders<T>.Filter.In(name, values) & filter)
                .Project(name)
                .ToListAsync()
                .ConfigureAwait(false);
            return names.ToHashSet(StringComparer.Ordinal);
        }
    }
}
