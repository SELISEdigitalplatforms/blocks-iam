using System.Text.Json;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Oidc.Contracts;
using Authentication.DomainService.Oidc.Services;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Dtos;
using Authentication.DomainService.Shared.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Iam.DomainService.Utilities;
using Mfa.DomainService.Entities;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth.Oidc
{
    /// <summary>
    /// "Confirm it's you": a Microsoft identity is linked to an existing account only after the person proves the
    /// account with a code sent to its email (then its second factor when that is not the same email), in the browser
    /// that started the sign-in, once. The password is never a proof here.
    /// </summary>
    public class SsoAccountLinkServiceTests
    {
        private const string TenantId = "tenant-1";
        private const string LinkId = "fedcba9876543210fedcba9876543210";
        private const string Secret = "link-secret";
        private const string Issuer = "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0";
        private const string ObjectId = "oid-1";
        private static readonly string CookieName = IdpConstants.BuildSsoAccountLinkCookieKey(TenantId);

        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<IAuthenticationRepository> _authRepo = new();
        private readonly Mock<IMfaChallengeIssuer> _mfa = new();
        private readonly Mock<IMfaAttemptGate> _gate = new();
        private readonly Mock<IOtpServiceFactory> _otpFactory = new();
        private readonly Mock<IOtpService> _emailCodes = new();
        private readonly Mock<IOtpService> _secondFactor = new();
        private readonly Mock<IAccountVerificationCodeSender> _codeSender = new();
        private readonly Mock<IExternalIdentityLinkRepository> _links = new();
        private readonly Mock<IAuthenticationService> _authService = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly Dictionary<string, string> _store = new();
        private User _account = Account();

        public SsoAccountLinkServiceTests()
        {
            BlocksContext.IsTestMode = true;
            SetTenant(TenantId);

            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((k, v, _) => _store[k] = v)
                .ReturnsAsync(true);
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>()))
                .ReturnsAsync((string k) => _store.TryGetValue(k, out var v) ? v : null!);
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>()))
                .ReturnsAsync((string k) => _store.Remove(k));
            _cache.Setup(c => c.KeyExistsAsync(It.IsAny<string>()))
                .ReturnsAsync((string k) => _store.ContainsKey(k));

            _authRepo.Setup(r => r.GetUserByIdAsync("u-1")).ReturnsAsync(() => _account);
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _authRepo.Setup(r => r.ResetFailureCountersAfterSuccessAsync(It.IsAny<User>(), It.IsAny<DateTime>())).ReturnsAsync(true);

            _otpFactory.Setup(f => f.GetOTPService(UserMfaType.Email)).Returns(_emailCodes.Object);
            _mfa.Setup(m => m.IsRequiredAsync(It.IsAny<User>())).ReturnsAsync(false);
            _mfa.Setup(m => m.GetOtpServiceAsync(It.IsAny<User>())).ReturnsAsync(_secondFactor.Object);

            // The gate runs the check and says what it found; lockout accounting is its own tests' business.
            _gate.Setup(g => g.CheckAsync(It.IsAny<string>(), It.IsAny<IdentityConfiguration>(), It.IsAny<Func<Task<bool>>>()))
                .Returns(async (string _, IdentityConfiguration _, Func<Task<bool>> check) =>
                    new GuardedAttempt(await check() ? GuardedAttemptResult.Valid : GuardedAttemptResult.Invalid));

            _links.Setup(l => l.FindUserAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((User?)null);
            _links.Setup(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>())).ReturnsAsync(true);
            _links.Setup(l => l.ReplaceAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<ExternalIdentity>())).ReturnsAsync((true, 0L));
        }

        private static void SetTenant(string? tenantId) =>
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: tenantId, roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://iam.test/api/oidc", organizationId: null,
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: tenantId, impersonationSessionId: null, applicationDomain: "iam.test"));

        private static User Account() => new()
        {
            ItemId = "u-1",
            Email = "jane@acme.com",
            Active = true,
            IsVerified = true,
            Password = "bcrypt-hash",
            Language = "en-US"
        };

        private SsoAccountLinkService Create(FakeLoginPolicy? policy = null) => new(
            _cache.Object,
            _authRepo.Object,
            _mfa.Object,
            _gate.Object,
            _otpFactory.Object,
            _codeSender.Object,
            _links.Object,
            _authService.Object,
            policy ?? new FakeLoginPolicy(),
            _tenants.Object,
            NullLogger<SsoAccountLinkService>.Instance);

        private static OidcContext Context() => new()
        {
            ClientId = "client-1",
            ProviderClientId = "ms-client",
            State = "rp-state",
            RedirectUri = "https://app.test/cb",
            ProviderRedirectUri = "https://iam.test/oidc/microsoft/callback/tenant-1",
            Scope = "openid profile",
            TenantId = TenantId
        };

        private static BYOSsoUserData MicrosoftUser() => new()
        {
            Email = "jane@acme.com",
            ExternalProviderUserId = ObjectId,
            ExternalIssuer = Issuer,
            Platform = "microsoft"
        };

        private PendingSsoAccountLink StorePending(Action<PendingSsoAccountLink>? change = null)
        {
            var pending = new PendingSsoAccountLink
            {
                SecretHash = SsoSignupConfirmationService.Hash(Secret),
                TenantId = TenantId,
                Provider = "microsoft",
                ExternalUser = PendingExternalUser.From(MicrosoftUser()),
                Context = Context(),
                UserId = "u-1",
                CreatedAt = DateTime.UtcNow
            };
            change?.Invoke(pending);
            _store[SsoAccountLinkService.CacheKey(LinkId)] = JsonSerializer.Serialize(pending);
            return pending;
        }

        private PendingSsoAccountLink Stored() =>
            JsonSerializer.Deserialize<PendingSsoAccountLink>(_store[SsoAccountLinkService.CacheKey(LinkId)])!;

        private bool PendingStillThere() => _store.ContainsKey(SsoAccountLinkService.CacheKey(LinkId));

        private static DefaultHttpContext Http(string? cookie = Secret)
        {
            var http = new DefaultHttpContext();
            if (cookie != null)
            {
                http.Request.Headers.Cookie = $"{CookieName}={cookie}";
            }
            return http;
        }

        private static bool CookieCleared(HttpContext http) =>
            http.Response.Headers.SetCookie.Any(c => c != null && c.StartsWith(CookieName + "=;") && c.Contains("expires=", StringComparison.OrdinalIgnoreCase));

        /// <summary>A pause with a live email code "code-1", and whether the code the tests send ("246810") is it.</summary>
        private void PendingWithLiveCode(bool correct = true)
        {
            StorePending(p => p.CodeMfaId = "code-1");
            _store["code-1"] = "live";
            _emailCodes.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>()))
                .ReturnsAsync((VerifyOtpRequest r) => new OtpVerificationResponse
                {
                    IsSuccess = true,
                    IsValid = correct && r.MfaId == "code-1" && r.VerificationCode == "246810"
                });
        }

        private Task<SsoAccountLinkOutcome<SsoAccountLinkStep>> ProveWithCode(SsoAccountLinkService service, HttpContext http) =>
            service.VerifyCodeAsync(LinkId, "246810", http.Request, http.Response);

        // Proving the code replaces: the identity becomes the account's only verified link (other records with its email included).
        private void VerifyLinkedOnce() =>
            _links.Verify(l => l.ReplaceAsync("u-1", "jane@acme.com", It.Is<ExternalIdentity>(e =>
                e.Provider == "microsoft" && e.Issuer == Issuer && e.ProviderUserId == ObjectId)), Times.Once);

        private void VerifyNotLinked()
        {
            _links.Verify(l => l.ReplaceAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<ExternalIdentity>()), Times.Never);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        // ---------- The pause ----------

        [Fact]
        public async Task Pause_StoresTheIdentityAndTheAccount_ButLinksNothing()
        {
            var pause = await Create().PauseAsync(MicrosoftUser(), "microsoft", Context(), _account);

            pause.LinkId.Should().MatchRegex("^[0-9a-f]{32}$");
            pause.Secret.Should().NotBeNullOrWhiteSpace();
            pause.TenantId.Should().Be(TenantId);

            var stored = JsonSerializer.Deserialize<PendingSsoAccountLink>(_store[SsoAccountLinkService.CacheKey(pause.LinkId)])!;
            stored.UserId.Should().Be("u-1");
            stored.Step.Should().Be(SsoAccountLinkSteps.Proof);
            stored.ExternalUser.ExternalIssuer.Should().Be(Issuer);
            stored.ExternalUser.ExternalProviderUserId.Should().Be(ObjectId);
            stored.SecretHash.Should().Be(SsoSignupConfirmationService.Hash(pause.Secret));
            stored.SecretHash.Should().NotBe(pause.Secret);
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), IdpConstants.OidcSsoAccountLinkCacheTtlSeconds), Times.Once);
            stored.ReplacesConnection.Should().BeFalse();
            VerifyNotLinked();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Pause_OnAnAccountAlreadyConnected_ToldThePage_ThatTheCodeReplacesIt(bool connected)
        {
            _links.Setup(l => l.HasVerifiedLinkAsync("u-1", "jane@acme.com", "microsoft")).ReturnsAsync(connected);
            var service = Create();
            var pause = await service.PauseAsync(MicrosoftUser(), "microsoft", Context(), _account);

            var outcome = await service.GetAsync(pause.LinkId, Http(cookie: pause.Secret).Request);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.ReplacesConnection.Should().Be(connected);
            VerifyNotLinked();
        }

        [Fact]
        public async Task Get_WithoutThisBrowsersCookie_IsRefused()
        {
            StorePending();

            var outcome = await Create().GetAsync(LinkId, Http(cookie: null).Request);

            outcome.Error.Should().Be(SsoAccountLinkError.NotThisBrowser);
        }

        [Fact]
        public async Task Get_FromAnotherTenant_IsRefused()
        {
            StorePending(p => p.TenantId = "tenant-2");

            var outcome = await Create().GetAsync(LinkId, Http().Request);

            outcome.Error.Should().Be(SsoAccountLinkError.NotThisBrowser);
        }

        [Fact]
        public async Task Get_ShowsWhatThePageNeeds_AndNothingAboutAPassword()
        {
            StorePending();

            var outcome = await Create().GetAsync(LinkId, Http().Request);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.Provider.Should().Be("microsoft");
            outcome.Value.Email.Should().Be("jane@acme.com");
            outcome.Value.Step.Should().Be(SsoAccountLinkSteps.Proof);
            outcome.Value.CodeSent.Should().BeFalse();
            outcome.Value.ResendAfterSeconds.Should().Be(0);
            outcome.Value.LoginUrl.Should().Contain("client_id=client-1");
            JsonSerializer.Serialize(outcome.Value).Should().NotContain("password", "the email code is the only proof the page offers");
        }

        [Fact]
        public async Task Get_SoonAfterACode_SaysHowLongBeforeAnother_SoAReloadKeepsTheCountdown()
        {
            StorePending(p => { p.CodeMfaId = "code-1"; p.CodeSentAtUtc = DateTime.UtcNow.AddSeconds(-10); });

            var outcome = await Create().GetAsync(LinkId, Http().Request);

            outcome.Value!.CodeSent.Should().BeTrue();
            outcome.Value.ResendAfterSeconds.Should().BeInRange(19, 20);
        }

        [Fact]
        public async Task Get_OnceTheWaitIsOver_SaysANewCodeCanBeSentNow()
        {
            StorePending(p => { p.CodeMfaId = "code-1"; p.CodeSentAtUtc = DateTime.UtcNow.AddSeconds(-31); });

            var outcome = await Create().GetAsync(LinkId, Http().Request);

            outcome.Value!.ResendAfterSeconds.Should().Be(0);
        }

        [Fact]
        public void CodesAreSpacedThirtySecondsApart()
        {
            IdpConstants.SsoAccountLinkResendCooldownSeconds.Should().Be(30, "the page counts down the same 30 seconds");
        }

        // ---------- The second factor ----------

        [Fact]
        public async Task SecondFactor_Correct_LinksAndResumes_WithTheSecondFactorDone()
        {
            StorePending(p => { p.Step = SsoAccountLinkSteps.Mfa; p.MfaId = "mfa-1"; });
            _account.UserMfaType = UserMfaType.TOTP;
            _secondFactor.Setup(o => o.VerifyAsync(It.Is<VerifyOtpRequest>(r => r.MfaId == "mfa-1" && r.VerificationCode == "123456")))
                .ReturnsAsync(new OtpVerificationResponse { IsSuccess = true, IsValid = true });
            var http = Http();

            var outcome = await Create().VerifyMfaAsync(LinkId, "123456", http.Request, http.Response);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.UserId.Should().Be("u-1");
            outcome.Value.MfaCompleted.Should().BeTrue();
            VerifyLinkedOnce();
            PendingStillThere().Should().BeFalse();
        }

        [Fact]
        public async Task SecondFactor_Wrong_LinksNothing()
        {
            StorePending(p => { p.Step = SsoAccountLinkSteps.Mfa; p.MfaId = "mfa-1"; });
            _secondFactor.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsValid = false });

            var outcome = await Create().VerifyMfaAsync(LinkId, "000000", Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoAccountLinkError.InvalidCode);
            VerifyNotLinked();
            PendingStillThere().Should().BeTrue();
        }

        [Fact]
        public async Task SecondFactor_BeforeAnyProof_IsTheWrongStep()
        {
            StorePending();

            var outcome = await Create().VerifyMfaAsync(LinkId, "123456", Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoAccountLinkError.WrongStep);
            VerifyNotLinked();
        }

        // ---------- The email code ----------

        [Fact]
        public async Task SendCode_SendsToTheAccountsEmail()
        {
            StorePending();
            UserInfo? recipient = null;
            _codeSender.Setup(o => o.SendAsync(It.IsAny<UserInfo>(), IdpConstants.SsoAccountLinkResendCooldownSeconds))
                .Callback<UserInfo, int?>((u, _) => recipient = u)
                .ReturnsAsync(new OtpGenerationResponse { IsSuccess = true, MfaId = "code-1" });

            var outcome = await Create().SendCodeAsync(LinkId, Http().Request);

            outcome.IsSuccess.Should().BeTrue();
            recipient!.Email.Should().Be("jane@acme.com");
            recipient.ItemId.Should().Be("u-1");
            Stored().CodeMfaId.Should().Be("code-1");
            Stored().CodeSends.Should().Be(1);
            Stored().CodeSentAtUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task SendCode_WithALiveCode_ResendsItUnderTheSameId()
        {
            StorePending(p => { p.CodeMfaId = "code-1"; p.CodeSends = 1; p.CodeAttempts = 3; });
            _store["code-1"] = "live";
            _emailCodes.Setup(o => o.ResendAsync("code-1", It.IsAny<UserInfo>(), null)).ReturnsAsync(new OtpGenerationResponse { IsSuccess = true, MfaId = "code-1" });

            var outcome = await Create().SendCodeAsync(LinkId, Http().Request);

            outcome.IsSuccess.Should().BeTrue();
            Stored().CodeSends.Should().Be(2);
            Stored().CodeAttempts.Should().Be(0, "a new code gets its own attempts");
            Stored().CodeSentAtUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5), "the wait restarts");
            _codeSender.Verify(o => o.SendAsync(It.IsAny<UserInfo>(), It.IsAny<int?>()), Times.Never);
            _emailCodes.Verify(o => o.GenerateAsync(It.IsAny<UserInfo>(), It.IsAny<string?>()), Times.Never);
        }

        [Fact]
        public async Task SendCode_TooSoon_SaysWhenToTryAgain()
        {
            StorePending(p => { p.CodeMfaId = "code-1"; p.CodeSends = 1; });
            _store["code-1"] = "live";
            _emailCodes.Setup(o => o.ResendAsync("code-1", It.IsAny<UserInfo>(), null)).ReturnsAsync(new OtpGenerationResponse
            {
                IsSuccess = false,
                Errors = new Dictionary<string, string> { { "message", "resend_too_soon" }, { "retry_after_seconds", "42" } }
            });

            var outcome = await Create().SendCodeAsync(LinkId, Http().Request);

            outcome.Error.Should().Be(SsoAccountLinkError.ResendTooSoon);
            outcome.RetryAfterSeconds.Should().Be(42);
        }

        [Fact]
        public async Task SendCode_StopsAtTheLimit()
        {
            StorePending(p => p.CodeSends = IdpConstants.SsoAccountLinkMaxCodeSends);

            var outcome = await Create().SendCodeAsync(LinkId, Http().Request);

            outcome.Error.Should().Be(SsoAccountLinkError.ResendLimitReached);
            _emailCodes.VerifyNoOtherCalls();
            _codeSender.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task Code_Correct_NoSecondFactor_LinksAndResumesForTheAccount()
        {
            PendingWithLiveCode();
            var http = Http();

            var outcome = await ProveWithCode(Create(), http);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.RequiresMfa.Should().BeFalse();
            outcome.Value.UserId.Should().Be("u-1");
            outcome.Value.Context!.ClientId.Should().Be("client-1");
            outcome.Value.MfaCompleted.Should().BeFalse();
            VerifyLinkedOnce();
            PendingStillThere().Should().BeFalse("a pause is used once");
            CookieCleared(http).Should().BeTrue();
            _authRepo.Verify(r => r.ResetFailureCountersAfterSuccessAsync(It.Is<User>(u => u.ItemId == "u-1"), It.IsAny<DateTime>()), Times.Once);
        }

        [Fact]
        public async Task Code_Correct_OnAnAccountWithAPassword_IsEnough()
        {
            // An account that also has a password is proven the same way: the password is never asked for.
            _account.Password = "bcrypt-hash";
            PendingWithLiveCode();

            var outcome = await ProveWithCode(Create(), Http());

            outcome.IsSuccess.Should().BeTrue();
            VerifyLinkedOnce();
        }

        [Fact]
        public async Task Code_Correct_OnAnAccountWithAnAppSecondFactor_StillAsksForIt()
        {
            StorePending(p => p.CodeMfaId = "code-1");
            _store["code-1"] = "live";
            _account.UserMfaType = UserMfaType.TOTP;
            _mfa.Setup(m => m.IsRequiredAsync(It.IsAny<User>())).ReturnsAsync(true);
            _emailCodes.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsSuccess = true, IsValid = true });
            _secondFactor.Setup(o => o.GenerateAsync(It.IsAny<UserInfo>(), null)).ReturnsAsync(new OtpGenerationResponse { IsSuccess = true, MfaId = "mfa-1" });

            var outcome = await Create().VerifyCodeAsync(LinkId, "246810", Http().Request, Http().Response);

            outcome.Value!.RequiresMfa.Should().BeTrue("an inbox alone must not bypass an authenticator app");
            outcome.Value.MfaType.Should().Be("TOTP");
            Stored().Step.Should().Be(SsoAccountLinkSteps.Mfa);
            Stored().MfaId.Should().Be("mfa-1");
            VerifyNotLinked();
        }

        [Fact]
        public async Task Code_Correct_OnAnAccountWhoseSecondFactorIsEmail_IsEnough()
        {
            StorePending(p => p.CodeMfaId = "code-1");
            _store["code-1"] = "live";
            _account.UserMfaType = UserMfaType.Email;
            _mfa.Setup(m => m.IsRequiredAsync(It.IsAny<User>())).ReturnsAsync(true);
            _emailCodes.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsSuccess = true, IsValid = true });

            var outcome = await Create().VerifyCodeAsync(LinkId, "246810", Http().Request, Http().Response);

            outcome.Value!.RequiresMfa.Should().BeFalse();
            VerifyLinkedOnce();
        }

        [Fact]
        public async Task Code_Wrong_LinksNothing_AndCountsTheAttempt()
        {
            StorePending(p => p.CodeMfaId = "code-1");
            _store["code-1"] = "live";
            _emailCodes.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsValid = false });

            var outcome = await Create().VerifyCodeAsync(LinkId, "000000", Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoAccountLinkError.InvalidCode);
            Stored().CodeAttempts.Should().Be(1);
            VerifyNotLinked();
        }

        [Fact]
        public async Task Code_Wrong_ThatLocksTheAccount_IsReportedAsLocked()
        {
            PendingWithLiveCode(correct: false);
            _gate.Setup(g => g.CheckAsync(It.IsAny<string>(), It.IsAny<IdentityConfiguration>(), It.IsAny<Func<Task<bool>>>()))
                .ReturnsAsync(new GuardedAttempt(GuardedAttemptResult.Locked));

            var outcome = await ProveWithCode(Create(), Http());

            outcome.Error.Should().Be(SsoAccountLinkError.AccountLocked);
            VerifyNotLinked();
        }

        [Fact]
        public async Task Code_AfterTooManyWrongOnes_IsRefusedUntilANewOneIsSent()
        {
            StorePending(p => { p.CodeMfaId = "code-1"; p.CodeAttempts = IdpConstants.SsoAccountLinkMaxCodeAttempts; });
            _store["code-1"] = "live";

            var outcome = await Create().VerifyCodeAsync(LinkId, "246810", Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoAccountLinkError.TooManyAttempts);
            _emailCodes.Verify(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>()), Times.Never);
        }

        [Fact]
        public async Task Code_Expired_AsksForANewOne_WithoutCounting()
        {
            StorePending(p => p.CodeMfaId = "code-gone");

            var outcome = await Create().VerifyCodeAsync(LinkId, "246810", Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoAccountLinkError.CodeExpired);
            Stored().CodeAttempts.Should().Be(0);
        }

        [Fact]
        public async Task Code_BeforeOneWasSent_IsTheWrongStep()
        {
            StorePending();

            var outcome = await Create().VerifyCodeAsync(LinkId, "246810", Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoAccountLinkError.WrongStep);
        }

        // ---------- Safety rails ----------

        [Fact]
        public async Task AProvenPause_CannotBeUsedTwice()
        {
            PendingWithLiveCode();
            var service = Create();

            (await ProveWithCode(service, Http())).IsSuccess.Should().BeTrue();
            var second = await ProveWithCode(service, Http());

            second.Error.Should().Be(SsoAccountLinkError.Expired);
            VerifyLinkedOnce();
        }

        [Fact]
        public async Task IdentityLinkedToAnotherAccount_IsRefused_AndNothingIsLinked()
        {
            PendingWithLiveCode();
            _links.Setup(l => l.FindUserAsync("microsoft", Issuer, ObjectId)).ReturnsAsync(new User { ItemId = "u-other" });
            var http = Http();

            var outcome = await ProveWithCode(Create(), http);

            outcome.Error.Should().Be(SsoAccountLinkError.LinkedElsewhere);
            VerifyNotLinked();
            PendingStillThere().Should().BeFalse();
            CookieCleared(http).Should().BeTrue();
        }

        [Fact]
        public async Task IdentityAlreadyLinkedToThisAccount_SignsIn_WithoutWritingAgain()
        {
            PendingWithLiveCode();
            _links.Setup(l => l.FindUserAsync("microsoft", Issuer, ObjectId)).ReturnsAsync(new User { ItemId = "u-1" });

            var outcome = await ProveWithCode(Create(), Http());

            outcome.Value!.UserId.Should().Be("u-1");
            VerifyNotLinked();
        }

        [Theory]
        [InlineData(false, UserLifecycleStatus.Active, true)]                 // deactivated
        [InlineData(false, UserLifecycleStatus.Active, false)]                // invited, not activated yet
        [InlineData(true, UserLifecycleStatus.Disabled, true)]                // disabled although Active is still true
        [InlineData(true, UserLifecycleStatus.Suspended, true)]
        [InlineData(true, UserLifecycleStatus.PendingVerification, false)]
        public async Task AnAccountThatIsNotActive_IsRefused_ForEveryProof(bool active, UserLifecycleStatus status, bool verified)
        {
            _account.Active = active;
            _account.Status = status;
            _account.IsVerified = verified;
            StorePending(p => p.CodeMfaId = "code-1");
            _store["code-1"] = "live";

            (await Create().SendCodeAsync(LinkId, Http().Request)).Error.Should().Be(SsoAccountLinkError.UserInactive);
            (await Create().VerifyCodeAsync(LinkId, "246810", Http().Request, Http().Response)).Error.Should().Be(SsoAccountLinkError.UserInactive);
            _codeSender.VerifyNoOtherCalls();
            VerifyNotLinked();
        }

        // ---------- An active account that was never verified (signs in only through SSO) ----------

        [Fact]
        public async Task UnverifiedAccount_EmailCode_IsSentToTheAccountsEmail()
        {
            _account.IsVerified = false;
            StorePending();
            _codeSender.Setup(o => o.SendAsync(It.Is<UserInfo>(u => u.Email == "jane@acme.com" && u.ItemId == "u-1"), IdpConstants.SsoAccountLinkResendCooldownSeconds))
                .ReturnsAsync(new OtpGenerationResponse { IsSuccess = true, MfaId = "code-1" });

            var outcome = await Create().SendCodeAsync(LinkId, Http().Request);

            outcome.IsSuccess.Should().BeTrue();
            Stored().CodeMfaId.Should().Be("code-1");
        }

        [Fact]
        public async Task UnverifiedAccount_CorrectCode_LinksAndResumes_AndTheAccountStaysUnverified()
        {
            _account.IsVerified = false;
            StorePending(p => p.CodeMfaId = "code-1");
            _store["code-1"] = "live";
            _emailCodes.Setup(o => o.VerifyAsync(It.Is<VerifyOtpRequest>(r => r.MfaId == "code-1" && r.VerificationCode == "246810")))
                .ReturnsAsync(new OtpVerificationResponse { IsSuccess = true, IsValid = true });

            var outcome = await Create().VerifyCodeAsync(LinkId, "246810", Http().Request, Http().Response);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.UserId.Should().Be("u-1");
            VerifyLinkedOnce();
            _account.IsVerified.Should().BeFalse("proving the account links the identity and changes nothing else");
            _authRepo.Verify(r => r.ResetFailureCountersAfterSuccessAsync(_account, It.IsAny<DateTime>()), Times.Once);
        }

        [Fact]
        public async Task UnverifiedAccount_CorrectCode_WithAnAppSecondFactor_StillAsksForIt()
        {
            _account.IsVerified = false;
            _account.UserMfaType = UserMfaType.TOTP;
            _mfa.Setup(m => m.IsRequiredAsync(It.IsAny<User>())).ReturnsAsync(true);
            _secondFactor.Setup(o => o.GenerateAsync(It.IsAny<UserInfo>(), null)).ReturnsAsync(new OtpGenerationResponse { IsSuccess = true, MfaId = "mfa-1" });
            StorePending(p => p.CodeMfaId = "code-1");
            _store["code-1"] = "live";
            _emailCodes.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsSuccess = true, IsValid = true });

            var proof = await Create().VerifyCodeAsync(LinkId, "246810", Http().Request, Http().Response);

            proof.IsSuccess.Should().BeTrue();
            proof.Value!.RequiresMfa.Should().BeTrue();
            VerifyNotLinked();

            _secondFactor.Setup(o => o.VerifyAsync(It.Is<VerifyOtpRequest>(r => r.MfaId == "mfa-1"))).ReturnsAsync(new OtpVerificationResponse { IsSuccess = true, IsValid = true });
            var second = await Create().VerifyMfaAsync(LinkId, "135790", Http().Request, Http().Response);

            second.IsSuccess.Should().BeTrue();
            second.Value!.MfaCompleted.Should().BeTrue();
            VerifyLinkedOnce();
        }

        [Fact]
        public async Task ALockedAccount_IsRefused_BeforeAnyCheck()
        {
            _account.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10);
            PendingWithLiveCode();

            (await Create().SendCodeAsync(LinkId, Http().Request)).Error.Should().Be(SsoAccountLinkError.AccountLocked);
            (await ProveWithCode(Create(), Http())).Error.Should().Be(SsoAccountLinkError.AccountLocked);
            _codeSender.VerifyNoOtherCalls();
            _emailCodes.Verify(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>()), Times.Never);
        }

        [Fact]
        public async Task ThePolicyTurningSocialOff_StopsTheLink()
        {
            PendingWithLiveCode();
            var policy = new FakeLoginPolicy { Decide = (_, _, _, _) => LoginPolicyDecision.Denied("Social sign-in is off.") };

            var outcome = await ProveWithCode(Create(policy), Http());

            outcome.Error.Should().Be(SsoAccountLinkError.LoginNotAllowed);
            VerifyNotLinked();
        }

        [Fact]
        public async Task AnotherBrowser_CannotProveAnything()
        {
            PendingWithLiveCode();

            var outcome = await Create().VerifyCodeAsync(LinkId, "246810", Http(cookie: "someone-elses").Request, Http().Response);

            outcome.Error.Should().Be(SsoAccountLinkError.NotThisBrowser);
            _emailCodes.Verify(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>()), Times.Never);
            VerifyNotLinked();
        }

        // ---------- Use a different account / back ----------

        [Fact]
        public async Task SwitchAccount_RestartsMicrosoft_WithItsAccountChooser()
        {
            StorePending();
            var started = new OkObjectResult(new { authorizationUrl = "https://login.microsoftonline.com/x" });
            string? newState = null;
            _authService.Setup(a => a.GetOidcSocialAuthorizationUrlAsync("ms-client", It.IsAny<string>(), "https://iam.test/oidc/microsoft/callback/tenant-1"))
                .Callback<string, string, string>((_, state, _) => newState = state)
                .ReturnsAsync(started);
            var http = Http();

            var outcome = await Create().SwitchAccountAsync(LinkId, http.Request, http.Response);

            outcome.Value.Should().BeSameAs(started);
            PendingStillThere().Should().BeFalse();
            CookieCleared(http).Should().BeTrue();
            JsonSerializer.Deserialize<OidcContext>(_store[$"oidc_context:{newState}"])!.ProviderPrompt.Should().Be(SsoSignInIntent.SelectAccountPrompt);
        }

        [Fact]
        public async Task Cancel_DropsThePause()
        {
            StorePending();
            var http = Http();

            var outcome = await Create().CancelAsync(LinkId, http.Request, http.Response);

            outcome.IsSuccess.Should().BeTrue();
            PendingStillThere().Should().BeFalse();
            CookieCleared(http).Should().BeTrue();
        }

        [Fact]
        public async Task Cancel_SomeoneElsesPause_IsLeftAlone()
        {
            StorePending();

            var outcome = await Create().CancelAsync(LinkId, Http(cookie: null).Request, Http().Response);

            outcome.Error.Should().Be(SsoAccountLinkError.NotThisBrowser);
            PendingStillThere().Should().BeTrue();
        }

        // ---------- #753 C16: "Use a different account" drops the typed email ----------

        [Fact]
        public async Task C16_SwitchAccount_ClearsTheLoginHint_AndKeepsSelectAccount()
        {
            StorePending(p => p.Context.LoginHint = "jdoe@selisegroup.com");
            string? newState = null;
            _authService.Setup(a => a.GetOidcSocialAuthorizationUrlAsync("ms-client", It.IsAny<string>(), "https://iam.test/oidc/microsoft/callback/tenant-1"))
                .Callback<string, string, string>((_, state, _) => newState = state)
                .ReturnsAsync(new OkObjectResult(new { authorizationUrl = "https://login.microsoftonline.com/x" }));
            var http = Http();

            var outcome = await Create().SwitchAccountAsync(LinkId, http.Request, http.Response);

            outcome.IsSuccess.Should().BeTrue();
            var stored = _store[$"oidc_context:{newState}"];
            var restarted = JsonSerializer.Deserialize<OidcContext>(stored)!;
            restarted.LoginHint.Should().BeNull();
            restarted.ProviderPrompt.Should().Be(SsoSignInIntent.SelectAccountPrompt);
            restarted.ClientId.Should().Be("client-1");
            stored.Should().NotContain("jdoe@selisegroup.com");
        }
    }
}
