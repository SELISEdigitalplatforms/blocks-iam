using System.Text.Json;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Oidc.Services;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Dtos;
using Authentication.DomainService.Shared.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth.Oidc
{
    /// <summary>
    /// A hosted Microsoft sign-in whose email belongs to an account not linked to the identity stops at "This email
    /// already has an account": nothing is linked, nobody is signed in, and the provider leg is spent.
    /// </summary>
    public class OidcCallbackHandlerAccountLinkTests
    {
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<ISsoUserProvisioningService> _provisioning = new();
        private readonly Mock<ISocialLogInServiceProvider> _social = new();
        private readonly Mock<ISsoAccountLinkService> _accountLinks = new();
        private readonly Mock<ISsoSignupConfirmationService> _signupConfirmations = new();
        private readonly User _owner = new() { ItemId = "u-owner", Email = "jane@acme.com", Active = true };

        public OidcCallbackHandlerAccountLinkTests()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>()))
                .ReturnsAsync(JsonSerializer.Serialize(new OidcSocialStateContext { OidcState = "oidc-state-1", Provider = "microsoft" }));
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:oidc-state-1"))
                .ReturnsAsync(JsonSerializer.Serialize(new OidcContext
                {
                    ClientId = "client-1",
                    RedirectUri = "https://app.test/cb",
                    State = "rp-state",
                    Scope = "openid",
                    TenantId = "tenant-1"
                }));
            _social.Setup(s => s.HandleSocialLoginCallback(It.IsAny<StateInfo>()))
                .ReturnsAsync(new SocialCallbackResult
                {
                    ExternalUserData = new MicrosoftUserData
                    {
                        Email = "jane@acme.com",
                        ExternalProviderUserId = "oid-1",
                        ExternalIssuer = "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0"
                    }
                });
            _accountLinks
                .Setup(a => a.PauseAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>(), It.IsAny<OidcContext>(), It.IsAny<User>()))
                .ReturnsAsync(new SsoAccountLinkPause { LinkId = "link-1", Secret = "secret-1", TenantId = "tenant-1" });
            _signupConfirmations.Setup(s => s.ShouldAskAsync(It.IsAny<OidcContext>())).ReturnsAsync(false);
        }

        private OidcCallbackHandler Create(bool withAccountLinks = true) => new(
            NullLogger<OidcCallbackHandler>.Instance,
            new Mock<IAuthenticationRepository>().Object,
            _cache.Object,
            _social.Object,
            _provisioning.Object,
            new FakeLoginPolicy(),
            _signupConfirmations.Object,
            withAccountLinks ? _accountLinks.Object : null);

        private void PreviewAnswers(SsoSignupPreview preview) =>
            _provisioning.Setup(p => p.PreviewAsync(It.IsAny<IExternalUserData>(), "microsoft")).ReturnsAsync(preview);

        [Fact]
        public async Task UnlinkedAccountForTheEmail_PausesForTheLink_WithoutSigningIn()
        {
            PreviewAnswers(new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.LinkRequired, ExistingUser = _owner });

            var result = await Create().HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeTrue();
            result.RequiresAccountLink.Should().BeTrue();
            result.AccountLinkId.Should().Be("link-1");
            result.AccountLinkSecret.Should().Be("secret-1");
            result.BlocksUserId.Should().BeNull();
            result.RequiresSignupConfirmation.Should().BeFalse();

            _accountLinks.Verify(a => a.PauseAsync(
                It.Is<IExternalUserData>(u => u.ExternalProviderUserId == "oid-1"),
                "microsoft",
                It.Is<OidcContext>(ctx => ctx.ClientId == "client-1"),
                _owner), Times.Once);
            _provisioning.Verify(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), It.IsAny<string>()), Times.Never);
            _cache.Verify(c => c.AddStringValueAsync("oidc_social_state_used:state-1", "1", It.IsAny<long>()), Times.Once);
            _cache.Verify(c => c.RemoveKeyAsync("oidc_context:oidc-state-1"), Times.Once);
        }

        [Fact]
        public async Task Microsoft_IsPreviewed_EvenWhenTheProjectDoesNotAskBeforeSignUp()
        {
            PreviewAnswers(new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.ExistingUser, ExistingUser = _owner });
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "microsoft"))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, _owner));

            var result = await Create().HandleCallbackAsync("code-1", "state-1");

            result.BlocksUserId.Should().Be("u-owner");
            _provisioning.Verify(p => p.PreviewAsync(It.IsAny<IExternalUserData>(), "microsoft"), Times.Once);
        }

        [Fact]
        public async Task AnUnlinkedAccountAppearingAfterThePreview_IsAlsoPausedForTheLink()
        {
            PreviewAnswers(new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.NewUser });
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "microsoft"))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.LinkRequired, _owner));

            var result = await Create().HandleCallbackAsync("code-1", "state-1");

            result.RequiresAccountLink.Should().BeTrue();
            result.BlocksUserId.Should().BeNull();
        }

        [Fact]
        public async Task WithoutTheLinkStep_TheSignInIsRefused_NeverCompletedByEmail()
        {
            PreviewAnswers(new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.LinkRequired, ExistingUser = _owner });

            var result = await Create(withAccountLinks: false).HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorCode.Should().Be(ExternalIdentityErrors.AccountLinkRequired);
            result.BlocksUserId.Should().BeNull();
        }

        [Theory]
        [InlineData(ExternalIdentityErrors.MicrosoftTokenInvalid)]
        [InlineData(ExternalIdentityErrors.MicrosoftDirectoryNotAllowed)]
        public async Task AnUntrustedProviderIdentity_IsReportedAsIs_NotAsAMissingEmail(string code)
        {
            _social.Setup(s => s.HandleSocialLoginCallback(It.IsAny<StateInfo>()))
                .ReturnsAsync(new SocialCallbackResult { ExternalUserData = new MicrosoftUserData(), ErrorCode = code, ErrorDescription = "why" });

            var result = await Create().HandleCallbackAsync("code-1", "state-1");

            result.IsSuccess.Should().BeFalse();
            result.ErrorCode.Should().Be(code);
            result.ErrorMessage.Should().Be("why");
            result.ClientId.Should().Be("client-1", "the person is sent back to the login page they started from");
            _provisioning.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task Google_IsNotPreviewed_WhenTheProjectDoesNotAsk()
        {
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>()))
                .ReturnsAsync(JsonSerializer.Serialize(new OidcSocialStateContext { OidcState = "oidc-state-1", Provider = "google" }));
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:oidc-state-1"))
                .ReturnsAsync(JsonSerializer.Serialize(new OidcContext { ClientId = "client-1", TenantId = "tenant-1" }));
            _social.Setup(s => s.HandleSocialLoginCallback(It.IsAny<StateInfo>()))
                .ReturnsAsync(new SocialCallbackResult { ExternalUserData = new BYOSsoUserData { Email = "g@x.com" } });
            _provisioning.Setup(p => p.ResolveOrProvisionAsync(It.IsAny<IExternalUserData>(), "google"))
                .ReturnsAsync(SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, new User { ItemId = "u-g", Active = true }));

            var result = await Create().HandleCallbackAsync("code-1", "state-1");

            result.BlocksUserId.Should().Be("u-g");
            _provisioning.Verify(p => p.PreviewAsync(It.IsAny<IExternalUserData>(), It.IsAny<string?>()), Times.Never);
        }
    }
}
