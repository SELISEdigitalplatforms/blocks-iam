using System.Collections.Concurrent;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.EmailOtp;
using Authentication.DomainService.Services;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.Entities;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth.EmailOtp;

/// <summary>
/// Spec #822 §6 "Account decision, after the code is proven", the mail decision of <c>start</c>, the creation lock
/// (C7) and the new-user rules (H5, H6, C5, C13, C14).
/// </summary>
public sealed class EmailOtpSignInTests : IDisposable
{
    private const string Email = "new@example.com";
    private static readonly string StoredHash = Guid.NewGuid().ToString("n");

    private readonly RealRedis _redis = new();
    private readonly Mock<IEmailOtpAccountService> _accounts = new();
    private readonly Mock<IEmailSignupPolicy> _emailPolicy = new();
    private readonly Mock<ISignupOrganizationResolver> _organizations = new();
    private readonly Mock<IEmailOtpLimiter> _limiter = new();
    private readonly Mock<IAuthenticationRepository> _authRepo = new();
    private readonly Mock<IEmailOtpTokenIssuer> _tokens = new();
    private readonly Mock<IEmailOtpAudit> _audit = new();
    private readonly IdentityConfiguration _configuration = new();

    public EmailOtpSignInTests()
    {
        _limiter.Setup(l => l.TryLockCreationAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync("owner");
        _emailPolicy.Setup(p => p.CheckAsync(It.IsAny<IReadOnlyCollection<string>>(), EmailCheckScope.Full, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> emails, EmailCheckScope _, CancellationToken _) =>
                emails.ToDictionary(e => e, _ => EmailDecision.Allowed));
        _organizations.Setup(o => o.ResolveAsync(It.IsAny<IamTenantConfiguration?>(), SignupRoute.Email, false))
            .ReturnsAsync(new SignupOrganizationDecision(SignupOrganizationOutcome.Default, "default"));
        _accounts.Setup(a => a.CreateVerifiedUserAsync(Email, It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new User { ItemId = "created-1", Email = Email, Active = true, IsVerified = true });
        _accounts.Setup(a => a.ActivatePendingAsync(It.IsAny<User>())).ReturnsAsync(true);
        _tokens.Setup(t => t.IssueAsync(It.IsAny<User>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()))
            .ReturnsAsync((User u, IdentityConfiguration _, HttpContext _) => new OkObjectResult("tokens:" + u.ItemId));
    }

    public void Dispose() => _redis.Dispose();

    private EmailOtpSignIn Sut(IEmailOtpLimiter? limiter = null, IEmailOtpAccountService? accounts = null) =>
        new(accounts ?? _accounts.Object, _emailPolicy.Object, _organizations.Object, limiter ?? _limiter.Object, _authRepo.Object, _tokens.Object, _audit.Object);

    private static EmailOtpTenant Tenant(bool signUp, bool signIn, string tenantId = "T1") => new()
    {
        TenantId = tenantId,
        TenantSalt = Guid.NewGuid().ToString("n"),
        Configuration = new IamTenantConfiguration { IsEmailOtpSignUpEnabled = signUp, IsEmailOtpSignInEnabled = signIn }
    };

    private static User Active(string id = "u1") => new()
    {
        ItemId = id, Email = Email, Active = true, IsVerified = true, Status = UserLifecycleStatus.Active, Password = StoredHash, Language = "en-GB"
    };

    private static User Pending() => new()
    {
        ItemId = "p1", Email = Email, Active = false, IsVerified = false, Status = UserLifecycleStatus.PendingVerification
    };

    private void HasAccount(User? user) => _accounts.Setup(a => a.FindByEmailAsync(Email)).ReturnsAsync(user);

    private async Task<(int Status, object? Value)> CompleteAsync(EmailOtpTenant tenant, EmailOtpSignIn? sut = null)
    {
        var result = (ObjectResult)await (sut ?? Sut()).CompleteAsync(tenant, Email, _configuration, new DefaultHttpContext());
        return (result.StatusCode ?? 200, result.Value);
    }

    private static string Error(object? value) =>
        System.Text.Json.JsonSerializer.SerializeToElement(value).GetProperty("error").GetString()!;

    // ---------- account table ----------

    [Fact]
    public async Task H7_H8_ActiveUser_SignInOn_GetsTheLoginResult_AndThePasswordIsUntouched()
    {
        var user = Active();
        HasAccount(user);

        var (status, value) = await CompleteAsync(Tenant(signUp: false, signIn: true));

        status.Should().Be(200);
        value.Should().Be("tokens:u1");
        user.Password.Should().Be(StoredHash);
        _accounts.Verify(a => a.ActivatePendingAsync(It.IsAny<User>()), Times.Never);
        _accounts.Verify(a => a.CreateVerifiedUserAsync(It.IsAny<string>(), It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task ActiveUser_SignInOff_IsLoginMethodNotAllowed()
    {
        HasAccount(Active());

        var (status, value) = await CompleteAsync(Tenant(signUp: true, signIn: false));

        status.Should().Be(403);
        Error(value).Should().Be("login_method_not_allowed");
        _tokens.Verify(t => t.IssueAsync(It.IsAny<User>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Never);
    }

    [Fact]
    public async Task C13_LockedUser_Is423_AndIsNotUnlocked()
    {
        var user = Active();
        user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);
        HasAccount(user);

        var (status, value) = await CompleteAsync(Tenant(true, true));

        status.Should().Be(423);
        Error(value).Should().Be("account_locked");
        user.LockoutUntilUtc.Should().NotBeNull();
        _tokens.Verify(t => t.IssueAsync(It.IsAny<User>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Never);
    }

    [Theory]
    [InlineData(UserLifecycleStatus.Disabled)]
    [InlineData(UserLifecycleStatus.Suspended)]
    public async Task C13_BlockedUser_Is403AccountNotAllowed_AndIsNotReactivated(UserLifecycleStatus status)
    {
        var user = Active();
        user.Status = status;
        user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);
        HasAccount(user);

        var (code, value) = await CompleteAsync(Tenant(true, true));

        code.Should().Be(403);
        Error(value).Should().Be("account_not_allowed");
        _accounts.Verify(a => a.ActivatePendingAsync(It.IsAny<User>()), Times.Never);
        _tokens.Verify(t => t.IssueAsync(It.IsAny<User>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Never);
    }

    [Fact]
    public async Task DeactivatedOrInactiveButNotPending_Is403AccountNotAllowed()
    {
        var deactivated = Active();
        deactivated.DeactivatedAtUtc = DateTime.UtcNow.AddDays(-1);
        HasAccount(deactivated);
        Error((await CompleteAsync(Tenant(true, true))).Value).Should().Be("account_not_allowed");

        var inactiveVerified = Active();
        inactiveVerified.Active = false;
        HasAccount(inactiveVerified);
        Error((await CompleteAsync(Tenant(true, true))).Value).Should().Be("account_not_allowed");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task H9_PendingUser_EitherSwitchOn_IsActivated_ThenSignedIn(bool signUp, bool signIn)
    {
        var user = Pending();
        HasAccount(user);

        var (status, value) = await CompleteAsync(Tenant(signUp, signIn));

        status.Should().Be(200);
        value.Should().Be("tokens:p1");
        _accounts.Verify(a => a.ActivatePendingAsync(user), Times.Once);
    }

    [Fact]
    public async Task PendingUser_ActivationFails_Is500()
    {
        HasAccount(Pending());
        _accounts.Setup(a => a.ActivatePendingAsync(It.IsAny<User>())).ReturnsAsync(false);

        var (status, value) = await CompleteAsync(Tenant(true, true));

        status.Should().Be(500);
        Error(value).Should().Be("user_provisioning_failed");
    }

    [Fact]
    public async Task H5_H6_NoAccount_SignUpOn_ChecksTheEmail_CreatesInThePlacement_AndSignsIn()
    {
        HasAccount(null);
        _organizations.Setup(o => o.ResolveAsync(It.IsAny<IamTenantConfiguration?>(), SignupRoute.Email, false))
            .ReturnsAsync(new SignupOrganizationDecision(SignupOrganizationOutcome.JoinTarget, "org-7"));
        _authRepo.Setup(r => r.GetDefaultLanguageAsync()).ReturnsAsync("en-AU");
        var tenant = Tenant(signUp: true, signIn: false);

        var (status, value) = await CompleteAsync(tenant);

        status.Should().Be(200);
        value.Should().Be("tokens:created-1");
        _emailPolicy.Verify(p => p.CheckAsync(It.Is<IReadOnlyCollection<string>>(e => e.Single() == Email), EmailCheckScope.Full, It.IsAny<CancellationToken>()), Times.Once);
        _accounts.Verify(a => a.CreateVerifiedUserAsync(Email, tenant.Configuration, "org-7", "en-AU"), Times.Once);
        _limiter.Verify(l => l.ReleaseCreationAsync("T1", Email, "owner"), Times.Once);
        _audit.Verify(a => a.WriteAsync(LoginAuditEvents.EmailOtpSignUpCompleted, "created-1", Email, It.IsAny<HttpRequest>(), false), Times.Once);
    }

    [Fact]
    public async Task NoAccount_NoOrganizationPlacement_CreatesWithoutOrganization_InTheFallbackLanguage()
    {
        HasAccount(null);
        _organizations.Setup(o => o.ResolveAsync(It.IsAny<IamTenantConfiguration?>(), SignupRoute.Email, false))
            .ReturnsAsync(new SignupOrganizationDecision(SignupOrganizationOutcome.NoOrganization));

        await CompleteAsync(Tenant(true, false));

        _accounts.Verify(a => a.CreateVerifiedUserAsync(Email, It.IsAny<TenantConfiguration>(), null, "en-US"), Times.Once);
    }

    [Fact]
    public async Task NoAccount_SignUpOff_IsLoginMethodNotAllowed_AndCreatesNothing()
    {
        HasAccount(null);

        var (status, value) = await CompleteAsync(Tenant(signUp: false, signIn: true));

        status.Should().Be(403);
        Error(value).Should().Be("login_method_not_allowed");
        _limiter.Verify(l => l.TryLockCreationAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _accounts.Verify(a => a.CreateVerifiedUserAsync(It.IsAny<string>(), It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task C14_EmailRulesRefuse_Is403EmailNotAllowed_AndNoUser()
    {
        HasAccount(null);
        _emailPolicy.Setup(p => p.CheckAsync(It.IsAny<IReadOnlyCollection<string>>(), EmailCheckScope.Full, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> emails, EmailCheckScope _, CancellationToken _) =>
                emails.ToDictionary(e => e, _ => new EmailDecision(EmailRefusal.NotInTenantDomains)));

        var (status, value) = await CompleteAsync(Tenant(true, true));

        status.Should().Be(403);
        Error(value).Should().Be("email_not_allowed");
        _accounts.Verify(a => a.CreateVerifiedUserAsync(It.IsAny<string>(), It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
        _limiter.Verify(l => l.ReleaseCreationAsync("T1", Email, "owner"), Times.Once);
    }

    [Fact]
    public async Task NoAccount_AutoJoinTargetUnavailable_Is409_AndNoUser()
    {
        HasAccount(null);
        _organizations.Setup(o => o.ResolveAsync(It.IsAny<IamTenantConfiguration?>(), SignupRoute.Email, false))
            .ReturnsAsync(new SignupOrganizationDecision(SignupOrganizationOutcome.TargetUnavailable));

        var (status, value) = await CompleteAsync(Tenant(true, true));

        status.Should().Be(409);
        Error(value).Should().Be("signup_organization_unavailable");
        _accounts.Verify(a => a.CreateVerifiedUserAsync(It.IsAny<string>(), It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task NoAccount_SaveFails_Is500UserProvisioningFailed()
    {
        HasAccount(null);
        _accounts.Setup(a => a.CreateVerifiedUserAsync(Email, It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>())).ReturnsAsync((User?)null);

        var (status, value) = await CompleteAsync(Tenant(true, true));

        status.Should().Be(500);
        Error(value).Should().Be("user_provisioning_failed");
        _limiter.Verify(l => l.ReleaseCreationAsync("T1", Email, "owner"), Times.Once);
    }

    [Fact]
    public async Task LockStillHeldAfter3Seconds_Is409SignUpInProgress()
    {
        HasAccount(null);
        _limiter.Setup(l => l.TryLockCreationAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((string?)null);
        var started = DateTime.UtcNow;

        var (status, value) = await CompleteAsync(Tenant(true, true));

        status.Should().Be(409);
        Error(value).Should().Be("otp_sign_up_in_progress");
        (DateTime.UtcNow - started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2.9)).And.BeLessThan(TimeSpan.FromSeconds(6));
        _accounts.Verify(a => a.CreateVerifiedUserAsync(It.IsAny<string>(), It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task AccountAppearedWhileWaitingForTheLock_IsReadAgain_AndTheTableApplies()
    {
        _accounts.SetupSequence(a => a.FindByEmailAsync(Email)).ReturnsAsync((User?)null).ReturnsAsync(Active("raced"));

        var (signInOn, value) = await CompleteAsync(Tenant(true, true));
        signInOn.Should().Be(200);
        value.Should().Be("tokens:raced");

        _accounts.SetupSequence(a => a.FindByEmailAsync(Email)).ReturnsAsync((User?)null).ReturnsAsync(Active("raced"));
        var (signInOff, refusal) = await CompleteAsync(Tenant(true, false));
        signInOff.Should().Be(403);
        Error(refusal).Should().Be("login_method_not_allowed");
        _accounts.Verify(a => a.CreateVerifiedUserAsync(It.IsAny<string>(), It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C7_TwentyParallelVerificationsForOneNewEmail_CreateExactlyOneUser()
    {
        var tenantId = _redis.NewTenant();
        var users = new ConcurrentDictionary<string, User>();
        var accounts = new Mock<IEmailOtpAccountService>();
        accounts.Setup(a => a.FindByEmailAsync(Email)).ReturnsAsync(() => users.Values.FirstOrDefault());
        accounts.Setup(a => a.CreateVerifiedUserAsync(Email, It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(async () =>
            {
                await Task.Delay(50);
                var user = Active("u-" + Guid.NewGuid().ToString("n"));
                users[user.ItemId] = user;
                return user;
            });
        var sut = Sut(new EmailOtpLimiter(_redis.CacheClient()), accounts.Object);
        var tenant = Tenant(true, true, tenantId);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => CompleteAsync(tenant, sut))));

        users.Should().ContainSingle();
        accounts.Verify(a => a.CreateVerifiedUserAsync(Email, It.IsAny<TenantConfiguration>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Once);
        results.Should().OnlyContain(r => r.Status == 200 || r.Status == 409);
        results.Where(r => r.Status == 200).Should().OnlyContain(r => (string)r.Value! == "tokens:" + users.Keys.Single());
    }

    // ---------- mail decision (start / resend) ----------

    [Theory]
    [InlineData("usable", true, false, true)]
    [InlineData("usable", false, true, false)]
    [InlineData("pending", true, false, true)]
    [InlineData("pending", false, true, true)]
    [InlineData("none", false, true, true)]
    [InlineData("none", true, false, false)]
    [InlineData("blocked", true, true, false)]
    [InlineData("locked", true, true, false)]
    public async Task MailIsQueuedOnlyWhenVerifyingCouldSucceed(string account, bool signIn, bool signUp, bool expected)
    {
        var user = account switch
        {
            "usable" => Active(),
            "pending" => Pending(),
            "blocked" => new User { ItemId = "b1", Email = Email, Active = true, IsVerified = true, Status = UserLifecycleStatus.Suspended },
            "locked" => new User { ItemId = "l1", Email = Email, Active = true, IsVerified = true, Status = UserLifecycleStatus.Active, LockoutUntilUtc = DateTime.UtcNow.AddMinutes(9) },
            _ => null
        };
        HasAccount(user);

        var plan = await Sut().PlanMailAsync(Tenant(signUp, signIn), Email);

        plan.Send.Should().Be(expected);
        plan.UserId.Should().Be(user?.ItemId);
    }

    [Fact]
    public async Task MailLanguage_TheAccounts_ElseTheProjectDefault_ElseEnUs()
    {
        HasAccount(Active());
        (await Sut().PlanMailAsync(Tenant(true, true), Email)).Language.Should().Be("en-GB");

        HasAccount(null);
        _authRepo.Setup(r => r.GetDefaultLanguageAsync()).ReturnsAsync("en-CA");
        (await Sut().PlanMailAsync(Tenant(true, true), Email)).Language.Should().Be("en-CA");

        _authRepo.Setup(r => r.GetDefaultLanguageAsync()).ReturnsAsync((string?)null);
        (await Sut().PlanMailAsync(Tenant(true, true), Email)).Language.Should().Be("en-US");
    }
}
