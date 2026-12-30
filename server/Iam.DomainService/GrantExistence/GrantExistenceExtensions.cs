using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Iam.DomainService.GrantExistence
{
    public static class GrantExistenceExtensions
    {
        /// <summary>Registers the check. Safe to call from both registration roots: everything is TryAdd.</summary>
        public static IServiceCollection AddGrantExistenceCheck(this IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.TryAddSingleton<IGrantExistenceRepository, GrantExistenceRepository>();
            services.TryAddSingleton<IGrantExistenceCheck, GrantExistenceCheck>();

            return services;
        }

        /// <summary>
        /// <see cref="IGrantExistenceCheck.CheckAsync"/>, tolerant of a service that was not wired. DI always wires
        /// it; the test fixtures that build the services by hand do not, and for them nothing changes.
        /// </summary>
        public static async Task<Dictionary<string, string>?> CheckIfWiredAsync(
            this IGrantExistenceCheck? check, GrantLookup where, params GrantField[] fields) =>
            check is null ? null : await check.CheckAsync(where, fields).ConfigureAwait(false);

        /// <summary><see cref="IGrantExistenceCheck.CheckPermissionIdsAsync"/>, tolerant of a service that was not wired.</summary>
        public static async Task<Dictionary<string, string>?> CheckPermissionIdsIfWiredAsync(
            this IGrantExistenceCheck? check, string field, IEnumerable<string>? permissionIds, string organizationId, string roleSlug) =>
            check is null ? null : await check.CheckPermissionIdsAsync(field, permissionIds, organizationId, roleSlug).ConfigureAwait(false);
    }
}
