using System.Linq.Expressions;
using Authentication.DomainService.ApiVerification;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Mfa.DomainService.TOTP;
using Moq;
using StackExchange.Redis;

namespace XUnitTest.Auth.ApiVerification;

/// <summary>
/// #819 §6.4: the MFA part of the shared check, used by the two endpoints and in process. Every row of "usable
/// method", every step and result, the call budget of P2 and P3, and that nothing is written to the user.
/// </summary>
public sealed class ApiVerificationMfaServiceTests : IDisposable
{
    private readonly ApiVerificationMfaKit _kit = new();

    public void Dispose()
    {
        BlocksContext.SetContext(null);
    }

    private Task<bool> Status() => _kit.Create().GetStatusAsync(CancellationToken.None);

    private Task<ApiVerificationMfaResult> Verify(string mfaId, string code) => _kit.Create().VerifyAsync(mfaId, code, CancellationToken.None);

    private void NoUserWrites()
    {
        _kit.AuthRepository.Verify(r => r.UpdatePartialAsync<User>(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Never);
        _kit.MfaRepository.Verify(r => r.SaveAsync(It.IsAny<UserTotpDetail>(), It.IsAny<string>()), Times.Never);
        _kit.MfaRepository.Verify(r => r.UpdatePartialAsync<UserTotpDetail>(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Never);
        _kit.MfaRepository.Verify(r => r.UpdatePartialAsync<User>(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Never);
        _kit.Cache.Client.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
        _kit.Cache.Client.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    private void NotCounted() =>
        _kit.AuthRepository.Verify(r => r.TryReserveMfaAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);

    // ---------- usable method (H4, C3) ----------

    [Fact] // H4
    public async Task Email_user_with_an_address_is_usable()
    {
        (await Status()).Should().BeTrue();
    }

    [Fact] // H4
    public async Task Authenticator_user_with_a_secret_reference_is_usable()
    {
        _kit.UseTotp();

        (await Status()).Should().BeTrue();
    }

    public static TheoryData<string> NotUsableCases() =>
    [
        "user-missing", "mfa-off-for-environment", "user-mfa-off", "user-method-none", "method-not-allowed",
        "email-without-address", "totp-without-row", "totp-row-without-reference", "no-user-in-token", "settings-null"
    ];

    private void Apply(string notUsable)
    {
        switch (notUsable)
        {
            case "user-missing": _kit.User = null!; break;
            case "mfa-off-for-environment": _kit.Configuration.EnableMfa = false; break;
            case "user-mfa-off": _kit.User.MfaEnabled = false; break;
            case "user-method-none": _kit.User.UserMfaType = UserMfaType.None; break;
            case "method-not-allowed": _kit.Configuration.UserMfaType = [UserMfaType.TOTP]; break;
            case "email-without-address": _kit.User.Email = " "; break;
            case "totp-without-row": _kit.UseTotp(); _kit.TotpRow = null; break;
            case "totp-row-without-reference": _kit.UseTotp(); _kit.TotpRow!.SecretReference = null; break;
            case "no-user-in-token": ApiVerificationMfaKit.SetCaller(null); break;
            case "settings-null": _kit.Configuration = null!; break;
        }
    }

    [Theory] // C3
    [MemberData(nameof(NotUsableCases))]
    public async Task Without_a_usable_method_status_is_false_and_verify_is_setup_required(string notUsable)
    {
        Apply(notUsable);
        var mfaId = _kit.OpenEmailChallenge();

        (await Status()).Should().BeFalse();
        (await Verify(mfaId, "123456")).Should().Be(ApiVerificationMfaResult.SetupRequired);

        // C3: nothing is used up, counted or sent.
        _kit.Cache.Values.Should().ContainKey(mfaId);
        _kit.Cache.Reads.Should().Be(0);
        NotCounted();
        NoUserWrites();
        _kit.Accounts.VerifyNoOtherCalls();
    }

    [Fact] // a user of another environment is not found in the token's environment (condition 1)
    public async Task A_user_of_another_environment_is_not_usable()
    {
        ApiVerificationMfaKit.SetCaller("user-of-another-environment", "tenant-2");

        (await Status()).Should().BeFalse();
    }

    [Fact] // C18
    public async Task A_role_exempt_from_mfa_at_sign_in_is_not_exempt_here()
    {
        _kit.Configuration.MfaExemptRoles = ["admin"];
        var mfaId = _kit.OpenEmailChallenge("123456");

        (await Status()).Should().BeTrue();
        (await Verify(mfaId, "654321")).Should().Be(ApiVerificationMfaResult.Invalid);
        (await Verify(mfaId, "123456")).Should().Be(ApiVerificationMfaResult.Valid);
    }

    [Fact] // P2
    public async Task Status_reads_settings_and_user_once_and_the_authenticator_row_only_for_an_authenticator_user()
    {
        await Status();

        _kit.Settings.Verify(s => s.GetAsync(), Times.Once);
        _kit.AuthRepository.Verify(r => r.GetUserByIdAsync(ApiVerificationMfaKit.UserId), Times.Once);
        _kit.MfaRepository.Verify(r => r.GetItemAsync(It.IsAny<Expression<Func<UserTotpDetail, bool>>>(), It.IsAny<string>()), Times.Never);

        _kit.UseTotp();
        await Status();

        _kit.MfaRepository.Verify(r => r.GetItemAsync(It.IsAny<Expression<Func<UserTotpDetail, bool>>>(), It.IsAny<string>()), Times.Once);
        _kit.Cache.Client.VerifyNoOtherCalls();
        NotCounted();
        NoUserWrites();
    }

    [Fact] // H13
    public async Task A_user_who_set_up_a_method_after_setup_required_is_usable_and_their_next_right_code_passes()
    {
        _kit.User.MfaEnabled = false;
        _kit.User.UserMfaType = UserMfaType.None;
        (await Status()).Should().BeFalse();

        _kit.User.MfaEnabled = true;
        _kit.User.UserMfaType = UserMfaType.Email;
        var mfaId = _kit.OpenEmailChallenge("246810");

        (await Status()).Should().BeTrue();
        (await Verify(mfaId, "246810")).Should().Be(ApiVerificationMfaResult.Valid);
    }

    // ---------- verify: email (H5, C4, C6) ----------

    [Fact] // H5, example 1
    public async Task Email_right_code_is_valid_once_and_uses_up_the_challenge()
    {
        var mfaId = _kit.OpenEmailChallenge("123456");

        (await Verify(mfaId, "123456")).Should().Be(ApiVerificationMfaResult.Valid);
        _kit.Cache.Values.Should().NotContainKey(mfaId);
        (await Verify(mfaId, "123456")).Should().Be(ApiVerificationMfaResult.Invalid);
        NoUserWrites();
    }

    public static TheoryData<string> InvalidEmailChallenges() =>
        ["unknown", "other-user", "authenticator-session", "account-verification-code", "totp-type-context", "unparseable"];

    [Theory] // C4: all alike, none counted
    [MemberData(nameof(InvalidEmailChallenges))]
    public async Task Email_challenge_that_is_not_this_users_open_challenge_is_invalid_and_not_counted(string kind)
    {
        var mfaId = kind switch
        {
            "unknown" => Guid.NewGuid().ToString(),
            "other-user" => _kit.OpenEmailChallenge("123456", userId: "user-2"),
            "authenticator-session" => _kit.OpenTotpChallenge(),
            "account-verification-code" => _kit.OpenEmailChallenge("123456", mailPurpose: "AccountVerification"),
            "totp-type-context" => _kit.OpenEmailChallenge("123456", type: UserMfaType.TOTP),
            _ => Guid.NewGuid().ToString()
        };
        if (kind == "unparseable")
        {
            _kit.Cache.Values[mfaId] = "{not json";
        }

        (await Verify(mfaId, "123456")).Should().Be(ApiVerificationMfaResult.Invalid);

        NotCounted();
        if (kind != "unknown" && kind != "unparseable")
        {
            _kit.Cache.Values.Should().ContainKey(mfaId, "a challenge that is not ours is never used up");
        }
    }

    [Theory] // §6.4 step 3: nothing is read from the cache
    [InlineData("not-a-guid", "123456")]
    [InlineData("0f8fad5bd9cb469fa16570867728950e", "123456")] // a GUID without hyphens is not how mfa/generate issues it
    [InlineData("{0f8fad5b-d9cb-469f-a165-70867728950e}", "123456")]
    [InlineData("", "123456")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e", "")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e", "   ")]
    public async Task Malformed_challenge_id_or_empty_code_is_invalid_without_a_cache_read(string mfaId, string code)
    {
        (await Verify(mfaId, code)).Should().Be(ApiVerificationMfaResult.Invalid);

        _kit.Cache.Reads.Should().Be(0);
        NotCounted();
    }

    [Fact] // C7: a wrong code for a valid challenge is counted with the sign-in counter
    public async Task Email_wrong_code_is_invalid_and_counted_and_keeps_the_challenge()
    {
        var mfaId = _kit.OpenEmailChallenge("123456");

        (await Verify(mfaId, "000000")).Should().Be(ApiVerificationMfaResult.Invalid);

        _kit.AuthRepository.Verify(r => r.TryReserveMfaAttemptAsync(ApiVerificationMfaKit.UserId, ApiVerificationMfaKit.LockThreshold, It.IsAny<DateTime>()), Times.Once);
        _kit.AuthRepository.Verify(r => r.ReleaseMfaAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
        _kit.Cache.Values.Should().ContainKey(mfaId);
    }

    [Fact] // C6
    public async Task Email_only_the_call_that_really_deleted_the_challenge_passes()
    {
        var mfaId = _kit.OpenEmailChallenge("123456");
        _kit.Cache.Client.Setup(c => c.RemoveKeyAsync(mfaId)).ReturnsAsync(false);

        (await Verify(mfaId, "123456")).Should().Be(ApiVerificationMfaResult.Invalid);
    }

    // ---------- verify: authenticator (H6, C4, C5) ----------

    [Fact] // H6
    public async Task Totp_right_code_is_valid_and_uses_up_the_challenge_and_the_time_step()
    {
        _kit.UseTotp();
        var mfaId = _kit.OpenTotpChallenge();

        (await Verify(mfaId, ApiVerificationMfaKit.TotpCodeNow())).Should().Be(ApiVerificationMfaResult.Valid);

        _kit.Cache.Values.Should().NotContainKey(mfaId);
        _kit.Cache.SetIfNotExistsCalls.Should().ContainSingle();
        _kit.Cache.SetIfNotExistsCalls[0].Key.Should().StartWith($"totp:used:{ApiVerificationMfaKit.UserId}:");
        _kit.Cache.SetIfNotExistsCalls[0].Lifetime.Should().Be(TimeSpan.FromSeconds(120));
        _kit.TotpSecrets.Verify(s => s.GetAsync(ApiVerificationMfaKit.UserId, "ref-1", It.IsAny<CancellationToken>()), Times.Once);
        NoUserWrites();
    }

    [Fact] // example 3, C5
    public async Task Totp_the_same_code_under_a_new_challenge_is_invalid()
    {
        _kit.UseTotp();
        var code = ApiVerificationMfaKit.TotpCodeNow();
        var first = _kit.OpenTotpChallenge();
        var second = _kit.OpenTotpChallenge();

        (await Verify(first, code)).Should().Be(ApiVerificationMfaResult.Valid);
        (await Verify(second, code)).Should().Be(ApiVerificationMfaResult.Invalid);
    }

    public static TheoryData<string> InvalidTotpChallenges() => ["unknown", "other-user", "email-context"];

    [Theory] // C4
    [MemberData(nameof(InvalidTotpChallenges))]
    public async Task Totp_challenge_that_is_not_this_users_is_invalid_and_not_counted(string kind)
    {
        _kit.UseTotp();
        var mfaId = kind switch
        {
            "other-user" => _kit.OpenTotpChallenge("user-2"),
            "email-context" => _kit.OpenEmailChallenge(ApiVerificationMfaKit.TotpCodeNow()),
            _ => Guid.NewGuid().ToString()
        };

        (await Verify(mfaId, ApiVerificationMfaKit.TotpCodeNow())).Should().Be(ApiVerificationMfaResult.Invalid);

        NotCounted();
        _kit.TotpSecrets.Verify(s => s.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact] // C7
    public async Task Totp_wrong_code_is_invalid_and_counted()
    {
        _kit.UseTotp();
        var mfaId = _kit.OpenTotpChallenge();

        (await Verify(mfaId, ApiVerificationMfaKit.WrongTotpCode())).Should().Be(ApiVerificationMfaResult.Invalid);

        _kit.AuthRepository.Verify(r => r.TryReserveMfaAttemptAsync(ApiVerificationMfaKit.UserId, It.IsAny<int>(), It.IsAny<DateTime>()), Times.Once);
        _kit.Cache.Values.Should().ContainKey(mfaId);
    }

    [Fact] // both writes must succeed
    public async Task Totp_a_time_step_already_used_is_invalid()
    {
        _kit.UseTotp();
        var mfaId = _kit.OpenTotpChallenge();
        _kit.Cache.Database.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), When.NotExists))
            .ReturnsAsync(false);

        (await Verify(mfaId, ApiVerificationMfaKit.TotpCodeNow())).Should().Be(ApiVerificationMfaResult.Invalid);
    }

    [Fact] // §6.4 table: the key text and lifetime match TOTPService
    public void The_used_time_step_key_and_lifetime_match_the_sign_in_service()
    {
        var totpLifetime = typeof(TotpService)
            .GetField("UsedTimeStepLifetime", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null);

        ApiVerificationMfaService.UsedTimeStepLifetime.Should().Be((TimeSpan)totpLifetime!);
        ApiVerificationMfaService.UsedTimeStepKey("u1", 42).Should().Be("totp:used:u1:42");
    }

    // ---------- lockout (C7, C8) ----------

    [Fact] // C8
    public async Task Locked_account_is_locked_without_checking_the_code()
    {
        _kit.User.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);
        var mfaId = _kit.OpenEmailChallenge("123456");

        (await Verify(mfaId, "123456")).Should().Be(ApiVerificationMfaResult.Locked);

        _kit.Cache.Reads.Should().Be(0);
        _kit.Cache.Values.Should().ContainKey(mfaId);
        NotCounted();
    }

    [Fact] // a lock that has run out no longer locks
    public async Task An_expired_lock_does_not_lock()
    {
        _kit.User.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(-1);
        var mfaId = _kit.OpenEmailChallenge("123456");

        (await Verify(mfaId, "123456")).Should().Be(ApiVerificationMfaResult.Valid);
    }

    [Fact] // C7, C8: the gate refuses the reservation
    public async Task Gate_refusing_the_attempt_is_locked()
    {
        _kit.ReserveRefused = true;
        var mfaId = _kit.OpenEmailChallenge("123456");

        (await Verify(mfaId, "123456")).Should().Be(ApiVerificationMfaResult.Locked);
        _kit.Cache.Values.Should().ContainKey(mfaId);
    }

    [Fact] // C7: at the limit the account locks, the same notice goes out and the answer is locked
    public async Task Wrong_code_at_the_limit_locks_sends_the_notice_and_is_locked()
    {
        _kit.FailedCountAfterReserve = ApiVerificationMfaKit.LockThreshold;
        var mfaId = _kit.OpenEmailChallenge("123456");

        (await Verify(mfaId, "000000")).Should().Be(ApiVerificationMfaResult.Locked);

        _kit.AuthRepository.Verify(r => r.LockAccountIfMfaThresholdReachedAsync(ApiVerificationMfaKit.UserId, ApiVerificationMfaKit.LockThreshold, 15, It.IsAny<DateTime>()), Times.Once);
        _kit.Accounts.Verify(a => a.NotifyAccountLockedAsync(It.IsAny<User>(), It.Is<AccountLockNotice>(n => n.Reason == AccountLockNotice.FailedMfa)), Times.Once);
    }

    // ---------- unavailable (C9) ----------

    [Fact] // C9
    public async Task Unreadable_settings_throw_and_nothing_is_counted()
    {
        _kit.Settings.Setup(s => s.GetAsync()).ThrowsAsync(new InvalidOperationException("db down"));

        await FluentActions.Awaiting(Status).Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => Verify(_kit.OpenEmailChallenge(), "123456")).Should().ThrowAsync<InvalidOperationException>();
        NotCounted();
    }

