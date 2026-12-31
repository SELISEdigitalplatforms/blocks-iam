using Authentication.DomainService.EmailOtp;
using FluentAssertions;
using StackExchange.Redis;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth.EmailOtp;

/// <summary>
/// Spec #822 §6 "Redis challenge" and "Limits" against the local throwaway test Redis: the Lua scripts are what makes
/// counting, comparing and deleting atomic, which a mock cannot show (C3, C4, C9, C17, H13).
/// </summary>
public sealed class EmailOtpChallengeStoreRedisTests : IDisposable
{
    private static readonly string Salt = Guid.NewGuid().ToString("n");
    private readonly RealRedis _redis = new();

    public void Dispose() => _redis.Dispose();

    private EmailOtpChallengeStore Store() => new(_redis.CacheClient());

    private EmailOtpLimiter Limiter() => new(_redis.CacheClient());

    private static (EmailOtpChallenge Challenge, string Code, string Secret) NewChallenge(string tenant, long? sentUnix = null, int lifetime = 300)
    {
        var id = EmailOtpSecrets.NewChallengeId();
        var code = EmailOtpSecrets.NewCode();
        var secret = EmailOtpSecrets.NewBrowserSecret();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return (new EmailOtpChallenge
        {
            ChallengeId = id,
            TenantId = tenant,
            Email = "new@example.com",
            CodeHmac = EmailOtpSecrets.CodeHmac(Salt, id, code),
            SecretHash = EmailOtpSecrets.Sha256Hex(secret),
            LastSentUnix = sentUnix ?? now,
            ExpiresUnix = now + lifetime
        }, code, secret);
    }

    private static string WrongCode(string code) => code == "000000" ? "000001" : "000000";

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Create_OneHashKey_LivingAtMost300Seconds_WithoutThePlainCodeOrSecret()
    {
        var tenant = _redis.NewTenant();
        var (challenge, code, secret) = NewChallenge(tenant);

        await Store().CreateAsync(challenge);

        var key = EmailOtpChallengeStore.Key(tenant, challenge.ChallengeId);
        key.Should().Be($"iam:{tenant}:email-otp:challenge:{challenge.ChallengeId}");
        (await _redis.Database.KeyTypeAsync(key)).Should().Be(RedisType.Hash);
        var ttl = await _redis.Database.KeyTimeToLiveAsync(key);
        ttl!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(290)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(300));

        // C17: neither the code nor the browser secret is in Redis in plain text.
        var values = (await _redis.Database.HashGetAllAsync(key)).Select(e => e.Value.ToString()).ToList();
        values.Should().NotContain(code).And.NotContain(secret);
        values.Should().Contain("new@example.com");

        var read = await Store().GetAsync(tenant, challenge.ChallengeId);
        read.Should().BeEquivalentTo(challenge);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Get_UnknownOrOtherTenant_IsNull()
    {
        var tenant = _redis.NewTenant();
        var (challenge, _, _) = NewChallenge(tenant);
        await Store().CreateAsync(challenge);

        (await Store().GetAsync(tenant, EmailOtpSecrets.NewChallengeId())).Should().BeNull();
        (await Store().GetAsync(_redis.NewTenant(), challenge.ChallengeId)).Should().BeNull();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Check_RightCode_ReturnsTheEmail_AndDeletesTheChallenge()
    {
        var tenant = _redis.NewTenant();
        var (challenge, code, _) = NewChallenge(tenant);
        await Store().CreateAsync(challenge);

        var result = await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, code), 5);

        result.Status.Should().Be(EmailOtpCheckStatus.Verified);
        result.Email.Should().Be("new@example.com");
        (await _redis.Database.KeyExistsAsync(EmailOtpChallengeStore.Key(tenant, challenge.ChallengeId))).Should().BeFalse();

