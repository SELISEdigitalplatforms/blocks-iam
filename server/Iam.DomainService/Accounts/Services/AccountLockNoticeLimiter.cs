using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Blocks.Genesis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace Iam.DomainService.Accounts
{
    /// <summary>
    /// Redis-backed <see cref="IAccountLockNoticeLimiter"/>: an hourly key set with SET NX EX, then a daily
    /// counter (INCR, with an expiry set when the key is created). The user id is hashed in both keys.
    /// </summary>
    public sealed class AccountLockNoticeLimiter : IAccountLockNoticeLimiter
    {
        public const int MaxNoticesPerDay = 3;
        public static readonly TimeSpan HourWindow = TimeSpan.FromSeconds(3600);
        public static readonly TimeSpan DayKeyLifetime = TimeSpan.FromSeconds(90000);

        private readonly ICacheClient _cacheClient;
        private readonly ILogger<AccountLockNoticeLimiter> _logger;

        public AccountLockNoticeLimiter(ICacheClient cacheClient, ILogger<AccountLockNoticeLimiter>? logger)
        {
            _cacheClient = cacheClient;
            _logger = logger ?? NullLogger<AccountLockNoticeLimiter>.Instance;
        }

        public static string HourKey(string tenantId, string userId) =>
            $"iam:{tenantId}:lock-notice:hour:{Sha256Hex(userId)}";

        public static string DayKey(string tenantId, string userId, DateTime nowUtc) =>
            $"iam:{tenantId}:lock-notice:day:{nowUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}:{Sha256Hex(userId)}";

        public async Task<bool> TryAcquireAsync(string tenantId, string userId, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(userId))
            {
                return false;
            }

            try
            {
                var db = _cacheClient.CacheDatabase();
                if (!await db.StringSetAsync(HourKey(tenantId, userId), "1", HourWindow, When.NotExists))
                {
                    return false;
                }

                var dayKey = DayKey(tenantId, userId, nowUtc);
                var sentToday = await db.StringIncrementAsync(dayKey);
                if (sentToday == 1)
                {
                    await db.KeyExpireAsync(dayKey, DayKeyLifetime);
                }

                return sentToday <= MaxNoticesPerDay;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Account locked notice limiter could not reach Redis; the notice is skipped");
                return false;
            }
        }

        private static string Sha256Hex(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }
}