    [Fact] // C9
    public async Task Unreadable_user_throws()
    {
        _kit.AuthRepository.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ThrowsAsync(new TimeoutException());

        await FluentActions.Awaiting(Status).Should().ThrowAsync<TimeoutException>();
    }

    [Fact] // C9
    public async Task Unreadable_authenticator_row_throws()
    {
        _kit.UseTotp();
        _kit.MfaRepository.Setup(r => r.GetItemAsync(It.IsAny<Expression<Func<UserTotpDetail, bool>>>(), It.IsAny<string>()))
            .ThrowsAsync(new TimeoutException());

        await FluentActions.Awaiting(Status).Should().ThrowAsync<TimeoutException>();
    }

    [Fact] // C9
    public async Task Unreadable_cache_throws_and_nothing_is_counted()
    {
        _kit.Cache.Client.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "down"));

        await FluentActions.Awaiting(() => Verify(Guid.NewGuid().ToString(), "123456")).Should().ThrowAsync<RedisConnectionException>();
        NotCounted();
    }

    [Fact] // C9: the gate gives the attempt back, so no wrong code is counted
    public async Task Unreadable_authenticator_secret_throws_and_the_attempt_is_given_back()
    {
        _kit.UseTotp();
        var mfaId = _kit.OpenTotpChallenge();
        _kit.TotpSecrets.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TotpSecretUnavailableException(ApiVerificationMfaKit.UserId, "SecretVaultException"));

        await FluentActions.Awaiting(() => Verify(mfaId, ApiVerificationMfaKit.TotpCodeNow())).Should().ThrowAsync<TotpSecretUnavailableException>();

        _kit.AuthRepository.Verify(r => r.ReleaseMfaAttemptAsync(ApiVerificationMfaKit.UserId, It.IsAny<DateTime>()), Times.Once);
        _kit.Cache.Values.Should().ContainKey(mfaId);
    }

    // ---------- budget and logs (P3, C10, C17) ----------

    [Fact] // P3
    public async Task Verify_reads_once_checks_one_code_and_sends_no_email()
    {
        _kit.UseTotp();
        var mfaId = _kit.OpenTotpChallenge();

        await Verify(mfaId, ApiVerificationMfaKit.TotpCodeNow());

        _kit.Settings.Verify(s => s.GetAsync(), Times.Once);
        _kit.AuthRepository.Verify(r => r.GetUserByIdAsync(ApiVerificationMfaKit.UserId), Times.Once);
        _kit.MfaRepository.Verify(r => r.GetItemAsync(It.IsAny<Expression<Func<UserTotpDetail, bool>>>(), It.IsAny<string>()), Times.Once);
        _kit.TotpSecrets.Verify(s => s.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _kit.Cache.Reads.Should().Be(1);
        _kit.Accounts.VerifyNoOtherCalls();
    }

    [Fact] // C17
    public async Task Logs_hold_environment_user_and_result_but_never_the_code_or_the_challenge_id()
    {
        var emailId = _kit.OpenEmailChallenge("918273");
        await Verify(emailId, "111111");
        await Verify(emailId, "918273");

        _kit.UseTotp();
        var totpId = _kit.OpenTotpChallenge();
        var totpCode = ApiVerificationMfaKit.TotpCodeNow();
        await Verify(totpId, totpCode);
        await Status();

        var log = string.Join("\n", _kit.Logger.Lines);
        log.Should().Contain(ApiVerificationMfaKit.UserId).And.Contain(ApiVerificationMfaKit.TenantId);
        log.Should().NotContain("918273").And.NotContain("111111").And.NotContain(totpCode);
        log.Should().NotContain(emailId).And.NotContain(totpId).And.NotContain(ApiVerificationMfaKit.TotpSecret);
    }
}
