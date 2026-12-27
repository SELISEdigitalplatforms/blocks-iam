using Blocks.Genesis;
using FluentAssertions;
using FluentValidation.TestHelper;
using Iam.DomainService.Configurations;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Resources;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Moq;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.IamTests.Users
{
    public class CreateUserValidatorTests : IDisposable
    {
        private readonly Mock<IUserRepository> _userRepo = new();
        private readonly Mock<IIamConfigurationRepository> _configRepo = new();
        private readonly Mock<IResourceRepository> _resourceRepo = new();

        public CreateUserValidatorTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: "user-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));

            // Defaults: unique username/email, no blacklist, no password regex, single-org tenant.
            _userRepo.Setup(r => r.GetUserByUserNameOrgIdAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((User?)null!);
            _userRepo.Setup(r => r.CheckPasswordBlackListedAsync(It.IsAny<string>()))
                .ReturnsAsync(false);
            _configRepo.Setup(c => c.GetConfigurationAsync())
                .ReturnsAsync(new IamConfiguration { PasswordStrengthCheckerRegex = string.Empty });
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = false });
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private CreateUserValidator Create() =>
            new(_userRepo.Object, _configRepo.Object, _resourceRepo.Object, _emailPolicy.Object);

        private Mock<IEmailSignupPolicy> _emailPolicy = EmailPolicyStub.Blocking("mailinator.com");

        private static CreateUserRequest ValidRequest() => new()
        {
            Email = "valid.user@example.com"
        };

        [Fact]
        public async Task Valid_MinimalRequest_Passes()
        {
            var result = await Create().TestValidateAsync(ValidRequest());
            result.IsValid.Should().BeTrue();
        }

        [Fact]
        public async Task Email_Empty_Fails()
        {
            var req = ValidRequest();
            req.Email = "";
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.Email);
        }

        [Fact]
        public async Task Email_InvalidFormat_Fails()
        {
            var req = ValidRequest();
            req.Email = "not-an-email";
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.Email);
        }

        [Fact]
        public async Task Email_RefusedByTheGlobalCheck_FailsWithTheNeutralMessage()
        {
            var req = ValidRequest();
            req.Email = "someone@Inbox.Mailinator.com";
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.Email).WithErrorMessage(EmailDomainRules.BlockedEmailMessage);
        }

        [Fact]
        public async Task Email_OutsideTheTenantsDomains_FailsWithTheCompanyEmailMessage()
        {
            _emailPolicy = EmailPolicyStub.Refusing(EmailRefusal.NotInTenantDomains, "example.com");
            var result = await Create().TestValidateAsync(ValidRequest());
            result.ShouldHaveValidationErrorFor(x => x.Email).WithErrorMessage(EmailDomainRules.TenantOnlyDomainsMessage);
        }

        [Fact]
        public async Task Email_BlackListUnreachable_FailsTheRequest()
        {
            // An outage must never read as "not listed": the disposable address would get through.
            _emailPolicy.Setup(p => p.CheckAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<EmailCheckScope>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException());
            var act = () => Create().TestValidateAsync(ValidRequest());
            await act.Should().ThrowAsync<TimeoutException>();
        }

        [Fact]
        public async Task Email_AlreadyHasAnAccount_PassesValidation_SoTheServiceCanGrantTheOrganization()
        {
            // The validator deliberately carries no uniqueness rule. An email that already has an
            // account is not an error: UserManagementMutationService grants the requested
            // organization to that account. A validator can only reject, so rejecting here would
            // make the merge unreachable and send the caller back to creating a duplicate.
            _userRepo.Setup(r => r.GetUserByEmailAsync("valid.user@example.com"))
                .ReturnsAsync(new User { ItemId = "existing" });
            _userRepo.Setup(r => r.GetUserByUserNameOrgIdAsync("valid.user@example.com", It.IsAny<string>()))
                .ReturnsAsync(new User { ItemId = "existing" });

            var result = await Create().TestValidateAsync(ValidRequest());

            result.ShouldNotHaveValidationErrorFor(x => x.Email);
        }

        [Fact]
        public async Task FirstName_TooLong_Fails()
        {
            var req = ValidRequest();
            req.FirstName = new string('a', 151);
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.FirstName);
        }

        [Fact]
        public async Task LastName_TooLong_Fails()
        {
            var req = ValidRequest();
            req.LastName = new string('b', 151);
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.LastName);
        }

        [Fact]
        public async Task UserName_TooShort_Fails()
        {
            var req = ValidRequest();
            req.UserName = "abc";
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.UserName);
        }

        [Fact]
        public async Task UserName_AlreadyExists_Fails()
        {
            var req = ValidRequest();
            req.UserName = "existinguser";
            _userRepo.Setup(r => r.GetUserByUserNameOrgIdAsync("existinguser", It.IsAny<string>()))
                .ReturnsAsync(new User { ItemId = "u" });
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.UserName);
        }

        [Fact]
        public async Task PhoneNumber_WithoutPlus_Fails()
        {
            var req = ValidRequest();
            req.PhoneNumber = "8801700000000";
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.PhoneNumber);
        }

        [Fact]
        public async Task PhoneNumber_WithPlus_Passes()
        {
            var req = ValidRequest();
            req.PhoneNumber = "+8801700000000";
            var result = await Create().TestValidateAsync(req);
            result.ShouldNotHaveValidationErrorFor(x => x.PhoneNumber);
        }

        [Fact]
        public async Task MfaEnabled_WithNoneMfaType_Fails()
        {
            var req = ValidRequest();
            req.MfaEnabled = true;
            req.UserMfaType = UserMfaType.None;
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.UserMfaType);
        }

        [Theory]
        [InlineData("weak")]
        [InlineData("alllowercase123")] // no uppercase letter
        public async Task Password_Weak_FailsAgainstTenantRegex(string password)
        {
            _configRepo.Setup(c => c.GetConfigurationAsync())
                .ReturnsAsync(new IamConfiguration { PasswordStrengthCheckerRegex = "^(?=.*[A-Z])(?=.*\\d).{8,}$" });
            var req = ValidRequest();
            req.Password = password;
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.Password);
        }

        [Fact]
        public async Task Password_Blacklisted_Fails()
        {
            _userRepo.Setup(r => r.CheckPasswordBlackListedAsync("Password1!"))
                .ReturnsAsync(true);
            var req = ValidRequest();
            req.Password = "Password1!";
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.Password);
        }

        [Fact]
        public async Task Password_BlacklistLookupFails_PropagatesInsteadOfAllowing()
        {
            // Fail closed. If the root database cannot be reached the validator must not decide the
            // password is fine; the exception has to escape and fail the request. This runs the real
            // validator, so it would fail if the lookup were ever wrapped in a catch.
            _userRepo.Setup(r => r.CheckPasswordBlackListedAsync(It.IsAny<string>()))
                .ThrowsAsync(new TimeoutException("root database unreachable"));
            var req = ValidRequest();
            req.Password = "Password1!";

            var act = async () => await Create().ValidateAsync(req);

            await act.Should().ThrowAsync<TimeoutException>();
        }

        [Fact]
        public async Task MultiOrgEnabled_NonExistingOrg_Fails()
        {
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-x")).ReturnsAsync((Organization?)null!);
            var req = ValidRequest();
            req.OrganizationId = "org-x";
            var result = await Create().TestValidateAsync(req);
            result.ShouldHaveValidationErrorFor(x => x.OrganizationId);
        }

        [Fact]
        public async Task MultiOrgEnabled_DefaultOrg_Passes()
        {
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            var req = ValidRequest();
            req.OrganizationId = "default";
            var result = await Create().TestValidateAsync(req);
            result.ShouldNotHaveValidationErrorFor(x => x.OrganizationId);
        }

        [Fact]
        public async Task MultiOrgEnabled_ExistingOrg_Passes()
        {
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-1"))
                .ReturnsAsync(new Organization { ItemId = "org-1", Name = "Org One" });
            var req = ValidRequest();
            req.OrganizationId = "org-1";
            var result = await Create().TestValidateAsync(req);
            result.ShouldNotHaveValidationErrorFor(x => x.OrganizationId);
        }
    }
}

