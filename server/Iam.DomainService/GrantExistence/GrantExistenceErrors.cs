namespace Iam.DomainService.GrantExistence
{
    /// <summary>The errors for a role or permission that does not exist. The key is the request field.</summary>
    public static class GrantExistenceErrors
    {
        private const string UnknownRolePrefix = "Unknown role: ";
        private const string UnknownPermissionPrefix = "Unknown permission: ";

        public static string Unknown(GrantKind kind, string value) =>
            (kind == GrantKind.Role ? UnknownRolePrefix : UnknownPermissionPrefix) + value;

        /// <summary>
        /// True when <paramref name="errors"/> names an unknown role or permission. Some endpoints answer 200 with
        /// <c>isSuccess: false</c> for their older errors; these are always a 400.
        /// </summary>
        public static bool IsUnknownGrant(IDictionary<string, string>? errors) =>
            errors is not null && errors.Values.Any(message =>
                message is not null
                && (message.StartsWith(UnknownRolePrefix, StringComparison.Ordinal)
                    || message.StartsWith(UnknownPermissionPrefix, StringComparison.Ordinal)));
    }
}
