using System.Collections.Concurrent;
using System.Linq.Expressions;
using Authentication.DomainService.ApiVerification;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Accounts;
using Microsoft.Extensions.Logging;
using Mfa.DomainService.Configuration;
using Mfa.DomainService.Services;
using Mfa.DomainService.TOTP;
using Moq;
using StackExchange.Redis;
using MfaSettings = Mfa.DomainService.Configuration.Configuration;

namespace XUnitTest.Auth.ApiVerification;

/// <summary>A stateful in-memory cache: removal reports whether this call removed the key, and SET NX is atomic.</summary>
public sealed class InMemoryChallengeCache
{
    public ConcurrentDictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    public Mock<ICacheClient> Client { get; } = new();

    public Mock<IDatabase> Database { get; } = new();

    public List<(string Key, TimeSpan? Lifetime)> SetIfNotExistsCalls { get; } = [];

    public int Reads { get; private set; }

    public InMemoryChallengeCache()
    {
        Client.Setup(c => c.KeyExistsAsync(It.IsAny<string>())).ReturnsAsync((string k) => Values.ContainsKey(k));
        Client.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string k) =>
        {
            Reads++;
            return Values.TryGetValue(k, out var v) ? v : null!;
        });
        Client.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()))
            .ReturnsAsync((string k, string v, long _) => { Values[k] = v; return true; });
        Client.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync((string k) => Values.TryRemove(k, out _));
        Database.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), When.NotExists))
            .ReturnsAsync((RedisKey k, RedisValue v, TimeSpan? lifetime, When _) =>
            {
                lock (SetIfNotExistsCalls)
                {
                    SetIfNotExistsCalls.Add((k.ToString(), lifetime));
                }

                return Values.TryAdd(k.ToString(), v.ToString());
            });
        Client.Setup(c => c.CacheDatabase()).Returns(Database.Object);
    }
}

/// <summary>Captures every formatted log line and its structured values.</summary>
public sealed class CapturingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? string.Join(" ", pairs.Select(p => $"{p.Key}={p.Value}"))
            : string.Empty;
        Lines.Enqueue($"{formatter(state, exception)} | {values} | {exception}");
    }
}

/// <summary>Builds <see cref="ApiVerificationMfaService"/> over mocks, with the real <see cref="MfaAttemptGate"/>.</summary>
public sealed class ApiVerificationMfaKit
{
    public const string TenantId = "tenant-1";
    public const string UserId = "user-1";
    public const string TotpSecret = "JBSWY3DPEHPK3PXP";
    public const int LockThreshold = 3;

    public Mock<IAuthenticationRepository> AuthRepository { get; } = new();
    public Mock<IMfaConfigurationService> Settings { get; } = new();
    public Mock<IMfaManagementRepository> MfaRepository { get; } = new();
    public Mock<ITotpSecretResolver> TotpSecrets { get; } = new();
    public Mock<IAccountService> Accounts { get; } = new();
    public InMemoryChallengeCache Cache { get; } = new();
    public CapturingLogger<ApiVerificationMfaService> Logger { get; } = new();

    public User User { get; set; } = new() { ItemId = UserId, Email = "ada@example.test", MfaEnabled = true, UserMfaType = UserMfaType.Email, Roles = new() { ["default"] = ["admin"] } };

    public MfaSettings Configuration { get; set; } = new() { EnableMfa = true, UserMfaType = [UserMfaType.Email, UserMfaType.TOTP], MfaExemptRoles = [] };

    public UserTotpDetail? TotpRow { get; set; } = new() { CreatedBy = UserId, SecretReference = "ref-1" };

    /// <summary>The failed-attempt count after the reservation (the gate locks at <see cref="LockThreshold"/>).</summary>
    public int FailedCountAfterReserve { get; set; } = 1;

    public bool ReserveRefused { get; set; }

    public ApiVerificationMfaKit()
    {
        BlocksContext.IsTestMode = true;
        SetCaller(UserId);

        AuthRepository.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((string id) => id == User?.ItemId ? User! : null!);
        AuthRepository.Setup(r => r.GetAuthenticationConfigurationAsync())
            .ReturnsAsync(new IdentityConfiguration { GetNumberOfWrongAttemptsToLockTheAccount = LockThreshold, AccountLockDurationInMinutes = 15 });
        AuthRepository.Setup(r => r.TryReserveMfaAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
            .ReturnsAsync((string id, int _, DateTime _) => ReserveRefused ? null : new User { ItemId = id, FailedMfaCount = FailedCountAfterReserve });
        AuthRepository.Setup(r => r.ReleaseMfaAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(true);
        AuthRepository.Setup(r => r.LockAccountIfMfaThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()))
            .ReturnsAsync((string id, int _, int _, DateTime _) => new User { ItemId = id, LockoutUntilUtc = DateTime.UtcNow.AddMinutes(15) });

        Settings.Setup(s => s.GetAsync()).ReturnsAsync(() => Configuration);
        MfaRepository.Setup(r => r.GetItemAsync(It.IsAny<Expression<Func<UserTotpDetail, bool>>>(), It.IsAny<string>()))
            .ReturnsAsync((Expression<Func<UserTotpDetail, bool>> filter, string _) =>
                TotpRow != null && filter.Compile()(TotpRow) ? TotpRow : null!);
        TotpSecrets.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(TotpSecret);
    }

    public static void SetCaller(string? userId, string tenantId = TenantId) =>
        BlocksContext.SetContext(BlocksContext.Create(
            tenantId: tenantId, roles: ["member"], userId: userId, isAuthenticated: true,
            requestUri: "https://test/api", organizationId: "default", expireOn: DateTime.UtcNow.AddHours(1),
            email: null, permissions: null, userName: null, phoneNumber: null, displayName: null,
            oauthToken: null, originalTenantId: tenantId, applicationDomain: "test"));

    public ApiVerificationMfaService Create() => new(
        AuthRepository.Object,
        Settings.Object,
        MfaRepository.Object,
        Cache.Client.Object,
        TotpSecrets.Object,
        new MfaAttemptGate(AuthRepository.Object, Accounts.Object),
        Logger);

    public void UseTotp()
    {
        User.UserMfaType = UserMfaType.TOTP;
    }

    /// <summary>An open email challenge as <c>mfa/generate</c> stores it.</summary>
    public string OpenEmailChallenge(string code = "123456", string? userId = UserId, UserMfaType type = UserMfaType.Email, string? mailPurpose = null)
    {
        var mfaId = Guid.NewGuid().ToString();
        var context = MfaAuthenticationContext.Create(mfaId, userId ?? string.Empty, type);
        context.MfaCode = code;
        context.MailPurpose = mailPurpose;
        Cache.Values[mfaId] = context.Sterilize();
        return mfaId;
    }

    /// <summary>An open authenticator challenge as <c>mfa/generate</c> stores it: the value is the user ID.</summary>
    public string OpenTotpChallenge(string userId = UserId)
    {
        var mfaId = Guid.NewGuid().ToString();
        Cache.Values[mfaId] = userId;
        return mfaId;
    }

    public static string TotpCodeNow() => new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(TotpSecret)).ComputeTotp(DateTime.UtcNow);

    public static string WrongTotpCode()
    {
        var right = TotpCodeNow();
        var totp = new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(TotpSecret));
        // A code outside the accepted window of one step either side.
        return Enumerable.Range(0, 1_000_000).Select(i => i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture))
            .First(c => c != right && !totp.VerifyTotp(c, out _, OtpNet.VerificationWindow.RfcSpecifiedNetworkDelay));
    }
}
