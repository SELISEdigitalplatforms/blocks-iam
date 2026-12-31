using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Users.ResponseModel;
using Moq;

namespace XUnitTest.IamTests.Accounts
{
    /// <summary>Spec #822 §6 Settings: <c>allowEmailOtp</c> on <c>iam/login-policy</c> (H1, H2, C16, D9).</summary>
    public class LoginPolicyEmailOtpSettingsTests
    {
        private readonly Mock<IIdentityAccessManagementRepository> _repo = new();

        private LoginPolicySettingsService Create() => new(_repo.Object);

        [Fact]
        public async Task H1_Get_NeverSaved_AllowEmailOtpIsFalse_TheFourSwitchesOn()
        {
            _repo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration());

            var policy = (await Create().GetAsync()).LoginPolicy;

            policy.AllowEmailOtp.Should().BeFalse();
            policy.AllowEmbedded.Should().BeTrue();
            policy.AllowOidc.Should().BeTrue();
            policy.AllowPassword.Should().BeTrue();
            policy.AllowSocial.Should().BeTrue();
        }

        [Fact]
        public async Task Get_ReturnsTheStoredSwitch_AndTheStoredPolicy()
        {
            _repo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration
            {
                IsEmailOtpSignInEnabled = true,
                LoginPolicy = new TenantLoginPolicy { AllowSocial = false }
            });

            var policy = (await Create().GetAsync()).LoginPolicy;

            policy.AllowEmailOtp.Should().BeTrue();
            policy.AllowSocial.Should().BeFalse();
        }

        [Fact]
        public async Task Get_NoConfiguration_IsEverythingOnAndOtpOff()
        {
            _repo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync((IamTenantConfiguration)null!);

            (await Create().GetAsync()).LoginPolicy.Should().BeEquivalentTo(new LoginPolicyModel());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task H2_Save_WithAllowEmailOtp_StoresItWithThePolicy_InOneWrite(bool allow)
        {
            var result = await Create().SaveAsync(new SaveLoginPolicyRequest { AllowSocial = false, AllowEmailOtp = allow });

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.SaveLoginPolicyAsync(
                It.Is<TenantLoginPolicy>(p => p.AllowEmbedded && p.AllowOidc && p.AllowPassword && !p.AllowSocial),
                allow,
                It.IsAny<string?>()), Times.Once);
            _repo.Verify(r => r.SaveLoginPolicyAsync(It.IsAny<TenantLoginPolicy>(), It.IsAny<string?>()), Times.Never);
        }

        [Fact]
        public async Task C16_Save_WithoutAllowEmailOtp_KeepsTheStoredValue()
        {
            var result = await Create().SaveAsync(new SaveLoginPolicyRequest { AllowEmbedded = false });

            result.IsSuccess.Should().BeTrue();
            _repo.Verify(r => r.SaveLoginPolicyAsync(It.Is<TenantLoginPolicy>(p => !p.AllowEmbedded && p.AllowOidc), It.IsAny<string?>()), Times.Once);
            _repo.Verify(r => r.SaveLoginPolicyAsync(It.IsAny<TenantLoginPolicy>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        }

        [Fact]
        public async Task D9_EmailOtpDoesNotCountAsTheMethodThatMustStayOn()
        {
            var result = await Create().SaveAsync(new SaveLoginPolicyRequest { AllowPassword = false, AllowSocial = false, AllowEmailOtp = true });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey(LoginPolicySettingsService.LocksEveryoneError);
            _repo.Verify(r => r.SaveLoginPolicyAsync(It.IsAny<TenantLoginPolicy>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        }

        [Fact]
        public async Task Save_NullRequest_Throws()
        {
            await FluentActions.Awaiting(() => Create().SaveAsync((SaveLoginPolicyRequest)null!)).Should().ThrowAsync<ArgumentNullException>();
        }

        [Fact]
        public void Request_DefaultsMatchTheSharedPolicy()
        {
            new SaveLoginPolicyRequest().ToTenantLoginPolicy().Should().BeEquivalentTo(new TenantLoginPolicy());
            new SaveLoginPolicyRequest().AllowEmailOtp.Should().BeNull();
            LoginPolicyModel.From(null, false).Should().BeEquivalentTo(new LoginPolicyModel());
        }
    }
}
