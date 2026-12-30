using Iam.DomainService.Utilities;

namespace Iam.DomainService.GrantExistence
{
    /// <summary>
    /// Whether the roles and permissions a request names exist. The one check behind every endpoint that saves
    /// them, so no service has its own.
    /// <para>
    /// It runs for every caller, the console and the CLI included, unlike the access grant rules, which skip
    /// system callers. Call it after those rules: a caller they refuse must keep getting their generic 403, or
    /// the answers here would tell it which roles exist. Call it from admin endpoints only: sign-in, sign-up and
    /// the queue workers must not start failing on a value that was saved before.
    /// </para>
    /// </summary>
    public interface IGrantExistenceCheck
    {
        /// <summary>
        /// The first unknown value of every field, keyed by field name, or null when all new values exist.
        /// </summary>
        Task<Dictionary<string, string>?> CheckAsync(GrantLookup where, params GrantField[] fields);

        /// <summary>
        /// The same for <paramref name="permissionIds"/> added to a role: each must be a permission of the role's
        /// organization that is not archived. An id the role already has is not checked.
        /// </summary>
        Task<Dictionary<string, string>?> CheckPermissionIdsAsync(
            string field, IEnumerable<string>? permissionIds, string organizationId, string roleSlug);

        /// <summary>The values of <paramref name="values"/> that exist, for a caller with its own error format.</summary>
        Task<IReadOnlySet<string>> GetExistingAsync(GrantKind kind, IEnumerable<string> values, GrantLookup where);
    }

    public sealed class GrantExistenceCheck : IGrantExistenceCheck
    {
        /// <summary>
        /// How long after an organization, or a role or permission of the default organization, was created its
        /// copies may still be on their way. A worker makes them, normally within seconds.
        /// </summary>
        public static readonly TimeSpan CopyWindow = TimeSpan.FromHours(1);

        private readonly IGrantExistenceRepository _repository;

        public GrantExistenceCheck(IGrantExistenceRepository repository)
        {
            _repository = repository;
        }

        /// <summary>The clock; replaceable in tests.</summary>
        public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

        public async Task<Dictionary<string, string>?> CheckAsync(GrantLookup where, params GrantField[] fields)
        {
            ArgumentNullException.ThrowIfNull(where);
            ArgumentNullException.ThrowIfNull(fields);

            var errors = new Dictionary<string, string>();
            foreach (var ofOneKind in fields.GroupBy(field => field.Kind))
            {
                var existing = await GetExistingAsync(ofOneKind.Key, ofOneKind.SelectMany(field => field.NewValues), where)
                    .ConfigureAwait(false);
                foreach (var field in ofOneKind)
                {
                    AddFirstUnknown(errors, field.Kind, field.Name, field.NewValues, existing);
                }
            }

            return errors.Count > 0 ? errors : null;
        }

        public async Task<Dictionary<string, string>?> CheckPermissionIdsAsync(
            string field, IEnumerable<string>? permissionIds, string organizationId, string roleSlug)
        {
            var ids = Distinct(permissionIds ?? []);
            if (ids.Count == 0)
            {
                return null;
            }

            var existing = await _repository.GetAssignablePermissionIdsAsync(ids, organizationId, roleSlug).ConfigureAwait(false);
            var errors = new Dictionary<string, string>();
            AddFirstUnknown(errors, GrantKind.Permission, field, ids, existing);
            return errors.Count > 0 ? errors : null;
        }

        public async Task<IReadOnlySet<string>> GetExistingAsync(GrantKind kind, IEnumerable<string> values, GrantLookup where)
        {
            ArgumentNullException.ThrowIfNull(values);
            ArgumentNullException.ThrowIfNull(where);

            var wanted = Distinct(values);
            if (wanted.Count == 0)
            {
                return new HashSet<string>(StringComparer.Ordinal);
            }

            var existing = await _repository.GetLiveAsync(kind, wanted, where.OrganizationId).ConfigureAwait(false);
            var missing = wanted.Where(value => !existing.Contains(value)).ToList();
            if (missing.Count > 0 && where.OrganizationId is { } organizationId && organizationId != IdpConstants.DefaultOrganizationId)
            {
                existing.UnionWith(await _repository
                    .GetAwaitingCopyAsync(kind, missing, organizationId, UtcNow() - CopyWindow)
                    .ConfigureAwait(false));
            }

            return existing;
        }

        private static void AddFirstUnknown(
            Dictionary<string, string> errors, GrantKind kind, string field, IEnumerable<string> values, IReadOnlySet<string> existing)
        {
            var unknown = values.FirstOrDefault(value => !existing.Contains(value));
            if (unknown is not null)
            {
                errors[field] = GrantExistenceErrors.Unknown(kind, unknown);
            }
        }

        private static List<string> Distinct(IEnumerable<string> values) =>
            values.Select(value => value ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
    }
}
