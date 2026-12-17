using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Oidc.Services;
using Authentication.DomainService.Services;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Services;
using Idp.DomainService.Oidc.Contracts;
using Moq;
using XUnitTest.TestDoubles;
using XUnitTest.TestSupport;
using SessionService = Authentication.DomainService.Oidc.Services.IdpSessionService;

namespace XUnitTest.Auth.Oidc
{
    /// <summary>
    /// ARTEX 2026-12-16 (#162, #173). An IdP session id is the <c>idp_session_id_{tenantId}</c> cookie, and
    /// /oidc/authorize signs its owner in from that value alone. A refresh token id is the refresh token. Log
    /// lines carry only <see cref="SecretLogMask.Fingerprint"/> of either, never the value.
    /// </summary>
    public sealed class SessionIdLogMaskingTests : IDisposable
    {
        // The two shapes a live session id takes. Base64 matches IdpSessionService.GenerateSessionId
        // (login and rotation). Hex matches ResolveOrCreateAsync.
        private static readonly string Base64SessionId = Convert
            .ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray())
            .Replace("/", "_").Replace("+", "-");
        private const string HexSessionId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9";
        private const string RefreshTokenId = "rt-ZmFrZS1yZWZyZXNoLXRva2VuLWZvci10ZXN0cw";

        public SessionIdLogMaskingTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(null);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Fingerprint_OfNothing_IsEmpty(string? value)
        {
            SecretLogMask.Fingerprint(value).Should().BeEmpty();
        }

        [Fact]
        public void Fingerprint_IsTheSha256Prefix()
        {
            // SHA-256("abc") = ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad
            SecretLogMask.Fingerprint("abc").Should().Be("ba7816bf8f01");
        }

        [Fact]
        public void Fingerprint_Is12LowercaseHex_StableAndNeverPartOfTheSecret()
        {
            foreach (var secret in new[] { Base64SessionId, HexSessionId, RefreshTokenId })
            {
                var fingerprint = SecretLogMask.Fingerprint(secret);

                fingerprint.Should().MatchRegex("^[0-9a-f]{12}$");
                SecretLogMask.Fingerprint(secret).Should().Be(fingerprint);
                secret.Should().NotContain(fingerprint);
                fingerprint.Should().NotContain(secret);
            }

            SecretLogMask.Fingerprint(Base64SessionId).Should().NotBe(SecretLogMask.Fingerprint(HexSessionId));
        }

        [Fact]
        public async Task IdpSessionRepository_Create_LogsTheFingerprintOnly()
        {
            var logger = new CapturingLogger<IdpSessionRepository>();
            var repository = new IdpSessionRepository(ProviderWith<IdpSessionModel>("IdpSessions"), logger, new PassThroughIamDataAccess());

            await repository.CreateAsync(new IdpSessionModel { SessionId = Base64SessionId, TenantId = "t1" });

            AssertMasked(logger.Entries, Base64SessionId);
        }

        [Fact]
        public async Task RefreshTokenRepository_Create_LogsTheSessionFingerprintOnly()
        {
            var logger = new CapturingLogger<RefreshTokenRepository>();
            var repository = new RefreshTokenRepository(
                ProviderWith<RefreshTokenModel>("IdpRefreshTokens"), Mock.Of<ICacheClient>(), logger, new PassThroughIamDataAccess());

            await repository.CreateAsync(new RefreshTokenModel
            {
                TokenId = RefreshTokenId,
                UserId = "u1",
                TenantId = "t1",
                ClientId = "c1",
                SessionId = HexSessionId
            });

            AssertMasked(logger.Entries, HexSessionId);
            logger.Entries.Should().OnlyContain(e => !e.AllText.Contains(RefreshTokenId));
        }

        [Fact]
        public async Task CreateSession_LogsTheFingerprintOnly()
        {
            var (service, sessions, _, _, logger) = NewService();
            sessions.Setup(r => r.CreateAsync(It.IsAny<IdpSessionModel>())).ReturnsAsync((IdpSessionModel s) => s.SessionId);

            var sessionId = await service.CreateSessionAsync("u1", "t1", "203.0.113.7");

            sessionId.Should().NotBeNullOrWhiteSpace();
            AssertMasked(logger.Entries, sessionId);
        }

        [Fact]
        public async Task ResolveOrCreate_NewSession_LogsTheFingerprintOnly()
        {
            var (service, sessions, _, _, logger) = NewService();
            sessions.Setup(r => r.CreateAsync(It.IsAny<IdpSessionModel>())).ReturnsAsync((IdpSessionModel s) => s.SessionId);

            var sessionId = await service.ResolveOrCreateAsync(null, "u1", "t1", "203.0.113.7");

            sessionId.Should().MatchRegex("^[0-9a-f]{32}$");
            AssertMasked(logger.Entries, sessionId);
        }