        // Replay: the same right code again finds nothing (C4).
        (await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, code), 5))
            .Status.Should().Be(EmailOtpCheckStatus.Missing);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Check_FourWrongCodes_AreCounted_TheFifthSpendsIt_AndTheRightCodeThenFails()
    {
        var tenant = _redis.NewTenant();
        var (challenge, code, _) = NewChallenge(tenant);
        await Store().CreateAsync(challenge);
        var wrong = EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, WrongCode(code));

        for (var i = 1; i <= 4; i++)
        {
            var result = await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, wrong, 5);
            result.Status.Should().Be(EmailOtpCheckStatus.WrongCode);
            result.WrongCodes.Should().Be(i);
        }

        (await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, wrong, 5)).Status.Should().Be(EmailOtpCheckStatus.Spent);
        (await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, code), 5))
            .Status.Should().Be(EmailOtpCheckStatus.Missing);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Check_WrongSecret_ChangesNothing()
    {
        var tenant = _redis.NewTenant();
        var (challenge, code, _) = NewChallenge(tenant);
        await Store().CreateAsync(challenge);

        var result = await Store().CheckCodeAsync(tenant, challenge.ChallengeId, EmailOtpSecrets.Sha256Hex("other"), EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, code), 5);

        result.Status.Should().Be(EmailOtpCheckStatus.BrowserMismatch);
        (await Store().GetAsync(tenant, challenge.ChallengeId))!.WrongCodes.Should().Be(0);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C3_TwentyParallelWrongCodes_CheckNoMoreThanFive_AndDeleteTheChallenge()
    {
        var tenant = _redis.NewTenant();
        var (challenge, code, _) = NewChallenge(tenant);
        await Store().CreateAsync(challenge);
        var wrong = EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, WrongCode(code));
        var store = Store();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => store.CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, wrong, 5))));

        results.Count(r => r.Status is EmailOtpCheckStatus.WrongCode or EmailOtpCheckStatus.Spent).Should().Be(5);
        results.Count(r => r.Status == EmailOtpCheckStatus.Spent).Should().Be(1);
        results.Count(r => r.Status == EmailOtpCheckStatus.Missing).Should().Be(15);
        (await _redis.Database.KeyExistsAsync(EmailOtpChallengeStore.Key(tenant, challenge.ChallengeId))).Should().BeFalse();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C4_TwentyParallelRightCodes_ExactlyOneSucceeds()
    {
        var tenant = _redis.NewTenant();
        var (challenge, code, _) = NewChallenge(tenant);
        await Store().CreateAsync(challenge);
        var right = EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, code);
        var store = Store();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => store.CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, right, 5))));

        results.Count(r => r.Status == EmailOtpCheckStatus.Verified).Should().Be(1);
        results.Count(r => r.Status == EmailOtpCheckStatus.Missing).Should().Be(19);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task H13_Resend_After60s_AcceptsOnlyTheNewCode_KeepsTheExpiryAndTheCount()
    {
        var tenant = _redis.NewTenant();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (challenge, oldCode, _) = NewChallenge(tenant, sentUnix: now - 61);
        await Store().CreateAsync(challenge);
        var key = EmailOtpChallengeStore.Key(tenant, challenge.ChallengeId);
        await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, WrongCode(oldCode)), 5);
        await _redis.Database.KeyExpireAsync(key, TimeSpan.FromSeconds(200));

        var newCode = oldCode == "222222" ? "333333" : "222222";
        var resent = await Store().ResendAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, newCode), now, 60);

        resent.Status.Should().Be(EmailOtpResendStatus.Resent);
        (await _redis.Database.KeyTimeToLiveAsync(key))!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(200));
        var after = await Store().GetAsync(tenant, challenge.ChallengeId);
        after!.WrongCodes.Should().Be(1);
        after.ExpiresUnix.Should().Be(challenge.ExpiresUnix);
        after.LastSentUnix.Should().Be(now);

        (await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, oldCode), 5))
            .Status.Should().Be(EmailOtpCheckStatus.WrongCode);
        (await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, newCode), 5))
            .Status.Should().Be(EmailOtpCheckStatus.Verified);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C9_ResendWithin60s_IsTooSoon_AndTheCurrentCodeStaysValid()
    {
        var tenant = _redis.NewTenant();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (challenge, code, _) = NewChallenge(tenant, sentUnix: now - 10);
        await Store().CreateAsync(challenge);

        var resent = await Store().ResendAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, "999999"), now, 60);

        resent.Status.Should().Be(EmailOtpResendStatus.TooSoon);
        resent.RetryAfterSeconds.Should().Be(50);
        (await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, code), 5))
            .Status.Should().Be(EmailOtpCheckStatus.Verified);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Resend_UnknownOrWrongSecret_ChangesNothing()
    {
        var tenant = _redis.NewTenant();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (challenge, code, _) = NewChallenge(tenant, sentUnix: now - 100);
        await Store().CreateAsync(challenge);

        (await Store().ResendAsync(tenant, EmailOtpSecrets.NewChallengeId(), challenge.SecretHash, "x", now, 60)).Status.Should().Be(EmailOtpResendStatus.Missing);
        (await Store().ResendAsync(tenant, challenge.ChallengeId, "other", "x", now, 60)).Status.Should().Be(EmailOtpResendStatus.BrowserMismatch);
        (await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, code), 5))
            .Status.Should().Be(EmailOtpCheckStatus.Verified);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Challenge_Expires_AfterItsLifetime()
    {
        var tenant = _redis.NewTenant();
        var (challenge, code, _) = NewChallenge(tenant, lifetime: 1);
        await Store().CreateAsync(challenge);

        await Task.Delay(TimeSpan.FromMilliseconds(2100));

        (await Store().GetAsync(tenant, challenge.ChallengeId)).Should().BeNull();
        (await Store().CheckCodeAsync(tenant, challenge.ChallengeId, challenge.SecretHash, EmailOtpSecrets.CodeHmac(Salt, challenge.ChallengeId, code), 5))
            .Status.Should().Be(EmailOtpCheckStatus.Missing);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Delete_RemovesTheChallenge()
    {
        var tenant = _redis.NewTenant();
        var (challenge, _, _) = NewChallenge(tenant);
        await Store().CreateAsync(challenge);

        await Store().DeleteAsync(tenant, challenge.ChallengeId);

        (await Store().GetAsync(tenant, challenge.ChallengeId)).Should().BeNull();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Limiter_FixedWindow_AllowsTheLimit_ThenRefusesWithTheSecondsLeft()
    {
        var tenant = _redis.NewTenant();
        var limiter = Limiter();

        for (var i = 0; i < 5; i++)
        {
            (await limiter.HitEmailAsync(tenant, "a@example.com", 5)).IsAllowed.Should().BeTrue();
        }

        var sixth = await limiter.HitEmailAsync(tenant, "a@example.com", 5);
        sixth.IsAllowed.Should().BeFalse();
        sixth.RetryAfterSeconds.Should().BeInRange(3500, 3600);
        (await limiter.HitEmailAsync(tenant, "b@example.com", 5)).IsAllowed.Should().BeTrue();

        var key = EmailOtpLimiter.EmailKey(tenant, "a@example.com");
        key.Should().NotContain("a@example.com");
        (await _redis.Database.KeyTimeToLiveAsync(key))!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromHours(1));
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Limiter_IpCounter_IsPerTenantAndIp_AndAtomicUnderParallelHits()
    {
        var tenant = _redis.NewTenant();
        var limiter = Limiter();

        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => Task.Run(() => limiter.HitIpAsync(tenant, "10.0.0.1", 50))));

        results.Count(r => r.IsAllowed).Should().Be(50);
        (await limiter.HitIpAsync(tenant, "10.0.0.2", 50)).IsAllowed.Should().BeTrue();
        (await limiter.HitIpAsync(_redis.NewTenant(), "10.0.0.1", 50)).IsAllowed.Should().BeTrue();
        (await _redis.Database.KeyTimeToLiveAsync(EmailOtpLimiter.IpKey(tenant, "10.0.0.1")))!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromHours(1));
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Limiter_KeyWithoutExpiry_IsRepaired()
    {
        var tenant = _redis.NewTenant();
        var key = EmailOtpLimiter.EmailKey(tenant, "c@example.com");
        await _redis.Database.StringSetAsync(key, "2");

        var hit = await Limiter().HitEmailAsync(tenant, "c@example.com", 5);

        hit.IsAllowed.Should().BeTrue();
        (await _redis.Database.KeyTimeToLiveAsync(key)).Should().NotBeNull();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task CreationLock_OneOwner_30Seconds_ReleasedOnlyByItsOwner()
    {
        var tenant = _redis.NewTenant();
        var limiter = Limiter();

        var owners = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => limiter.TryLockCreationAsync(tenant, "new@example.com"))));
        var owner = owners.Single(o => o != null)!;

        var key = EmailOtpLimiter.CreationLockKey(tenant, "new@example.com");
        key.Should().Be($"iam:{tenant}:email-otp:create:{EmailOtpSecrets.Sha256Hex("new@example.com")}");
        (await _redis.Database.KeyTimeToLiveAsync(key))!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));

        await limiter.ReleaseCreationAsync(tenant, "new@example.com", "not-the-owner");
        (await _redis.Database.KeyExistsAsync(key)).Should().BeTrue();

        await limiter.ReleaseCreationAsync(tenant, "new@example.com", owner);
        (await _redis.Database.KeyExistsAsync(key)).Should().BeFalse();
        (await limiter.TryLockCreationAsync(tenant, "new@example.com")).Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "RedisIntegration")]
    public async Task C10_RedisUnavailable_ThrowsUnavailable_NeverNotFound()
    {
        var cache = RealRedis.CacheClientFor(RealRedis.Unreachable());
        var store = new EmailOtpChallengeStore(cache);
        var limiter = new EmailOtpLimiter(cache);
        var (challenge, _, _) = NewChallenge("T1");

        await FluentActions.Awaiting(() => store.CreateAsync(challenge)).Should().ThrowAsync<EmailOtpUnavailableException>();
        await FluentActions.Awaiting(() => store.GetAsync("T1", challenge.ChallengeId)).Should().ThrowAsync<EmailOtpUnavailableException>();
        await FluentActions.Awaiting(() => store.CheckCodeAsync("T1", challenge.ChallengeId, "s", "c", 5)).Should().ThrowAsync<EmailOtpUnavailableException>();
        await FluentActions.Awaiting(() => limiter.HitIpAsync("T1", "1.1.1.1", 50)).Should().ThrowAsync<EmailOtpUnavailableException>();
        await FluentActions.Awaiting(() => limiter.TryLockCreationAsync("T1", "a@example.com")).Should().ThrowAsync<EmailOtpUnavailableException>();
    }

    [Fact]
    public void AScriptThatReturnedNothing_ReadsAsUnavailable()
    {
        var act = () => EmailOtpChallengeStore.AsArray(RedisResult.Create((RedisResult[])null!));

        act.Should().Throw<EmailOtpUnavailableException>();
        EmailOtpChallengeStore.AsArray(RedisResult.Create([RedisResult.Create(1)])).Should().ContainSingle();
    }

    [Fact]
    public void Key_WithoutTenant_Throws()
    {
        var act = () => EmailOtpChallengeStore.Key(" ", "c1");

        act.Should().Throw<InvalidOperationException>();
    }
}
