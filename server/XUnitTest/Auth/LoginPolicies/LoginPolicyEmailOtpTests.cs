using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Resources;
using Iam.DomainService.Shared.Entities;
using Moq;

namespace XUnitTest.Auth.LoginPolicies
{
    /// <summary>
    /// Spec #822 H15 and §5 "no additional database reads": <c>signIn.embedded.emailOtp</c> is true only when embedded
    /// login and email code sign-in are both on and the tenant is not root, from the one configuration read.
    /// </summary>
    public sealed class LoginPolicyEmailOtpTests : IDisposable
    {
        private const string TenantId = "tenant-1";
        private readonly Mock<IResourceRepository> _resources = new();
        private readonly Mock<IAuthenticationRepository> _auth = new();
        private readonly Mock<ITenants> _tenants = new();

        public LoginPolicyEmailOtpTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TenantId, roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: null,
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: null, applicationDomain: "test"));
            Root(false);
            _auth.Setup(a => a.GetIdentityProvidersAsync()).ReturnsAsync([]);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private void Root(bool isRoot) =>
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(new Tenant
            {
                TenantId = TenantId,
                IsRootTenant = isRoot,
                DbConnectionString = string.Empty,
                JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow }
            });

        private void Configure(bool signIn, bool embedded = true, bool signUp = false) =>
            _resources.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration
            {
                IsEmailOtpSignInEnabled = signIn,
                IsEmailOtpSignUpEnabled = signUp,
                LoginPolicy = new TenantLoginPolicy { AllowEmbedded = embedded }
            });

        private Task<LoginOptionsByPlace> OptionsAsync() => new LoginPolicyService(_resources.Object, _auth.Object, _tenants.Object).GetOptionsByPlaceAsync(null);

        [Fact]
        public async Task H15_EmbeddedAndSignInOn_IsTrue_FromOneConfigurationRead()
        {
            Configure(signIn: true);

            (await OptionsAsync()).EmbeddedEmailOtp.Should().BeTrue();
            _resources.Verify(r => r.GetTenantConfigurationAsync(), Times.Once);
        }

        [Theory]
        [InlineData(false, true, true)]
        [InlineData(true, false, false)]
        [InlineData(false, false, true)]
        public async Task SignInOffOrEmbeddedOff_IsFalse_SignUpAloneDoesNotCount(bool signIn, bool embedded, bool signUp)
        {
            Configure(signIn, embedded, signUp);

            (await OptionsAsync()).EmbeddedEmailOtp.Should().BeFalse();
        }

        [Fact]
        public async Task D10_RootTenant_IsFalse()
        {
            Root(true);
            Configure(signIn: true);

            (await OptionsAsync()).EmbeddedEmailOtp.Should().BeFalse();
        }

        [Fact]
        public async Task NoConfiguration_IsFalse()
        {
            _resources.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync((IamTenantConfiguration)null!);

            (await OptionsAsync()).EmbeddedEmailOtp.Should().BeFalse();
        }

        [Fact]
        public void Rules_EmailOtpSignInOffered()
        {
            LoginPolicyRules.EmailOtpSignInOffered(null, true).Should().BeTrue();
            LoginPolicyRules.EmailOtpSignInOffered(new TenantLoginPolicy { AllowEmbedded = false }, true).Should().BeFalse();
            LoginPolicyRules.EmailOtpSignInOffered(new TenantLoginPolicy(), false).Should().BeFalse();
        }
    }
}
