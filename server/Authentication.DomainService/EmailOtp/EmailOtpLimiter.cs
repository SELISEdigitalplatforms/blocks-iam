using Blocks.Genesis;
using StackExchange.Redis;

namespace Authentication.DomainService.EmailOtp
{
    /// <summary>The answer of one counted request: whether it is within the limit, and when the window ends.</summary>
    public sealed record EmailOtpLimitResult(bool IsAllowed, int RetryAfterSeconds);

    public interface IEmailOtpLimiter
    {
        /// <summary>Counts one send for the tenant and IP in a fixed one-hour window.</summary>
        Task<EmailOtpLimitResult> HitIpAsync(string tenantId, string ipAddress, int limit);

        /// <summary>Counts one send for the tenant and email in a fixed one-hour window, whether or not an account exists.</summary>
        Task<EmailOtpLimitResult> HitEmailAsync(string tenantId, string normalizedEmail, int limit);

        /// <summary>
        /// Takes the account-creation lock for an email (set only if absent, 30 s). Returns the owner token, or null
        /// while someone else holds it.
        /// </summary>
        Task<string?> TryLockCreationAsync(string tenantId, string normalizedEmail);

        /// <summary>Releases the lock only when <paramref name="ownerToken"/> still owns it.</summary>
        Task ReleaseCreationAsync(string tenantId, string normalizedEmail, string ownerToken);
    }

    /// <summary>
    /// Fixed-window counters and the creation lock in Redis. Increment and expiry happen in one script, so a counter
    /// never outlives its window. Emails and IPs appear in key names only as SHA-256.
    /// </summary>
    public sealed class EmailOtpLimiter : IEmailOtpLimiter
    {
        // Returns {count, secondsLeft}. The expiry is set with the first hit, and repaired if a key ever lacks one.
        private const string HitScript = @"
local n = redis.call('INCR', KEYS[1])
if n == 1 then redis.call('EXPIRE', KEYS[1], ARGV[1]) end
local ttl = redis.call('TTL', KEYS[1])
if ttl < 0 then
  redis.call('EXPIRE', KEYS[1], ARGV[1])
  ttl = tonumber(ARGV[1])
end
return {n, ttl}";

        private const string ReleaseScript = @"
if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
return 0";

        private readonly ICacheClient _cacheClient;

        public EmailOtpLimiter(ICacheClient cacheClient)
        {
            _cacheClient = cacheClient;
        }

        public static string IpKey(string tenantId, string ipAddress) =>
            $"iam:{tenantId}:email-otp:limit:ip:{EmailOtpSecrets.Sha256Hex(ipAddress)}";

        public static string EmailKey(string tenantId, string normalizedEmail) =>
            $"iam:{tenantId}:email-otp:limit:email:{EmailOtpSecrets.Sha256Hex(normalizedEmail)}";

        public static string CreationLockKey(string tenantId, string normalizedEmail) =>
            $"iam:{tenantId}:email-otp:create:{EmailOtpSecrets.Sha256Hex(normalizedEmail)}";

        public Task<EmailOtpLimitResult> HitIpAsync(string tenantId, string ipAddress, int limit) =>
            HitAsync(IpKey(tenantId, ipAddress), limit);

        public Task<EmailOtpLimitResult> HitEmailAsync(string tenantId, string normalizedEmail, int limit) =>
            HitAsync(EmailKey(tenantId, normalizedEmail), limit);

        public Task<string?> TryLockCreationAsync(string tenantId, string normalizedEmail) =>
            EmailOtpChallengeStore.GuardAsync(async () =>
            {
                var token = Guid.NewGuid().ToString("n");
                var taken = await Database().StringSetAsync(
                    CreationLockKey(tenantId, normalizedEmail),
                    token,
                    TimeSpan.FromSeconds(EmailOtpLimits.CreationLockSeconds),
                    When.NotExists);
                return taken ? token : null;
            });

        public Task ReleaseCreationAsync(string tenantId, string normalizedEmail, string ownerToken) =>
            EmailOtpChallengeStore.GuardAsync(() =>
                Database().ScriptEvaluateAsync(ReleaseScript, [CreationLockKey(tenantId, normalizedEmail)], [ownerToken]));

        private Task<EmailOtpLimitResult> HitAsync(string key, int limit) =>
            EmailOtpChallengeStore.GuardAsync(async () =>
            {
                var result = EmailOtpChallengeStore.AsArray(await Database().ScriptEvaluateAsync(
                    HitScript, [key], [EmailOtpLimits.LimitWindowSeconds]));
                var count = (long)result[0];
                var secondsLeft = Math.Max(1, (int)result[1]);
                return new EmailOtpLimitResult(count <= limit, secondsLeft);
            });

        private IDatabase Database() => _cacheClient.CacheDatabase();
    }
}
