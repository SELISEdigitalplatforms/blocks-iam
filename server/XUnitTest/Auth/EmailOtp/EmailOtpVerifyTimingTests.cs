using System.Diagnostics;
using System.Globalization;
using System.Net;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.EmailOtp;
using Authentication.DomainService.Services;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using FluentValidation;
using Iam.DomainService.Accounts;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.TestSupport;
using Xunit.Abstractions;

namespace XUnitTest.Auth.EmailOtp;

/// <summary>
/// Spec #822 §5 / C20 "Successful verify": 20 sign-ups by email code, each a successful <c>verify</c> against the local
/// test Redis (challenge, limits, creation lock) and the local test Mongo (account read and write), p95 at most 1 s.
/// Token minting is outside the measured OTP path and answered by a fake. The budget is loose on purpose: a loaded CI
/// runner must not fail it, while a real regression (seconds) still does.
/// </summary>
public sealed class EmailOtpVerifyTimingTests : IDisposable
{
    private const int Runs = 20;
    private readonly RealRedis _redis = new();
    private readonly RealMongo _mongo = new();
    private readonly ITestOutputHelper _output;

    public EmailOtpVerifyTimingTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose()
    {
        _redis.Dispose();
        _mongo.Dispose();
        BlocksContext.SetContext(null);
        BlocksContext.IsTestMode = false;
    }

