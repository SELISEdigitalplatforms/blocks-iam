using Authentication.DomainService.Oidc.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Batch;
using Iam.DomainService.Utilities;
using Mfa.DomainService.Entities;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace XUnitTest.Auth.Oidc
{
    /// <summary>
    /// The account-link email code goes out in the AccountVerification template when the tenant has it (as the mail
    /// service would pick it), and in the tenant's MFA template otherwise, so the code always arrives.
    /// </summary>
    public class AccountVerificationCodeSenderTests
    {
        private const string TenantId = "tenant-1";
        private const string Template = "AccountVerification";

        private readonly Mock<IEmailCodeSender> _templated = new();
        private readonly Mock<IOtpServiceFactory> _otpFactory = new();
        private readonly Mock<IOtpService> _mfaTemplated = new();
        private readonly Mock<IBatchMailTemplateRepository> _templates = new();
        private readonly OtpGenerationResponse _sent = new() { IsSuccess = true, MfaId = "code-1" };

        public AccountVerificationCodeSenderTests()
        {
            BlocksContext.IsTestMode = true;
            SetTenant(TenantId);
            _otpFactory.Setup(f => f.GetOTPService(UserMfaType.Email)).Returns(_mfaTemplated.Object);
            _templated.Setup(s => s.GenerateWithTemplateAsync(It.IsAny<UserInfo>(), Template)).ReturnsAsync(_sent);
            _mfaTemplated.Setup(s => s.GenerateAsync(It.IsAny<UserInfo>(), null)).ReturnsAsync(_sent);
        }

        private static void SetTenant(string? tenantId) =>
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: tenantId, roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://iam.test/api/oidc", organizationId: null,
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: tenantId, impersonationSessionId: null, applicationDomain: "iam.test"));

        private AccountVerificationCodeSender Create() =>
            new(_templated.Object, _otpFactory.Object, _templates.Object, NullLogger<AccountVerificationCodeSender>.Instance);

        private static UserInfo Recipient(string? language = "en-US") => new() { ItemId = "u-1", Email = "jane@acme.com", Language = language };

        private void TenantHas(params BatchMailTemplate[] templates) =>
            _templates.Setup(r => r.GetAsync(TenantId, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()))
                .ReturnsAsync(templates.ToList());

        private void VerifySentInTheTemplate() =>
            _templated.Verify(s => s.GenerateWithTemplateAsync(It.Is<UserInfo>(u => u.Email == "jane@acme.com"), Template), Times.Once);

        private void VerifySentInTheMfaTemplate()
        {
            _mfaTemplated.Verify(s => s.GenerateAsync(It.Is<UserInfo>(u => u.Email == "jane@acme.com"), null), Times.Once);
            _templated.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task TenantWithTheTemplate_SendsTheCodeInIt()
        {
            TenantHas(new BatchMailTemplate(Template, "en-US", "default"));

            var result = await Create().SendAsync(Recipient());

            result.Should().BeSameAs(_sent);
            VerifySentInTheTemplate();
            _mfaTemplated.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task AsksForTheTemplate_InTheRecipientsLanguage_AndTheMailServicesFallbackLanguage()
        {
            TenantHas();

            await Create().SendAsync(Recipient("de-DE"));

            _templates.Verify(r => r.GetAsync(
                TenantId,
                It.Is<IReadOnlyCollection<string>>(n => n.SequenceEqual(new[] { Template })),
                It.Is<IReadOnlyCollection<string>>(l => l.SequenceEqual(new[] { "de-DE", "en-US" }))), Times.Once);
        }

        [Fact]
        public async Task TemplateOnlyInEnglish_StillUsedForAnotherLanguage_AsTheMailServiceFallsBackToEnglish()
        {
            TenantHas(new BatchMailTemplate(Template, "en-US", "default"));

            await Create().SendAsync(Recipient("de-DE"));

            VerifySentInTheTemplate();
        }

        [Fact]
        public async Task TenantWithoutTheTemplate_SendsTheCodeInTheMfaTemplate()
        {
            TenantHas();

            var result = await Create().SendAsync(Recipient());

            result.Should().BeSameAs(_sent);
            VerifySentInTheMfaTemplate();
        }

        [Fact]
        public async Task TemplateOnlyForAnotherOrganization_IsNotOneTheMailServiceWouldUse()
        {
            TenantHas(new BatchMailTemplate(Template, "en-US", "org-a"));

            await Create().SendAsync(Recipient());

            VerifySentInTheMfaTemplate();
        }

        [Fact]
        public async Task TemplateOnlyInAnotherLanguage_IsNotUsed()
        {
            TenantHas(new BatchMailTemplate(Template, "fr-FR", "default"));

            await Create().SendAsync(Recipient("de-DE"));

            VerifySentInTheMfaTemplate();
        }

        [Fact]
        public async Task TemplatesUnreadable_SendsTheCodeInTheMfaTemplate()
        {
            _templates.Setup(r => r.GetAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()))
                .ThrowsAsync(new TimeoutException("mongo"));

            await Create().SendAsync(Recipient());

            VerifySentInTheMfaTemplate();
        }

        [Fact]
        public async Task NoTenant_SendsTheCodeInTheMfaTemplate_WithoutLookingForTheTemplate()
        {
            SetTenant(null);

            await Create().SendAsync(Recipient());

            VerifySentInTheMfaTemplate();
            _templates.VerifyNoOtherCalls();
        }

        [Fact]
        public void TheTemplateName_IsTheOneTheBackfillScriptAdds()
        {
            IdpConstants.AccountVerificationMailTemplate.Should().Be(Template);
        }
    }
}
