using FluentAssertions;
using Iam.DomainService.Accounts;
using Microsoft.Extensions.Logging;
using XUnitTest.TestDoubles;
using XUnitTest.TestSupport;

namespace XUnitTest.IamTests.Accounts.Services
{
    /// <summary>
    /// SPEC36 C5/C6/C14 (D8): one lock notice an hour and three a UTC day per account, tenant-scoped keys,
    /// and no notice (with a warning) when Redis cannot be reached. Real Redis: the SET NX EX and INCR are
    /// the thing under test.
    /// </summary>
    public sealed class AccountLockNoticeLimiterTests : IDisposable
    {
        private readonly RealRedis _redis = new();
        private readonly CapturingLogger<AccountLockNoticeLimiter> _log = new();
        private static readonly DateTime Now = new(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);

        public void Dispose() => _redis.Dispose();

        private AccountLockNoticeLimiter Limiter() => new(_redis.CacheClient(), _log);

        [Fact]
        public void Keys_AreTenantScoped_AndHashTheUserId()
        {
            AccountLockNoticeLimiter.HourKey("T1", "user-1").Should().MatchRegex("^iam:T1:lock-notice:hour:[0-9a-f]{64}$");
            AccountLockNoticeLimiter.DayKey("T1", "user-1", Now).Should().MatchRegex("^iam:T1:lock-notice:day:20261223:[0-9a-f]{64}$");
            AccountLockNoticeLimiter.HourKey("T1", "user-1").Should().NotContain("user-1");
        }

        [RealRedisFact]
        [Trait("Category", "RedisIntegration")]
        public async Task OnePerHour_TheSecondLockWithinTheHourGetsNoNotice()
        {
            var tenant = _redis.NewTenant();
            var limiter = Limiter();

            (await limiter.TryAcquireAsync(tenant, "user-1", Now)).Should().BeTrue();
            (await limiter.TryAcquireAsync(tenant, "user-1", Now.AddMinutes(20))).Should().BeFalse("E5: within the hour");

            var ttl = await _redis.Database.KeyTimeToLiveAsync(AccountLockNoticeLimiter.HourKey(tenant, "user-1"));
            ttl.Should().NotBeNull();
            ttl!.Value.Should().BeCloseTo(TimeSpan.FromSeconds(3600), TimeSpan.FromSeconds(5));
            var dayTtl = await _redis.Database.KeyTimeToLiveAsync(AccountLockNoticeLimiter.DayKey(tenant, "user-1", Now));
            dayTtl!.Value.Should().BeCloseTo(TimeSpan.FromSeconds(90000), TimeSpan.FromSeconds(5));
        }

        [RealRedisFact]
        [Trait("Category", "RedisIntegration")]
        public async Task ThreePerUtcDay_TheFourthLockOfTheDayGetsNoNotice()
        {
            var tenant = _redis.NewTenant();
            var limiter = Limiter();
            var hourKey = AccountLockNoticeLimiter.HourKey(tenant, "user-1");

            for (var i = 0; i < 3; i++)
            {
                (await limiter.TryAcquireAsync(tenant, "user-1", Now.AddHours(i * 2))).Should().BeTrue("notice {0} of the day", i + 1);
                await _redis.Database.KeyDeleteAsync(hourKey); // more than an hour passes
            }

            (await limiter.TryAcquireAsync(tenant, "user-1", Now.AddHours(7))).Should().BeFalse("E10: the 4th of one UTC day");
            await _redis.Database.KeyDeleteAsync(hourKey);
            (await limiter.TryAcquireAsync(tenant, "user-1", Now.AddDays(1))).Should().BeTrue("a new UTC day has its own count");
        }

        [RealRedisFact]
        [Trait("Category", "RedisIntegration")]
        public async Task TenantsAndUsers_AreCountedSeparately()
        {
            var t1 = _redis.NewTenant();
            var t2 = _redis.NewTenant();
            var limiter = Limiter();

            (await limiter.TryAcquireAsync(t1, "same-id", Now)).Should().BeTrue();
            (await limiter.TryAcquireAsync(t2, "same-id", Now)).Should().BeTrue("C14: another tenant's user with the same id");
            (await limiter.TryAcquireAsync(t1, "other-id", Now)).Should().BeTrue();
        }

        [RealRedisFact]
        [Trait("Category", "RedisIntegration")]
        public async Task ParallelLocks_OnlyOneGetsTheNotice()
        {
            var tenant = _redis.NewTenant();
            var limiter = Limiter();

            var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => limiter.TryAcquireAsync(tenant, "user-1", Now))));

            results.Count(r => r).Should().Be(1);
        }

        [Fact]
        public async Task RedisUnreachable_NoNotice_AndAWarning()
        {
            var limiter = new AccountLockNoticeLimiter(RealRedis.CacheClientFor(RealRedis.Unreachable()), _log);

            (await limiter.TryAcquireAsync("T1", "user-1", Now)).Should().BeFalse();

            _log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning);
        }

        [Fact]
        public async Task MissingTenantOrUser_NoNotice()
        {
            var limiter = new AccountLockNoticeLimiter(RealRedis.CacheClientFor(RealRedis.Unreachable()), _log);

            (await limiter.TryAcquireAsync("", "user-1", Now)).Should().BeFalse();
            (await limiter.TryAcquireAsync("T1", " ", Now)).Should().BeFalse();
            _log.Entries.Should().BeEmpty();
        }
    }
}
