using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Services;
using Mfa.DomainService.Configuration;
using Mfa.DomainService.Services;
using Mfa.DomainService.TOTP;
using Microsoft.Extensions.Logging;
using OtpNet;
using StackExchange.Redis;

namespace Authentication.DomainService.ApiVerification;

/// <summary>
/// The MFA part of the shared captcha and MFA check of Genesis (<see cref="IApiVerificationMfa"/>) for the user of
/// the current token. The two endpoints for other services and the check inside blocks-iam use this same class.
/// <para>
/// It shares the challenges, the used authenticator time steps and the failed-attempt counter with sign-in, but
/// never starts a challenge and never writes the user's MFA method. A failed read is an exception: the endpoints turn
/// it into 503 and the shared check into <c>verification_unavailable</c>. Logs carry the environment, the user and
/// the result, never the code, the challenge ID or a secret.
/// </para>
/// </summary>
public sealed class ApiVerificationMfaService : IApiVerificationMfa
{
    /// <summary>Same lifetime as <c>TotpService.UsedTimeStepLifetime</c>; a test compares both.</summary>
    public static readonly TimeSpan UsedTimeStepLifetime = TimeSpan.FromSeconds(120);

    private readonly IAuthenticationRepository _authenticationRepository;
    private readonly IMfaConfigurationService _mfaConfiguration;
    private readonly IMfaManagementRepository _mfaRepository;
    private readonly ICacheClient _cacheClient;
    private readonly ITotpSecretResolver _totpSecrets;
    private readonly IMfaAttemptGate _attemptGate;
    private readonly ILogger<ApiVerificationMfaService> _logger;

    public ApiVerificationMfaService(
        IAuthenticationRepository authenticationRepository,
        IMfaConfigurationService mfaConfiguration,
        IMfaManagementRepository mfaRepository,
        ICacheClient cacheClient,
        ITotpSecretResolver totpSecrets,
        IMfaAttemptGate attemptGate,
        ILogger<ApiVerificationMfaService> logger)
    {
        _authenticationRepository = authenticationRepository;
        _mfaConfiguration = mfaConfiguration;
        _mfaRepository = mfaRepository;
        _cacheClient = cacheClient;
        _totpSecrets = totpSecrets;
        _attemptGate = attemptGate;
        _logger = logger;
    }

    /// <summary>Same key as the used time step of <c>TotpService.VerifyAsync</c>; a test compares both.</summary>
    public static string UsedTimeStepKey(string userId, long timeStep) =>
        string.Create(CultureInfo.InvariantCulture, $"totp:used:{userId}:{timeStep}");

    /// <inheritdoc />
    public async Task<bool> GetStatusAsync(CancellationToken cancellationToken)
    {
        var caller = Caller.Current();
        var method = await FindUsableMethodAsync(caller).ConfigureAwait(false);
        _logger.LogInformation(
            "API verification MFA status in environment {TenantId} for user {UserId}: usable {Usable}",
            caller.TenantId, caller.UserId, method != null);
        return method != null;
    }

    /// <inheritdoc />
    public async Task<ApiVerificationMfaResult> VerifyAsync(string mfaId, string code, CancellationToken cancellationToken)
    {
        var caller = Caller.Current();
        var result = await VerifyForCallerAsync(caller, mfaId, code, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "API verification MFA verify in environment {TenantId} for user {UserId}: {Result}",
            caller.TenantId, caller.UserId, result);
        return result;
    }

    private async Task<ApiVerificationMfaResult> VerifyForCallerAsync(Caller caller, string? mfaId, string? code, CancellationToken cancellationToken)
    {
        // 1. No usable method.
        var method = await FindUsableMethodAsync(caller).ConfigureAwait(false);
        if (method == null)
        {
            return ApiVerificationMfaResult.SetupRequired;
        }

        // 2. Locked, without looking at the code.
        if (method.User.LockoutUntilUtc is { } lockedUntil && lockedUntil > DateTime.UtcNow)
        {
            return ApiVerificationMfaResult.Locked;
        }

        // 3. Not the format mfa/generate issues, or no code: nothing is read from the cache.
        if (!Guid.TryParseExact(mfaId, "D", out _) || string.IsNullOrWhiteSpace(code))
        {
            return ApiVerificationMfaResult.Invalid;
        }

        // 4. This user's own open challenge of the current method, read without using it up. Not counted otherwise.
        var stored = await _cacheClient.GetStringValueAsync(mfaId!).ConfigureAwait(false);
        var expectedCode = method.Type == UserMfaType.Email ? EmailChallengeCode(stored, caller.UserId) : null;
        var isOwnChallenge = method.Type == UserMfaType.Email
            ? expectedCode != null
            : string.Equals(stored, caller.UserId, StringComparison.Ordinal);
        if (!isOwnChallenge)
        {
            return ApiVerificationMfaResult.Invalid;
        }

        // 5. One code check inside the sign-in gate: same counter, limit, lock and notice.
        var configuration = await _authenticationRepository.GetAuthenticationConfigurationAsync().ConfigureAwait(false)
            ?? new IdentityConfiguration();
        var attempt = await _attemptGate.CheckAsync(caller.UserId, configuration, () => method.Type == UserMfaType.Email
            ? UseEmailCodeAsync(mfaId!, expectedCode!, code!)
            : UseTotpCodeAsync(caller.UserId, mfaId!, method.TotpSecretReference!, code!, cancellationToken)).ConfigureAwait(false);

        // 6. The attempt that reached the limit is answered as locked, like every later one.
        if (attempt.Result == GuardedAttemptResult.Locked || attempt.LockedNow != null)
        {
            return ApiVerificationMfaResult.Locked;
        }

        return attempt.IsValid ? ApiVerificationMfaResult.Valid : ApiVerificationMfaResult.Invalid;
    }

