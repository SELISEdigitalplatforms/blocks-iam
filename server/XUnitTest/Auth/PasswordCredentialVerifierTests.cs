using Authentication.DomainService.Authentication;
using Authentication.DomainService.Entities;
using Authentication.DomainService.Services;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.Actions;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Blocks.Genesis.Entities.Iam;
using BCryptNet = BCrypt.Net.BCrypt;

namespace XUnitTest.Auth;

/// <summary>
/// #593: the verifier extracted from embedded login. Login and the signup-link password step
/// both depend on it, so its lockout, CAPTCHA and accounting rules are pinned here.
/// </summary>
public class PasswordCredentialVerifierTests
{
    private const string Salt = "tenant-salt";
    private readonly Mock<ITenants> _tenants = new();
    private readonly Mock<IAuthenticationRepository> _repo = new();
    private readonly Mock<IAccountService> _account = new();
    private readonly Mock<IUserActivityDispatcher> _activity = new();
    private readonly Mock<IAuthenticationDomainService> _authDomain = new();
    private readonly Mock<ICaptchaEvaluator> _captcha = new();

    public PasswordCredentialVerifierTests()
    {
        _tenants.Setup(t => t.GetTenantByID("t1")).Returns(new Tenant
        {
            TenantId = "t1",
            TenantSalt = Salt,
            DbConnectionString = "",
            JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = "", IssueDate = DateTime.UtcNow }
        });
        _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
        _repo.Setup(r => r.TryReserveLoginAttemptAsync("u1", It.IsAny<int>(), It.IsAny<DateTime>()))
            .ReturnsAsync(new User { ItemId = "u1", FailedLoginCount = 1 });
        _repo.Setup(r => r.ReleaseLoginAttemptAsync("u1", It.IsAny<DateTime>())).ReturnsAsync(true);
        _authDomain.Setup(a => a.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(["10.0.0.1"]);
    }

    private PasswordCredentialVerifier Sut(bool withCaptcha = true) => new(
        NullLogger<PasswordCredentialVerifier>.Instance,
        _tenants.Object,
        _repo.Object,
        _account.Object,
        _activity.Object,
        _authDomain.Object,
        withCaptcha ? _captcha.Object : null);

    private static User UserWith(string password, int failed = 0) => new()
    {
        ItemId = "u1",
        Active = true,
        IsVerified = true,
        Password = BCryptNet.HashPassword($"{password}::{Salt}", 4),
        FailedLoginCount = failed
    };

    private static HttpRequest Request() => new DefaultHttpContext().Request;

    private void CaptchaEnabled(bool verified)
    {
        _captcha.Setup(c => c.GetEnforcedConfigurationAsync())
            .ReturnsAsync(new CaptchaConfiguration { IsEnable = true, CaptchaKey = "site-key", Provider = "recaptcha", CaptchaSecret = "s" });
        _captcha.Setup(c => c.VerifyAsync(It.IsAny<string>(), "recaptcha"))
            .ReturnsAsync(new VerificationResult { Verified = verified });
    }

