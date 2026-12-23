using Authentication.DomainService.Authentication;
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
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Idp.DomainService.Oidc.Services;
using Mfa.DomainService.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth
{
    /// <summary>
    /// Lockout under parallel requests, against a real Mongo (single-document atomic updates are the
    /// thing under test, so a mock cannot prove it). All three password paths: /auth/login (password
    /// grant), /oidc/login, and the signup-link password step.
    /// </summary>
    public sealed class LoginLockoutRaceTests : IDisposable
    {
        private const string UserId = "victim";
        private const string Right = "Right#Pass1";
        private const int Threshold = 5;   // IdentityConfiguration default
        private const int BaseMinutes = 15; // IdentityConfiguration default

        private readonly RealMongo _mongo;
        private readonly IMongoCollection<User> _users;
        private readonly AuthenticationRepository _repo;
        private readonly IdentityConfiguration _config = new();
        private readonly Mock<IAccountService> _account = new();
        private int _reservations;

        public LoginLockoutRaceTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(null);
            _mongo = new RealMongo();
            _users = _mongo.Database.GetCollection<User>("Users");
            _repo = new AuthenticationRepository(_mongo.ProviderFor(), new OidcDiscoveryClient(new Mock<IHttpClientFactory>().Object), new Mock<IKeyValueStore>().Object, new XUnitTest.TestDoubles.PassThroughIamDataAccess());
        }

        public void Dispose()
        {
            _mongo.Dispose();
            BlocksContext.IsTestMode = false;
        }

        private async Task SeedAsync(Action<User>? change = null)
        {
            var user = new User
            {
                ItemId = UserId,
                UserName = "victim@x.com",
                Email = "victim@x.com",
                Active = true,
                IsVerified = true,
                Password = BCrypt.Net.BCrypt.HashPassword(Right, 10), // real cost: a real race window
                OrganizationIds = ["default"]
            };
            change?.Invoke(user);
            await _users.InsertOneAsync(user);
            var configs = _mongo.Database.GetCollection<IdentityConfiguration>("IdentityConfigurations");
            if (await configs.CountDocumentsAsync(_ => true) == 0)
            {
                await configs.InsertOneAsync(_config); // the signup-link step reads it from the DB
            }
        }

        private Task<User> DbUserAsync() => _users.Find(u => u.ItemId == UserId).FirstAsync();

        private Task SetAsync(UpdateDefinition<User> update) => _users.UpdateOneAsync(u => u.ItemId == UserId, update);

        /// <summary>Moves time forward: the lock and the last failure lie in the past.</summary>
        private Task ExpireLockAsync() => SetAsync(Builders<User>.Update
            .Set(u => u.LockoutUntilUtc, DateTime.UtcNow.AddSeconds(-1))
            .Set(u => u.LastFailedLoginUtc, DateTime.UtcNow.AddMinutes(-20)));

        private PasswordCredentialVerifier Verifier() => new(
            NullLogger<PasswordCredentialVerifier>.Instance, new Mock<ITenants>().Object, Counting().Object,
            _account.Object, new Mock<IUserActivityDispatcher>().Object, new Mock<IAuthenticationDomainService>().Object);

        /// <summary>
        /// The real repository, counting the attempts it reserved (counted). Every answer is now the same
        /// 401, so the count, not the response, shows how many attempts got a slot.
        /// </summary>
        private Mock<IAuthenticationRepository> Counting()
        {
            var repo = new Mock<IAuthenticationRepository>();
            repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(_config);
            repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string?>()))
                .Returns((string u, string? o) => _repo.GetUserByUsernameAsync(u, o));
            repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Returns(async (string u, int t, DateTime n) =>
                {
                    var reserved = await _repo.TryReserveLoginAttemptAsync(u, t, n);
                    if (reserved != null)
                    {
                        Interlocked.Increment(ref _reservations);
                    }

                    return reserved;
                });
            repo.Setup(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()))
                .Returns((string u, DateTime n) => _repo.ReleaseLoginAttemptAsync(u, n));
            repo.Setup(r => r.LockAccountIfLoginThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Returns((string u, int t, int d, DateTime n) => _repo.LockAccountIfLoginThresholdReachedAsync(u, t, d, n));
            repo.Setup(r => r.ResetFailureCountersAfterSuccessAsync(It.IsAny<User>(), It.IsAny<DateTime>()))
                .Returns((User u, DateTime n) => _repo.ResetFailureCountersAfterSuccessAsync(u, n));
            return repo;
        }

        // ---------- /auth/login (password grant) ----------

        private PasswordAuthenticationService Login()
        {
            var tokens = new Mock<IOAuthJwtAccessTokenManager>();
            tokens.Setup(t => t.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>(), It.IsAny<StateInfo?>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "ACCESS", StatusCode = 200 });
            return new PasswordAuthenticationService(NullLogger<PasswordAuthenticationService>.Instance, tokens.Object,
                new Mock<ICryptoService>().Object, Counting().Object, Verifier());
        }

        private Task<TokenResponse> LoginAsync(PasswordAuthenticationService sut, string password) =>
            sut.AuthenticateAsync(new TokenRequest { GrantType = GrantTypes.Password, Username = "victim@x.com", Password = password }, _config);

        /// <summary>The one answer every failed sign-in gets, a locked account included (SPEC36 H2).</summary>
        private static int Refused(IEnumerable<TokenResponse> r) =>
            r.Count(x => x.StatusCode == StatusCodes.Status401Unauthorized && x.Error == OAuthError.InValidUseNamePassword);
        private static int Tokens(IEnumerable<TokenResponse> r) => r.Count(x => x.AccessToken == "ACCESS");

        private static Task<T[]> Burst<T>(int n, Func<int, Task<T>> call) =>
            Task.WhenAll(Enumerable.Range(0, n).Select(i => Task.Run(() => call(i))));

        [RealMongoFact]
        public async Task AuthLogin_40ParallelWrong_ExactlyThresholdChecks_RestLocked()
        {
            await SeedAsync();
            var sut = Login();

            var results = await Burst(40, i => LoginAsync(sut, "wrong" + i));

            _reservations.Should().Be(Threshold, "only the threshold of attempts is counted");
            Refused(results).Should().Be(40);
            _account.Verify(a => a.NotifyAccountLockedAsync(It.IsAny<User>(), It.IsAny<AccountLockNotice>()), Times.Once, "one lock, announced once");
            var db = await DbUserAsync();
            db.FailedLoginCount.Should().Be(0, "a lock starts the next round from zero");
            db.LockoutCount.Should().Be(1);
            db.LockoutUntilUtc.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(BaseMinutes), TimeSpan.FromSeconds(30));

            // Correct password after the burst: the wrong-password answer, no token.
            var after = await LoginAsync(sut, Right);
            after.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            after.Error.Should().Be(OAuthError.InValidUseNamePassword);
            after.AccessToken.Should().BeNullOrEmpty();
        }

        [RealMongoFact]
        public async Task AuthLogin_CorrectPasswordInsideTheBurst_NeverMoreThanThresholdChecks_NoTokenOnceLocked()
        {
            var rng = new Random(7);
            for (var round = 0; round < 10; round++)
            {
                await _users.DeleteManyAsync(_ => true);
                await SeedAsync();
                var sut = Login();
                var rightAt = rng.Next(40);
                _reservations = 0;

                var results = await Burst(40, i => LoginAsync(sut, i == rightAt ? Right : "wrong" + i));

                var tokens = Tokens(results);
                var wrongChecks = _reservations - (tokens == 1 ? 1 : 0);
                // A correct password gives its slot back, so never more than the threshold of WRONG checks
                // while no one signs in. A real sign-in resets the counter (by design, see
                // Sequential_Escalation_..._ThenSuccessResets), so wrong checks still in the burst get one
                // fresh threshold after it: at most one threshold before the sign-in and one after.
                tokens.Should().BeLessThanOrEqualTo(1);
                wrongChecks.Should().BeLessThanOrEqualTo(tokens == 0 ? Threshold + 1 : 2 * Threshold, "round {0}", round);
                (tokens + Refused(results)).Should().Be(40);

                // Whatever the burst did: once the account is locked, the correct password gets no token.
                if ((await DbUserAsync()).LockoutUntilUtc > DateTime.UtcNow)
                {
                    var late = await Burst(10, i => LoginAsync(sut, i % 2 == 0 ? Right : "late" + i));
                    Tokens(late).Should().Be(0);
                    Refused(late).Should().Be(10);
                }
            }
        }

        // ---------- /oidc/login ----------

        private OidcLoginOrchestrator Oidc()
        {
            var repo = new Mock<IAuthenticationRepository>();
            repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ReturnsAsync(new OidcClientRegistration { ClientId = "client-1", RedirectUris = ["https://app.example.com/callback"] });
            repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(_config);
            repo.Setup(r => r.GetUserByUsernameAsync(It.IsAny<string>(), It.IsAny<string?>()))
                .Returns((string u, string? o) => _repo.GetUserByUsernameAsync(u, o));
            repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Returns((string u, int t, DateTime n) => _repo.TryReserveLoginAttemptAsync(u, t, n));
            repo.Setup(r => r.ReleaseLoginAttemptAsync(It.IsAny<string>(), It.IsAny<DateTime>()))
                .Returns((string u, DateTime n) => _repo.ReleaseLoginAttemptAsync(u, n));
            repo.Setup(r => r.LockAccountIfLoginThresholdReachedAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Returns((string u, int t, int d, DateTime n) => _repo.LockAccountIfLoginThresholdReachedAsync(u, t, d, n));

            var authService = new Mock<Authentication.DomainService.Authentication.IAuthenticationService>();
            var tenants = new Mock<ITenants>();
            var cache = new Mock<ICacheClient>();
            var userRepo = new Mock<IUserRepository>();
            var endpoint = new OidcAuthorizationEndpoint(
                new OidcAuthorizationSessionStores(
                    new Mock<IAuthorizationCodeRepository>().Object,
                    new Mock<IIdpSessionRepository>().Object,
                    new Mock<Authentication.DomainService.Oidc.Services.IIdpSessionService>().Object,
                    new Mock<IPkceService>().Object,
                    new Mock<ILinkSessionRepository>().Object),
                new OidcAuthorizationIdentityStores(userRepo.Object, repo.Object, authService.Object, tenants.Object, cache.Object,
                    new Mock<IResourceRepository>().Object, new FakeLoginPolicy()),
                NullLogger<OidcAuthorizationEndpoint>.Instance);
            var authDomain = new Mock<IAuthenticationDomainService>();
            authDomain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);

            repo.Setup(r => r.TryReserveLoginAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Returns(async (string u, int t, DateTime n) =>
                {
                    var reserved = await _repo.TryReserveLoginAttemptAsync(u, t, n);
                    if (reserved != null)
                    {
                        Interlocked.Increment(ref _reservations);
                    }

                    return reserved;
                });

            return new OidcLoginOrchestrator(repo.Object, new Mock<IMfaChallengeIssuer>().Object, authService.Object, tenants.Object,
                cache.Object, userRepo.Object, new PasswordHasher(NullLogger<PasswordHasher>.Instance),
                new OidcLoginAuditWriter(authDomain.Object, new Mock<IUserActivityDispatcher>().Object, NullLogger<OidcLoginAuditWriter>.Instance),
                new OidcCaptchaEvaluator(new Mock<ICaptchaEvaluator>().Object), endpoint, NullLogger<OidcLoginOrchestrator>.Instance,
                new FakeLoginPolicy(), accountService: _account.Object, authenticationDomainService: authDomain.Object);
        }

        private static Task<IActionResult> OidcLoginAsync(OidcLoginOrchestrator sut, string password) =>
            sut.ExecuteAsync(new OidcLoginRequest
            {
                Username = "victim@x.com",
                Password = password,
                ClientId = "client-1",
                RedirectUri = "https://app.example.com/callback",
                TenantId = "t1"
            }, new DefaultHttpContext().Request, new DefaultHttpContext().Response);

        [RealMongoFact]
        public async Task OidcLogin_40ParallelWrong_ExactlyThresholdChecks_RestLocked()
        {
            await SeedAsync();
            var sut = Oidc();

            var results = await Burst(40, i => OidcLoginAsync(sut, "wrong" + i));

            // SPEC36 H1: every attempt gets the same 401, the counted, the locking and the refused alike.
            results.Should().AllSatisfy(r => r.Should().BeOfType<UnauthorizedObjectResult>());
            _reservations.Should().Be(Threshold);
            _account.Verify(a => a.NotifyAccountLockedAsync(It.IsAny<User>(), It.IsAny<AccountLockNotice>()), Times.Once);
            var db = await DbUserAsync();
            db.FailedLoginCount.Should().Be(0, "a lock starts the next round from zero");
            db.LockoutCount.Should().Be(1);
            db.LockoutUntilUtc.Should().BeAfter(DateTime.UtcNow);

            var after = await OidcLoginAsync(sut, Right);
            after.Should().BeOfType<UnauthorizedObjectResult>();
        }

        // ---------- signup-link password step ----------

        [RealMongoFact]
        public async Task SignupLinkPassword_40ParallelWrong_ExactlyThresholdChecks_RestLocked()
        {
            await SeedAsync();
            var verifier = Verifier();
            var user = await DbUserAsync(); // the orchestrator also holds one read taken before the burst

            var results = await Burst(40, i => verifier.VerifyAsync(user, "wrong" + i, null, null, null));

            results.Count(r => r.Error == OAuthError.InValidUseNamePassword).Should().Be(Threshold);
            results.Count(r => r.StatusCode == StatusCodes.Status423Locked).Should().Be(40 - Threshold);
            results.Count(r => r.AccountLockedNow).Should().Be(1);
            (await DbUserAsync()).FailedLoginCount.Should().Be(0, "a lock starts the next round from zero");

            var after = await verifier.VerifyAsync(user, Right, null, null, null);
            after.Succeeded.Should().BeFalse();
            after.StatusCode.Should().Be(StatusCodes.Status423Locked);
        }

        [RealMongoFact]
        public async Task AllThreePaths_InParallel_ShareOneBudget()
        {
            await SeedAsync();
            var login = Login();
            var oidc = Oidc();
            var verifier = Verifier();
            var stale = await DbUserAsync();

            await Burst(45, i => (i % 3) switch
            {
                0 => LoginAsync(login, "w" + i).ContinueWith(_ => 0),
                1 => OidcLoginAsync(oidc, "w" + i).ContinueWith(_ => 0),
                _ => verifier.VerifyAsync(stale, "w" + i, null, null, null).ContinueWith(_ => 0)
            });

            var db = await DbUserAsync();
            db.FailedLoginCount.Should().Be(0, "a lock starts the next round from zero");
            db.LockoutCount.Should().Be(1);
            db.LockoutUntilUtc.Should().BeAfter(DateTime.UtcNow);
        }

        // ---------- unchanged sequential behaviour ----------

        [RealMongoFact]
        public async Task ResetAfterSuccess_Unchanged_ClearsAllCounters()
        {
            await SeedAsync(u =>
            {
                u.FailedLoginCount = 2;
                u.LastFailedLoginUtc = DateTime.UtcNow.AddSeconds(-5);
                u.FailedMfaCount = 1;
                u.LockoutCount = 1;
                u.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(-1);
            });
            var snapshot = await DbUserAsync();

            (await _repo.ResetFailureCountersAfterSuccessAsync(snapshot, DateTime.UtcNow)).Should().BeTrue();

            var db = await DbUserAsync();
            db.FailedLoginCount.Should().Be(0);
            db.FailedMfaCount.Should().Be(0);
            db.LockoutCount.Should().Be(0);
            db.LastFailedLoginUtc.Should().BeNull();
            db.LockoutUntilUtc.Should().BeNull();
        }

        [RealMongoFact]
        public async Task ResetAfterSuccess_WrongPasswordCountedAfterTheRead_ClearsNothing()
        {
            await SeedAsync(u => { u.FailedLoginCount = 2; u.LastFailedLoginUtc = DateTime.UtcNow; });
            var snapshot = await DbUserAsync();
            await SetAsync(Builders<User>.Update.Inc(u => u.FailedLoginCount, 1));

            (await _repo.ResetFailureCountersAfterSuccessAsync(snapshot, DateTime.UtcNow)).Should().BeFalse();

            (await DbUserAsync()).FailedLoginCount.Should().Be(3);
        }

        [RealMongoFact]
        public async Task ResetAfterSuccess_AccountLockedSinceTheRead_KeepsTheLock()
        {
            await SeedAsync(u => { u.FailedLoginCount = Threshold - 1; u.LastFailedLoginUtc = DateTime.UtcNow; });
            var snapshot = await DbUserAsync();
            var until = DateTime.UtcNow.AddMinutes(BaseMinutes);
            await SetAsync(Builders<User>.Update.Set(u => u.LockoutUntilUtc, until));

            (await _repo.ResetFailureCountersAfterSuccessAsync(snapshot, DateTime.UtcNow)).Should().BeFalse();

            var db = await DbUserAsync();
            db.LockoutUntilUtc.Should().BeCloseTo(until, TimeSpan.FromSeconds(1));
            db.FailedLoginCount.Should().Be(Threshold - 1);
        }

        [RealMongoFact]
        public async Task ResetAfterSuccess_CleanSnapshot_WritesNothing()
        {
            await SeedAsync();
            var snapshot = await DbUserAsync();
            await SetAsync(Builders<User>.Update.Set(u => u.FailedLoginCount, 1));

            (await _repo.ResetFailureCountersAfterSuccessAsync(snapshot, DateTime.UtcNow)).Should().BeFalse();

            (await DbUserAsync()).FailedLoginCount.Should().Be(1);
        }

        [RealMongoFact]
        public async Task Sequential_FourWrongThenRight_SignsIn_AndResetsCounters()
        {
            await SeedAsync();
            var sut = Login();

            for (var i = 0; i < Threshold - 1; i++)
            {
                (await LoginAsync(sut, "wrong" + i)).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            }
            (await DbUserAsync()).FailedLoginCount.Should().Be(Threshold - 1);

            (await LoginAsync(sut, Right)).AccessToken.Should().Be("ACCESS");
            var db = await DbUserAsync();
            db.FailedLoginCount.Should().Be(0);
            db.LockoutUntilUtc.Should().BeNull();
        }

        [RealMongoFact]
        public async Task Sequential_EachLockClimbsTheLadder_ToFourHours_ThenSuccessResets()
        {
            await SeedAsync();
            var sut = Login();

            for (var i = 0; i < Threshold; i++)
            {
                (await LoginAsync(sut, "wrong" + i)).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            }
            await AssertLockedForAsync(BaseMinutes, lockoutCount: 1);
            (await LoginAsync(sut, Right)).StatusCode.Should().Be(StatusCodes.Status401Unauthorized, "hidden lock");

            // SPEC36 ladder for 15 minutes: 15, 30, 60, 120, 240, then it stays at 4 hours.
            var ladder = new[] { 15, 30, 60, 120, 240, 240, 240 };
            for (var count = 2; count <= ladder.Length; count++)
            {
                await ExpireLockAsync();
                await AssertOneMoreWrongDoesNotLockAsync(sut);
                for (var i = 1; i < Threshold; i++)
                {
                    await LoginAsync(sut, "again" + i);
                }
                await AssertLockedForAsync(ladder[count - 1], count);
            }

            await ExpireLockAsync();
            (await LoginAsync(sut, Right)).AccessToken.Should().Be("ACCESS");
            var db = await DbUserAsync();
            db.FailedLoginCount.Should().Be(0);
            db.LockoutCount.Should().Be(0);
            db.LockoutUntilUtc.Should().BeNull();
        }

        private async Task AssertOneMoreWrongDoesNotLockAsync(PasswordAuthenticationService sut)
        {
            (await LoginAsync(sut, "again0")).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            (await DbUserAsync()).LockoutUntilUtc.Should().BeBefore(DateTime.UtcNow, "a lock that ended needs a full new round of wrong attempts");
        }

        [RealMongoFact]
        public async Task Escalation_StartsAgainAfterSevenQuietDays()
        {
            await SeedAsync(u =>
            {
                u.FailedLoginCount = Threshold - 1;
                u.LastFailedLoginUtc = DateTime.UtcNow.AddHours(-1);
                u.LockoutCount = 3;
                u.LastLockoutUtc = DateTime.UtcNow.AddDays(-8);
            });

            (await LoginAsync(Login(), "wrong")).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

            await AssertLockedForAsync(BaseMinutes, lockoutCount: 1);
        }

        [RealMongoFact]
        public async Task AfterLockExpires_ParallelBurst_GetsAFullNewRound_AndLocksOneStepLonger()
        {
            await SeedAsync();
            var sut = Login();
            await Burst(10, i => LoginAsync(sut, "wrong" + i));
            await ExpireLockAsync();

            _reservations = 0;
            var results = await Burst(20, i => LoginAsync(sut, "next" + i));

            _reservations.Should().Be(Threshold);
            Refused(results).Should().Be(20);
            await AssertLockedForAsync(BaseMinutes * 2, lockoutCount: 2);
        }

        [RealMongoFact]
        public async Task ReservationThatNeverFinishes_BlocksTheLastSlot_OnlyForTheLease()
        {
            await SeedAsync();
            // Five attempts reserved, their requests died before the password check finished.
            for (var i = 0; i < Threshold; i++)
            {
                (await _repo.TryReserveLoginAttemptAsync(UserId, Threshold, DateTime.UtcNow)).Should().NotBeNull();
            }
            (await _repo.TryReserveLoginAttemptAsync(UserId, Threshold, DateTime.UtcNow)).Should().BeNull();
            var sut = Login();
            (await LoginAsync(sut, Right)).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

            // Not a permanent lock: after the lease, one attempt is allowed again.
            await SetAsync(Builders<User>.Update.Set(u => u.LastFailedLoginUtc,
                DateTime.UtcNow - AuthenticationRepository.LoginAttemptLease - TimeSpan.FromSeconds(1)));
            (await LoginAsync(sut, Right)).AccessToken.Should().Be("ACCESS");
            (await DbUserAsync()).FailedLoginCount.Should().Be(0);
        }

        [RealMongoFact]
        public async Task CorrectPassword_GivesItsReservationBack_SoMfaUsersAreNotCounted()
        {
            await SeedAsync(u => { u.FailedLoginCount = 2; u.LastFailedLoginUtc = DateTime.UtcNow.AddMinutes(-5); });
            var verifier = Verifier();

            // The signup-link step and MFA users stop after the password: no reset yet.
            for (var i = 0; i < 10; i++)
            {
                (await verifier.VerifyAsync(await DbUserAsync(), Right, null, null, null)).Succeeded.Should().BeTrue();
            }

            (await DbUserAsync()).FailedLoginCount.Should().Be(2);
        }

        private async Task AssertLockedForAsync(int minutes, int lockoutCount)
        {
            var db = await DbUserAsync();
            db.LockoutCount.Should().Be(lockoutCount);
            db.LockoutUntilUtc.Should().NotBeNull();
            (db.LockoutUntilUtc!.Value - db.LastLockoutUtc!.Value).TotalMinutes.Should().BeApproximately(minutes, 0.01);
        }

        // ---------- MFA codes and change password: counted before the check ----------

        [RealMongoFact]
        public async Task MfaCode_40ParallelWrong_ExactlyThresholdChecks_RestLocked()
        {
            await SeedAsync();
            var gate = new MfaAttemptGate(_repo);
            var checks = 0;

            var results = await Burst(40, _ => gate.CheckAsync(UserId, _config, async () =>
            {
                Interlocked.Increment(ref checks);
                await Task.Delay(20);
                return false;
            }));

            checks.Should().Be(Threshold);
            results.Count(r => r.Result == GuardedAttemptResult.Locked).Should().Be(40 - Threshold);
            results.Count(r => r.LockedNow != null).Should().Be(1);
            (await DbUserAsync()).LockoutUntilUtc.Should().BeAfter(DateTime.UtcNow);
        }

        [RealMongoFact]
        public async Task MfaCode_RightCodes_GiveTheirSlotBack()
        {
            await SeedAsync();
            var gate = new MfaAttemptGate(_repo);

            for (var i = 0; i < Threshold * 2; i++)
            {
                (await gate.CheckAsync(UserId, _config, () => Task.FromResult(true))).IsValid.Should().BeTrue();
            }

            var user = await DbUserAsync();
            user.FailedMfaCount.Should().Be(0);
            user.LockoutUntilUtc.Should().BeNull();
        }

        [RealMongoFact]
        public async Task ChangePassword_40ParallelWrongOldPasswords_ExactlyThresholdChecks_RestLocked()
        {
            await SeedAsync();
            var tracker = new FailedLoginTracker(_repo);
            var hash = (await DbUserAsync()).Password;
            var checks = 0;

            var results = await Burst(40, _ => tracker.CheckPasswordAsync(UserId, () =>
            {
                Interlocked.Increment(ref checks);
                return BCrypt.Net.BCrypt.Verify("Wrong#Pass1", hash);
            }));

            checks.Should().Be(Threshold);
            results.Count(r => r.IsLocked).Should().Be(40 - Threshold + 1);
            (await DbUserAsync()).LockoutUntilUtc.Should().BeAfter(DateTime.UtcNow);
        }

        // ---------- SPEC36: ladder, 24-hour memory and one announcement per lock, on the real store ----------

        [RealMongoFact]
        public async Task E4_FourthLockInTheLadder_Lasts120Minutes_AndIsAnnouncedOnce()
        {
            await SeedAsync(u =>
            {
                u.FailedLoginCount = Threshold - 1;
                u.LastFailedLoginUtc = DateTime.UtcNow.AddHours(-1);
                u.LockoutCount = 3;
                u.LastLockoutUtc = DateTime.UtcNow.AddDays(-2);
            });

            var answer = await LoginAsync(Login(), "wrong");

            answer.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            answer.Error.Should().Be(OAuthError.InValidUseNamePassword);
            await AssertLockedForAsync(120, lockoutCount: 4);
            var db = await DbUserAsync();
            db.FailedLoginCount.Should().Be(0);
            db.FailedMfaCount.Should().Be(0);
            _account.Verify(a => a.NotifyAccountLockedAsync(It.Is<User>(u => u.LockoutCount == 4), It.Is<AccountLockNotice>(n => n.Reason == "failed_logins")), Times.Once);
        }

        [RealMongoTheory]
        [InlineData(-23 * 60 - 59, Threshold)]  // 23:59 ago: still remembered, this one locks
        [InlineData(-24 * 60 - 1, 1)]           // 24:01 ago: forgotten, the count starts at 1
        public async Task H8_WrongPasswordsAreForgottenAfter24Hours(int minutesAgo, int expectedCountOrLock)
        {
            await SeedAsync(u => { u.FailedLoginCount = Threshold - 1; u.LastFailedLoginUtc = DateTime.UtcNow.AddMinutes(minutesAgo); });

            (await LoginAsync(Login(), "wrong")).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

            var db = await DbUserAsync();
            if (expectedCountOrLock == Threshold)
            {
                db.LockoutUntilUtc.Should().BeAfter(DateTime.UtcNow);
            }
            else
            {
                db.FailedLoginCount.Should().Be(1);
                db.LockoutUntilUtc.Should().BeNull();
            }
        }

        [RealMongoFact]
        public async Task H8_ANullLastFailure_StartsTheCountAt1()
        {
            await SeedAsync(u => { u.FailedLoginCount = Threshold - 1; u.LastFailedLoginUtc = null; });

            (await LoginAsync(Login(), "wrong")).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

            (await DbUserAsync()).FailedLoginCount.Should().Be(1);
        }

        [RealMongoFact]
        public async Task H8_TheMfaCounterKeepsAddingUp()
        {
            await SeedAsync(u => { u.FailedMfaCount = 2; u.LastFailedMfaUtc = DateTime.UtcNow.AddDays(-3); });

            (await _repo.TryReserveMfaAttemptAsync(UserId, Threshold, DateTime.UtcNow))!.FailedMfaCount.Should().Be(3);
        }

        [RealMongoTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task E13_LadderRestartsAfterSevenQuietDays_OrASuccessfulSignIn(bool afterSuccess)
        {
            await SeedAsync(u =>
            {
                u.LockoutCount = 4;
                u.LastLockoutUtc = DateTime.UtcNow.AddDays(afterSuccess ? -1 : -8);
            });
            var sut = Login();
            if (afterSuccess)
            {
                await SetAsync(Builders<User>.Update.Set(u => u.FailedLoginCount, 1).Set(u => u.LastFailedLoginUtc, DateTime.UtcNow));
                (await LoginAsync(sut, Right)).AccessToken.Should().Be("ACCESS");
                (await DbUserAsync()).LockoutCount.Should().Be(0);
            }

            for (var i = 0; i < Threshold; i++)
            {
                await LoginAsync(sut, "wrong" + i);
            }

            await AssertLockedForAsync(BaseMinutes, lockoutCount: 1);
        }

        [RealMongoFact]
        public async Task C23_AnOldLadderCountAboveFour_GivesTheTop240()
        {
            await SeedAsync(u => { u.LockoutCount = 11; u.LastLockoutUtc = DateTime.UtcNow.AddDays(-1); });
            var sut = Login();

            for (var i = 0; i < Threshold; i++)
            {
                await LoginAsync(sut, "wrong" + i);
            }

            await AssertLockedForAsync(240, lockoutCount: 12);
        }

        [RealMongoFact]
        public async Task C11_ALongerLockWrittenBeforeThisRelease_IsHonouredUnchanged()
        {
            var until = DateTime.UtcNow.AddMinutes(600);
            await SeedAsync(u => { u.LockoutUntilUtc = until; u.LockoutCount = 2; u.LastLockoutUtc = DateTime.UtcNow.AddMinutes(-1); });
            var sut = Login();

            for (var i = 0; i < Threshold + 2; i++)
            {
                (await LoginAsync(sut, i % 2 == 0 ? Right : "wrong")).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            }

            var db = await DbUserAsync();
            db.LockoutUntilUtc.Should().BeCloseTo(until, TimeSpan.FromMilliseconds(5));
            db.LockoutCount.Should().Be(2);
            db.FailedLoginCount.Should().Be(0);
            _reservations.Should().Be(0);
        }

        [RealMongoFact]
        public async Task H7_MfaLocksClimbTheSameLadder_OnTheSameLockoutCount()
        {
            await SeedAsync(u => { u.LockoutCount = 1; u.LastLockoutUtc = DateTime.UtcNow.AddHours(-2); });
            var announced = new List<AccountLockNotice>();
            _account.Setup(a => a.NotifyAccountLockedAsync(It.IsAny<User>(), It.IsAny<AccountLockNotice>()))
                .Callback<User, AccountLockNotice>((_, n) => announced.Add(n)).Returns(Task.CompletedTask);
            var gate = new MfaAttemptGate(_repo, _account.Object);

            for (var i = 0; i < Threshold; i++)
            {
                await gate.CheckAsync(UserId, _config, () => Task.FromResult(false));
            }

            await AssertLockedForAsync(30, lockoutCount: 2);
            announced.Should().ContainSingle().Which.Reason.Should().Be("failed_mfa");
        }

        [RealRedisAndMongoFact]
        public async Task C9_TwentyParallelWrong_OneLock_OneAnnouncement_TheHourlyKeySetOnlyByTheLockWriter()
        {
            using var redis = new RealRedis();
            var tenant = redis.NewTenant();
            var limiter = new AccountLockNoticeLimiter(redis.CacheClient(), null);
            var granted = 0;
            var announced = 0;
            _account.Setup(a => a.NotifyAccountLockedAsync(It.IsAny<User>(), It.IsAny<AccountLockNotice>()))
                .Returns(async (User u, AccountLockNotice _) =>
                {
                    Interlocked.Increment(ref announced);
                    if (await limiter.TryAcquireAsync(tenant, u.ItemId, DateTime.UtcNow))
                    {
                        Interlocked.Increment(ref granted);
                    }
                });
            await SeedAsync();
            var sut = Login();

            var results = await Burst(20, i => LoginAsync(sut, "wrong" + i));

            Refused(results).Should().Be(20);
            _reservations.Should().BeLessThanOrEqualTo(Threshold);
            (await DbUserAsync()).LockoutCount.Should().Be(1);
            announced.Should().Be(1, "one UserLocked, from the request that wrote the lock");
            granted.Should().Be(1, "at most one notice");
            (await redis.Database.KeyExistsAsync(AccountLockNoticeLimiter.HourKey(tenant, UserId))).Should().BeTrue();
        }
    }
}