    [RealRedisAndMongoFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C20_SuccessfulVerify_P95WithinOneSecond_AndEachRunCreatesOneUser()
    {
        var tenant = _redis.NewTenant();
        BlocksContext.IsTestMode = true;
        BlocksContext.SetContext(BlocksContext.Create(
            tenantId: tenant, roles: null, userId: null, impersonated: false, isAuthenticated: false,
            requestUri: "https://iam.test", organizationId: null, permissions: null, expireOn: DateTime.UtcNow.AddHours(1),
            email: null, userName: null, phoneNumber: null, displayName: null, oauthToken: null,
            originalTenantId: tenant, impersonationSessionId: null, applicationDomain: "iam.test"));

        var secret = new Mock<IBlocksSecret>();
        secret.SetupGet(s => s.DatabaseConnectionString).Returns(RealMongo.ConnectionString);
        secret.SetupGet(s => s.RootDatabaseName).Returns(_mongo.Database.DatabaseNamespace.DatabaseName);
        var iam = new IdentityAccessManagementRepository(_mongo.ProviderFor(), secret.Object,
            NullLogger<IdentityAccessManagementRepository>.Instance, new XUnitTest.TestDoubles.PassThroughIamDataAccess());
        var users = new UserRepository(iam, new XUnitTest.TestDoubles.PassThroughIamDataAccess());
        var cache = _redis.CacheClient();
        var mutations = new UserManagementMutationService(NullLogger<UserManagementMutationService>.Instance,
            new Mock<IValidator<CreateUserRequest>>().Object, new Mock<IValidator<UpdateUserRequest>>().Object,
            new Mock<IValidator<UpdateMyAccountRequest>>().Object, new Mock<IIdentityAccessManagementService>().Object, users,
            new Mock<IMessageClient>().Object, cache, new Mock<ITenants>().Object, new Mock<IUserActivityDispatcher>().Object, null,
            new Mock<IResourceRepository>().Object);
        var accounts = new EmailOtpAccountService(iam, users, mutations, cache, new Mock<IUserActivityDispatcher>().Object,
            NullLogger<EmailOtpAccountService>.Instance);

        var emailPolicy = new Mock<IEmailSignupPolicy>();
        emailPolicy.Setup(p => p.CheckAsync(It.IsAny<IReadOnlyCollection<string>>(), EmailCheckScope.Full, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> emails, EmailCheckScope _, CancellationToken _) => emails.ToDictionary(e => e, _ => EmailDecision.Allowed));
        var organizations = new Mock<ISignupOrganizationResolver>();
        organizations.Setup(o => o.ResolveAsync(It.IsAny<IamTenantConfiguration?>(), SignupRoute.Email, false))
            .ReturnsAsync(new SignupOrganizationDecision(SignupOrganizationOutcome.Default, "default"));
        var tokens = new Mock<IEmailOtpTokenIssuer>();
        tokens.Setup(t => t.GetConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
        tokens.Setup(t => t.IssueAsync(It.IsAny<User>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()))
            .ReturnsAsync(new OkObjectResult("tokens"));
        var audit = new Mock<IEmailOtpAudit>();
        var limiter = new EmailOtpLimiter(cache);
        var signIn = new EmailOtpSignIn(accounts, emailPolicy.Object, organizations.Object, limiter, new Mock<IAuthenticationRepository>().Object, tokens.Object, audit.Object);

        var configuration = new IamTenantConfiguration { IsEmailOtpSignUpEnabled = true, DefaultRolesForNewUserOnSignUp = ["member"] };
        var policy = new Mock<IEmailOtpPolicy>();
        policy.Setup(p => p.OpenAsync()).ReturnsAsync(new EmailOtpGate(new EmailOtpTenant { TenantId = tenant, TenantSalt = Guid.NewGuid().ToString("n"), Configuration = configuration }, null));
        var captcha = new Mock<ICaptchaEvaluator>();
        captcha.Setup(c => c.GetEnforcedConfigurationAsync()).ReturnsAsync((CaptchaConfiguration?)null);
        var codes = new List<string>();
        var mailer = new Mock<IEmailOtpMailer>();
        mailer.Setup(m => m.QueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string>((_, c, _) => codes.Add(c)).Returns(Task.CompletedTask);
        var flow = new EmailOtpFlowService(
            new EmailOtpInfrastructure(new EmailOtpChallengeStore(cache), limiter, mailer.Object, new ConfigurationBuilder().Build()),
            policy.Object, captcha.Object, signIn, tokens.Object, audit.Object, NullLogger<EmailOtpFlowService>.Instance);

        var timings = new List<double>();
        for (var i = 0; i < Runs; i++)
        {
            var email = $"timing-{i}-{Guid.NewGuid():N}@example.com";
            var start = NewContext(null);
            var started = (ObjectResult)await flow.StartAsync(new StartEmailOtpRequest { Email = email }, start);
            (started.StatusCode ?? 200).Should().Be(200);
            var challengeId = ((EmailOtpChallengeResponse)started.Value!).ChallengeId;
            var cookie = start.Response.Headers.SetCookie.ToString().Split(';')[0];

            var verify = NewContext(cookie);
            var watch = Stopwatch.StartNew();
            var result = (ObjectResult)await flow.VerifyAsync(new VerifyEmailOtpRequest { ChallengeId = challengeId, Code = codes[^1] }, verify);
            watch.Stop();

            result.Value.Should().Be("tokens");
            (await iam.GetUserByEmailAsync(email)).Should().NotBeNull();
            timings.Add(watch.Elapsed.TotalMilliseconds);
        }

        var sorted = timings.OrderBy(t => t).ToList();
        var p95 = sorted[(int)Math.Ceiling(0.95 * sorted.Count) - 1];
        var report = string.Create(CultureInfo.InvariantCulture,
            $"Email code successful verify (real Redis + Mongo, {Runs} runs): p50 {sorted[sorted.Count / 2]:F1} ms, p95 {p95:F1} ms, max {sorted[^1]:F1} ms (budget p95 <= 1000 ms)");
        _output.WriteLine(report);
        if (Environment.GetEnvironmentVariable("BLOCKS_PERF_REPORT") is { Length: > 0 } path)
        {
            await File.WriteAllTextAsync(path + ".email-otp.md", report + Environment.NewLine);
        }

        p95.Should().BeLessThanOrEqualTo(1000, report);
    }

    private static DefaultHttpContext NewContext(string? cookie)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.20");
        if (cookie != null)
        {
            context.Request.Headers.Cookie = cookie;
        }

        return context;
    }
}