        [Fact]
        public async Task RevokeSession_LogsTheFingerprintOnly()
        {
            var (service, sessions, refreshTokens, _, logger) = NewService();
            sessions.Setup(r => r.GetBySessionIdAsync(Base64SessionId)).ReturnsAsync(LiveSession(Base64SessionId));
            sessions.Setup(r => r.DeleteAsync(Base64SessionId)).ReturnsAsync(true);
            refreshTokens.Setup(r => r.GetActiveTokensBySessionIdAsync(Base64SessionId))
                .ReturnsAsync(new[] { new RefreshTokenModel { TokenId = RefreshTokenId, SessionId = Base64SessionId } });

            (await service.RevokeSessionAsync(Base64SessionId, "test")).Should().BeTrue();

            AssertMasked(logger.Entries, Base64SessionId);
            logger.Entries.Should().OnlyContain(e => !e.AllText.Contains(RefreshTokenId));
        }

        [Fact]
        public async Task RotateSession_CacheFailure_LogsNeitherSessionIdNorRefreshToken()
        {
            var (service, sessions, refreshTokens, cache, logger) = NewService();
            sessions.Setup(r => r.GetBySessionIdAsync(HexSessionId)).ReturnsAsync(LiveSession(HexSessionId));
            sessions.Setup(r => r.CreateAsync(It.IsAny<IdpSessionModel>())).ReturnsAsync((IdpSessionModel s) => s.SessionId);
            refreshTokens.Setup(r => r.GetActiveTokensBySessionIdAsync(HexSessionId))
                .ReturnsAsync(new[] { new RefreshTokenModel { TokenId = RefreshTokenId, SessionId = HexSessionId } });
            cache.Setup(c => c.GetStringValueAsync(RefreshTokenId)).ThrowsAsync(new InvalidOperationException("cache down"));

            var rotatedId = await service.RotateSessionAsync(HexSessionId, "test");

            rotatedId.Should().NotBeNullOrWhiteSpace();
            var warning = logger.Entries.Should().ContainSingle(e => e.Message.StartsWith("Could not re-point cached refresh token", StringComparison.Ordinal)).Subject;
            warning.AllText.Should().Contain(SecretLogMask.Fingerprint(RefreshTokenId));
            foreach (var secret in new[] { HexSessionId, rotatedId!, RefreshTokenId })
            {
                logger.Entries.Should().OnlyContain(e => !e.AllText.Contains(secret), "no log line may carry {0}", secret);
            }
        }

        [Fact]
        public async Task GetSession_StoreFailure_LogsTheFingerprintOnly()
        {
            var (service, sessions, _, _, logger) = NewService();
            sessions.Setup(r => r.GetBySessionIdAsync(Base64SessionId)).ThrowsAsync(new InvalidOperationException("store down"));

            await FluentActions.Awaiting(() => service.GetSessionAsync(Base64SessionId)).Should().ThrowAsync<InvalidOperationException>();

            AssertMasked(logger.Entries, Base64SessionId);
        }

        private static void AssertMasked(IReadOnlyList<CapturedLogEntry> entries, string sessionId)
        {
            entries.Should().NotBeEmpty();
            entries.Should().OnlyContain(e => !e.AllText.Contains(sessionId), "no log line may carry the session id itself");
            entries.Should().Contain(e => e.AllText.Contains(SecretLogMask.Fingerprint(sessionId)), "the lines stay correlatable by fingerprint");
        }

        private static IdpSessionModel LiveSession(string sessionId) => new()
        {
            SessionId = sessionId,
            TenantId = "t1",
            Accounts = new List<IdpSessionAccount> { new() { UserId = "u1", TenantId = "t1", LoginAt = DateTime.UtcNow } },
            CreatedAt = DateTime.UtcNow,
            LastActivityAt = DateTime.UtcNow,
            IdleExpiry = DateTime.UtcNow.AddHours(1),
            AbsoluteExpiry = DateTime.UtcNow.AddDays(1)
        };

        private static IDbContextProvider ProviderWith<T>(string collectionName)
        {
            var database = MongoMock.Database();
            MongoMock.OnDatabase(database, collectionName, MongoMock.Collection<T>());
            var provider = new Mock<IDbContextProvider>();
            provider.Setup(p => p.GetDatabase()).Returns(database.Object);
            return provider.Object;
        }

        private static (SessionService Service, Mock<IIdpSessionRepository> Sessions, Mock<IRefreshTokenRepository> RefreshTokens,
            Mock<ICacheClient> Cache, CapturingLogger<SessionService> Logger) NewService()
        {
            var sessions = new Mock<IIdpSessionRepository>();
            var refreshTokens = new Mock<IRefreshTokenRepository>();
            var cache = new Mock<ICacheClient>();
            var logger = new CapturingLogger<SessionService>();
            var service = new SessionService(
                sessions.Object,
                Mock.Of<IAuthenticationDomainService>(),
                refreshTokens.Object,
                cache.Object,
                Mock.Of<IUserActivityDispatcher>(),
                Mock.Of<ITenants>(),
                logger);
            return (service, sessions, refreshTokens, cache, logger);
        }
    }
}
