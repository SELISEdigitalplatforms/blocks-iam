using System.Text.Json;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Oidc.Services;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Dtos;
using Authentication.DomainService.Shared.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Entities;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth.Oidc
{
    /// <summary>
    /// The "No account for this email yet" pause: when it applies, what it stores, how it is bound to the browser,
    /// and what each of the page's three ways out does.
    /// </summary>
    public class SsoSignupConfirmationServiceTests
    {
        private const string TenantId = "tenant-1";
        private const string ConfirmationId = "0123456789abcdef0123456789abcdef";
        private const string Secret = "browser-secret";
        private static readonly string CookieName = IdpConstants.BuildSsoSignupCookieKey(TenantId);

        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<IAuthenticationRepository> _authRepo = new();
        private readonly Mock<ISsoUserProvisioningService> _provisioning = new();
        private readonly Mock<IAuthenticationService> _authService = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly Dictionary<string, string> _store = new();

        public SsoSignupConfirmationServiceTests()
        {
            BlocksContext.IsTestMode = true;
            SetTenant(TenantId);

            // A tiny in-memory Redis: values by key, RemoveKey answers whether it deleted something.
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((k, v, _) => _store[k] = v)
                .ReturnsAsync(true);
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>()))
                .ReturnsAsync((string k) => _store.TryGetValue(k, out var v) ? v : null!);
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>()))
                .ReturnsAsync((string k) => _store.Remove(k));

            _provisioning.Setup(p => p.IsOrganizationNameAvailableAsync(It.IsAny<string?>())).ReturnsAsync(true);
        }

        private static void SetTenant(string? tenantId) =>
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: tenantId, roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://iam.test/api/oidc", organizationId: null,
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: tenantId, impersonationSessionId: null, applicationDomain: "iam.test"));

        private SsoSignupConfirmationService Create(FakeLoginPolicy? policy = null) => new(
            _cache.Object,
            _authRepo.Object,
            _provisioning.Object,
            _authService.Object,
            policy ?? new FakeLoginPolicy(),
            _tenants.Object,
            NullLogger<SsoSignupConfirmationService>.Instance);

        private static OidcContext Context(string? intent = SsoSignInIntent.LogIn) => new()
        {
            ClientId = "client-1",
            ProviderClientId = "google-client",
            State = "rp-state",
            RedirectUri = "https://app.test/cb",
            ProviderRedirectUri = "https://iam.test/oidc/google/callback/tenant-1",
            Scope = "openid profile",
            Nonce = "n-1",
            CodeChallenge = "challenge",
            CodeChallengeMethod = "S256",
            TenantId = TenantId,
            Intent = intent
        };

        private static BYOSsoUserData ExternalUser() => new()
        {
            Email = "jane.doe@gmail.com",
            FirstName = "Jane",
            LastName = "Doe",
            ExternalProviderUserId = "g-1",
            Roles = ["idp-role"],
            Permissions = ["idp-permission"]
        };

        /// <summary>Puts a pause in the cache as PauseAsync would, with a known secret.</summary>
        private PendingSsoSignup StorePending(bool createsOrganization = false, string? tenantId = TenantId, DateTime? createdAt = null)
        {
            var pending = new PendingSsoSignup
            {
                SecretHash = SsoSignupConfirmationService.Hash(Secret),
                TenantId = tenantId,
                Provider = "google",
                ExternalUser = PendingExternalUser.From(ExternalUser()),
                Context = Context(),
                CreatesOrganization = createsOrganization,
                SuggestedOrganizationName = createsOrganization ? "Jane Doe Organization" : null,
                CreatedAt = createdAt ?? DateTime.UtcNow
            };
            _store[SsoSignupConfirmationService.CacheKey(ConfirmationId)] = JsonSerializer.Serialize(pending);
            return pending;
        }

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

        private bool PendingStillThere() => _store.ContainsKey(SsoSignupConfirmationService.CacheKey(ConfirmationId));

        // ---------- When it applies ----------

        [Fact]
        public async Task ShouldAsk_SignUpPageStart_NeverAsks_AndDoesNotReadTheSetting()
        {
            var asks = await Create().ShouldAskAsync(Context(SsoSignInIntent.SignUp));

            asks.Should().BeFalse();
            _authRepo.Verify(r => r.GetConfirmSsoSignUpAsync(), Times.Never);
        }

        [Theory]
        [InlineData(SsoSignInIntent.LogIn)]
        [InlineData(null)]
        [InlineData("anything-else")]
        public async Task ShouldAsk_LogInStart_FollowsTheSetting(string? intent)
        {
            _authRepo.Setup(r => r.GetConfirmSsoSignUpAsync()).ReturnsAsync(true);
            (await Create().ShouldAskAsync(Context(intent))).Should().BeTrue();

            _authRepo.Setup(r => r.GetConfirmSsoSignUpAsync()).ReturnsAsync(false);
            (await Create().ShouldAskAsync(Context(intent))).Should().BeFalse();
        }

        // ---------- Pause ----------

        [Fact]
        public async Task Pause_StoresTheIdentityAndRequest_WithOnlyTheSecretsHash_ForTenMinutes()
        {
            long ttl = 0;
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((k, v, t) => { _store[k] = v; ttl = t; })
                .ReturnsAsync(true);

            var preview = new SsoSignupPreview
            {
                Outcome = SsoSignupPreviewOutcome.NewUser,
                CreatesOrganization = true,
                SuggestedOrganizationName = "Jane Doe Organization"
            };

            var pause = await Create().PauseAsync(ExternalUser(), "google", Context(), preview);

            pause.ConfirmationId.Should().MatchRegex("^[0-9a-f]{32}$");
            pause.Secret.Should().HaveLength(64);
            pause.TenantId.Should().Be(TenantId);
            ttl.Should().Be(IdpConstants.OidcSsoSignupConfirmationCacheTtlSeconds);

            var json = _store[SsoSignupConfirmationService.CacheKey(pause.ConfirmationId)];
            json.Should().NotContain(pause.Secret);
            var stored = JsonSerializer.Deserialize<PendingSsoSignup>(json)!;
            stored.SecretHash.Should().Be(SsoSignupConfirmationService.Hash(pause.Secret));
            stored.ExternalUser.Email.Should().Be("jane.doe@gmail.com");
            stored.ExternalUser.Roles.Should().Equal("idp-role");
            stored.Context.ClientId.Should().Be("client-1");
            stored.CreatesOrganization.Should().BeTrue();
            stored.SuggestedOrganizationName.Should().Be("Jane Doe Organization");
        }

        [Fact]
        public async Task Pause_WritesNoUserAndNoOrganization()
        {
            await Create().PauseAsync(ExternalUser(), "google", Context(), new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.NewUser });

            _provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>()), Times.Never);
            _provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        }

        [Fact]
        public void WriteBrowserBinding_SetsAnHttpOnlySecureLaxCookieForTheTenant()
        {
            var http = new DefaultHttpContext();

            Create().WriteBrowserBinding(http.Request, http.Response, Secret);

            var cookie = http.Response.Headers.SetCookie.Single()!;
            cookie.Should().StartWith($"{CookieName}={Secret}");
            cookie.Should().Contain("httponly", Exactly.Once()).And.Contain("secure").And.Contain("samesite=lax");
            cookie.Should().Contain("path=/");
        }

        // ---------- Browser binding ----------

        [Fact]
        public async Task Get_WithTheBrowsersCookie_AnswersWhatThePageShows()
        {
            StorePending(createsOrganization: true);

            var outcome = await Create().GetAsync(ConfirmationId, Http().Request);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.Provider.Should().Be("google");
            outcome.Value.Email.Should().Be("jane.doe@gmail.com");
            outcome.Value.DisplayName.Should().Be("Jane Doe");
            outcome.Value.AsksOrganizationName.Should().BeTrue();
            outcome.Value.SuggestedOrganizationName.Should().Be("Jane Doe Organization");
            outcome.Value.LoginUrl.Should().StartWith("/oidc/login?client_id=client-1")
                .And.Contain("redirect_uri=https%3A%2F%2Fapp.test%2Fcb")
                .And.Contain("state=rp-state")
                .And.Contain("tenant_id=tenant-1");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("someone-elses-secret")]
        public async Task Get_WithoutTheBrowsersCookie_IsRefused_AndLeavesThePause(string? cookie)
        {
            StorePending();

            var outcome = await Create().GetAsync(ConfirmationId, Http(cookie).Request);

            outcome.Error.Should().Be(SsoSignupConfirmationError.NotThisBrowser);
            outcome.Value.Should().BeNull();
            PendingStillThere().Should().BeTrue();
        }

        [Fact]
        public async Task Get_FromAnotherTenant_IsRefused()
        {
            StorePending(tenantId: "tenant-2");

            var outcome = await Create().GetAsync(ConfirmationId, Http().Request);

            outcome.Error.Should().Be(SsoSignupConfirmationError.NotThisBrowser);
        }

        [Theory]
        [InlineData(ConfirmationId)]          // well formed, but not (or no longer) in the cache
        [InlineData("not-a-confirmation-id")] // malformed: never looked up
        public async Task Get_UnknownOrExpired_IsExpired(string confirmationId)
        {
            var outcome = await Create().GetAsync(confirmationId, Http().Request);

            outcome.Error.Should().Be(SsoSignupConfirmationError.Expired);
        }

        // ---------- Confirm ----------

        [Fact]
        public async Task Confirm_ProvisionsWithTheChosenOrganizationName_AndReturnsTheRequestToResume()
        {
            StorePending(createsOrganization: true);
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "google", "Acme Labs"))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.Provisioned, new User { ItemId = "u-new", Active = true }));
            var http = Http();

            var outcome = await Create().ConfirmAsync(ConfirmationId, "  Acme Labs  ", http.Request, http.Response);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.UserId.Should().Be("u-new");
            outcome.Value.Context.ClientId.Should().Be("client-1");
            outcome.Value.Context.State.Should().Be("rp-state");
            _provisioning.Verify(p => p.ResolveOrProvisionAsync(
                It.Is<IExternalUserData>(u => u.Email == "jane.doe@gmail.com" && u.Roles.Contains("idp-role")),
                "google", "Acme Labs"), Times.Once);
            PendingStillThere().Should().BeFalse();
            CookieCleared(http).Should().BeTrue();
        }

        [Fact]
        public async Task Confirm_BlankName_KeepsTheGeneratedName()
        {
            StorePending(createsOrganization: true);
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.Provisioned, new User { ItemId = "u-new", Active = true }));
            var http = Http();

            var outcome = await Create().ConfirmAsync(ConfirmationId, "   ", http.Request, http.Response);

            outcome.IsSuccess.Should().BeTrue();
            _provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "google",
                It.Is<string?>(n => string.IsNullOrEmpty(n))), Times.Once);
        }

        [Fact]
        public async Task Confirm_WhenNoOrganizationIsCreated_IgnoresAnyNameSent()
        {
            StorePending(createsOrganization: false);
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.Provisioned, new User { ItemId = "u-new", Active = true }));
            var http = Http();

            await Create().ConfirmAsync(ConfirmationId, "Sneaky Org", http.Request, http.Response);

            _provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "google", null), Times.Once);
            _provisioning.Verify(p => p.IsOrganizationNameAvailableAsync(null), Times.Once);
        }

        [Fact]
        public async Task Confirm_TakenName_IsRefusedBeforeAnythingIsConsumed()
        {
            StorePending(createsOrganization: true);
            _provisioning.Setup(p => p.IsOrganizationNameAvailableAsync("Taken Inc")).ReturnsAsync(false);
            var http = Http();

            var outcome = await Create().ConfirmAsync(ConfirmationId, "Taken Inc", http.Request, http.Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.OrganizationNameTaken);
            PendingStillThere().Should().BeTrue();
            _provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        }

        [Fact]
        public async Task Confirm_NameTakenDuringTheWrite_PutsThePauseBackForAnotherTry()
        {
            StorePending(createsOrganization: true);
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.OrganizationNameTaken));
            var http = Http();

            var outcome = await Create().ConfirmAsync(ConfirmationId, "Raced Inc", http.Request, http.Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.OrganizationNameTaken);
            PendingStillThere().Should().BeTrue();
            CookieCleared(http).Should().BeFalse();
        }

        [Fact]
        public async Task Confirm_IsSingleUse_TheSecondCallFindsItExpired()
        {
            StorePending();
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.Provisioned, new User { ItemId = "u-new", Active = true }));

            var first = await Create().ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);
            var second = await Create().ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            first.IsSuccess.Should().BeTrue();
            second.Error.Should().Be(SsoSignupConfirmationError.Expired);
            _provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Once);
        }

        [Fact]
        public async Task Confirm_LosingTheConsumeRace_DoesNotProvision()
        {
            StorePending();
            // Another click removed the key between our read and our delete.
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(false);

            var outcome = await Create().ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.Expired);
            _provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        }

        [Fact]
        public async Task Confirm_AnAccountMadeForTheEmailMeanwhile_IsSignedIn_NotDuplicated()
        {
            StorePending();
            var raced = new User { ItemId = "u-existing", Active = true };
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, raced));

            var outcome = await Create().ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.UserId.Should().Be("u-existing");
        }

        [Fact]
        public async Task Confirm_PastExpiry_IsExpired()
        {
            // Redis dropped the key at its TTL: nothing to find.
            var outcome = await Create().ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.Expired);
        }

        [Fact]
        public async Task Confirm_WithoutTheBrowsersCookie_IsRefused_AndLeavesThePause()
        {
            StorePending();

            var outcome = await Create().ConfirmAsync(ConfirmationId, null, Http(cookie: null).Request, Http(cookie: null).Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.NotThisBrowser);
            PendingStillThere().Should().BeTrue();
        }

        [Fact]
        public async Task Confirm_RefusedByTheLoginPolicy_ConsumesNothing()
        {
            StorePending();
            var policy = new FakeLoginPolicy { Decide = (_, _, _, _) => LoginPolicyDecision.Denied("Social sign-in is turned off.") };

            var outcome = await Create(policy).ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.LoginNotAllowed);
            outcome.Message.Should().Be("Social sign-in is turned off.");
            PendingStillThere().Should().BeTrue();
        }

        [Theory]
        [InlineData(SsoProvisioningOutcome.SignupDisabled, SsoSignupConfirmationError.SignupDisabled)]
        [InlineData(SsoProvisioningOutcome.OrganizationUnavailable, SsoSignupConfirmationError.OrganizationUnavailable)]
        [InlineData(SsoProvisioningOutcome.Failed, SsoSignupConfirmationError.ProvisioningFailed)]
        public async Task Confirm_ProvisioningRefusals_AreReported(SsoProvisioningOutcome provisioned, SsoSignupConfirmationError expected)
        {
            StorePending();
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(SsoProvisioningResult.From(provisioned));

            var outcome = await Create().ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            outcome.Error.Should().Be(expected);
        }

        [Fact]
        public async Task Confirm_InactiveUser_IsReported()
        {
            StorePending();
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, new User { ItemId = "u-off", Active = false }));

            var outcome = await Create().ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.UserInactive);
        }

        [Fact]
        public async Task Confirm_HandsProvisioningTheIdentityExactlyAsTheProviderGaveIt()
        {
            var noFirstName = new BYOSsoUserData { Email = "x@y.com", DisplayName = "Shown Name", FirstName = null!, LastName = null! };
            var pending = new PendingSsoSignup
            {
                SecretHash = SsoSignupConfirmationService.Hash(Secret),
                TenantId = TenantId,
                Provider = "microsoft",
                ExternalUser = PendingExternalUser.From(noFirstName),
                Context = Context(),
                CreatedAt = DateTime.UtcNow
            };
            _store[SsoSignupConfirmationService.CacheKey(ConfirmationId)] = JsonSerializer.Serialize(pending);
            IExternalUserData? handed = null;
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()))
                .Callback<IExternalUserData, string, string?>((u, _, _) => handed = u)
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.Provisioned, new User { ItemId = "u", Active = true }));

            await Create().ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            // Null, not "": provisioning's FirstName ?? DisplayName fallback must still apply.
            handed!.FirstName.Should().BeNull();
            handed.DisplayName.Should().Be("Shown Name");
        }

        // ---------- Use a different account ----------

        [Fact]
        public async Task SwitchAccount_RestartsTheSameRequest_AskingTheProviderForItsAccountChooser()
        {
            StorePending();
            var started = new OkObjectResult(new { authorizationUrl = "https://accounts.google.com/o/oauth2/v2/auth?x=1" });
            string? newState = null;
            _authService.Setup(a => a.GetOidcSocialAuthorizationUrlAsync("google-client", It.IsAny<string>(), "https://iam.test/oidc/google/callback/tenant-1"))
                .Callback<string, string, string>((_, state, _) => newState = state)
                .ReturnsAsync(started);
            var http = Http();

            var outcome = await Create().SwitchAccountAsync(ConfirmationId, http.Request, http.Response);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value.Should().BeSameAs(started);
            PendingStillThere().Should().BeFalse();
            CookieCleared(http).Should().BeTrue();

            var restarted = JsonSerializer.Deserialize<OidcContext>(_store[$"oidc_context:{newState}"])!;
            restarted.ProviderPrompt.Should().Be(SsoSignInIntent.SelectAccountPrompt);
            restarted.Intent.Should().Be(SsoSignInIntent.LogIn);
            restarted.ClientId.Should().Be("client-1");
            restarted.State.Should().Be("rp-state");
            restarted.CodeChallenge.Should().Be("challenge");
        }

        [Fact]
        public async Task SwitchAccount_WithoutTheBrowsersCookie_IsRefused()
        {
            StorePending();

            var outcome = await Create().SwitchAccountAsync(ConfirmationId, Http(cookie: "wrong").Request, Http().Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.NotThisBrowser);
            PendingStillThere().Should().BeTrue();
            _authService.Verify(a => a.GetOidcSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        // ---------- Back to log in ----------

        [Fact]
        public async Task Cancel_DropsThePauseAndTheCookie()
        {
            StorePending();
            var http = Http();

            var outcome = await Create().CancelAsync(ConfirmationId, http.Request, http.Response);

            outcome.IsSuccess.Should().BeTrue();
            PendingStillThere().Should().BeFalse();
            CookieCleared(http).Should().BeTrue();
        }

        [Fact]
        public async Task Cancel_AlreadyExpired_StillSucceeds()
        {
            var outcome = await Create().CancelAsync(ConfirmationId, Http().Request, Http().Response);

            outcome.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task Cancel_SomeoneElsesPause_IsLeftAlone()
        {
            StorePending();

            var outcome = await Create().CancelAsync(ConfirmationId, Http(cookie: "wrong").Request, Http().Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.NotThisBrowser);
            PendingStillThere().Should().BeTrue();
        }
    
        // ---------- A Microsoft account appearing before "Create account" ----------

        [Fact]
        public async Task Confirm_MicrosoftAccountAppearedMeanwhile_MovesToTheLinkStep_WithoutSigningIn()
        {
            var pending = new PendingSsoSignup
            {
                SecretHash = SsoSignupConfirmationService.Hash(Secret),
                TenantId = TenantId,
                Provider = "microsoft",
                ExternalUser = PendingExternalUser.From(new BYOSsoUserData
                {
                    Email = "jane@acme.com",
                    ExternalProviderUserId = "oid-1",
                    ExternalIssuer = "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0"
                }),
                Context = Context(),
                CreatedAt = DateTime.UtcNow
            };
            _store[SsoSignupConfirmationService.CacheKey(ConfirmationId)] = JsonSerializer.Serialize(pending);
            var appeared = new User { ItemId = "u-appeared", Active = true };
            IExternalUserData? handed = null;
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "microsoft", It.IsAny<string?>()))
                .Callback<IExternalUserData, string, string?>((u, _, _) => handed = u)
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.LinkRequired, appeared));
            var accountLinks = new Mock<ISsoAccountLinkService>();
            accountLinks.Setup(a => a.PauseAsync(It.IsAny<IExternalUserData>(), "microsoft", It.IsAny<OidcContext>(), appeared))
                .ReturnsAsync(new SsoAccountLinkPause { LinkId = "link-1", Secret = "link-secret", TenantId = TenantId });
            var service = new SsoSignupConfirmationService(
                _cache.Object, _authRepo.Object, _provisioning.Object, _authService.Object,
                new FakeLoginPolicy(), _tenants.Object, NullLogger<SsoSignupConfirmationService>.Instance, accountLinks.Object);

            var outcome = await service.ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.AccountLink!.LinkId.Should().Be("link-1");
            outcome.Value.UserId.Should().BeEmpty("nobody is signed in by the email");
            handed!.ExternalIssuer.Should().Be(pending.ExternalUser.ExternalIssuer, "the paused identity keeps its verified issuer");
        }

        [Fact]
        public async Task Confirm_LinkRequired_WithoutTheLinkStep_IsRefused()
        {
            StorePending();
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.LinkRequired, new User { ItemId = "u", Active = true }));

            var outcome = await Create().ConfirmAsync(ConfirmationId, null, Http().Request, Http().Response);

            outcome.Error.Should().Be(SsoSignupConfirmationError.AccountLinkRequired);
        }

        // ---------- #753 C16: "Use a different account" drops the typed email ----------

        [Fact]
        public async Task C16_SwitchAccount_ClearsTheLoginHint_AndKeepsSelectAccount()
        {
            var context = Context();
            context.LoginHint = "jdoe@selisegroup.com";
            _store[SsoSignupConfirmationService.CacheKey(ConfirmationId)] = JsonSerializer.Serialize(new PendingSsoSignup
            {
                SecretHash = SsoSignupConfirmationService.Hash(Secret),
                TenantId = TenantId,
                Provider = "google",
                ExternalUser = PendingExternalUser.From(ExternalUser()),
                Context = context,
                CreatedAt = DateTime.UtcNow
            });
            string? newState = null;
            _authService.Setup(a => a.GetOidcSocialAuthorizationUrlAsync("google-client", It.IsAny<string>(), "https://iam.test/oidc/google/callback/tenant-1"))
                .Callback<string, string, string>((_, state, _) => newState = state)
                .ReturnsAsync(new OkObjectResult(new { authorizationUrl = "https://accounts.google.com/o/oauth2/v2/auth?x=1" }));
            var http = Http();

            var outcome = await Create().SwitchAccountAsync(ConfirmationId, http.Request, http.Response);

            outcome.IsSuccess.Should().BeTrue();
            var stored = _store[$"oidc_context:{newState}"];
            var restarted = JsonSerializer.Deserialize<OidcContext>(stored)!;
            restarted.LoginHint.Should().BeNull();
            restarted.ProviderPrompt.Should().Be(SsoSignInIntent.SelectAccountPrompt);
            restarted.State.Should().Be("rp-state");
            stored.Should().NotContain("jdoe@selisegroup.com");
        }

        [Fact]
        public async Task C17_TheRestartLoginUrl_NeverCarriesTheLoginHint()
        {
            var context = Context();
            context.LoginHint = "jdoe@selisegroup.com";
            _store[SsoSignupConfirmationService.CacheKey(ConfirmationId)] = JsonSerializer.Serialize(new PendingSsoSignup
            {
                SecretHash = SsoSignupConfirmationService.Hash(Secret),
                TenantId = TenantId,
                Provider = "google",
                ExternalUser = PendingExternalUser.From(ExternalUser()),
                Context = context,
                CreatedAt = DateTime.UtcNow
            });

            var outcome = await Create().GetAsync(ConfirmationId, Http().Request);

            outcome.IsSuccess.Should().BeTrue();
            outcome.Value!.LoginUrl.Should().StartWith("/oidc/login?client_id=client-1")
                .And.EndWith("tenant_id=tenant-1")
                .And.NotContain("login_hint")
                .And.NotContain("selisegroup");
        }
    }
}