    /// <summary>The code of a stored email challenge of <paramref name="userId"/> (not an account verification code).</summary>
    private static string? EmailChallengeCode(string? stored, string userId) =>
        MfaAuthenticationContext.TryDeserialize(stored, out var challenge)
        && challenge.MfaType == UserMfaType.Email
        && string.Equals(challenge.UserId, userId, StringComparison.Ordinal)
        && challenge.MailPurpose == null
            ? challenge.MfaCode
            : null;

    private async Task<bool> UseEmailCodeAsync(string mfaId, string expectedCode, string code)
    {
        // Single use: only the call that really deleted the challenge passes.
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expectedCode), Encoding.UTF8.GetBytes(code))
            && await _cacheClient.RemoveKeyAsync(mfaId).ConfigureAwait(false);
    }

    private async Task<bool> UseTotpCodeAsync(string userId, string mfaId, string secretReference, string code, CancellationToken cancellationToken)
    {
        // A failed read throws, so the gate gives the attempt back and the call is "unavailable".
        var secret = await _totpSecrets.GetAsync(userId, secretReference, cancellationToken).ConfigureAwait(false);
        var totp = new Totp(Base32Encoding.ToBytes(secret));
        if (!totp.VerifyTotp(code, out var timeStep, VerificationWindow.RfcSpecifiedNetworkDelay))
        {
            return false;
        }

        // The challenge is single use, and the time step is single use per user across sign-in and this check.
        return await _cacheClient.RemoveKeyAsync(mfaId).ConfigureAwait(false)
            && await _cacheClient.CacheDatabase().StringSetAsync(
                UsedTimeStepKey(userId, timeStep), "1", UsedTimeStepLifetime, When.NotExists).ConfigureAwait(false);
    }

    /// <summary>The user's method when all five conditions of a usable method hold, otherwise null.</summary>
    private async Task<UsableMethod?> FindUsableMethodAsync(Caller caller)
    {
        if (string.IsNullOrWhiteSpace(caller.UserId))
        {
            return null;
        }

        // 1. The user of the token exists in the token's environment (the repository reads the current one).
        var user = await _authenticationRepository.GetUserByIdAsync(caller.UserId).ConfigureAwait(false);
        if (user == null)
        {
            return null;
        }

        // 2. and 4. MFA is on for the environment and allows the user's method. 3. The user has Email or TOTP.
        var settings = await _mfaConfiguration.GetAsync().ConfigureAwait(false);
        var type = user.UserMfaType;
        if (settings is not { EnableMfa: true }
            || !user.MfaEnabled
            || type is not (UserMfaType.Email or UserMfaType.TOTP)
            || settings.UserMfaType?.Contains(type) != true)
        {
            return null;
        }

        // 5. Email needs an address; TOTP needs the authenticator row with a secret reference.
        if (type == UserMfaType.Email)
        {
            return string.IsNullOrWhiteSpace(user.Email) ? null : new UsableMethod(user, type, null);
        }

        var userId = caller.UserId;
        var row = await _mfaRepository.GetItemAsync<UserTotpDetail>(t => t.CreatedBy == userId).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(row?.SecretReference) ? null : new UsableMethod(user, type, row.SecretReference);
    }

    private sealed record UsableMethod(User User, UserMfaType Type, string? TotpSecretReference);

    /// <summary>The environment and the user of the signed token, never of the request.</summary>
    private sealed record Caller(string TenantId, string UserId)
    {
        public static Caller Current()
        {
            var context = BlocksContext.GetContext();
            return new Caller(context?.TenantId ?? string.Empty, context?.UserId ?? string.Empty);
        }
    }
}
