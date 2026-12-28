namespace Iam.DomainService.Accounts
{
    /// <summary>
    /// Limits the account locked mail and in-app notice to one per hour and three per UTC day per account,
    /// within the tenant. <c>UserLocked</c> is not limited.
    /// </summary>
    public interface IAccountLockNoticeLimiter
    {
        /// <summary>
        /// True when a notice may be sent now; it then counts as sent. False when one was sent in the last
        /// hour, three were sent this UTC day, or Redis cannot be reached (logged as a warning).
        /// </summary>
        Task<bool> TryAcquireAsync(string tenantId, string userId, DateTime nowUtc);
    }
}
