using Authentication.DomainService.Authentication.LoginPolicies;
using XUnitTest.TestSupport;
using System.Text.Json;
using Iam.DomainService.Utilities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Oidc.Services;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Dtos;
using Authentication.DomainService.Shared.Services;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth.Oidc
{
    public class OidcCallbackHandlerTests
    {
        private static OidcCallbackHandler Create(
            out Mock<IAuthenticationRepository> authRepo,
            out Mock<ICacheClient> cache,
            out Mock<ISsoUserProvisioningService> provisioning,
            out Mock<ISocialLogInServiceProvider> socialProvider,
            FakeLoginPolicy? loginPolicy = null)
        {
            authRepo = new Mock<IAuthenticationRepository>();
            cache = new Mock<ICacheClient>();
            provisioning = new Mock<ISsoUserProvisioningService>();
            socialProvider = new Mock<ISocialLogInServiceProvider>();

            return new OidcCallbackHandler(
                NullLogger<OidcCallbackHandler>.Instance,
                authRepo.Object, cache.Object, socialProvider.Object, provisioning.Object, loginPolicy ?? new FakeLoginPolicy());
        }

        private static string SocialStateJson(string oidcState = "oidc-state-1", string provider = "google")
            => JsonSerializer.Serialize(new OidcSocialStateContext { OidcState = oidcState, Provider = provider });

        private static string ContextJson(string? tenantId = null)
            => JsonSerializer.Serialize(new OidcContext
            {
                ClientId = "client-1",
                RedirectUri = "https://redirect.com",
                State = "state-1",
                Scope = "openid",
                Nonce = "nonce-1",
                CodeChallenge = "challenge",
                CodeChallengeMethod = "S256",
                TenantId = tenantId
            });

        /// <summary>
        /// Drives the handler as far as the provisioning call, with the given result waiting there.
        /// </summary>
        private static OidcCallbackHandler ArrangeUpToProvisioning(
            SsoProvisioningResult provisioningResult,
            out Mock<ICacheClient> cache,
            out Mock<ISsoUserProvisioningService> provisioning,
            string? tenantId = null)
        {
            var handler = Create(out _, out cache, out provisioning, out var social);

            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(SocialStateJson());
            cache.Setup(c => c.GetStringValueAsync("oidc_context:oidc-state-1")).ReturnsAsync(ContextJson(tenantId));

            social.Setup(s => s.HandleSocialLoginCallback(It.IsAny<StateInfo>()))
                .ReturnsAsync(new SocialCallbackResult
                {
                    ExternalUserData = new BYOSsoUserData { Email = "u@example.com", FirstName = "U", LastName = "S" }
                });

            provisioning
                .Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>()))
                .ReturnsAsync(provisioningResult);

            return handler;
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsError_WhenStateNotInCache()
        {
            var handler = Create(out _, out var cache, out _, out _);
            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorMessage.Should().Contain("Invalid or expired OIDC state");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsStateAlreadyUsed_WhenCallbackIsOpenedAgain()
        {
            var handler = Create(out _, out var cache, out _, out _);
            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
            cache.Setup(c => c.GetStringValueAsync("oidc_social_state_used:state-1")).ReturnsAsync("1");

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorCode.Should().Be("state_already_used");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsInvalidState_WhenStateUnknown()
        {
            var handler = Create(out _, out var cache, out _, out _);
            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.ErrorCode.Should().Be("invalid_state");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsError_WhenOidcStateNull()
        {
            var handler = Create(out _, out var cache, out _, out _);
            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(SocialStateJson(oidcState: ""));

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorMessage.Should().Contain("Invalid OIDC context");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsError_WhenProviderMissing()
        {
            var handler = Create(out _, out var cache, out _, out _);
            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(SocialStateJson(provider: ""));

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorMessage.Should().Contain("Provider not found");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsError_WhenOidcContextMissing()
        {
            var handler = Create(out _, out var cache, out _, out _);
            cache.SetupSequence(c => c.GetStringValueAsync(It.IsAny<string>()))
                .ReturnsAsync(SocialStateJson())
                .ReturnsAsync((string?)null);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorMessage.Should().Contain("OIDC flow expired");
            result.ErrorCode.Should().Be("oidc_flow_expired");
            // Nothing was recovered, so there is no login page to send the browser back to.
            result.ClientId.Should().BeNull();
        }

        [Fact]
        public async Task HandleCallbackAsync_RefusedByLoginPolicy_FailsBeforeTheCodeExchange()
        {
            var policy = new FakeLoginPolicy
            {
                Decide = (_, _, _, _) => LoginPolicyDecision.Denied("This sign-in provider is not available for this application.")
            };
            var handler = Create(out _, out var cache, out var provisioning, out var social, policy);
            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(SocialStateJson());
            cache.Setup(c => c.GetStringValueAsync("oidc_context:oidc-state-1")).ReturnsAsync(ContextJson());

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorCode.Should().Be(LoginPolicyRules.Error);
            result.ClientId.Should().Be("client-1");
            policy.Checks.Should().Equal((LoginChannel.Oidc, LoginMethods.Social));
            social.Verify(s => s.HandleSocialLoginCallback(It.IsAny<StateInfo>()), Times.Never);
            provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsError_WhenExternalUserMissingEmail()
        {
            var handler = Create(out _, out var cache, out _, out var social);
            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(SocialStateJson());
            cache.Setup(c => c.GetStringValueAsync("oidc_context:oidc-state-1")).ReturnsAsync(ContextJson());
            social.Setup(s => s.HandleSocialLoginCallback(It.IsAny<StateInfo>()))
                .ReturnsAsync(new SocialCallbackResult { ExternalUserData = new BYOSsoUserData() });

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorMessage.Should().Contain("did not return a valid user email");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsSuccess_AndCleansUpCache_WhenExistingUser()
        {
            var existing = new User { ItemId = "existing-user", Email = "u@example.com", Active = true };
            var handler = ArrangeUpToProvisioning(
                SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, existing),
                out var cache,
                out _);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeTrue();
            result.IsOidcFlow.Should().BeTrue();
            result.BlocksUserId.Should().Be("existing-user");
            result.ClientId.Should().Be("client-1");
            result.RedirectUri.Should().Be("https://redirect.com");
            result.Scope.Should().Be("openid");
            result.Nonce.Should().Be("nonce-1");
            cache.Verify(c => c.RemoveKeyAsync(It.IsAny<string>()), Times.Exactly(2));
            cache.Verify(c => c.AddStringValueAsync(
                "oidc_social_state_used:state-1", "1", IdpConstants.OidcSocialStateUsedCacheTtlSeconds), Times.Once);
        }

        [Fact]
        public async Task HandleCallbackAsync_ExchangesTheCode_WithTheRedirectUriCheckedAtStart()
        {
            var handler = Create(out _, out var cache, out var provisioning, out var social);
            var socialState = JsonSerializer.Serialize(new OidcSocialStateContext
            {
                OidcState = "oidc-state-1", Provider = "google", ProviderRedirectUri = "https://iam/checked"
            });
            var context = JsonSerializer.Serialize(new OidcContext
            {
                ClientId = "client-1", RedirectUri = "https://redirect.com", ProviderRedirectUri = "https://request/raw"
            });
            cache.Setup(c => c.GetStringValueAsync("oidc_social_state:state-1")).ReturnsAsync(socialState);
            cache.Setup(c => c.GetStringValueAsync("oidc_context:oidc-state-1")).ReturnsAsync(context);
            StateInfo? sent = null;
            social.Setup(s => s.HandleSocialLoginCallback(It.IsAny<StateInfo>()))
                .Callback<StateInfo>(s => sent = s)
                .ReturnsAsync(new SocialCallbackResult { ExternalUserData = new BYOSsoUserData { Email = "u@example.com" } });
            provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>()))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, new User { ItemId = "u1", Active = true }));

            await handler.HandleCallbackAsync("code-1", "state-1");

            sent!.RedirectUri.Should().Be("https://iam/checked");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsSuccess_WhenUserProvisioned()
        {
            var created = new User { ItemId = "new-user", Email = "u@example.com", Active = true };
            var handler = ArrangeUpToProvisioning(
                SsoProvisioningResult.From(SsoProvisioningOutcome.Provisioned, created),
                out _,
                out var provisioning);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeTrue();
            result.BlocksUserId.Should().Be("new-user");
            provisioning.Verify(
                p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "google"),
                Times.Once);
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsError_WhenSsoSignupDisabled()
        {
            var handler = ArrangeUpToProvisioning(
                SsoProvisioningResult.From(SsoProvisioningOutcome.SignupDisabled),
                out _,
                out _);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorMessage.Should().Contain("No account exists");
            result.ErrorCode.Should().Be("signup_disabled");
            // The refusal carries the original request so the controller can return the user to
            // the login page instead of leaving them on an error body.
            result.ClientId.Should().Be("client-1");
            result.RedirectUri.Should().Be("https://redirect.com");
            result.OriginalState.Should().Be("state-1");
        }

        [Fact]
        public async Task C8_HandleCallbackAsync_ReturnsSignupOrganizationUnavailable_WhenAutoJoinTargetIsUnavailable()
        {
            var handler = ArrangeUpToProvisioning(
                SsoProvisioningResult.From(SsoProvisioningOutcome.OrganizationUnavailable),
                out _,
                out _);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorCode.Should().Be("signup_organization_unavailable");
            result.ErrorMessage.Should().Be("This project's organization isn't available right now. Contact your administrator.");
            // Same redirect-back shape as signup_disabled, so the login page shows the sentence in its dialog.
            result.ClientId.Should().Be("client-1");
            result.RedirectUri.Should().Be("https://redirect.com");
            result.OriginalState.Should().Be("state-1");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsError_WhenProvisioningFails()
        {
            var handler = ArrangeUpToProvisioning(
                SsoProvisioningResult.From(SsoProvisioningOutcome.Failed),
                out _,
                out _);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorMessage.Should().Contain("Failed to create user account");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsError_WhenUserInactive()
        {
            var inactive = new User { ItemId = "u1", Email = "u@example.com", Active = false };
            var handler = ArrangeUpToProvisioning(
                SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, inactive),
                out _,
                out _);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorMessage.Should().Contain("not active");
        }

        [Fact]
        public async Task HandleCallbackAsync_DefaultsTenantId_ToDefault()
        {
            var existing = new User { ItemId = "u1", Email = "u@example.com", Active = true };
            var handler = ArrangeUpToProvisioning(
                SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, existing),
                out _,
                out _,
                tenantId: "");

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.TenantId.Should().Be("default");
        }

        [Fact]
        public async Task HandleCallbackAsync_ReturnsError_OnUnexpectedException()
        {
            var handler = Create(out _, out var cache, out _, out _);
            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ThrowsAsync(new Exception("boom"));

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorMessage.Should().Contain("error occurred");
        }

        // ---------- Asking before creating an account ----------

        private static OidcCallbackHandler ArrangeWithConfirmation(
            bool asks,
            SsoSignupPreview preview,
            out Mock<ICacheClient> cache,
            out Mock<ISsoUserProvisioningService> provisioning,
            out Mock<ISsoSignupConfirmationService> confirmations)
        {
            var authRepo = new Mock<IAuthenticationRepository>();
            var social = new Mock<ISocialLogInServiceProvider>();
            cache = new Mock<ICacheClient>();
            provisioning = new Mock<ISsoUserProvisioningService>();
            confirmations = new Mock<ISsoSignupConfirmationService>();

            cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync(SocialStateJson());
            cache.Setup(c => c.GetStringValueAsync("oidc_context:oidc-state-1")).ReturnsAsync(ContextJson("tenant-1"));
            social.Setup(s => s.HandleSocialLoginCallback(It.IsAny<StateInfo>()))
                .ReturnsAsync(new SocialCallbackResult
                {
                    ExternalUserData = new BYOSsoUserData { Email = "u@example.com", FirstName = "U", LastName = "S" }
                });

            provisioning.Setup(p => p.PreviewAsync(It.IsAny<IExternalUserData>(), It.IsAny<string?>())).ReturnsAsync(preview);
            provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>()))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.Provisioned, new User { ItemId = "u-new", Active = true }));

            confirmations.Setup(c => c.ShouldAskAsync(It.IsAny<OidcContext>())).ReturnsAsync(asks);
            confirmations
                .Setup(c => c.PauseAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<OidcContext>(), It.IsAny<SsoSignupPreview>()))
                .ReturnsAsync(new SsoSignupPause { ConfirmationId = "confirmation-1", Secret = "secret-1", TenantId = "tenant-1" });

            return new OidcCallbackHandler(
                NullLogger<OidcCallbackHandler>.Instance,
                authRepo.Object, cache.Object, social.Object, provisioning.Object, new FakeLoginPolicy(), confirmations.Object);
        }

        [Fact]
        public async Task HandleCallbackAsync_NoAccount_ProjectAsks_PausesWithoutWritingAnything()
        {
            var preview = new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.NewUser, CreatesOrganization = true };
            var handler = ArrangeWithConfirmation(asks: true, preview, out var cache, out var provisioning, out var confirmations);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeTrue();
            result.RequiresSignupConfirmation.Should().BeTrue();
            result.SignupConfirmationId.Should().Be("confirmation-1");
            result.SignupConfirmationSecret.Should().Be("secret-1");
            result.TenantId.Should().Be("tenant-1");
            result.BlocksUserId.Should().BeNull();

            provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>()), Times.Never);
            confirmations.Verify(c => c.PauseAsync(
                It.Is<IExternalUserData>(u => u.Email == "u@example.com"),
                "google",
                It.Is<OidcContext>(ctx => ctx.ClientId == "client-1" && ctx.State == "state-1"),
                preview), Times.Once);

            // The provider leg is finished either way: its state is spent and the request now lives in the pause.
            cache.Verify(c => c.AddStringValueAsync("oidc_social_state_used:state-1", "1", It.IsAny<long>()), Times.Once);
            cache.Verify(c => c.RemoveKeyAsync("oidc_social_state:state-1"), Times.Once);
            cache.Verify(c => c.RemoveKeyAsync("oidc_context:oidc-state-1"), Times.Once);
        }

        [Fact]
        public async Task HandleCallbackAsync_NoAccount_ProjectDoesNotAsk_CreatesTheAccountAsBefore()
        {
            var handler = ArrangeWithConfirmation(
                asks: false, new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.NewUser },
                out _, out var provisioning, out var confirmations);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.RequiresSignupConfirmation.Should().BeFalse();
            result.BlocksUserId.Should().Be("u-new");
            provisioning.Verify(p => p.PreviewAsync(It.IsAny<IExternalUserData>(), It.IsAny<string?>()), Times.Never);
            provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "google"), Times.Once);
            confirmations.Verify(c => c.PauseAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<OidcContext>(), It.IsAny<SsoSignupPreview>()), Times.Never);
        }

        /// <summary>
        /// Only "would create an account" pauses. An existing account, sign-up switched off, an unavailable
        /// auto-join target or a failed lookup all go on exactly as before, with their own answers.
        /// </summary>
        [Theory]
        [InlineData(SsoSignupPreviewOutcome.ExistingUser)]
        [InlineData(SsoSignupPreviewOutcome.SignupDisabled)]
        [InlineData(SsoSignupPreviewOutcome.OrganizationUnavailable)]
        [InlineData(SsoSignupPreviewOutcome.Failed)]
        public async Task HandleCallbackAsync_ProjectAsks_ButNothingWouldBeCreated_GoesOnAsBefore(SsoSignupPreviewOutcome outcome)
        {
            var handler = ArrangeWithConfirmation(
                asks: true, new SsoSignupPreview { Outcome = outcome },
                out _, out var provisioning, out var confirmations);

            var result = await handler.HandleCallbackAsync("code-1", "state-1");

            result.RequiresSignupConfirmation.Should().BeFalse();
            provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "google"), Times.Once);
            confirmations.Verify(c => c.PauseAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<OidcContext>(), It.IsAny<SsoSignupPreview>()), Times.Never);
        }
    }
}
