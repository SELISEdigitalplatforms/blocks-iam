using System.Diagnostics;
using System.Globalization;
using System.Text;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Services;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Idp.DomainService.Oidc.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using Xunit.Abstractions;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth
{
    /// <summary>
    /// SPEC36 section 5 (H14, H15): response-time parity of the password legs of /oidc/login and
    /// /auth/login for six cases, captcha off and captcha enforced with a stub verifier that answers at once.
    ///
    /// Composition: the real AuthenticationRepository on a real test Mongo, real BCrypt at the library's
    /// default work factor, a Mongo-backed timeline/audit dispatcher, and zero-delay stubs (identical for
    /// every case) for the captcha provider, the mail/notice service and the token minting. The services
    /// are built with ActivatorUtilities, so this same file also compiles and runs against the code before
    /// SPEC36 (set BLOCKS_PERF_MEASURE_ONLY=1 there: no assertion, the table is the baseline).
    ///
    /// Each case gets 5 warm-up and 30 measured attempts, interleaved round-robin; before every attempt
    /// the case's account is put back into its starting state (not timed). The Stopwatch wraps the
    /// endpoint's service call. H15 compares the successful-sign-in p50 with the baseline p50 measured on
    /// the same machine, passed in BLOCKS_PERF_BASELINE_SUCCESS_P50_MS_HOSTED / _EMBEDDED.
    /// </summary>
    public sealed class LoginTimingParityTests : IDisposable
    {
        private const string Right = "Right#Pass1";
        private const string Wrong = "Wrong-Pass-1!";
        private const int WarmUp = 5;
        private const int Measured = 30;
        private const double ParityBudgetMs = 50;
        private const double SuccessBudget = 1.10;

        private readonly ITestOutputHelper _output;
        private readonly RealMongo _mongo;
        private readonly RealRedis _redis;
        private readonly IMongoCollection<User> _users;
        private readonly AuthenticationRepository _repo;
        private readonly IdentityConfiguration _config = new(); // threshold 5, lock time 15
        private readonly Mock<ICaptchaConfigurationService> _captchaConfig = new();

        public LoginTimingParityTests(ITestOutputHelper output)
        {
            _output = output;
            BlocksContext.IsTestMode = true;
            _mongo = new RealMongo();
            _redis = new RealRedis();
            var tenant = _redis.NewTenant();
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: tenant, roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: tenant, impersonationSessionId: null, applicationDomain: "test"));
            _users = _mongo.Database.GetCollection<User>("Users");
            _repo = new AuthenticationRepository(_mongo.ProviderFor(), new OidcDiscoveryClient(new Mock<IHttpClientFactory>().Object), new Mock<IKeyValueStore>().Object, new XUnitTest.TestDoubles.PassThroughIamDataAccess());
        }

        public void Dispose()
        {
            _mongo.Dispose();
            _redis.Dispose();
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        // ---------- cases ----------

        private sealed record Case(string Name, string Username, string Password, Action<User> Start);

        private static readonly DateTime Recent = DateTime.UtcNow.AddMinutes(-1);

        private static readonly Case[] ParityCases =
        {
            new("A unknown email, wrong password", "ghost@x.com", Wrong, _ => { }),
            new("B active, wrong password", "b@x.com", Wrong, u => Clean(u)),
            new("C active, the attempt that locks", "c@x.com", Wrong, u => { Clean(u); u.FailedLoginCount = 4; u.LastFailedLoginUtc = Recent; }),
            new("D locked, wrong password", "d@x.com", Wrong, u => { Clean(u); u.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10); u.LockoutCount = 1; u.LastLockoutUtc = Recent; }),
            new("E locked, correct password", "e@x.com", Right, u => { Clean(u); u.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10); u.LockoutCount = 1; u.LastLockoutUtc = Recent; }),
            new("F unreadable stored hash", "f@x.com", Right, u => Clean(u)),
        };

        private static readonly Case Success = new("S active, correct password", "s@x.com", Right, u => Clean(u));

        private static void Clean(User u)
        {
            u.FailedLoginCount = 0;
            u.LastFailedLoginUtc = null;
            u.FailedMfaCount = 0;
            u.LastFailedMfaUtc = null;
            u.LockoutUntilUtc = null;
            u.LockoutCount = 0;
            u.LastLockoutUtc = null;
        }

        private async Task SeedAsync()
        {
            var hash = BCrypt.Net.BCrypt.HashPassword(Right); // the library default work factor, as stored passwords
            foreach (var c in ParityCases.Append(Success).Where(c => c.Username != "ghost@x.com"))
            {
                var user = new User
                {
                    ItemId = "id-" + c.Username,
                    UserName = c.Username,
                    Email = c.Username,
                    Active = true,
                    IsVerified = true,
                    Status = UserLifecycleStatus.Active,
                    Password = c.Username == "f@x.com" ? "not-a-bcrypt-hash" : hash,
                    OrganizationIds = ["default"],
                    LastUsedOrganizationId = "default"
                };
                c.Start(user);
                await _users.InsertOneAsync(user);
            }
        }

        /// <summary>Puts the case's account back into its starting state (not timed).</summary>
        private async Task ResetAsync(Case c)
        {
            if (c.Username == "ghost@x.com")
            {
                return;
            }

            var user = await _users.Find(u => u.UserName == c.Username).FirstAsync();
            c.Start(user);
            await _users.ReplaceOneAsync(u => u.ItemId == user.ItemId, user);
        }

        // ---------- composition ----------

        /// <summary>The audit and timeline writes land in Mongo, like a real write would.</summary>
        private sealed class MongoActivityDispatcher : IUserActivityDispatcher
        {
            private readonly IMongoCollection<BsonDocument> _collection;

            public MongoActivityDispatcher(IMongoDatabase db) => _collection = db.GetCollection<BsonDocument>("UserActivities");

            public Task SendUserActivityAsync(UserActivityEvent evt) =>
                _collection.InsertOneAsync(new BsonDocument { { "UserId", evt.UserId ?? string.Empty }, { "Event", evt.Event ?? string.Empty }, { "At", DateTime.UtcNow } });
        }

        private ServiceProvider Services()
        {
            var services = new ServiceCollection();
            services.AddLogging();

            var repo = new Mock<IAuthenticationRepository>();
            repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ReturnsAsync(new OidcClientRegistration { ClientId = "client-1", IsActive = true });
            repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(_config);
            repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string?>()))
                .Returns((string u, string? o) => _repo.GetUserByUsernameAsync(u, o));
            repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Returns((string u, int t, DateTime n) => _repo.TryReserveLoginAttemptAsync(u, t, n));
            repo.Setup(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()))
                .Returns((string u, DateTime n) => _repo.ReleaseLoginAttemptAsync(u, n));
            repo.Setup(r => r.LockAccountIfLoginThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Returns((string u, int t, int d, DateTime n) => _repo.LockAccountIfLoginThresholdReachedAsync(u, t, d, n));
            repo.Setup(r => r.ResetFailureCountersAfterSuccessAsync(It.IsAny<User>(), It.IsAny<DateTime>()))
                .Returns((User u, DateTime n) => _repo.ResetFailureCountersAfterSuccessAsync(u, n));
            services.AddSingleton(repo.Object);

            var tokens = new Mock<IOAuthJwtAccessTokenManager>();
            tokens.Setup(t => t.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>(), It.IsAny<StateInfo?>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "ACCESS", StatusCode = 200 });
            services.AddSingleton(tokens.Object);

            var captchaService = new Mock<ICaptchaService>();
            captchaService.Setup(c => c.VerifyCaptchaAsync(It.IsAny<VerifyCaptchaRequest>())).ReturnsAsync(new VerifyCaptchaRequestResponse { Verified = true });
            services.AddSingleton(captchaService.Object);
            services.AddSingleton(_captchaConfig.Object);
            services.AddSingleton<ICaptchaEvaluator>(sp => ActivatorUtilities.CreateInstance<CaptchaEvaluator>(sp));

            var mfa = new Mock<IMfaChallengeIssuer>();
            mfa.Setup(m => m.IsRequiredAsync(It.IsAny<User>())).ReturnsAsync(false);
            services.AddSingleton(mfa.Object);
            var authDomain = new Mock<IAuthenticationDomainService>();
            authDomain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            services.AddSingleton(authDomain.Object);
            services.AddSingleton<IUserActivityDispatcher>(new MongoActivityDispatcher(_mongo.Database));
            services.AddSingleton(new Mock<IAccountService>().Object);
            services.AddSingleton(new Mock<Authentication.DomainService.Authentication.IAuthenticationService>().Object);
            services.AddSingleton(new Mock<ITenants>().Object);
            services.AddSingleton(_redis.CacheClient());
            services.AddSingleton(new Mock<IUserRepository>().Object);
            services.AddSingleton(new Mock<ICryptoService>().Object);
            services.AddSingleton(new Mock<ITokenRefresher>().Object);
            services.AddSingleton(new Mock<IRefreshTokenRepository>().Object);
            services.AddSingleton(new Mock<IRefreshSessionResolver>().Object);
            services.AddSingleton<ILoginPolicyService>(new FakeLoginPolicy());
            services.AddSingleton<PasswordHasher>();
            services.AddSingleton<OidcLoginAuditWriter>();
            services.AddSingleton<OidcCaptchaEvaluator>();
            services.AddSingleton(sp => new OidcAuthorizationEndpoint(
                new OidcAuthorizationSessionStores(
                    new Mock<IAuthorizationCodeRepository>().Object,
                    new Mock<IIdpSessionRepository>().Object,
                    new Mock<Authentication.DomainService.Oidc.Services.IIdpSessionService>().Object,
                    new Mock<IPkceService>().Object,
                    new Mock<ILinkSessionRepository>().Object),
                new OidcAuthorizationIdentityStores(sp.GetRequiredService<IUserRepository>(), repo.Object,
                    sp.GetRequiredService<Authentication.DomainService.Authentication.IAuthenticationService>(), sp.GetRequiredService<ITenants>(),
                    sp.GetRequiredService<ICacheClient>(), new Mock<Iam.DomainService.Resources.IResourceRepository>().Object, new FakeLoginPolicy()),
                NullLogger<OidcAuthorizationEndpoint>.Instance));

            // Before SPEC36 the services also took the unknown-user guard; register it when it exists.
            var guard = typeof(PasswordHasher).Assembly.GetType("Authentication.DomainService.Authentication.IUnknownUserLoginGuard");
            var guardImpl = typeof(PasswordHasher).Assembly.GetType("Authentication.DomainService.Authentication.UnknownUserLoginGuard");
            if (guard != null && guardImpl != null)
            {
                services.AddSingleton(guard, sp => ActivatorUtilities.CreateInstance(sp, guardImpl));
            }

            services.AddSingleton<IPasswordCredentialVerifier>(sp => ActivatorUtilities.CreateInstance<PasswordCredentialVerifier>(sp));
            services.AddSingleton(sp => ActivatorUtilities.CreateInstance<PasswordAuthenticationService>(sp));
            services.AddSingleton<IAuthStrategy>(sp =>
            {
                var password = sp.GetRequiredService<PasswordAuthenticationService>();
                var strategy = new Mock<IAuthStrategy>();
                strategy.Setup(s => s.AuthenticatePasswordAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>()))
                    .Returns((TokenRequest r, IdentityConfiguration c) => password.AuthenticateAsync(r, c));
                return strategy.Object;
            });
            services.AddSingleton(sp => ActivatorUtilities.CreateInstance<OidcLoginOrchestrator>(sp));
            services.AddSingleton(sp => ActivatorUtilities.CreateInstance<AuthenticationFlowService>(sp));
            return services.BuildServiceProvider();
        }

        private void Captcha(bool enforced) =>
            _captchaConfig.Setup(c => c.GetCaptchaConfigurationAsync()).ReturnsAsync(enforced
                ? new CaptchaConfiguration { IsEnable = true, Provider = "recaptcha", CaptchaKey = "site-key", CaptchaSecret = "secret" }
                : null);

        private static async Task<double> TimeAsync(Func<Task> call)
        {
            var sw = Stopwatch.StartNew();
            await call();
            return sw.Elapsed.TotalMilliseconds;
        }

        private static Func<Task> Hosted(ServiceProvider sp, Case c, string? code) => () =>
            sp.GetRequiredService<OidcLoginOrchestrator>().ExecuteAsync(new OidcLoginRequest
            {
                Username = c.Username,
                Password = c.Password,
                CaptchaCode = code,
                ClientId = "client-1",
                RedirectUri = "https://app.example.com/callback",
                TenantId = "t1"
            }, new DefaultHttpContext().Request, new DefaultHttpContext().Response);

        private static Func<Task> Embedded(ServiceProvider sp, Case c, string? code) => () =>
            sp.GetRequiredService<AuthenticationFlowService>().ExecuteEmbeddedLoginAsync(
                new EmbeddedLoginRequest { Username = c.Username, Password = c.Password, CaptchaCode = code }, new DefaultHttpContext().Request);

        private sealed record Row(string Endpoint, string Config, string Case, double Median, double P90);

        private static double Percentile(List<double> samples, double p)
        {
            var sorted = samples.OrderBy(x => x).ToList();
            var rank = p * (sorted.Count - 1);
            var lo = (int)Math.Floor(rank);
            var hi = (int)Math.Ceiling(rank);
            return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
        }

        private async Task<List<Row>> MeasureAsync(string endpoint, bool captcha, Func<ServiceProvider, Case, string?, Func<Task>> call)
        {
            Captcha(captcha);
            using var sp = Services();
            var code = captcha ? "verified-at-once" : null;
            var cases = captcha ? ParityCases : ParityCases.Append(Success).ToArray();
            var samples = cases.ToDictionary(c => c.Name, _ => new List<double>());

            for (var round = 0; round < WarmUp + Measured; round++)
            {
                foreach (var c in cases)
                {
                    await ResetAsync(c);
                    var ms = await TimeAsync(call(sp, c, code));
                    if (round >= WarmUp)
                    {
                        samples[c.Name].Add(ms);
                    }
                }
            }

            return cases.Select(c => new Row(endpoint, captcha ? "captcha enforced" : "captcha off", c.Name,
                Percentile(samples[c.Name], 0.5), Percentile(samples[c.Name], 0.9))).ToList();
        }

        private static double? EnvMs(string name) =>
            double.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

        [RealRedisAndMongoFact]
        [Trait("Category", "Performance")]
        public async Task H14_H15_EveryFailureTakesAboutAsLong_AndSuccessStaysWithinItsBudget()
        {
            await SeedAsync();
            var rows = new List<Row>();
            foreach (var captcha in new[] { false, true })
            {
                rows.AddRange(await MeasureAsync("POST /api/oidc/login", captcha, Hosted));
                rows.AddRange(await MeasureAsync("POST /api/auth/login", captcha, Embedded));
            }

            var measureOnly = Environment.GetEnvironmentVariable("BLOCKS_PERF_MEASURE_ONLY") == "1";
            var report = new StringBuilder();
            report.AppendLine(CultureInfo.InvariantCulture, $"Machine: {Environment.MachineName}, {Environment.ProcessorCount} cores, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}; BCrypt default work factor; {WarmUp} warm-up + {Measured} measured per case, round-robin.");
            report.AppendLine("| Endpoint | Config | Case | Median ms | p90 ms |");
            report.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var r in rows)
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"| {r.Endpoint} | {r.Config} | {r.Case} | {r.Median:F1} | {r.P90:F1} |");
            }

            var failures = new List<string>();
            foreach (var group in rows.Where(r => !r.Case.StartsWith("S ", StringComparison.Ordinal)).GroupBy(r => (r.Endpoint, r.Config)))
            {
                var spread = group.Max(r => r.Median) - group.Min(r => r.Median);
                var verdict = spread <= ParityBudgetMs ? "pass" : "FAIL";
                report.AppendLine(CultureInfo.InvariantCulture, $"Parity {group.Key.Endpoint}, {group.Key.Config}: max-min median {spread:F1} ms (budget {ParityBudgetMs} ms): {verdict}");
                if (spread > ParityBudgetMs)
                {
                    failures.Add($"{group.Key.Endpoint} {group.Key.Config}: {spread:F1} ms");
                }
            }

            foreach (var (endpoint, env) in new[] { ("POST /api/oidc/login", "BLOCKS_PERF_BASELINE_SUCCESS_P50_MS_HOSTED"), ("POST /api/auth/login", "BLOCKS_PERF_BASELINE_SUCCESS_P50_MS_EMBEDDED") })
            {
                var success = rows.Single(r => r.Endpoint == endpoint && r.Case.StartsWith("S ", StringComparison.Ordinal));
                var baseline = EnvMs(env);
                if (baseline == null)
                {
                    report.AppendLine(CultureInfo.InvariantCulture, $"Success {endpoint}: p50 {success.Median:F1} ms (no baseline given: not compared)");
                    continue;
                }

                var ok = success.Median <= baseline.Value * SuccessBudget;
                report.AppendLine(CultureInfo.InvariantCulture, $"Success {endpoint}: p50 {success.Median:F1} ms vs baseline {baseline:F1} ms (budget 110%: {baseline * SuccessBudget:F1} ms): {(ok ? "pass" : "FAIL")}");
                if (!ok)
                {
                    failures.Add($"{endpoint} success p50 {success.Median:F1} ms > 110% of {baseline:F1} ms");
                }
            }

            _output.WriteLine(report.ToString());
            if (Environment.GetEnvironmentVariable("BLOCKS_PERF_REPORT") is { Length: > 0 } path)
            {
                await File.WriteAllTextAsync(path, report.ToString());
            }

            if (!measureOnly)
            {
                failures.Should().BeEmpty(report.ToString());
            }
        }
    }
}