    [Fact]
    public async Task CorrectPassword_WithTheTenantSalt_Succeeds_ButLeavesTheCountersToTheCaller()
    {
        // A correct password is not yet a sign-in: an MFA user still owes a code. Clearing
        // FailedMfaCount and LockoutCount here would let the password alone wipe the MFA
        // lockout backoff, so the caller resets once it has issued a session.
        var user = UserWith("Correct#1", failed: 1);
        user.LastFailedLoginUtc = DateTime.UtcNow.AddMinutes(-1);
        user.FailedMfaCount = 3;
        user.LockoutCount = 2;

        var result = await Sut().VerifyAsync(user, "Correct#1", null, Request(), "t1");

        result.Succeeded.Should().BeTrue();
        _repo.Verify(r => r.UpdatePartialAsync<User>(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ResetFailureCounters_UsesTheAtomicConditionalReset_WithTheReadSnapshot()
    {
        var user = UserWith("Correct#1", failed: 2);
        user.FailedMfaCount = 3;
        user.LockoutCount = 2;

        await Sut().ResetFailureCountersAsync(user);

        _repo.Verify(r => r.ResetFailureCountersAfterSuccessAsync(user, It.IsAny<DateTime>()), Times.Once);
        _repo.Verify(r => r.UpdatePartialAsync<User>(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task CorrectPassword_CleanCounters_WritesNothing()
    {
        var result = await Sut().VerifyAsync(UserWith("Correct#1"), "Correct#1", null, Request(), "t1");

        result.Succeeded.Should().BeTrue();
        _repo.Verify(r => r.UpdatePartialAsync<User>(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task WrongPassword_Increments_AndReports401()
    {
        var result = await Sut().VerifyAsync(UserWith("Correct#1"), "nope", null, Request(), "t1");

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_username_password");
        result.StatusCode.Should().Be(401);
        result.AccountLockedNow.Should().BeFalse();
        _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Event == "failed_login_invalid_password")), Times.Once);
        _account.Verify(a => a.NotifyAccountLockedAsync(It.IsAny<User>(), It.IsAny<AccountLockNotice>()), Times.Never);
        _repo.Verify(r => r.TryReserveLoginAttemptAsync("u1", 5, It.IsAny<DateTime>()), Times.Once);
        _repo.Verify(r => r.LockAccountIfLoginThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
        _repo.Verify(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task WrongPasswordThatLocks_NotifiesTheUser_AndSaysSo()
    {
        var lockedUntil = DateTime.UtcNow.AddMinutes(15);
        _repo.Setup(r => r.TryReserveLoginAttemptAsync("u1", 5, It.IsAny<DateTime>()))
            .ReturnsAsync(new User { ItemId = "u1", FailedLoginCount = 5 });
        _repo.Setup(r => r.LockAccountIfLoginThresholdReachedAsync("u1", 5, 15, It.IsAny<DateTime>()))
            .ReturnsAsync(new User { ItemId = "u1", LockoutUntilUtc = lockedUntil });

        var result = await Sut().VerifyAsync(UserWith("Correct#1"), "nope", null, Request(), "t1");

        result.AccountLockedNow.Should().BeTrue();
        _account.Verify(a => a.NotifyAccountLockedAsync(It.Is<User>(u => u.LockoutUntilUtc == lockedUntil), It.Is<AccountLockNotice>(n => n.Reason == AccountLockNotice.FailedLogins)), Times.Once);
        _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Event == "failed_login_and_account_locked")), Times.Once);
    }

    [Fact]
    public async Task WrongPasswordThatLocks_AnnouncesTheLockOnce_WithTheDeviceAndIp()
    {
        _repo.Setup(r => r.TryReserveLoginAttemptAsync("u1", 5, It.IsAny<DateTime>()))
            .ReturnsAsync(new User { ItemId = "u1", FailedLoginCount = 5 });
        var locked = new User { ItemId = "u1", Email = "private@example.com", LockoutUntilUtc = DateTime.UtcNow.AddMinutes(15) };
        _repo.Setup(r => r.LockAccountIfLoginThresholdReachedAsync("u1", 5, 15, It.IsAny<DateTime>())).ReturnsAsync(locked);
        _authDomain.Setup(a => a.GetDeviceInfo("UA/2")).Returns(new DeviceInformation { Browser = "Firefox", OS = "", Device = "smartphone" });
        var http = new DefaultHttpContext();
        http.Request.Headers.UserAgent = "UA/2";
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("198.51.100.4");

        await Sut().VerifyAsync(UserWith("Correct#1"), "nope", null, http.Request, "t1");

        _account.Verify(a => a.NotifyAccountLockedAsync(locked, new AccountLockNotice("failed_logins", "Firefox, smartphone", "198.51.100.4")), Times.Once);
    }

    [Fact]
    public async Task WrongPasswordThatDoesNotLock_AnnouncesNothing()
    {
        await Sut().VerifyAsync(UserWith("Correct#1"), "nope", null, Request(), "t1");

        _account.Verify(a => a.NotifyAccountLockedAsync(It.IsAny<User>(), It.IsAny<AccountLockNotice>()), Times.Never);
    }

    [Fact]
    public async Task LockNotificationFailure_DoesNotChangeTheOutcome()
    {
        _repo.Setup(r => r.TryReserveLoginAttemptAsync("u1", It.IsAny<int>(), It.IsAny<DateTime>()))
            .ReturnsAsync(new User { ItemId = "u1", FailedLoginCount = 5 });
        _repo.Setup(r => r.LockAccountIfLoginThresholdReachedAsync("u1", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()))
            .ReturnsAsync(new User { ItemId = "u1", LockoutUntilUtc = DateTime.UtcNow.AddMinutes(15) });
        _account.Setup(a => a.NotifyAccountLockedAsync(It.IsAny<User>(), It.IsAny<AccountLockNotice>()))
            .ThrowsAsync(new InvalidOperationException("smtp down"));

        var result = await Sut().VerifyAsync(UserWith("Correct#1"), "nope", null, Request(), "t1");

        result.Error.Should().Be("invalid_username_password");
        result.AccountLockedNow.Should().BeTrue();
    }

    [Fact]
    public async Task LockedAccount_Is423_WithoutCheckingThePassword()
    {
        var user = UserWith("Correct#1");
        user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);

        var result = await Sut().VerifyAsync(user, "Correct#1", null, Request(), "t1");

        result.StatusCode.Should().Be(423);
        result.Error.Should().Be("account_locked");
        _repo.Verify(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
        _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Event == "failed_login_account_locked")), Times.Once);
    }

    [Fact]
    public async Task ReservationRefused_Is423_WithoutCheckingThePassword()
    {
        // The stale copy says unlocked, but parallel attempts already took every slot.
        _repo.Setup(r => r.TryReserveLoginAttemptAsync("u1", It.IsAny<int>(), It.IsAny<DateTime>())).ReturnsAsync((User?)null);

        var result = await Sut().VerifyAsync(UserWith("Correct#1"), "Correct#1", null, Request(), "t1");

        result.StatusCode.Should().Be(423);
        result.Error.Should().Be("account_locked");
        _repo.Verify(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
        _repo.Verify(r => r.LockAccountIfLoginThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task CorrectPassword_ButLockedMeanwhile_Is423_NotSuccess()
    {
        _repo.Setup(r => r.ReleaseLoginAttemptAsync("u1", It.IsAny<DateTime>())).ReturnsAsync(false);

        var result = await Sut().VerifyAsync(UserWith("Correct#1"), "Correct#1", null, Request(), "t1");

        result.Succeeded.Should().BeFalse();
        result.StatusCode.Should().Be(423);
    }

    [Fact]
    public async Task CorrectPassword_GivesTheReservationBack()
    {
        var result = await Sut().VerifyAsync(UserWith("Correct#1"), "Correct#1", null, Request(), "t1");

        result.Succeeded.Should().BeTrue();
        _repo.Verify(r => r.TryReserveLoginAttemptAsync("u1", 5, It.IsAny<DateTime>()), Times.Once);
        _repo.Verify(r => r.ReleaseLoginAttemptAsync("u1", It.IsAny<DateTime>()), Times.Once);
    }

    [Fact]
    public async Task MissingAuthenticationConfiguration_Is400()
    {
        _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync((IdentityConfiguration)null!);

        var result = await Sut().VerifyAsync(UserWith("x"), "x", null, Request(), "t1");

        result.Error.Should().Be("auth_config_missing");
        result.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task CaptchaGate_NoCode_IsCaptchaEnabled_AndThePasswordIsNotChecked()
    {
        CaptchaEnabled(verified: true);

        var result = await Sut().VerifyAsync(UserWith("Correct#1", failed: 2), "Correct#1", null, Request(), "t1");

        result.Error.Should().Be("captcha_enabled");
        result.CaptchaRequired.Should().BeTrue();
        result.CaptchaSiteKey.Should().Be("site-key");
        _repo.Verify(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task CaptchaGate_InvalidCode_IsCaptchaInvalid()
    {
        CaptchaEnabled(verified: false);

        var result = await Sut().VerifyAsync(UserWith("Correct#1", failed: 2), "Correct#1", "bad", Request(), "t1");

        result.Error.Should().Be("captcha_invalid");
        result.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task CaptchaGate_ValidCode_ContinuesToThePassword()
    {
        CaptchaEnabled(verified: true);

        var result = await Sut().VerifyAsync(UserWith("Correct#1", failed: 2), "Correct#1", "good", Request(), "t1");

        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task CaptchaGate_NotEnforcedForTheTenant_IsSkipped()
    {
        _captcha.Setup(c => c.GetEnforcedConfigurationAsync()).ReturnsAsync((CaptchaConfiguration?)null);

        var result = await Sut().VerifyAsync(UserWith("Correct#1", failed: 3), "Correct#1", "ignored", Request(), "t1");

        result.Succeeded.Should().BeTrue();
        _captcha.Verify(c => c.VerifyAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task CaptchaGate_AppliesOnEveryAttempt_EvenWithNoFailures_ButNotWithoutEvaluator()
    {
        // SPEC36 H13/D7: the signup-link password step needs a verified code on every attempt.
        CaptchaEnabled(verified: false);

        (await Sut().VerifyAsync(UserWith("Correct#1", failed: 0), "Correct#1", null, Request(), "t1")).Error.Should().Be("captcha_enabled");
        (await Sut(withCaptcha: false).VerifyAsync(UserWith("Correct#1", failed: 4), "Correct#1", null, Request(), "t1")).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task SignupStep_LockedAccount_Is423_BeforeTheCaptcha()
    {
        CaptchaEnabled(verified: true);
        var user = UserWith("Correct#1");
        user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);

        var result = await Sut().VerifyAsync(user, "Correct#1", null, Request(), "t1");

        result.StatusCode.Should().Be(423);
        _captcha.Verify(c => c.GetEnforcedConfigurationAsync(), Times.Never);
    }

    // ---------- the sign-in password step (embedded login): hidden lock ----------

    [Theory]
    [InlineData("Correct#1")]
    [InlineData("nope")]
    public async Task PasswordStep_LockedAccount_AnswersLikeAWrongPassword_WithOneHashCheck_NoReservation(string password)
    {
        var user = UserWith("Correct#1");
        user.Password = BCryptNet.HashPassword($"Correct#1::{Salt}", 10); // measurable cost
        user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        BCryptNet.Verify("x", user.Password);
        var oneCheck = sw.Elapsed;

        sw.Restart();
        var result = await Sut().VerifyPasswordAsync(user, password, new IdentityConfiguration(), Request(), "t1");
        sw.Stop();

        result.Succeeded.Should().BeFalse();
        result.StatusCode.Should().Be(401);
        result.Error.Should().Be("invalid_username_password");
        result.ErrorDescription.Should().Be("Invalid username or password");
        result.AccountLocked.Should().BeTrue();
        result.AccountLockedNow.Should().BeFalse();
        sw.Elapsed.Should().BeGreaterThan(oneCheck / 2, "the stored hash is still checked");
        _repo.Verify(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task PasswordStep_NoFreeSlot_And_LostRelease_AnswerLikeAWrongPassword()
    {
        _repo.Setup(r => r.TryReserveLoginAttemptAsync("u1", It.IsAny<int>(), It.IsAny<DateTime>())).ReturnsAsync((User?)null);
        var noSlot = await Sut().VerifyPasswordAsync(UserWith("Correct#1"), "Correct#1", new IdentityConfiguration(), Request(), "t1");

        _repo.Setup(r => r.TryReserveLoginAttemptAsync("u1", It.IsAny<int>(), It.IsAny<DateTime>())).ReturnsAsync(new User { ItemId = "u1", FailedLoginCount = 1 });
        _repo.Setup(r => r.ReleaseLoginAttemptAsync("u1", It.IsAny<DateTime>())).ReturnsAsync(false);
        var lostRelease = await Sut().VerifyPasswordAsync(UserWith("Correct#1"), "Correct#1", new IdentityConfiguration(), Request(), "t1");

        foreach (var result in new[] { noSlot, lostRelease })
        {
            result.StatusCode.Should().Be(401);
            result.Error.Should().Be("invalid_username_password");
            result.AccountLocked.Should().BeTrue();
        }
    }

    [Fact]
    public void UnreadableStoredHash_RunsOneDummyCheck_AndFails()
    {
        // SPEC36 C24: as slow as a wrong password, so the timing does not single the account out.
        UnknownUserLoginGuard.VerifyAgainstDummy("warm-up", null);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Sut().VerifyPassword("pw", "not-a-bcrypt-hash").Should().BeFalse();
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(5));
    }

    [Theory]
    [InlineData(null, "hash")]
    [InlineData("", "hash")]
    [InlineData("pw", null)]
    [InlineData("pw", "")]
    [InlineData("pw", "not-a-bcrypt-hash")]
    public void VerifyPassword_RejectsMissingOrMalformedInput(string? password, string? hash)
    {
        Sut().VerifyPassword(password, hash).Should().BeFalse();
    }

    [Fact]
    public void BuildPasswordMaterial_AppendsTheSaltOnlyWhenPresent()
    {
        PasswordCredentialVerifier.BuildPasswordMaterial("pw", "s").Should().Be("pw::s");
        PasswordCredentialVerifier.BuildPasswordMaterial("pw", null).Should().Be("pw");
    }

    [Fact]
    public async Task NoHttpContext_SkipsTimelineEvents()
    {
        var user = UserWith("Correct#1");
        user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);

        await Sut().VerifyAsync(user, "Correct#1", null, null, "t1");

        _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Never);
    }
}
