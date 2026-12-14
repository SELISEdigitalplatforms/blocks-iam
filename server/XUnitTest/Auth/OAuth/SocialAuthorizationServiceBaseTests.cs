using System.Text.Json;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.OAuth.Services;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Services;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth.OAuth
{
    public class SocialAuthorizationServiceBaseTests
    {
        private readonly Mock<IOAuthJwtAccessTokenManager> _tokenManager = new();
        private readonly Mock<IAuthenticationRepository> _repo = new();
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<ISocialLogInServiceProvider> _provider = new();

        // Concrete test double: exposes the abstract GetUser via an injected delegate.
        private sealed class TestSocialAuthorizationService : SocialAuthorizationServiceBase
        {
            private readonly Func<StateInfo, IExternalUserData, (User?, string)> _getUser;

            public TestSocialAuthorizationService(
                IOAuthJwtAccessTokenManager tokenManager,
                IAuthenticationRepository repo,
                ICacheClient cache,
                ISocialLogInServiceProvider provider,
                Func<StateInfo, IExternalUserData, (User?, string)> getUser)
                : base(NullLogger.Instance, tokenManager, repo, cache, provider)
            {
                _getUser = getUser;
            }

            public override Task<(User? user, string redirectUrl)> GetUser(StateInfo stateInfo, IExternalUserData externalUser)
                => Task.FromResult(_getUser(stateInfo, externalUser));
        }

        private TestSocialAuthorizationService Create(Func<StateInfo, IExternalUserData, (User?, string)> getUser)
            => new(_tokenManager.Object, _repo.Object, _cache.Object, _provider.Object, getUser);

        private static TokenRequest Request() => new() { Code = "auth-code", State = "state-1", OrganizationId = "org-9" };

        private static string ValidStateJson() => JsonSerializer.Serialize(new StateInfo
        {
            ClientId = "client-1",
            Provider = "google",
            Audience = "aud-1"
        });

        private static BYOSsoUserData ExternalUser(string email = "ext@user.com", string extId = "ext-123")
            => new() { Email = email, ExternalProviderUserId = extId };

        private void SetupCallback(IExternalUserData externalUser)
        {
            _cache.Setup(c => c.GetStringValueAsync("state-1")).ReturnsAsync(ValidStateJson());
            _provider.Setup(p => p.HandleSocialLoginCallback(It.IsAny<StateInfo>()))
                .ReturnsAsync(new SocialCallbackResult { ExternalUserData = externalUser });
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);
        }

        private void SetupTokenSuccess()
        {
            _tokenManager.Setup(t => t.ManageTokenAsync(
                    It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>(), It.IsAny<StateInfo>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "tok" });
            _repo.Setup(r => r.UpdatePartialAsync<User>(
                    It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()))
                .Returns(Task.CompletedTask);
        }

        [Fact]
        public async Task Code_Empty_ReturnsCodeRequire()
        {
            var svc = Create((_, _) => (null, ""));

            var result = await svc.AuthenticateAsync(new TokenRequest { Code = "", State = "state-1" }, new IdentityConfiguration());

            result.Error.Should().Be("code_require");
            result.StatusCode.Should().Be(400);
        }

        [Fact]
        public async Task State_Empty_ReturnsStateRequire()
        {
            var svc = Create((_, _) => (null, ""));

            var result = await svc.AuthenticateAsync(new TokenRequest { Code = "auth-code", State = "" }, new IdentityConfiguration());

            result.Error.Should().Be("state_require");
            result.StatusCode.Should().Be(400);
        }

        [Fact]
        public async Task StateData_NotFound_ReturnsStateDataNotFound()
        {
            _cache.Setup(c => c.GetStringValueAsync("state-1")).ReturnsAsync((string)null!);
            var svc = Create((_, _) => (null, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be("state_data_not_found");
            result.StatusCode.Should().Be(400);
        }

        [Fact]
        public async Task StateData_Invalid_ReturnsStateDataInvalid()
        {
            _cache.Setup(c => c.GetStringValueAsync("state-1")).ReturnsAsync("null");
            var svc = Create((_, _) => (null, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be("state_data_invalid");
            result.StatusCode.Should().Be(400);
        }

        [Fact]
        public async Task Email_NotProvided_ReturnsError_AndRemovesState()
        {
            SetupCallback(ExternalUser(email: ""));
            var svc = Create((_, _) => (null, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be("External provider did not provide any email.");
            result.StatusCode.Should().Be(401);
            _cache.Verify(c => c.RemoveKeyAsync("state-1"), Times.Once);
        }

        [Fact]
        public async Task ExternalUserId_Missing_ReturnsError()
        {
            SetupCallback(ExternalUser(extId: ""));
            var svc = Create((_, _) => (null, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be("External provider did not provide any user id.");
            result.StatusCode.Should().Be(401);
        }

        [Fact]
        public async Task UserNull_WithRedirect_ReturnsRedirectUrl()
        {
            SetupCallback(ExternalUser());
            var svc = Create((_, _) => (null, "https://redirect/consent"));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.SsoUserRedirectUrl.Should().Be("https://redirect/consent");
        }

        [Fact]
        public async Task UserNull_NoRedirect_ReturnsUserNotFound()
        {
            SetupCallback(ExternalUser());
            var svc = Create((_, _) => (null, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be("user_not_found");
            result.ErrorDescription.Should().Contain("does not exist");
            result.StatusCode.Should().Be(401);
        }

        [Fact]
        public async Task User_NotActive_ReturnsError()
        {
            SetupCallback(ExternalUser());
            var user = new User { ItemId = "u1", Active = false, IsVerified = true };
            var svc = Create((_, _) => (user, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Contain("not active");
            result.StatusCode.Should().Be(401);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task User_NotActive_IsRefused_VerifiedOrNot(bool isVerified)
        {
            SetupCallback(ExternalUser());
            var user = new User { ItemId = "u1", Active = false, IsVerified = isVerified, Status = UserLifecycleStatus.PendingVerification };
            var svc = Create((_, _) => (user, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be("There is a user with external user id but is not active.");
            result.StatusCode.Should().Be(401);
            _tokenManager.Verify(t => t.ManageTokenAsync(
                It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>(), It.IsAny<StateInfo>()), Times.Never);
        }

        // The hosted SSO pages let an active but never verified account in (it can only sign in through SSO: its password
        // login is refused). An app's own form used to refuse it as "not active" (Test Construct 2, 2026-12-08).
        [Fact]
        public async Task User_ActiveButNeverVerified_SignsIn_AndStaysUnverified()
        {
            SetupCallback(ExternalUser());
            SetupTokenSuccess();
            var user = new User
            {
                ItemId = "u1",
                Active = true,
                IsVerified = false,
                Status = UserLifecycleStatus.Active,
                OrganizationIds = new List<string> { "org-9" },
                LastUsedOrganizationId = "org-9"
            };
            var svc = Create((_, _) => (user, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().BeNull();
            result.AccessToken.Should().Be("tok");
            user.IsVerified.Should().BeFalse();
            _repo.Verify(r => r.UpdatePartialAsync<User>(
                It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Never);
        }

        // Working accounts exist whose stored status was left at PendingVerification although they are active and verified
        // (22 on dev root, 2026-12-08). They signed in before and still must.
        [Fact]
        public async Task User_ActiveAndVerified_WithAStalePendingStatus_StillSignsIn()
        {
            SetupCallback(ExternalUser());
            SetupTokenSuccess();
            var user = new User
            {
                ItemId = "u1",
                Active = true,
                IsVerified = true,
                Status = UserLifecycleStatus.PendingVerification,
                OrganizationIds = new List<string> { "org-9" },
                LastUsedOrganizationId = "org-9"
            };
            var svc = Create((_, _) => (user, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.AccessToken.Should().Be("tok");
        }

        [Theory]
        [InlineData(UserLifecycleStatus.Suspended, true)]
        [InlineData(UserLifecycleStatus.Suspended, false)]
        [InlineData(UserLifecycleStatus.Disabled, true)]
        [InlineData(UserLifecycleStatus.Disabled, false)]
        public async Task User_SuspendedOrDisabled_IsRefused_EvenIfStillFlaggedActive(UserLifecycleStatus status, bool isVerified)
        {
            SetupCallback(ExternalUser());
            var user = new User { ItemId = "u1", Active = true, IsVerified = isVerified, Status = status };
            var svc = Create((_, _) => (user, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be("There is a user with external user id but is not active.");
            result.StatusCode.Should().Be(401);
            _tokenManager.Verify(t => t.ManageTokenAsync(
                It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>(), It.IsAny<StateInfo>()), Times.Never);
        }

        [Fact]
        public async Task User_ActiveButNeverVerified_AndLockedOut_IsStillLockedOut()
        {
            SetupCallback(ExternalUser());
            var user = new User
            {
                ItemId = "u1",
                Active = true,
                IsVerified = false,
                LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10)
            };
            var svc = Create((_, _) => (user, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be(OAuthError.AccountLocked);
            result.StatusCode.Should().Be(423);
        }

        [Fact]
        public async Task User_Locked_ReturnsAccountLocked()
        {
            SetupCallback(ExternalUser());
            var user = new User
            {
                ItemId = "u1",
                Active = true,
                IsVerified = true,
                LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10)
            };
            var svc = Create((_, _) => (user, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be(OAuthError.AccountLocked);
            result.StatusCode.Should().Be(423);
        }

        [Fact]
        public async Task HappyPath_OrgDiffers_UpdatesUser_AndReturnsToken()
        {
            SetupCallback(ExternalUser());
            SetupTokenSuccess();
            var user = new User
            {
                ItemId = "u1",
                Active = true,
                IsVerified = true,
                OrganizationIds = new List<string> { "org-9" },
                LastUsedOrganizationId = "org-1"
            };
            var svc = Create((_, _) => (user, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.AccessToken.Should().Be("tok");
            _repo.Verify(r => r.UpdatePartialAsync<User>(
                "u1", It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task HappyPath_OrgSame_DoesNotUpdateUser()
        {
            SetupCallback(ExternalUser());
            SetupTokenSuccess();
            var user = new User
            {
                ItemId = "u1",
                Active = true,
                IsVerified = true,
                OrganizationIds = new List<string> { "org-9" },
                LastUsedOrganizationId = "org-9"
            };
            var svc = Create((_, _) => (user, ""));

            var result = await svc.AuthenticateAsync(Request(), new IdentityConfiguration());

            result.AccessToken.Should().Be("tok");
            _repo.Verify(r => r.UpdatePartialAsync<User>(
                It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(), It.IsAny<string>()), Times.Never);
        }

        // ---------- Direct social grant, sign-up auto-join ----------

        private readonly Mock<ISsoUserProvisioningService> _provisioning = new();

        private SocialAuthorizationService CreateSocial() => new(
            NullLogger<SocialAuthorizationService>.Instance,
            _tokenManager.Object,
            _repo.Object,
            _cache.Object,
            _provider.Object,
            _provisioning.Object);

        private void ProvisioningAnswers(SsoProvisioningResult result) =>
            _provisioning.Setup(p => p.ResolveOrProvisionEmbeddedAsync(It.IsAny<IExternalUserData>(), "google")).ReturnsAsync(result);

        [Fact]
        public async Task C9_SocialGrant_TargetUnavailable_Returns400SignupOrganizationUnavailable_NotUserNotFound()
        {
            SetupCallback(ExternalUser());
            ProvisioningAnswers(SsoProvisioningResult.From(SsoProvisioningOutcome.OrganizationUnavailable));

            var result = await CreateSocial().AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be("signup_organization_unavailable");
            result.ErrorDescription.Should().Be("This project's organization isn't available right now.");
            result.StatusCode.Should().Be(400);
            result.Error.Should().NotBe("user_not_found");
            _tokenManager.Verify(t => t.ManageTokenAsync(
                It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>(), It.IsAny<StateInfo>()), Times.Never);
        }

        [Theory]
        [InlineData(SsoProvisioningOutcome.SignupDisabled)]
        [InlineData(SsoProvisioningOutcome.Failed)]
        public async Task SocialGrant_RefusedOrFailedSignup_StillReadsAsUserNotFound(SsoProvisioningOutcome outcome)
        {
            SetupCallback(ExternalUser());
            ProvisioningAnswers(SsoProvisioningResult.From(outcome));

            var result = await CreateSocial().AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be("user_not_found");
            result.StatusCode.Should().Be(401);
        }

        [Fact]
        public async Task H10_SocialGrant_AutoJoinedUser_GetsATokenForTheTarget()
        {
            SetupCallback(ExternalUser());
            SetupTokenSuccess();
            var provisioned = new User
            {
                ItemId = "u-new",
                Active = true,
                IsVerified = true,
                OrganizationIds = ["org-sales"],
                Roles = new Dictionary<string, List<string>> { ["org-sales"] = ["idp-role"] }
            };
            ProvisioningAnswers(SsoProvisioningResult.From(SsoProvisioningOutcome.Provisioned, provisioned));
            TokenRequest? issuedFor = null;
            _tokenManager.Setup(t => t.ManageTokenAsync(
                    It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>(), It.IsAny<StateInfo>()))
                .Callback<TokenRequest, IdentityConfiguration, User, StateInfo>((r, _, _, _) => issuedFor = r)
                .ReturnsAsync(new TokenResponse { AccessToken = "tok" });

            var result = await CreateSocial().AuthenticateAsync(
                new TokenRequest { Code = "auth-code", State = "state-1" }, new IdentityConfiguration());

            result.AccessToken.Should().Be("tok");
            issuedFor!.OrganizationId.Should().Be("org-sales");
        }

        [Fact]
        public async Task SocialGrant_GetUser_DelegatesToTheSharedResolution()
        {
            var user = new User { ItemId = "u1" };
            ProvisioningAnswers(SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, user));

            var (resolved, redirect) = await CreateSocial().GetUser(new StateInfo { ClientId = "client-1", Audience = "aud-1", Provider = "google" }, ExternalUser());

            resolved.Should().BeSameAs(user);
            redirect.Should().BeEmpty();
            _provisioning.Verify(p => p.ResolveOrProvisionEmbeddedAsync(It.IsAny<IExternalUserData>(), "google"), Times.Once);
        }

        /// <summary>
        /// The app's own form uses the resolution that never asks for proof: it has no "Confirm it's you" page, so the
        /// hosted entry (which may ask) must never be the one it calls.
        /// </summary>
        [Fact]
        public async Task SocialGrant_UsesTheEmbeddedResolution_NeverTheHostedOne()
        {
            SetupCallback(ExternalUser());
            SetupTokenSuccess();
            ProvisioningAnswers(SsoProvisioningResult.From(
                SsoProvisioningOutcome.ExistingUser,
                new User { ItemId = "u-1", Active = true, IsVerified = true }));

            var result = await CreateSocial().AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().BeNullOrEmpty();
            _provisioning.Verify(p => p.ResolveOrProvisionEmbeddedAsync(It.IsAny<IExternalUserData>(), "google"), Times.Once);
            _provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>()), Times.Never);
            _provisioning.Verify(
                p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        }

        /// <summary>
        /// The "No account for this email yet" question is for IAM's hosted pages only. An app's own login form
        /// (the direct social grant) keeps creating the account straight away until it opts in.
        /// </summary>
        [Fact]
        public async Task SocialGrant_NewUser_IsStillCreatedWithoutAsking()
        {
            SetupCallback(ExternalUser());
            SetupTokenSuccess();
            ProvisioningAnswers(SsoProvisioningResult.From(
                SsoProvisioningOutcome.Provisioned,
                new User { ItemId = "u-new", Active = true, IsVerified = true }));

            var result = await CreateSocial().AuthenticateAsync(
                new TokenRequest { Code = "auth-code", State = "state-1" }, new IdentityConfiguration());

            result.Error.Should().BeNullOrEmpty();
            _provisioning.Verify(p => p.ResolveOrProvisionEmbeddedAsync(It.IsAny<IExternalUserData>(), "google"), Times.Once);
            _provisioning.Verify(p => p.PreviewAsync(It.IsAny<IExternalUserData>()), Times.Never);
            _provisioning.Verify(p => p.PreviewAsync(It.IsAny<IExternalUserData>(), It.IsAny<string?>()), Times.Never);
        }
    
        // ---------- Microsoft: linked identity on the app's own form ----------

        /// <summary>
        /// The shared resolution refused the email's account (a different Microsoft identity is pinned to it, or the
        /// token's xms_edov is false). The app's own form has no page to prove it on, so the sign-in is refused, never
        /// completed by the email alone.
        /// </summary>
        [Fact]
        public async Task SocialGrant_UnlinkedAccountForTheEmail_IsRefusedWithAccountLinkRequired()
        {
            SetupCallback(ExternalUser());
            ProvisioningAnswers(SsoProvisioningResult.From(
                SsoProvisioningOutcome.LinkRequired,
                new User { ItemId = "u-existing", Active = true, IsVerified = true }));

            var result = await CreateSocial().AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be(ExternalIdentityErrors.AccountLinkRequired);
            result.ErrorDescription.Should().Be(ExternalIdentityErrors.AccountLinkRequiredMessage);
            result.StatusCode.Should().Be(400);
            result.AccessToken.Should().BeNullOrEmpty();
            _tokenManager.Verify(t => t.ManageTokenAsync(
                It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>(), It.IsAny<StateInfo>()), Times.Never);
        }

        [Theory]
        [InlineData(ExternalIdentityErrors.MicrosoftTokenInvalid, ExternalIdentityErrors.MicrosoftTokenInvalidMessage)]
        [InlineData(ExternalIdentityErrors.MicrosoftDirectoryNotAllowed, ExternalIdentityErrors.MicrosoftDirectoryNotAllowedMessage)]
        public async Task SocialGrant_ProviderIdentityNotTrusted_IsReportedAsIs_BeforeAnyLookup(string code, string description)
        {
            _cache.Setup(c => c.GetStringValueAsync("state-1")).ReturnsAsync(ValidStateJson());
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);
            _provider.Setup(p => p.HandleSocialLoginCallback(It.IsAny<StateInfo>()))
                .ReturnsAsync(new SocialCallbackResult { ExternalUserData = new MicrosoftUserData(), ErrorCode = code, ErrorDescription = description });

            var result = await CreateSocial().AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be(code);
            result.ErrorDescription.Should().Be(description);
            result.StatusCode.Should().Be(400);
            _provisioning.Verify(p => p.ResolveOrProvisionEmbeddedAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>()), Times.Never);
        }
    
        [Theory]
        [InlineData(SsoLinkBlock.ProofRequired, ExternalIdentityErrors.AccountLinkRequiredMessage)]
        [InlineData(SsoLinkBlock.OtherIdentityConnected, ExternalIdentityErrors.AccountConnectedToOtherIdentityMessage)]
        [InlineData(SsoLinkBlock.EmailDomainNotVerified, ExternalIdentityErrors.EmailDomainNotVerifiedMessage)]
        public async Task SocialGrant_LinkRequired_KeepsItsErrorCode_AndSaysWhy(SsoLinkBlock reason, string description)
        {
            // An app's own form has no code page: the same error code apps already handle, with the reason in words.
            SetupCallback(ExternalUser());
            ProvisioningAnswers(SsoProvisioningResult.From(
                SsoProvisioningOutcome.LinkRequired,
                new User { ItemId = "u-existing", Active = true, IsVerified = true },
                reason));

            var result = await CreateSocial().AuthenticateAsync(Request(), new IdentityConfiguration());

            result.Error.Should().Be(ExternalIdentityErrors.AccountLinkRequired);
            result.ErrorDescription.Should().Be(description);
            result.StatusCode.Should().Be(400);
            result.AccessToken.Should().BeNullOrEmpty();
        }
    }
}
