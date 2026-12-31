using Blocks.CaptchaDriver;
using Blocks.Genesis;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Iam.DomainService.Accounts;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using SignupUserRequest = Iam.DomainService.Accounts.SignupUserRequest;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Iam.DomainService.GrantExistence;
using XUnitTest.IamTests.Users;
using XUnitTest.TestDoubles;
using MongoDB.Driver;
using XUnitTest.IamTests.Accounts.TestHelpers;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.IamTests.Accounts.Services
{
    public partial class AccountServiceTests : IDisposable
    {
        private readonly Mock<ILogger<AccountService>> _loggerMock = new();
        private readonly Mock<IIdentityAccessManagementRepository> _repositoryMock = new();
        private readonly Mock<IIdentityAccessManagementService> _iamServiceMock = new();
        private readonly Mock<ICacheClient> _cacheClientMock = new();
        private readonly Mock<ITenants> _tenantsMock = new();
        private readonly Mock<IValidator<BaseAccountRequest>> _accountValidatorMock = new();
        private readonly Mock<IValidator<ChangePasswordRequest>> _changePasswordValidatorMock = new();
        private readonly Mock<IValidator<RecoveryUserRequest>> _recoverValidatorMock = new();
        private readonly Mock<IUserManagementMutationService> _userMutationMock = new();
        private readonly Mock<IResourceMutationService> _resourceMutationMock = new();
        private readonly Mock<ICaptchaService> _captchaServiceMock = new();
        private readonly Mock<IUserActivityDispatcher> _userActivityDispatcherMock = new();
        private readonly Mock<IOrganizationNameResolver> _organizationNameResolverMock = new();
        // The real placement resolver over a mocked repository, so these tests cover the decision table end to end.
        private readonly Mock<IResourceRepository> _resourceRepositoryMock = new();
        // TestDataBuilder.CreateTenantConfiguration's sign-up defaults.
        private static readonly string[] SignupDefaultRoles = ["user"];
        private static readonly string[] SignupDefaultPermissions = ["perm.read"];
        // The real validator, not a mock: these tests are partly about which payloads the
        // anonymous signup surface actually accepts.
        private readonly SignupOrganizationValidator _signupOrganizationValidator = new();

        public AccountServiceTests()
        {
            TestDataBuilder.InstallBlocksContext();
            SetupDefaultMocks();
        }

        public void Dispose()
        {
            TestDataBuilder.ResetBlocksContext();
        }

        private void SetupDefaultMocks()
        {
            _tenantsMock.Setup(t => t.GetTenantByID(It.IsAny<string>()))
                .Returns(new Tenant
                {
                    DbConnectionString = "x",
                    TenantSalt = TestDataBuilder.DefaultSalt,
                    JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow }
                });

            _iamServiceMock.Setup(s => s.HashPassword(It.IsAny<string>(), It.IsAny<string?>()))
                .Returns((string p, string? _) => "h:" + p);
            _iamServiceMock.Setup(s => s.VerifyPassword(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
                .Returns((string p, string stored, string? _) => stored == "h:" + p);

            _cacheClientMock.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);
            _cacheClientMock.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()))
                .ReturnsAsync(true);
            _cacheClientMock.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string?)"user-1");
            _cacheClientMock.Setup(c => c.KeyExistsAsync(It.IsAny<string>())).ReturnsAsync(false);

            // Default user-lookup: nothing exists; specific tests override.
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _repositoryMock.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _repositoryMock.Setup(r => r.TryConsumeUserKeyMapAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
                .ReturnsAsync(true);

            // By default, signup test path consults the captcha configuration collection.
            // Returning an empty (disabled) collection disables captcha checks.
            // Signup now reads the active configuration through the driver rather than the
            // defunct CaptchaConfigurations collection. Null means "no captcha configured", which
            // is what these tests assumed the empty collection meant.
            _captchaConfigurationServiceMock.Setup(c => c.GetCaptchaConfigurationAsync())
                .ReturnsAsync((CaptchaConfiguration?)null);
        }

        private readonly Mock<ICaptchaConfigurationService> _captchaConfigurationServiceMock = new();

        private readonly Mock<IUserSessionTerminator> _sessionTerminatorMock = new();

        private AccountService CreateService(IHttpContextAccessor? http = null, IUserSessionTerminator? sessionTerminator = null, IFailedLoginTracker? failedLoginTracker = null) =>
            new(
                _loggerMock.Object,
                _repositoryMock.Object,
                _iamServiceMock.Object,
                _cacheClientMock.Object,
                _tenantsMock.Object,
                _accountValidatorMock.Object,
                _changePasswordValidatorMock.Object,
                _recoverValidatorMock.Object,
                _userMutationMock.Object,
                _resourceMutationMock.Object,
                _captchaServiceMock.Object,
                _captchaConfigurationServiceMock.Object,
                _userActivityDispatcherMock.Object,
                new SignupOrganizationResolver(_resourceRepositoryMock.Object),
                http,
                null,
                _signupOrganizationValidator,
                _organizationNameResolverMock.Object,
                null,
                sessionTerminator,
                failedLoginTracker);

        private static Mock<IMongoCollection<T>> MockMongoCollection<T>(IEnumerable<T> items)
        {
            var mock = new Mock<IMongoCollection<T>>();
            var cursor = new Mock<IAsyncCursor<T>>();
            cursor.Setup(c => c.Current).Returns(items);
            cursor.Setup(c => c.MoveNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
            cursor.Setup(c => c.MoveNext(It.IsAny<CancellationToken>())).Returns(true);

            mock.Setup(m => m.FindAsync(
                    It.IsAny<FilterDefinition<T>>(),
                    It.IsAny<FindOptions<T, T>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(cursor.Object);
            mock.Setup(m => m.FindAsync(
                    It.IsAny<FilterDefinition<T>>(),
                    It.IsAny<FindOptions<T>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(cursor.Object);
            return mock;
        }

        #region Signup

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task Signup_NullOrEmptyEmail_ReturnsError(string? email)
        {
            var service = CreateService();
            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = email! });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("Email");
        }

        [Fact]
        public async Task Signup_SsoWithoutProvider_ReturnsError()
        {
            var service = CreateService();
            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                IsSsoSignup = true,
                Provider = string.Empty
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("Provider");
        }

        [Fact]
        public async Task Signup_OrgFlagSetButOrgNameMissing_ReturnsError()
        {
            var service = CreateService();
            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                OrganizationName = string.Empty
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("OrganizationName");
        }

        [Fact]
        public async Task Signup_TenantConfigMissing_ReturnsConfigurationError()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync((IamTenantConfiguration?)null);

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("signup_configuration");
        }

        [Fact]
        public async Task Signup_SsoDisabledByTenant_ReturnsDisabledError()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration(isEmailPasswordSignUpEnabled: false, isSsoSignUpEnabled: false));

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                IsSsoSignup = true,
                Provider = "google"
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("signup_disabled");
        }

        [Fact]
        public async Task Signup_EmailDisabledByTenant_ReturnsDisabledError()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration(isEmailPasswordSignUpEnabled: false));

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("signup_disabled");
        }

        [Fact]
        public async Task Signup_CaptchaEnabledWithoutCode_ReturnsCaptchaError()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _captchaConfigurationServiceMock.Setup(c => c.GetCaptchaConfigurationAsync())
                .ReturnsAsync(new CaptchaConfiguration { IsEnable = true, Provider = "recaptcha" });

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com", CaptchaCode = null });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("CaptchaCode");
        }

        [Fact]
        public async Task Signup_CaptchaEnabledWithInvalidCode_ReturnsCaptchaError()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _captchaConfigurationServiceMock.Setup(c => c.GetCaptchaConfigurationAsync())
                .ReturnsAsync(new CaptchaConfiguration { IsEnable = true, Provider = "recaptcha" });
            _captchaServiceMock.Setup(c => c.VerifyCaptchaAsync(It.IsAny<VerifyCaptchaRequest>()))
                .ReturnsAsync(new VerifyCaptchaRequestResponse { Verified = false });

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com", CaptchaCode = "wrong" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("CaptchaCode");
        }

        [Fact]
        public async Task Signup_CaptchaDisabled_SkipsCaptchaValidation()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _repositoryMock.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(TestDataBuilder.CreateUser());

            _captchaConfigurationServiceMock.Setup(c => c.GetCaptchaConfigurationAsync())
                .ReturnsAsync((CaptchaConfiguration?)null);

            _userMutationMock.Setup(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { ItemId = "u-new", IsSuccess = true });
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().BeNull("signup never returns a user id (pentest M6)");
            _userMutationMock.Verify(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()), Times.Once);
        }

        [Fact]
        public async Task Signup_ExistingActiveVerifiedUser_ReturnsTheNewSignupSuccess()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>()))
                .ReturnsAsync(TestDataBuilder.CreateUser(active: true, isVerified: true));

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            // Pentest M6: no "already registered" answer; the owner gets a password-reset mail instead.
            result.IsSuccess.Should().BeTrue();
            result.Errors.Should().BeEmpty();
            result.ItemId.Should().BeNull();
        }

        [Fact]
        public async Task Signup_ExistingInactiveUser_SendsReactivation_Success()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>()))
                .ReturnsAsync(TestDataBuilder.CreateUser(active: false, isVerified: false));
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task Signup_ExistingInactiveUser_ReactivationMailFails_StillSameSuccess()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>()))
                .ReturnsAsync(TestDataBuilder.CreateUser(active: false, isVerified: false));
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(false);

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            // Pentest M6: a send failure is logged, never shown (it would only happen for a real account).
            result.IsSuccess.Should().BeTrue();
            result.Errors.Should().BeEmpty();
        }

        [Fact]
        public async Task Signup_Email_NewUser_CreationSucceeds_ReturnsSuccessWithoutItemId()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _repositoryMock.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(TestDataBuilder.CreateUser());
            _userMutationMock.Setup(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { ItemId = "u-new", IsSuccess = true });

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().BeNull("an existing account must not be told apart by an id (pentest M6)");
            result.Errors.Should().BeEmpty();
        }

        [Fact]
        public async Task Signup_UserCreationFails_ReturnsCreationFailedError()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _userMutationMock.Setup(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { "Email", "duplicate" } } });

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("Email");
        }

        [Fact]
        public async Task Signup_Sso_NewUser_CreatesUserFromSso_Success()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration(isSsoSignUpEnabled: true));
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _userMutationMock.Setup(m => m.CreateUserFromSsoAsync(It.IsAny<CreateUserViaSsoRequest>()))
                .ReturnsAsync(new BaseMutationResponse { ItemId = "u-sso", IsSuccess = true });

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                IsSsoSignup = true,
                Provider = "google",
                ExternalUserId = "ext-1"
            });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().BeNull();
            _userMutationMock.Verify(m => m.CreateUserFromSsoAsync(It.IsAny<CreateUserViaSsoRequest>()), Times.Once);
        }

        [Fact]
        public async Task Signup_Sso_NewUser_SsoCreationFails_ReturnsError()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration(isSsoSignUpEnabled: true));
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _userMutationMock.Setup(m => m.CreateUserFromSsoAsync(It.IsAny<CreateUserViaSsoRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false });

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                IsSsoSignup = true,
                Provider = "google"
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("sso_creation_failed");
        }

        [Fact]
        public async Task Signup_OrgCreateEnabled_OrgSucceeds_PropagatesOrgId()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _resourceMutationMock.Setup(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "org-xyz" });
            _userMutationMock.Setup(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "u-new" });
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-new")).ReturnsAsync(TestDataBuilder.CreateUser());

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                OrganizationName = "Acme",
                OrganizationDescription = "Org desc"
            });

            result.IsSuccess.Should().BeTrue();
            _resourceMutationMock.Verify(r => r.CreateOrganizationAsync(
                It.Is<CreateOrganizationRequest>(o => o.Name == "Acme" && o.CreatedFrom == CreatedFrom.ConstructSignup),
                It.IsAny<string?>()),
                Times.Once);
        }

        [Fact]
        public async Task Signup_OrgCreateEnabled_OrgFails_ReturnsOrgCreationFailed()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _resourceMutationMock.Setup(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { "Name", "dup" } } });

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                OrganizationName = "Acme"
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("Name");
        }

        [Fact]
        public async Task Signup_ExistingDisabledUser_SameSuccess_NoMail()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            var disabled = TestDataBuilder.CreateUser(active: false, isVerified: false);
            disabled.Status = UserLifecycleStatus.Disabled;
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(disabled);

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            // Pentest M6: same answer as a new email; a blocked account gets no mail.
            result.IsSuccess.Should().BeTrue();
            result.Errors.Should().BeEmpty();
            _iamServiceMock.Verify(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Never);
        }

        [Fact]
        public async Task Signup_ExistingInactiveUser_SsoLinkSucceeds_ReturnsSuccess()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration(isSsoSignUpEnabled: true));
            var existing = TestDataBuilder.CreateUser(itemId: "u-existing", active: false, isVerified: false);
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(existing);
            _userMutationMock.Setup(m => m.ActivateAndLinkSocialIdentityAsync(It.IsAny<ActivateAndLinkSocialIdentityRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "u-existing" });

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                IsSsoSignup = true,
                Provider = "google",
                ExternalUserId = "ext-1"
            });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().BeNull();
            _userMutationMock.Verify(m => m.ActivateAndLinkSocialIdentityAsync(It.Is<ActivateAndLinkSocialIdentityRequest>(r => r.UserId == "u-existing")), Times.Once);
        }

        [Fact]
        public async Task Signup_ExistingInactiveUser_SsoLinkFails_ReturnsLinkErrors()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration(isSsoSignUpEnabled: true));
            var existing = TestDataBuilder.CreateUser(itemId: "u-existing", active: false, isVerified: false);
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(existing);
            _userMutationMock.Setup(m => m.ActivateAndLinkSocialIdentityAsync(It.IsAny<ActivateAndLinkSocialIdentityRequest>()))
                .ReturnsAsync(new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string> { { "provider_conflict", "already linked" } }
                });

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                IsSsoSignup = true,
                Provider = "google",
                ExternalUserId = "ext-1"
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("provider_conflict");
        }

        [Fact]
        public async Task Signup_ExistingInactiveUser_SsoLinkFailsWithoutErrors_ReturnsSocialLinkFailed()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration(isSsoSignUpEnabled: true));
            var existing = TestDataBuilder.CreateUser(itemId: "u-existing", active: false, isVerified: false);
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(existing);
            _userMutationMock.Setup(m => m.ActivateAndLinkSocialIdentityAsync(It.IsAny<ActivateAndLinkSocialIdentityRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false, Errors = null });

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                IsSsoSignup = true,
                Provider = "google",
                ExternalUserId = "ext-1"
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("social_link_failed");
        }

        #endregion

        #region ActivateAndLinkSocialIdentity

        [Fact]
        public async Task ActivateAndLink_NullRequest_ReturnsRequestError()
        {
            var service = CreateService();

            var result = await service.ActivateAndLinkSocialIdentityAsync(null!);

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("request");
        }

        [Fact]
        public async Task ActivateAndLink_MutationSucceeds_ReturnsSuccessWithItemId()
        {
            var service = CreateService();
            _userMutationMock.Setup(m => m.ActivateAndLinkSocialIdentityAsync(It.IsAny<ActivateAndLinkSocialIdentityRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "u-1" });

            var result = await service.ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest
            {
                UserId = "u-1",
                Provider = "google",
                ProviderUserId = "ext-1",
                Issuer = "google"
            });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().Be("u-1");
            result.Errors.Should().BeNull();
        }

        [Fact]
        public async Task ActivateAndLink_MutationFailsWithErrors_PropagatesErrors()
        {
            var service = CreateService();
            _userMutationMock.Setup(m => m.ActivateAndLinkSocialIdentityAsync(It.IsAny<ActivateAndLinkSocialIdentityRequest>()))
                .ReturnsAsync(new BaseMutationResponse
                {
                    IsSuccess = false,
                    ItemId = "u-1",
                    Errors = new Dictionary<string, string> { { "provider_conflict", "already linked" } }
                });

            var result = await service.ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest
            {
                UserId = "u-1",
                Provider = "google",
                ProviderUserId = "ext-1"
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("provider_conflict");
        }

        [Fact]
        public async Task ActivateAndLink_MutationFailsWithoutErrors_ReturnsActivationFailed()
        {
            var service = CreateService();
            _userMutationMock.Setup(m => m.ActivateAndLinkSocialIdentityAsync(It.IsAny<ActivateAndLinkSocialIdentityRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false, Errors = null });

            var result = await service.ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest
            {
                UserId = "u-1",
                Provider = "google",
                ProviderUserId = "ext-1"
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("activation_failed");
        }

        #endregion

        #region Activate / ProcessActivation

        [Fact]
        public async Task Activate_InvalidModel_ReturnsValidationErrors()
        {
            var service = CreateService();
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult(new[] { new ValidationFailure("Code", "err") }));

            var result = await service.ActivateAccountAsync(new ActivateUserRequest { Code = "c" });

            result.Errors.Should().ContainKey("Code");
        }

        [Fact]
        public async Task Activate_Valid_UpdatesUser_AndQueuesAccountActivityEvent()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser(active: false, isVerified: false);
            _cacheClientMock.Setup(c => c.GetStringValueAsync("code-1")).ReturnsAsync(user.ItemId);
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.LatestKey(AccountCodes.Activation, user.ItemId))).ReturnsAsync("code-1");
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());

            var result = await service.ActivateAccountAsync(new ActivateUserRequest
            {
                Code = "code-1",
                MailPurpose = "AccountActivated",
                PreventPostEvent = false
            });

            result.IsSuccess.Should().BeTrue();
            _cacheClientMock.Verify(c => c.RemoveKeyAsync("code-1"), Times.Once);
            _userActivityDispatcherMock.Verify(d => d.SendUserActivityAsync(
                It.Is<UserActivityEvent>(e =>
                    e.Event == "Activate_Account" &&
                    e.UserId == user.ItemId &&
                    e.Category == UserActivityCategory.Account)),
                Times.Once);
            _iamServiceMock.Verify(s => s.SendAccountActivationEmailAsync(user, "AccountActivated"), Times.Once);
        }

        [Fact]
        public async Task Activate_PasswordProvided_RotatesHashAndStampAndTokenVersion()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser(active: false, isVerified: false);
            user.Password = "oldHashed";
            user.TokenVersion = 1;
            user.SecurityStamp = "old-stamp";
            user.FailedLoginCount = 3;
            user.LockoutCount = 2;
            user.LastLockoutUtc = DateTime.UtcNow.AddHours(-1);
            _cacheClientMock.Setup(c => c.GetStringValueAsync("code-1")).ReturnsAsync(user.ItemId);
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.LatestKey(AccountCodes.Activation, user.ItemId))).ReturnsAsync("code-1");
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());

            await service.ActivateAccountAsync(new ActivateUserRequest
            {
                Code = "code-1",
                Password = "NewStrong1!"
            });

            _iamServiceMock.Verify(s => s.HashPassword("NewStrong1!", TestDataBuilder.DefaultSalt), Times.Once);
            _repositoryMock.Verify(r => r.UpdateUserAsync(It.Is<User>(u =>
                u.Password == "h:NewStrong1!" &&
                u.TokenVersion == 2 &&
                u.SecurityStamp != "old-stamp" &&
                u.FailedLoginCount == 0 &&
                u.LockoutUntilUtc == null &&
                u.LockoutCount == 0 &&
                u.LastLockoutUtc == null)),
                Times.Once);
        }

        [Fact]
        public async Task Activate_UserNotFound_ReturnsFalse_AndDoesNotQueue()
        {
            var service = CreateService();
            _cacheClientMock.Setup(c => c.GetStringValueAsync("code-1")).ReturnsAsync("u-missing");
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.LatestKey(AccountCodes.Activation, "u-missing"))).ReturnsAsync("code-1");
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-missing")).ReturnsAsync((User?)null);
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());

            var result = await service.ActivateAccountAsync(new ActivateUserRequest { Code = "code-1" });

            result.IsSuccess.Should().BeFalse();
            _userActivityDispatcherMock.Verify(d => d.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Never);
        }

        [Fact]
        public async Task Activate_UpdateFails_DoesNotRemoveCache_AndDoesNotQueue()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser(active: false);
            _cacheClientMock.Setup(c => c.GetStringValueAsync("code-1")).ReturnsAsync(user.ItemId);
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.LatestKey(AccountCodes.Activation, user.ItemId))).ReturnsAsync("code-1");
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(false);
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());

            var result = await service.ActivateAccountAsync(new ActivateUserRequest { Code = "code-1" });

            result.IsSuccess.Should().BeFalse();
            _cacheClientMock.Verify(c => c.RemoveKeyAsync("code-1"), Times.Never);
            _userActivityDispatcherMock.Verify(d => d.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Never);
        }

        [Theory]
        [InlineData(true, 1)]
        [InlineData(false, 0)]
        public async Task Activate_PublishesActivatedViaEmailLink_OnlyWhenTheSaveWorked(bool saved, int times)
        {
            var actions = new Mock<Blocks.Genesis.IActionPublisher>();
            var service = new AccountService(_loggerMock.Object, _repositoryMock.Object, _iamServiceMock.Object, _cacheClientMock.Object, _tenantsMock.Object,
                _accountValidatorMock.Object, _changePasswordValidatorMock.Object, _recoverValidatorMock.Object,
                _userMutationMock.Object, _resourceMutationMock.Object, _captchaServiceMock.Object, _captchaConfigurationServiceMock.Object,
                _userActivityDispatcherMock.Object, new SignupOrganizationResolver(_resourceRepositoryMock.Object),
                actionPublisher: actions.Object);
            var user = TestDataBuilder.CreateUser(active: false);
            _cacheClientMock.Setup(c => c.GetStringValueAsync("code-1")).ReturnsAsync(user.ItemId);
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.LatestKey(AccountCodes.Activation, user.ItemId))).ReturnsAsync("code-1");
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(saved);
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());

            await service.ActivateAccountAsync(new ActivateUserRequest { Code = "code-1", PreventPostEvent = true });

            actions.Verify(a => a.PublishAsync("iam.user.activated", It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(times));
        }

        #endregion

        #region RecoverAccount

        [Fact]
        public async Task Recover_InvalidEmail_ReturnsErrors()
        {
            var service = CreateService();
            _recoverValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<RecoveryUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult(new[] { new ValidationFailure("Email", "Invalid email format.") }));

            var result = await service.RecoverAccountAsync(new RecoveryUserRequest { Email = "bad" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("Email");
        }

        [Fact]
        public async Task Recover_TwoErrorsOnOneField_ReturnsTheFirst_InsteadOfThrowing()
        {
            // Rollbar #2126: a blank email failed both Email rules and the error map threw a 500.
            var service = CreateService();
            _recoverValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<RecoveryUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult(new[]
                {
                    new ValidationFailure("Email", "Email is required."),
                    new ValidationFailure("Email", "Invalid email format."),
                    new ValidationFailure("CaptchaCode", "Captcha verification is required.")
                }));

            var result = await service.RecoverAccountAsync(new RecoveryUserRequest { Email = "" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["Email"] = "Email is required.",
                ["CaptchaCode"] = "Captcha verification is required."
            });
        }

        [Fact]
        public async Task Recover_UnknownEmail_ReturnsSuccess_NoEmailSent()
        {
            var service = CreateService();
            _recoverValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<RecoveryUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);

            var result = await service.RecoverAccountAsync(new RecoveryUserRequest { Email = "miss@example.com" });

            // INVARIANT: unknown email must always look like success to the client.
            result.IsSuccess.Should().BeTrue();
            _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Never);
            _iamServiceMock.Verify(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _cacheClientMock.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
            _repositoryMock.Verify(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>()), Times.Never);
        }

        [Fact]
        public async Task Recover_ActiveUser_SendsResetEmail()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser(active: true);
            _recoverValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<RecoveryUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>())).ReturnsAsync(true);

            var result = await service.RecoverAccountAsync(new RecoveryUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeTrue();
            _cacheClientMock.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), user.ItemId, It.IsAny<long>()), Times.Once);
            _repositoryMock.Verify(r => r.InsertUserKeyMapAsync(It.Is<UserKeyMap>(k => k.UserId == user.ItemId)), Times.Once);
            _iamServiceMock.Verify(s => s.SendEmailAsync(It.Is<SendMail>(m => m.Purpose == "RecoverAccount")), Times.Once);
            // Activation path must NOT be used for active users.
            _iamServiceMock.Verify(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task Recover_InactiveUser_SendsActivationEmail()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser(active: false);
            _recoverValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<RecoveryUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);

            var result = await service.RecoverAccountAsync(new RecoveryUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeTrue();
            _iamServiceMock.Verify(s => s.SendActivationToEmailAsync(user, It.IsAny<string>(), "AccountActivation"), Times.Once);
            // Reset-mail path must NOT be used for inactive users.
            _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Never);
        }

        [Fact]
        public async Task Recover_IgnoresMailPurposeOnRequest()
        {
            // Even though the DTO no longer carries MailPurpose, the active-user branch
            // must always send a RecoverAccount email regardless of any purpose logic.
            var service = CreateService();
            var user = TestDataBuilder.CreateUser(active: true);
            _recoverValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<RecoveryUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>())).ReturnsAsync(true);

            var result = await service.RecoverAccountAsync(new RecoveryUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeTrue();
            _iamServiceMock.Verify(s => s.SendEmailAsync(It.Is<SendMail>(m => m.Purpose == "RecoverAccount")), Times.Once);
        }

        [Fact]
        public async Task SendActivationToEmailAsync_NormalizesEmailLower_AndSetsPurpose()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            user.Email = "USER@Example.COM";

            SendMail? captured = null;
            _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>()))
                .Callback<SendMail>(m => captured = m)
                .ReturnsAsync(true);

            await service.SendActivationToEmailAsync(user, "https://app.example.com/recover", "ResetPassword");

            captured.Should().NotBeNull();
            captured!.To.Should().Contain("user@example.com");
            captured.Purpose.Should().Be("ResetPassword");
        }

        [Fact]
        public async Task SendActivationToEmailAsync_DefaultsLanguageToEnUs_WhenUserLanguageMissing()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            user.Language = null;

            SendMail? captured = null;
            _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>()))
                .Callback<SendMail>(m => captured = m)
                .ReturnsAsync(true);

            await service.SendActivationToEmailAsync(user, "https://app.example.com/recover", "X");

            captured!.Language.Should().Be("en-US");
        }

        #endregion

        #region ResetPassword

        [Fact]
        public async Task Reset_InvalidModel_ReturnsErrors()
        {
            var service = CreateService();
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult(new[] { new ValidationFailure("Code", "expired") }));

            var result = await service.ResetAccountPasswordAsync(new ResetPasswordRequest { Code = "x", Password = "p", LogoutFromAllDevices = false });

            result.Errors.Should().ContainKey("Code");
        }

        [Fact]
        public async Task Reset_UserNotFound_ReturnsFalse()
        {
            var service = CreateService();
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.CodeKey(AccountCodes.Reset, "x"))).ReturnsAsync("u-gone");
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.LatestKey(AccountCodes.Reset, "u-gone"))).ReturnsAsync(AccountCodes.Stored(AccountCodes.Reset, "x"));
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-gone")).ReturnsAsync((User?)null);

            var result = await service.ResetAccountPasswordAsync(new ResetPasswordRequest { Code = "x", Password = "p", LogoutFromAllDevices = true });

            result.IsSuccess.Should().BeFalse();
        }

        [Fact]
        public async Task Reset_Valid_UpdatesPassword_AndQueuesResetPasswordEvent_LogoutFromAllTrue()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            user.TokenVersion = 3;
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.CodeKey(AccountCodes.Reset, "x"))).ReturnsAsync(user.ItemId);
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.LatestKey(AccountCodes.Reset, user.ItemId))).ReturnsAsync(AccountCodes.Stored(AccountCodes.Reset, "x"));
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);

            var result = await service.ResetAccountPasswordAsync(new ResetPasswordRequest
            {
                Code = "x",
                Password = "NewP@ssw0rd",
                LogoutFromAllDevices = true
            });

            result.IsSuccess.Should().BeTrue();
            _repositoryMock.Verify(r => r.UpdateUserAsync(It.Is<User>(u =>
                u.Password == "h:NewP@ssw0rd" && u.TokenVersion == 4)),
                Times.Once);
            _cacheClientMock.Verify(c => c.RemoveKeyAsync(AccountCodes.CodeKey(AccountCodes.Reset, "x")), Times.Once);
            _userActivityDispatcherMock.Verify(d => d.SendUserActivityAsync(
                It.Is<UserActivityEvent>(e => e.Event == "Reset_Password")),
                Times.Once);
            _iamServiceMock.Verify(s => s.SendToQueueAsync(
                IdpConstants.AuthenticationQueue,
                It.Is<LogoutAllEvent>(e => e.UserId == user.ItemId)),
                Times.Once);
        }

        [Fact]
        public async Task Reset_Valid_LogoutFromAllFalse_StillEndsSessions()
        {
            var user = SetupValidReset();

            await CreateService().ResetAccountPasswordAsync(new ResetPasswordRequest
            {
                Code = "x",
                Password = "NewP@ssw0rd",
                LogoutFromAllDevices = false
            });

            _iamServiceMock.Verify(s => s.SendToQueueAsync(
                IdpConstants.AuthenticationQueue,
                It.Is<LogoutAllEvent>(e => e.UserId == user.ItemId)),
                Times.Once);
        }

        [Fact]
        public async Task Reset_Valid_EndsSessionsInline_AndDoesNotQueue()
        {
            var user = SetupValidReset();

            var result = await CreateService(sessionTerminator: _sessionTerminatorMock.Object)
                .ResetAccountPasswordAsync(new ResetPasswordRequest { Code = "x", Password = "NewP@ssw0rd" });

            result.IsSuccess.Should().BeTrue();
            _sessionTerminatorMock.Verify(t => t.EndAllSessionsAsync(user.ItemId, "password_reset"), Times.Once);
            _iamServiceMock.Verify(s => s.SendToQueueAsync(It.IsAny<string>(), It.IsAny<LogoutAllEvent>()), Times.Never);
        }

        [Fact]
        public async Task Reset_Valid_InlineFails_QueuesLogoutAll_AndStillSucceeds()
        {
            var user = SetupValidReset();
            _sessionTerminatorMock.Setup(t => t.EndAllSessionsAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ThrowsAsync(new TimeoutException("mongo"));

            var result = await CreateService(sessionTerminator: _sessionTerminatorMock.Object)
                .ResetAccountPasswordAsync(new ResetPasswordRequest { Code = "x", Password = "NewP@ssw0rd" });

            result.IsSuccess.Should().BeTrue();
            _iamServiceMock.Verify(s => s.SendToQueueAsync(
                IdpConstants.AuthenticationQueue,
                It.Is<LogoutAllEvent>(e => e.UserId == user.ItemId)),
                Times.Once);
        }

        [Fact]
        public async Task Reset_CodeAlreadySpentInTheStore_ReturnsFalse_AndChangesNothing()
        {
            var user = SetupValidReset();
            _repositoryMock.Setup(r => r.TryConsumeUserKeyMapAsync(AccountCodes.Stored(AccountCodes.Reset, "x"), user.ItemId, It.IsAny<DateTime>())).ReturnsAsync(false);

            var result = await CreateService(sessionTerminator: _sessionTerminatorMock.Object)
                .ResetAccountPasswordAsync(new ResetPasswordRequest { Code = "x", Password = "NewP@ssw0rd" });

            result.IsSuccess.Should().BeFalse();
            _repositoryMock.Verify(r => r.UpdateUserAsync(It.IsAny<User>()), Times.Never);
            _sessionTerminatorMock.Verify(t => t.EndAllSessionsAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _userActivityDispatcherMock.Verify(d => d.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Never);
        }

        [Fact]
        public async Task Reset_SpendsTheCodeBeforeThePasswordIsWritten()
        {
            var user = SetupValidReset();
            var order = new List<string>();
            _repositoryMock.Setup(r => r.TryConsumeUserKeyMapAsync(AccountCodes.Stored(AccountCodes.Reset, "x"), user.ItemId, It.IsAny<DateTime>()))
                .Callback(() => order.Add("consume"))
                .ReturnsAsync(true);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>()))
                .Callback(() => order.Add("update"))
                .ReturnsAsync(true);

            await CreateService().ResetAccountPasswordAsync(new ResetPasswordRequest { Code = "x", Password = "NewP@ssw0rd" });

            order.Should().Equal("consume", "update");
        }

        private User SetupValidReset()
        {
            var user = TestDataBuilder.CreateUser();
            _accountValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<BaseAccountRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.CodeKey(AccountCodes.Reset, "x"))).ReturnsAsync(user.ItemId);
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.LatestKey(AccountCodes.Reset, user.ItemId))).ReturnsAsync(AccountCodes.Stored(AccountCodes.Reset, "x"));
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            return user;
        }

        #endregion

        #region ChangePassword

        [Fact]
        public async Task Change_InvalidModel_ReturnsErrors()
        {
            var service = CreateService();
            _changePasswordValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<ChangePasswordRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult(new[] { new ValidationFailure("NewPassword", "weak") }));

            var result = await service.ChangePasswordAsync(new ChangePasswordRequest { OldPassword = "o", NewPassword = "n" });

            result.Errors.Should().ContainKey("NewPassword");
        }

        [Fact]
        public async Task Change_UserNotFound_ReturnsFalse()
        {
            var service = CreateService();
            _changePasswordValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<ChangePasswordRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((User?)null);

            var result = await service.ChangePasswordAsync(new ChangePasswordRequest { OldPassword = "o", NewPassword = "n" });

            result.IsSuccess.Should().BeFalse();
        }

        [Fact]
        public async Task Change_OldPasswordMismatch_ReturnsFalse()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            user.Password = "h:other"; // not h:OldP@ss
            TestDataBuilder.ResetBlocksContext();
            TestDataBuilder.InstallBlocksContext();

            _changePasswordValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<ChangePasswordRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);

            var result = await service.ChangePasswordAsync(new ChangePasswordRequest { OldPassword = "OldP@ss", NewPassword = "NewP@ss" });

            result.IsSuccess.Should().BeFalse();
        }

        [Fact]
        public async Task Change_Valid_QueuesChangePasswordEvent_PreventPostEventFalse_WhenLogoutOnPasswordChangeTrue()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            user.Password = "h:OldP@ss";
            _changePasswordValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<ChangePasswordRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration(logoutOnPasswordChange: true));

            var result = await service.ChangePasswordAsync(new ChangePasswordRequest { OldPassword = "OldP@ss", NewPassword = "NewP@ss1" });

            result.IsSuccess.Should().BeTrue();
            _userActivityDispatcherMock.Verify(d => d.SendUserActivityAsync(
                It.Is<UserActivityEvent>(e => e.Event == "Change_Password")),
                Times.Once);
            _iamServiceMock.Verify(s => s.SendToQueueAsync(
                IdpConstants.AuthenticationQueue,
                It.Is<LogoutAllEvent>(e => e.UserId == user.ItemId)),
                Times.Once);
        }

        [Fact]
        public async Task Change_Valid_EndsSessionsInline_WhenLogoutOnPasswordChangeTrue()
        {
            var user = TestDataBuilder.CreateUser();
            user.Password = "h:OldP@ss";
            _changePasswordValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<ChangePasswordRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration(logoutOnPasswordChange: true));

            await CreateService(sessionTerminator: _sessionTerminatorMock.Object)
                .ChangePasswordAsync(new ChangePasswordRequest { OldPassword = "OldP@ss", NewPassword = "NewP@ss1" });

            _sessionTerminatorMock.Verify(t => t.EndAllSessionsAsync(It.IsAny<string>(), "password_change"), Times.Once);
            _iamServiceMock.Verify(s => s.SendToQueueAsync(It.IsAny<string>(), It.IsAny<LogoutAllEvent>()), Times.Never);
        }

        [Fact]
        public async Task Change_Valid_PreventPostEventTrue_WhenLogoutOnPasswordChangeFalse()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            user.Password = "h:OldP@ss";
            _changePasswordValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<ChangePasswordRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration(logoutOnPasswordChange: false));

            await service.ChangePasswordAsync(new ChangePasswordRequest { OldPassword = "OldP@ss", NewPassword = "NewP@ss1" });

            _userActivityDispatcherMock.Verify(d => d.SendUserActivityAsync(
                It.Is<UserActivityEvent>(e => e.Event == "Change_Password")),
                Times.Once);
            _iamServiceMock.Verify(s => s.SendToQueueAsync(
                IdpConstants.AuthenticationQueue,
                It.IsAny<LogoutAllEvent>()),
                Times.Never);
        }

        // Stands in for the login counter: increments on the user and locks at the threshold.
        private sealed class FakeFailedLoginTracker : IFailedLoginTracker
        {
            private readonly User _user;
            private readonly int _threshold;
            public int Calls { get; private set; }

            public FakeFailedLoginTracker(User user, int threshold)
            {
                _user = user;
                _threshold = threshold;
            }

            public Task<GuardedAttempt> CheckPasswordAsync(string userId, Func<bool> isCorrect)
            {
                if (isCorrect())
                {
                    _user.FailedLoginCount = 0;
                    return Task.FromResult(new GuardedAttempt(GuardedAttemptResult.Valid));
                }

                Calls++;
                _user.FailedLoginCount++;
                if (_user.FailedLoginCount < _threshold)
                {
                    return Task.FromResult(new GuardedAttempt(GuardedAttemptResult.Invalid));
                }

                _user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);
                return Task.FromResult(new GuardedAttempt(GuardedAttemptResult.Invalid, _user));
            }
        }

        private User SetUpChangePasswordUser()
        {
            var user = TestDataBuilder.CreateUser();
            user.Password = "h:OldP@ss";
            _changePasswordValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<ChangePasswordRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration(logoutOnPasswordChange: false));
            return user;
        }

        private static ChangePasswordRequest WrongOld() => new() { OldPassword = "Wrong", NewPassword = "NewP@ss1" };
        private static ChangePasswordRequest RightOld() => new() { OldPassword = "OldP@ss", NewPassword = "NewP@ss1" };

        [Fact]
        public async Task Change_WrongOldPassword_CountsAndLocksAtThreshold()
        {
            var user = SetUpChangePasswordUser();
            var tracker = new FakeFailedLoginTracker(user, 3);
            var service = CreateService(failedLoginTracker: tracker);

            (await service.ChangePasswordAsync(WrongOld())).IsSuccess.Should().BeFalse();
            (await service.ChangePasswordAsync(WrongOld())).IsSuccess.Should().BeFalse();
            user.LockoutUntilUtc.Should().BeNull();
            var third = await service.ChangePasswordAsync(WrongOld());

            tracker.Calls.Should().Be(3);
            user.LockoutUntilUtc.Should().NotBeNull();
            third.IsSuccess.Should().BeFalse();
            third.Errors.Should().ContainKey(AccountService.AccountLockedErrorKey);
        }

        [Fact]
        public async Task Change_WhileLocked_RightAndWrongOldPassword_GetSameLockedAnswer_AndPasswordUntouched()
        {
            var user = SetUpChangePasswordUser();
            user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);
            var tracker = new FakeFailedLoginTracker(user, 3);
            var service = CreateService(failedLoginTracker: tracker);

            var right = await service.ChangePasswordAsync(RightOld());
            var wrong = await service.ChangePasswordAsync(WrongOld());

            right.IsSuccess.Should().BeFalse();
            wrong.IsSuccess.Should().BeFalse();
            right.Errors.Should().BeEquivalentTo(wrong.Errors);
            right.Errors.Should().ContainKey(AccountService.AccountLockedErrorKey);
            tracker.Calls.Should().Be(0);
            user.Password.Should().Be("h:OldP@ss");
            _repositoryMock.Verify(r => r.UpdateUserAsync(It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task Change_AfterLockExpires_RightOldPasswordWorks()
        {
            var user = SetUpChangePasswordUser();
            user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(-1);
            var service = CreateService(failedLoginTracker: new FakeFailedLoginTracker(user, 3));

            var result = await service.ChangePasswordAsync(RightOld());

            result.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task Change_Success_ResetsFailureCounters()
        {
            var user = SetUpChangePasswordUser();
            var service = CreateService(failedLoginTracker: new FakeFailedLoginTracker(user, 3));

            await service.ChangePasswordAsync(WrongOld());
            await service.ChangePasswordAsync(WrongOld());
            user.FailedLoginCount.Should().Be(2);
            var result = await service.ChangePasswordAsync(RightOld());

            result.IsSuccess.Should().BeTrue();
            user.FailedLoginCount.Should().Be(0);
            user.LockoutUntilUtc.Should().BeNull();
        }

        [Fact]
        public async Task Change_Normal_DoesNotCallTracker()
        {
            var user = SetUpChangePasswordUser();
            var tracker = new FakeFailedLoginTracker(user, 3);

            var result = await CreateService(failedLoginTracker: tracker).ChangePasswordAsync(RightOld());

            result.IsSuccess.Should().BeTrue();
            tracker.Calls.Should().Be(0);
        }

        #endregion

        #region ResendActivation / SendReActivation

        [Fact]
        public async Task Resend_NullOrEmptyUserId_ReturnsUserIdRequired()
        {
            var service = CreateService();
            var result = await service.ResendActivationAsync(new ResendActivationRequest { UserId = string.Empty });
            result.Errors.Should().ContainKey("UserId");
        }

        [Fact]
        public async Task Resend_UserNotFound_ReturnsFalseResponse()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-x")).ReturnsAsync((User?)null);

            var result = await service.ResendActivationAsync(new ResendActivationRequest { UserId = "u-x" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("UserId").WhoseValue.Should().Be("User_Not_Found");
        }

        [Fact]
        public async Task Resend_MailNotQueued_ReturnsErrorAndKeepsNoKeyMap()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser(active: false, isVerified: false);
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(false);

            var result = await service.ResendActivationAsync(new ResendActivationRequest { UserId = user.ItemId });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("ActivationMail");
            _repositoryMock.Verify(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>()), Times.Never);
        }

        [Fact]
        public async Task SendReActivation_NoEmail_ReturnsFalseWithoutSending()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser(active: false, isVerified: false);
            user.Email = string.Empty;

            var result = await service.SendReActivationAsync(user);

            result.Should().BeFalse();
            _repositoryMock.Verify(r => r.GetIamConfigurationAsync(), Times.Never);
            _iamServiceMock.Verify(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task Resend_Success_CallsSendReActivation_AndReturnsIsSuccessTrue()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);

            var result = await service.ResendActivationAsync(new ResendActivationRequest { UserId = user.ItemId });

            result.IsSuccess.Should().BeTrue();
            _iamServiceMock.Verify(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        }

        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 0)]
        public async Task Resend_ByAdmin_TellsTheAdminOnlyWhenTheMailIsNotQueued(bool queued, int expectedNotices)
        {
            var sender = new XUnitTest.IamTests.Notifications.RecordingSender();
            XUnitTest.IamTests.Notifications.TestContext.Install(userId: "admin-1", orgId: "org-1");
            var service = new AccountService(_loggerMock.Object, _repositoryMock.Object, _iamServiceMock.Object, _cacheClientMock.Object, _tenantsMock.Object,
                _accountValidatorMock.Object, _changePasswordValidatorMock.Object, _recoverValidatorMock.Object,
                _userMutationMock.Object, _resourceMutationMock.Object, _captchaServiceMock.Object, _captchaConfigurationServiceMock.Object,
                _userActivityDispatcherMock.Object, new SignupOrganizationResolver(_resourceRepositoryMock.Object),
                notificationSender: sender);
            var user = TestDataBuilder.CreateUser(active: false, isVerified: false);
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(queued);

            await service.ResendActivationAsync(new ResendActivationRequest { UserId = user.ItemId });

            sender.Sent.Should().HaveCount(expectedNotices);
            if (!queued)
            {
                var sent = sender.Sent.Single();
                sent.ConfigurationName.Should().Be("iam-invitation-mail-failed");
                sent.UserIds.Should().Equal("admin-1");
                sent.OrganizationId.Should().Be("org-1");
                XUnitTest.IamTests.Notifications.RecordingSender.PayloadJson(sent).Should().NotContain(user.Email);
            }
        }

        private AccountService CreateServiceWithAccessGrant(Iam.DomainService.AccessGrant.IAccessGrantService accessGrant) =>
            new(_loggerMock.Object, _repositoryMock.Object, _iamServiceMock.Object, _cacheClientMock.Object, _tenantsMock.Object,
                _accountValidatorMock.Object, _changePasswordValidatorMock.Object, _recoverValidatorMock.Object,
                _userMutationMock.Object, _resourceMutationMock.Object, _captchaServiceMock.Object, _captchaConfigurationServiceMock.Object,
                _userActivityDispatcherMock.Object, new SignupOrganizationResolver(_resourceRepositoryMock.Object),
                accessGrant: accessGrant);

        private XUnitTest.TestSupport.AccessGrantTestKit ResendKit()
        {
            var kit = new XUnitTest.TestSupport.AccessGrantTestKit().WithStandardTree();
            kit.WithUser("caller", ["manager"]);
            foreach (var user in new[] { kit.WithUser("boss", ["owner"]), kit.WithUser("junior", ["viewer"]), kit.FindUser("caller")! })
            {
                _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            }

            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);
            XUnitTest.TestSupport.AccessGrantTestKit.SignIn("caller");
            return kit;
        }

        [Fact]
        public async Task ResendActivationToAUserAboveTheCallerIsRefused()
        {
            var kit = ResendKit();

            var refused = await CreateServiceWithAccessGrant(kit.Service()).ResendActivationAsync(new ResendActivationRequest { UserId = "boss" });
            var allowed = await CreateServiceWithAccessGrant(kit.Service()).ResendActivationAsync(new ResendActivationRequest { UserId = "junior" });

            refused.Errors.Should().ContainKey(Iam.DomainService.AccessGrant.AccessGrantErrors.GrantNotAllowed);
            allowed.IsSuccess.Should().BeTrue();
            _iamServiceMock.Verify(s => s.SendActivationToEmailAsync(It.Is<User>(u => u.ItemId == "boss"), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ResendActivationToYourselfIsNeverChecked()
        {
            var kit = ResendKit();

            var result = await CreateServiceWithAccessGrant(kit.Service()).ResendActivationAsync(new ResendActivationRequest { UserId = "caller" });

            result.IsSuccess.Should().BeTrue();
            kit.Repository.Verify(r => r.GetRolesAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ResendActivationRefusalIsLogged()
        {
            var kit = ResendKit();

            var result = await CreateServiceWithAccessGrant(kit.Service()).ResendActivationAsync(new ResendActivationRequest { UserId = "boss" });

            result.Errors.Should().ContainKey(Iam.DomainService.AccessGrant.AccessGrantErrors.GrantNotAllowed);
            kit.Logged("AccessGrant denied R3-ManageUser caller").Should().BeTrue();
        }

        [Fact]
        public async Task SendReActivation_DefaultsMailPurpose_ToAccountActivation()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            user.MailPurpose = null;
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);

            string? capturedPurpose = null;
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .Callback<User, string, string>((_, _, p) => capturedPurpose = p)
                .ReturnsAsync(true);

            await service.SendReActivationAsync(user);

            capturedPurpose.Should().Be("AccountActivation");
        }

        [Fact]
        public async Task SendReActivation_CachesKey_WithActivationLifetime()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateIamConfiguration(activationLifetimeMinutes: 30));
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);

            await service.SendReActivationAsync(user);

            _cacheClientMock.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), user.ItemId, (long)(30 * 60)), Times.Once);
        }

        [Fact]
        public async Task SendReActivation_InsertsUserKeyMap_WithSameExpireWindow()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            var config = TestDataBuilder.CreateIamConfiguration(activationLifetimeMinutes: 30);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(config);
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);

            UserKeyMap? captured = null;
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>()))
                .Callback<UserKeyMap>(k => captured = k)
                .ReturnsAsync(true);

            await service.SendReActivationAsync(user);

            captured.Should().NotBeNull();
            (captured!.ExpireDate - captured.IssueDate).TotalMinutes.Should().BeApproximately(30, 0.01);
        }

        #endregion

        #region ValidateActivationCode

        [Fact]
        public async Task Validate_NullOrEmptyCode_ReturnsActivationCodeRequired()
        {
            var service = CreateService();
            var result = await service.ValidateAccountActivationCodeAsync(new ValidateActivationCodeRequest { ActivationCode = string.Empty });
            result.Errors.Should().ContainKey("ActivationCode");
        }

        [Fact]
        public async Task Validate_LiveCodeForInactiveAccount_ReturnsValid_WithUserIdAndName()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetUserIdFromKeyMapByKeyAsync("xyz")).ReturnsAsync("u-99");
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-99"))
                .ReturnsAsync(TestDataBuilder.CreateUser(itemId: "u-99", active: false));
            _cacheClientMock.Setup(c => c.GetStringValueAsync("xyz")).ReturnsAsync("u-99");
            _cacheClientMock.Setup(c => c.GetStringValueAsync(AccountCodes.LatestKey(AccountCodes.Activation, "u-99"))).ReturnsAsync("xyz");

            var result = await service.ValidateAccountActivationCodeAsync(new ValidateActivationCodeRequest { ActivationCode = "xyz" });

            result.Status.Should().Be(ActivationCodeStatus.Valid);
            result.IsSuccess.Should().BeTrue();
            result.UserId.Should().Be("u-99");
            result.FirstName.Should().Be("Jane");
            result.Errors.Should().BeNull();
        }

        [Fact]
        public async Task Validate_UnissuedCode_ReturnsInvalid()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetUserIdFromKeyMapByKeyAsync("xyz")).ReturnsAsync(string.Empty);

            var result = await service.ValidateAccountActivationCodeAsync(new ValidateActivationCodeRequest { ActivationCode = "xyz" });

            result.Status.Should().Be(ActivationCodeStatus.Invalid);
            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("ActivationCode");
        }

        /// <summary>
        /// The link was followed before the user got to it -- an email scanner, or a second tab.
        /// The account is active and the code is spent, which is a finished job rather than a
        /// broken link, and the two used to be indistinguishable.
        /// </summary>
        [Fact]
        public async Task Validate_SpentCodeForActiveAccount_ReturnsAlreadyActivated()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetUserIdFromKeyMapByKeyAsync("xyz")).ReturnsAsync("u-99");
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-99"))
                .ReturnsAsync(TestDataBuilder.CreateUser(itemId: "u-99", active: true));
            _cacheClientMock.Setup(c => c.KeyExistsAsync("xyz")).ReturnsAsync(false);

            var result = await service.ValidateAccountActivationCodeAsync(new ValidateActivationCodeRequest { ActivationCode = "xyz" });

            result.Status.Should().Be(ActivationCodeStatus.AlreadyActivated);
            result.IsSuccess.Should().BeFalse();
            // A spent code hands out no account data: the key map row never expires.
            result.UserId.Should().BeEmpty();
            result.FirstName.Should().BeEmpty();
            result.LastName.Should().BeEmpty();
        }

        [Fact]
        public async Task Validate_LapsedCodeForInactiveAccount_ReturnsExpired_WithoutUserData()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetUserIdFromKeyMapByKeyAsync("xyz")).ReturnsAsync("u-99");
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-99"))
                .ReturnsAsync(TestDataBuilder.CreateUser(itemId: "u-99", active: false));
            _cacheClientMock.Setup(c => c.KeyExistsAsync("xyz")).ReturnsAsync(false);

            var result = await service.ValidateAccountActivationCodeAsync(new ValidateActivationCodeRequest { ActivationCode = "xyz" });

            result.Status.Should().Be(ActivationCodeStatus.Expired);
            result.IsSuccess.Should().BeFalse();
            result.UserId.Should().BeEmpty();
            result.FirstName.Should().BeEmpty();
            result.Errors.Should().BeNull();
        }

        [Fact]
        public async Task Validate_KeyMapRowWithoutAnAccount_ReturnsInvalid()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetUserIdFromKeyMapByKeyAsync("xyz")).ReturnsAsync("u-gone");
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-gone")).ReturnsAsync((User)null!);

            var result = await service.ValidateAccountActivationCodeAsync(new ValidateActivationCodeRequest { ActivationCode = "xyz" });

            result.Status.Should().Be(ActivationCodeStatus.Invalid);
            result.IsSuccess.Should().BeFalse();
        }

        [Fact]
        public async Task Recover_UrlBuildFails_ReturnsFalse_AndDoesNotCache()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();

            _recoverValidatorMock.Setup(v => v.ValidateAsync(It.IsAny<RecoveryUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync())
                .ReturnsAsync(new IamConfiguration
                {
                    IsOidcEnabled = false,
                    AccountActivationPath = string.Empty, // forces TryBuildUserActionUrl to return false
                    RecoverAccountPath = string.Empty,
                    AccountActionBaseUrl = string.Empty,
                    UseAccountActionBaseUrlAsDefault = true
                });

            // Trigger ProcessRecoverAccountAsync directly to keep the path deterministic.
            var result = await service.ProcessRecoverAccountAsync(user, "RecoverAccount");

            result.Should().BeFalse();
            _cacheClientMock.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
            _repositoryMock.Verify(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>()), Times.Never);
        }

        [Fact]
        public async Task ProcessRecover_MailNotQueued_ReturnsFalse()
        {
            // The admin reset reports "not sent" from this result, so a failed queue must not read as sent.
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateIamConfiguration());
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>())).ReturnsAsync(false);

            var result = await service.ProcessRecoverAccountAsync(user, "RecoverAccount");

            result.Should().BeFalse();
        }

        [Fact]
        public async Task SendReActivation_UrlBuildFails_ReturnsFalse_AndDoesNotCache()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync())
                .ReturnsAsync(new IamConfiguration
                {
                    IsOidcEnabled = false,
                    AccountActionBaseUrl = string.Empty,
                    UseAccountActionBaseUrlAsDefault = true,
                    AccountActivationPath = string.Empty
                });

            var result = await service.SendReActivationAsync(user);

            result.Should().BeFalse();
            _cacheClientMock.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
            _repositoryMock.Verify(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>()), Times.Never);
        }

        [Fact]
        public async Task SendReActivation_OidcEnabled_UsesOidcActivateRoute()
        {
            // Provide HTTP context so IamHelper.TryBuildUserActionUrl succeeds in OIDC mode.
            var http = new Mock<IHttpContextAccessor>();
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Scheme = "https";
            httpContext.Request.Host = new HostString("app.example.com");
            http.Setup(h => h.HttpContext).Returns(httpContext);

            var service = CreateService(http.Object);
            var user = TestDataBuilder.CreateUser();
            _repositoryMock.Setup(r => r.GetIamConfigurationAsync())
                .ReturnsAsync(new IamConfiguration
                {
                    IsOidcEnabled = true,
                    AccountActionBaseUrl = string.Empty,
                    UseAccountActionBaseUrlAsDefault = true,
                    AccountActivationPath = "Account/Activate"
                });
            _repositoryMock.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);

            // Provide a tenant id via BlocksContext to exercise the OIDC branch.
            TestDataBuilder.ResetBlocksContext();
            TestDataBuilder.InstallBlocksContext(tenantId: "tenant-xyz");
            var result = await service.SendReActivationAsync(user);

            result.Should().BeTrue();
        }

        #endregion

        #region SaveSignUpSetting / GetSignUpSetting

        [Fact]
        public async Task Save_TenantConfigMissing_ReturnsSignUpSettingExistError()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync((IamTenantConfiguration?)null);

            var result = await service.SaveSignUpSettingAsync(new SaveSignUpSettingRequest
            {
                IsEmailPasswordSignUpEnabled = true,
                IsSSoSignUpEnabled = false
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("sign_up_setting_exist");
        }

        [Fact]
        public async Task Save_TenantConfigPresent_Persists_AndReturnsItemId()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.SaveSignUpSettingAsync(It.IsAny<IamTenantConfiguration>())).Returns(Task.CompletedTask);

            var result = await service.SaveSignUpSettingAsync(new SaveSignUpSettingRequest
            {
                IsEmailPasswordSignUpEnabled = true,
                IsSSoSignUpEnabled = true
            });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().Be(TestDataBuilder.CreateTenantConfiguration().ItemId);
        }

        [Fact]
        public async Task SaveSignUpSettingBelongsToTheSystemUser()
        {
            var accessGrant = new Mock<Iam.DomainService.AccessGrant.IAccessGrantService>();
            accessGrant.Setup(d => d.AuthorizeSystemOnlyAsync("signup-settings")).ReturnsAsync(false);
            var service = new AccountService(
                _loggerMock.Object, _repositoryMock.Object, _iamServiceMock.Object, _cacheClientMock.Object, _tenantsMock.Object,
                _accountValidatorMock.Object, _changePasswordValidatorMock.Object, _recoverValidatorMock.Object,
                _userMutationMock.Object, _resourceMutationMock.Object, _captchaServiceMock.Object, _captchaConfigurationServiceMock.Object,
                _userActivityDispatcherMock.Object, new SignupOrganizationResolver(_resourceRepositoryMock.Object),
                accessGrant: accessGrant.Object);

            var result = await service.SaveSignUpSettingAsync(new SaveSignUpSettingRequest { DefaultRolesForNewUserOnSignUp = ["admin"] });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey(Iam.DomainService.AccessGrant.AccessGrantErrors.GrantNotAllowed);
            _repositoryMock.Verify(r => r.SaveSignUpSettingAsync(It.IsAny<IamTenantConfiguration>()), Times.Never);
        }

        private AccountService CreateServiceWithGrantExistence(List<string> storedRoles, List<string> storedPermissions)
        {
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration
            {
                ItemId = "config-1", DefaultRolesForNewUserOnSignUp = storedRoles, DefaultPermissionsForNewUserOnSignUp = storedPermissions
            });
            _repositoryMock.Setup(r => r.SaveSignUpSettingAsync(It.IsAny<IamTenantConfiguration>())).Returns(Task.CompletedTask);
            return new AccountService(
                _loggerMock.Object, _repositoryMock.Object, _iamServiceMock.Object, _cacheClientMock.Object, _tenantsMock.Object,
                _accountValidatorMock.Object, _changePasswordValidatorMock.Object, _recoverValidatorMock.Object,
                _userMutationMock.Object, _resourceMutationMock.Object, _captchaServiceMock.Object, _captchaConfigurationServiceMock.Object,
                _userActivityDispatcherMock.Object, new SignupOrganizationResolver(_resourceRepositoryMock.Object),
                grantExistence: new GrantExistenceCheck(InMemoryGrantExistenceRepository.Standard("org-acme")));
        }

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        public async Task SaveSignUpSetting_UnknownDefault_IsRefusedAndNothingIsSaved(string value)
        {
            var service = CreateServiceWithGrantExistence([], []);

            (await service.SaveSignUpSettingAsync(new SaveSignUpSettingRequest { DefaultRolesForNewUserOnSignUp = ["known", value] }))
                .Errors.Should().Equal(new Dictionary<string, string> { ["DefaultRolesForNewUserOnSignUp"] = "Unknown role: " + value });
            (await service.SaveSignUpSettingAsync(new SaveSignUpSettingRequest { DefaultPermissionsForNewUserOnSignUp = [value] }))
                .Errors.Should().Equal(new Dictionary<string, string> { ["DefaultPermissionsForNewUserOnSignUp"] = "Unknown permission: " + value });

            _repositoryMock.Verify(r => r.SaveSignUpSettingAsync(It.IsAny<IamTenantConfiguration>()), Times.Never);
        }

        [Fact]
        public async Task SaveSignUpSetting_ValuesOfAnyOrganization_AndOldBadOnes_AreSaved_AndOldBadOnesCanBeRemoved()
        {
            var service = CreateServiceWithGrantExistence(["ghost"], ["ghost"]);

            (await service.SaveSignUpSettingAsync(new SaveSignUpSettingRequest
            {
                IsSSoSignUpEnabled = true, DefaultRolesForNewUserOnSignUp = ["ghost", "known", "elsewhere"], DefaultPermissionsForNewUserOnSignUp = ["ghost"]
            })).IsSuccess.Should().BeTrue();
            (await service.SaveSignUpSettingAsync(new SaveSignUpSettingRequest { DefaultRolesForNewUserOnSignUp = ["known"] })).IsSuccess.Should().BeTrue();

            _repositoryMock.Verify(r => r.SaveSignUpSettingAsync(It.IsAny<IamTenantConfiguration>()), Times.Exactly(2));
        }

        [Fact]
        public async Task Get_TenantConfigMissing_ReturnsAllDisabled()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync((IamTenantConfiguration?)null);

            var result = await service.GetSignUpSettingAsync();

            result.Should().ContainKey("isSignUpEnable");
            ((bool)result["isSignUpEnable"]).Should().BeFalse();
        }

        [Fact]
        public async Task Get_TenantConfigPresent_EmailAndSsoDisabled_ReturnsIsSignUpEnableFalse()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration(isEmailPasswordSignUpEnabled: false, isSsoSignUpEnabled: false));

            var result = await service.GetSignUpSettingAsync();

            ((bool)result["isSignUpEnable"]).Should().BeFalse();
            ((bool)result["isEmailPasswordSignUpEnabled"]).Should().BeFalse();
            ((bool)result["isSSoSignUpEnabled"]).Should().BeFalse();
        }

        [Fact]
        public async Task Get_TenantConfigPresent_EmailEnabled_ReturnsCorrespondingFlags()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration(isEmailPasswordSignUpEnabled: true, isSsoSignUpEnabled: false));

            var result = await service.GetSignUpSettingAsync();

            ((bool)result["isSignUpEnable"]).Should().BeTrue();
            ((bool)result["isEmailPasswordSignUpEnabled"]).Should().BeTrue();
            ((bool)result["isSSoSignUpEnabled"]).Should().BeFalse();
        }

        // ---------- #822 email code (OTP) sign-up switch ----------

        [Fact]
        public async Task EmailOtp_H1_NeverSaved_ReadsFalse_OnBothReads()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());

            var result = await service.GetSignUpSettingAsync();

            ((bool)result["isEmailOtpSignUpEnabled"]).Should().BeFalse();

            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync((IamTenantConfiguration?)null);
            ((bool)(await service.GetSignUpSettingAsync())["isEmailOtpSignUpEnabled"]).Should().BeFalse();
        }

        [Fact]
        public async Task EmailOtp_OnDoesNotChangeIsSignUpEnable_WhichKeepsItsPasswordOrSsoMeaning()
        {
            var service = CreateService();
            var configuration = TestDataBuilder.CreateTenantConfiguration(isEmailPasswordSignUpEnabled: false, isSsoSignUpEnabled: false);
            configuration.IsEmailOtpSignUpEnabled = true;
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(configuration);

            var result = await service.GetSignUpSettingAsync();

            ((bool)result["isEmailOtpSignUpEnabled"]).Should().BeTrue();
            ((bool)result["isSignUpEnable"]).Should().BeFalse();
        }

        [Theory]
        [InlineData(null, true, true)]
        [InlineData(null, false, false)]
        [InlineData(true, false, true)]
        [InlineData(false, true, false)]
        public async Task EmailOtp_H2_C16_Save_SetsTheSwitchOnlyWhenSent(bool? sent, bool stored, bool expected)
        {
            var service = CreateService();
            var configuration = TestDataBuilder.CreateTenantConfiguration();
            configuration.IsEmailOtpSignUpEnabled = stored;
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(configuration);
            IamTenantConfiguration? saved = null;
            _repositoryMock.Setup(r => r.SaveSignUpSettingAsync(It.IsAny<IamTenantConfiguration>()))
                .Callback<Blocks.Genesis.Entities.Iam.TenantConfiguration>(c => saved = (IamTenantConfiguration)c)
                .Returns(Task.CompletedTask);

            var result = await service.SaveSignUpSettingAsync(new SaveSignUpSettingRequest
            {
                IsEmailPasswordSignUpEnabled = true,
                IsEmailOtpSignUpEnabled = sent
            });

            result.IsSuccess.Should().BeTrue();
            saved!.IsEmailOtpSignUpEnabled.Should().Be(expected);
            saved.IsEmailPasswordSignUpEnabled.Should().BeTrue();
        }

        #endregion

        #region UnlockAccount

        [Fact]
        public async Task Unlock_NullOrEmptyUserId_ReturnsUserIdRequired()
        {
            var service = CreateService();
            var result = await service.UnlockAccountAsync(string.Empty);
            result.Errors.Should().ContainKey("UserId");
        }

        [Fact]
        public async Task Unlock_UserNotFound_ReturnsUserNotFound()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-x")).ReturnsAsync((User?)null);

            var result = await service.UnlockAccountAsync("u-x");

            result.Errors.Should().ContainKey("UserId");
        }

        [Fact]
        public async Task Unlock_Success_ResetsCounters_AndSendsUnlockedEmail()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            user.FailedLoginCount = 5;
            user.LockoutCount = 2;
            user.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10);
            user.LastFailedLoginUtc = DateTime.UtcNow;
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);

            var result = await service.UnlockAccountAsync(user.ItemId);

            result.IsSuccess.Should().BeTrue();
            _repositoryMock.Verify(r => r.UpdateUserAsync(It.Is<User>(u =>
                u.FailedLoginCount == 0 &&
                u.LockoutCount == 0 &&
                u.LockoutUntilUtc == null &&
                u.LastFailedLoginUtc == null)),
                Times.Once);
            _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Once);
        }

        [Fact]
        public async Task Unlock_EmailThrows_StillReturnsIsSuccessTrue()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
            _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>())).ThrowsAsync(new Exception("boom"));

            var result = await service.UnlockAccountAsync(user.ItemId);

            result.IsSuccess.Should().BeTrue();
        }

        #endregion

        #region SendAccountLocked / Unlocked Notifications

        [Fact]
        public async Task NotifyLocked_NullUserOrNotice_Throws()
        {
            var service = CreateService();
            await FluentActions.Awaiting(() => service.NotifyAccountLockedAsync(null!, new AccountLockNotice("failed_logins", "", "")))
                .Should().ThrowAsync<ArgumentNullException>();
            await FluentActions.Awaiting(() => service.NotifyAccountLockedAsync(TestDataBuilder.CreateUser(), null!))
                .Should().ThrowAsync<ArgumentNullException>();
        }

        [Fact]
        public async Task SendUnlocked_NullUser_Throws()
        {
            var service = CreateService();
            var act = async () => await service.SendAccountUnlockedNotificationAsync(null!);
            await act.Should().ThrowAsync<ArgumentNullException>();
        }

        [Fact]
        public async Task SendUnlocked_NoEmail_SkipsSending()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            user.Email = null;

            await service.SendAccountUnlockedNotificationAsync(user);

            _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Never);
        }

        [Fact]
        public async Task SendUnlocked_WithEmail_SendsMail_WithUnlockedPurpose()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            SendMail? captured = null;
            _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>()))
                .Callback<SendMail>(m => captured = m)
                .ReturnsAsync(true);

            await service.SendAccountUnlockedNotificationAsync(user);

            captured.Should().NotBeNull();
            captured!.Purpose.Should().Be("AccountUnlockedNotification");
        }

        [Fact]
        public async Task SendUnlocked_EmailThrows_DoesNotRethrow()
        {
            var service = CreateService();
            var user = TestDataBuilder.CreateUser();
            _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>())).ThrowsAsync(new Exception("boom"));

            var act = async () => await service.SendAccountUnlockedNotificationAsync(user);
            await act.Should().NotThrowAsync();
        }

        #endregion

        #region Signup organization profile

        /// <summary>
        /// Arranges the happy path for a signup that creates an organization.
        /// </summary>
        private void ArrangeOrgSignup(string orgId = "org-xyz")
        {
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _resourceMutationMock.Setup(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = orgId });
            _userMutationMock.Setup(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "u-new" });
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);
            _repositoryMock.Setup(r => r.GetUserByIdAsync("u-new")).ReturnsAsync(TestDataBuilder.CreateUser());
        }

        /// <summary>The CreateOrganizationRequest the service actually built.</summary>
        private CreateOrganizationRequest CapturedOrgRequest()
        {
            var captured = _resourceMutationMock.Invocations
                .Where(i => i.Method.Name == nameof(IResourceMutationService.CreateOrganizationAsync))
                .Select(i => i.Arguments[0] as CreateOrganizationRequest)
                .LastOrDefault();

            captured.Should().NotBeNull("the service should have called CreateOrganizationAsync");
            return captured!;
        }

        [Fact]
        public async Task Signup_NestedOrganizationProfile_MapsEveryAllowedField()
        {
            var service = CreateService();
            ArrangeOrgSignup();

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo
                {
                    Name = "Acme",
                    Description = "Org desc",
                    Email = "billing@acme.com",
                    PhoneNumber = "+8801700000000",
                    WebsiteUrl = "https://acme.com",
                    Industry = "Software",
                    TimeZone = "UTC",
                    Currency = "CHF",
                    DateFormat = "dd/MM/yyyy",
                    TimeFormat = "hh:mm tt",
                    Locale = "de-CH",
                    LogoUrl = "https://acme.com/logo.png",
                    Addresses = new List<Address> { new() { Name = "HQ", City = "Zurich", Country = "CH", IsPrimary = true } },
                    Theme = new Theme { Name = "default", PrimaryColor = "#124091" }
                }
            });

            result.IsSuccess.Should().BeTrue();

            var org = CapturedOrgRequest();
            org.Name.Should().Be("Acme");
            org.Description.Should().Be("Org desc");
            org.Email.Should().Be("billing@acme.com");
            org.PhoneNumber.Should().Be("+8801700000000");
            org.WebsiteUrl.Should().Be("https://acme.com");
            org.Industry.Should().Be("Software");
            org.TimeZone.Should().Be("UTC");
            org.Currency.Should().Be("CHF");
            org.DateFormat.Should().Be("dd/MM/yyyy");
            org.TimeFormat.Should().Be("hh:mm tt");
            org.Locale.Should().Be("de-CH");
            org.LogoUrl.Should().Be("https://acme.com/logo.png");
            org.Addresses.Should().ContainSingle(a => a.City == "Zurich");
            org.Theme!.PrimaryColor.Should().Be("#124091");
            org.CreatedFrom.Should().Be(CreatedFrom.ConstructSignup);
        }

        [Fact]
        public async Task Signup_OrganizationProfile_NeverSetsMemberRoleDefaults()
        {
            // The escalation guard: DefaultRoleForMembers is inherited by every user created into
            // the org, so nothing an anonymous caller sends may ever reach it.
            var service = CreateService();
            ArrangeOrgSignup();

            await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo { Name = "Acme" }
            });

            var org = CapturedOrgRequest();
            org.DefaultRoleForMembers.Should().BeEmpty();
            org.DefaultPermissionsForMembers.Should().BeEmpty();
        }

        [Fact]
        public async Task Signup_OrganizationAttributes_AreNormalizedNotStoredAsJsonElement()
        {
            var service = CreateService();
            ArrangeOrgSignup();

            // Exactly how the values arrive after ASP.NET model binding.
            var bound = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(
                "{\"plan\":\"pro\",\"seats\":10,\"trial\":true,\"revenue\":1250.5}")!;

            await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo { Name = "Acme", Attributes = bound }
            });

            var attributes = CapturedOrgRequest().Attributes;
            attributes["plan"].Should().Be("pro");
            attributes["seats"].Should().Be(10L, "integers must not be widened to double");
            attributes["trial"].Should().Be(true);
            attributes["revenue"].Should().Be(1250.5);
            attributes.Values.Should().NotContain(v => v is System.Text.Json.JsonElement);
        }

        [Fact]
        public async Task Signup_LegacyFlatOrganizationName_StillWorks()
        {
            var service = CreateService();
            ArrangeOrgSignup();

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                OrganizationName = "Legacy Org",
                OrganizationDescription = "Legacy desc"
            });

            result.IsSuccess.Should().BeTrue();
            CapturedOrgRequest().Name.Should().Be("Legacy Org");
            CapturedOrgRequest().Description.Should().Be("Legacy desc");
        }

        [Fact]
        public async Task Signup_NestedNameWinsOverLegacyFlatName()
        {
            var service = CreateService();
            ArrangeOrgSignup();

            await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                OrganizationName = "Legacy Org",
                Organization = new SignupOrganizationInfo { Name = "Nested Org" }
            });

            CapturedOrgRequest().Name.Should().Be("Nested Org");
        }

        [Fact]
        public async Task Signup_OrgNameOnlyInNestedObject_PassesRequiredNameValidation()
        {
            var service = CreateService();
            ArrangeOrgSignup();

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo { Name = "Acme" }
            });

            // A successful signup returns a null Errors dictionary, so success itself is the
            // assertion that the required-name rule was satisfied by the nested object alone.
            result.IsSuccess.Should().BeTrue();
            CapturedOrgRequest().Name.Should().Be("Acme");
        }

        [Fact]
        public async Task Signup_NoOrganizationNameAnywhere_ReturnsRequiredError()
        {
            var service = CreateService();

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo { Description = "no name" }
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("OrganizationName");
        }

        [Fact]
        public async Task Signup_InvalidOrganizationProfile_IsRejectedBeforeAnythingIsCreated()
        {
            var service = CreateService();
            ArrangeOrgSignup();

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo { Name = "Acme", Email = "not-an-email" }
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("Email");
            _resourceMutationMock.Verify(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()), Times.Never);
            _userMutationMock.Verify(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()), Times.Never);
        }

        [Fact]
        public async Task Signup_Success_CreatesTheOrganization_ButReportsNoIds()
        {
            var service = CreateService();
            ArrangeOrgSignup("org-xyz");

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo { Name = "Acme" }
            });

            // Pentest M6: an existing account could not return these, so nobody does.
            result.IsSuccess.Should().BeTrue();
            result.OrganizationId.Should().BeNull();
            result.ItemId.Should().BeNull();
            _resourceMutationMock.Verify(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()), Times.Once);
        }

        [Fact]
        public async Task Signup_WithoutOrgCreation_ReportsNoOrganizationId()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _userMutationMock.Setup(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "u-new" });

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeTrue();
            result.OrganizationId.Should().BeNull();
            // Assert what is stored, not only the response. Multi-org is off here (C12), so the
            // user is still created in "default" with the sign-up roles, and "default" is reported as null.
            _userMutationMock.Verify(m => m.CreateUserAsync(It.Is<CreateUserRequest>(r =>
                r.OrganizationId == "default"
                && r.Roles!.SequenceEqual(SignupDefaultRoles)
                && r.Permissions!.SequenceEqual(SignupDefaultPermissions))), Times.Once);
            _userMutationMock.Verify(m => m.CreateSignupUserWithoutOrganizationAsync(It.IsAny<CreateUserRequest>()), Times.Never);
        }

        [Fact]
        public async Task Signup_DuplicateOrgName_ReturnsSuggestionsAndCreatesNothing()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _resourceMutationMock.Setup(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()))
                .ReturnsAsync(new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string> { { "name_already_exists", "Organization with same name already exists." } }
                });
            _organizationNameResolverMock.Setup(r => r.SuggestAvailableNamesAsync("Acme", It.IsAny<int>()))
                .ReturnsAsync(new List<string> { "Acme 4821", "Acme 7204" });

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo { Name = "Acme" }
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("name_already_exists");
            result.OrganizationNameSuggestions.Should().Equal("Acme 4821", "Acme 7204");
            _userMutationMock.Verify(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()), Times.Never,
                "a duplicate name must leave no user behind");
        }

        [Fact]
        public async Task Signup_NonDuplicateOrgFailure_ReturnsNoSuggestions()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _resourceMutationMock.Setup(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()))
                .ReturnsAsync(new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string> { { "org_creation_disabled", "disabled" } }
                });

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo { Name = "Acme" }
            });

            result.OrganizationNameSuggestions.Should().BeEmpty();
            _organizationNameResolverMock.Verify(r => r.SuggestAvailableNamesAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        }

        [Fact]
        public async Task Signup_UserCreationFails_StillRollsBackTheOrganization()
        {
            var service = CreateService();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(TestDataBuilder.CreateTenantConfiguration());
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User?)null);
            _resourceMutationMock.Setup(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "org-xyz" });
            _userMutationMock.Setup(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { "creation_failed", "x" } } });

            var result = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                CreateOrganizationDuringSignup = true,
                Organization = new SignupOrganizationInfo { Name = "Acme" }
            });

            result.IsSuccess.Should().BeFalse();
            _resourceMutationMock.Verify(r => r.DeleteOrganizationAsync("org-xyz"), Times.Once);
        }

        #endregion

        #region Signup auto-join

        private const string TargetOrgId = "org-sales";

        private static IamTenantConfiguration MultiOrgConfig(bool autoJoin, bool creation = false, string? target = TargetOrgId)
        {
            var config = TestDataBuilder.CreateTenantConfiguration();
            config.IsMultiOrgEnabled = true;
            config.AllowOrgCreationFromSignup = creation;
            config.IsSignupAutoJoinEnabled = autoJoin;
            config.SignupAutoJoinOrganizationId = target;
            return config;
        }

        private void ArrangeNewEmailSignup(IamTenantConfiguration config, Organization? target)
        {
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(config);
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User)null!);
            _resourceRepositoryMock.Setup(r => r.GetOrganizationById(TargetOrgId)).ReturnsAsync(target!);
            _userMutationMock.Setup(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "u-new" });
            _userMutationMock.Setup(m => m.CreateSignupUserWithoutOrganizationAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "u-new" });
            _resourceMutationMock.Setup(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = true, ItemId = "org-acme" });
        }

        private static Organization EnabledTarget() => new() { ItemId = TargetOrgId, Name = "Sales" };

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task H5_Signup_AutoJoinOn_NoCreate_JoinsTheTarget_WithSignupRoles(bool creation)
        {
            ArrangeNewEmailSignup(MultiOrgConfig(autoJoin: true, creation: creation), EnabledTarget());

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "a@x.io" });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().BeNull("sign-up answers every email the same way");
            result.OrganizationId.Should().BeNull("sign-up answers every email the same way");
            _userMutationMock.Verify(m => m.CreateUserAsync(It.Is<CreateUserRequest>(r =>
                r.OrganizationId == TargetOrgId
                && r.Roles!.SequenceEqual(SignupDefaultRoles)
                && r.Permissions!.SequenceEqual(SignupDefaultPermissions))), Times.Once);
            _userMutationMock.Verify(m => m.CreateSignupUserWithoutOrganizationAsync(It.IsAny<CreateUserRequest>()), Times.Never);
            _resourceMutationMock.Verify(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()), Times.Never);
            // The resolver's own target lookup. User creation is mocked here, so its reads are not counted;
            // the whole sign-up is pinned in B1_C16_Signup_RealCreatePath_ReadsFourTimesForARealTarget_ZeroOtherwise.
            _resourceRepositoryMock.Verify(r => r.GetOrganizationById(It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task H5_Signup_AutoJoinToDefault_JoinsDefault_WithoutAnyOrganizationRead()
        {
            ArrangeNewEmailSignup(MultiOrgConfig(autoJoin: true, target: "default"), null);

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "a@x.io" });

            result.IsSuccess.Should().BeTrue();
            result.OrganizationId.Should().BeNull("sign-up answers every email the same way");
            _userMutationMock.Verify(m => m.CreateUserAsync(It.Is<CreateUserRequest>(r => r.OrganizationId == "default")), Times.Once);
            _resourceRepositoryMock.Verify(r => r.GetOrganizationById(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task H7_Signup_AutoJoinAndCreationOn_CreateChosen_JoinsOnlyTheNewOrganization()
        {
            ArrangeNewEmailSignup(MultiOrgConfig(autoJoin: true, creation: true), EnabledTarget());

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest
            {
                Email = "a@x.io",
                CreateOrganizationDuringSignup = true,
                OrganizationName = "Acme"
            });

            result.IsSuccess.Should().BeTrue();
            _userMutationMock.Verify(m => m.CreateUserAsync(It.Is<CreateUserRequest>(r => r.OrganizationId == "org-acme")), Times.Once);
            _userMutationMock.Verify(m => m.CreateUserAsync(It.Is<CreateUserRequest>(r => r.OrganizationId == TargetOrgId)), Times.Never);
            _resourceRepositoryMock.Verify(r => r.GetOrganizationById(It.IsAny<string>()), Times.Never,
                "choosing to create never consults the auto-join target");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task H8_Signup_MultiOrgAutoJoinOff_NoCreate_StoresNoOrganization(bool creation)
        {
            ArrangeNewEmailSignup(MultiOrgConfig(autoJoin: false, creation: creation), null);

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "a@x.io" });

            result.IsSuccess.Should().BeTrue();
            _userMutationMock.Verify(m => m.CreateSignupUserWithoutOrganizationAsync(It.Is<CreateUserRequest>(r =>
                r.Email == "a@x.io" && r.UserPassType == UserPassType.Password)), Times.Once);
            _userMutationMock.Verify(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()), Times.Never);
            _resourceRepositoryMock.Verify(r => r.GetOrganizationById(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task Signup_NoOrganizationCreateFails_PropagatesItsErrors()
        {
            ArrangeNewEmailSignup(MultiOrgConfig(autoJoin: false), null);
            _userMutationMock.Setup(m => m.CreateSignupUserWithoutOrganizationAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { "Email", "Email invalid" } } });

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "a@x.io" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("Email");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task C6_Signup_TargetMissingOrDisabled_Fails_AndWritesNothing(bool exists)
        {
            ArrangeNewEmailSignup(
                MultiOrgConfig(autoJoin: true, creation: true),
                exists ? new Organization { ItemId = TargetOrgId, Name = "Sales", IsDisabled = true } : null);

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "a@x.io" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainSingle();
            result.Errors!["signup_organization_unavailable"].Should().Be("This project's organization isn't available right now.");
            _userMutationMock.Verify(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()), Times.Never);
            _userMutationMock.Verify(m => m.CreateSignupUserWithoutOrganizationAsync(It.IsAny<CreateUserRequest>()), Times.Never);
            _resourceMutationMock.Verify(r => r.CreateOrganizationAsync(It.IsAny<CreateOrganizationRequest>(), It.IsAny<string?>()), Times.Never);
            _iamServiceMock.Verify(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Never);
        }

        [Fact]
        public async Task C7_Signup_TargetUnavailable_ResubmittingWithCreate_Succeeds()
        {
            ArrangeNewEmailSignup(MultiOrgConfig(autoJoin: true, creation: true), null);
            var service = CreateService();

            var join = await service.SignupAccountAsync(new SignupUserRequest { Email = "a@x.io" });
            var create = await service.SignupAccountAsync(new SignupUserRequest
            {
                Email = "a@x.io",
                CreateOrganizationDuringSignup = true,
                OrganizationName = "AJ Org 2"
            });

            join.Errors.Should().ContainKey("signup_organization_unavailable");
            create.IsSuccess.Should().BeTrue();
            _userMutationMock.Verify(m => m.CreateUserAsync(It.Is<CreateUserRequest>(r => r.OrganizationId == "org-acme")), Times.Once);
        }

        [Fact]
        public async Task Signup_JoinTargetUserCreationFails_NeverRollsBackTheTarget()
        {
            ArrangeNewEmailSignup(MultiOrgConfig(autoJoin: true), EnabledTarget());
            _userMutationMock.Setup(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()))
                .ReturnsAsync(new BaseMutationResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { "creation_failed", "x" } } });

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "a@x.io" });

            result.IsSuccess.Should().BeFalse();
            _resourceMutationMock.Verify(r => r.DeleteOrganizationAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task C10_Signup_ExistingActiveUser_AutoJoinOn_LeavesMembershipsUnchanged()
        {
            var existing = TestDataBuilder.CreateUser(active: true, isVerified: true);
            var organizationsBefore = existing.OrganizationIds.ToList();
            var rolesBefore = existing.Roles.Keys.ToList();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(MultiOrgConfig(autoJoin: true));
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(existing);
            _resourceRepositoryMock.Setup(r => r.GetOrganizationById(TargetOrgId)).ReturnsAsync(EnabledTarget());

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            // The same answer a new email gets; the account holder is mailed instead.
            result.IsSuccess.Should().BeTrue();
            existing.OrganizationIds.Should().Equal(organizationsBefore);
            existing.Roles.Keys.Should().Equal(rolesBefore);
            _userMutationMock.Verify(m => m.CreateUserAsync(It.IsAny<CreateUserRequest>()), Times.Never);
            _userMutationMock.Verify(m => m.CreateSignupUserWithoutOrganizationAsync(It.IsAny<CreateUserRequest>()), Times.Never);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task C6_C10_Signup_TargetUnavailable_RefusesAnExistingEmailExactlyLikeANewOne(bool emailHasAccount)
        {
            // The unavailable-target refusal runs before the account lookup, like the organization checks, so
            // it cannot tell whether the email has an account.
            ArrangeNewEmailSignup(MultiOrgConfig(autoJoin: true), null);
            if (emailHasAccount)
            {
                _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>()))
                    .ReturnsAsync(TestDataBuilder.CreateUser(active: true, isVerified: true));
            }

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainSingle().Which.Key.Should().Be("signup_organization_unavailable");
            _repositoryMock.Verify(r => r.GetUserByEmailAsync(It.IsAny<string>()), Times.Never);
            _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Never);
        }

        [Fact]
        public async Task C11_Signup_PendingUser_AutoJoinOn_ResendsActivation_WithoutMovingTheAccount()
        {
            var pending = TestDataBuilder.CreateUser(active: false, isVerified: false);
            var organizationsBefore = pending.OrganizationIds.ToList();
            var rolesBefore = pending.Roles.Keys.ToList();
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(MultiOrgConfig(autoJoin: true));
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync(pending);
            _resourceRepositoryMock.Setup(r => r.GetOrganizationById(TargetOrgId)).ReturnsAsync(EnabledTarget());
            _iamServiceMock.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "u@example.com" });

            result.IsSuccess.Should().BeTrue();
            result.OrganizationId.Should().BeNull();
            pending.OrganizationIds.Should().Equal(organizationsBefore);
            pending.Roles.Keys.Should().Equal(rolesBefore);
            _iamServiceMock.Verify(s => s.SendActivationToEmailAsync(pending, It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            _repositoryMock.Verify(r => r.UpdateUserAsync(It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task C12_Signup_MultiOrgOff_AutoJoinStored_StillLandsInDefault()
        {
            var config = TestDataBuilder.CreateTenantConfiguration();
            config.IsSignupAutoJoinEnabled = true;
            config.SignupAutoJoinOrganizationId = TargetOrgId;
            ArrangeNewEmailSignup(config, EnabledTarget());

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest { Email = "a@x.io" });

            result.IsSuccess.Should().BeTrue();
            result.OrganizationId.Should().BeNull();
            _userMutationMock.Verify(m => m.CreateUserAsync(It.Is<CreateUserRequest>(r => r.OrganizationId == "default")), Times.Once);
            _resourceRepositoryMock.Verify(r => r.GetOrganizationById(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task Signup_UnreachableSsoBranch_KeepsItsOriginalDefaultPlacement()
        {
            // IsSsoSignup is forced off by POST auth/signup; the branch is out of scope and must not change.
            var config = MultiOrgConfig(autoJoin: true);
            config.IsSSoSignUpEnabled = true;
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(config);
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User)null!);
            _userMutationMock.Setup(m => m.CreateUserFromSsoAsync(It.IsAny<CreateUserViaSsoRequest>()))
                .ReturnsAsync(new BaseMutationResponse { ItemId = "u-sso", IsSuccess = true });

            var result = await CreateService().SignupAccountAsync(new SignupUserRequest
            {
                Email = "u@example.com",
                IsSsoSignup = true,
                Provider = "google",
                ExternalUserId = "ext-1"
            });

            result.IsSuccess.Should().BeTrue();
            _userMutationMock.Verify(m => m.CreateUserFromSsoAsync(It.Is<CreateUserViaSsoRequest>(r => r.OrganizationId == "default")), Times.Once);
            _resourceRepositoryMock.Verify(r => r.GetOrganizationById(It.IsAny<string>()), Times.Never);
        }

        /// <summary>
        /// Sign-up through the real UserManagementMutationService and CreateUserValidator, counting organization
        /// reads by id. Against the spec's budget of one extra read (B1/C16), the measured delta is:
        /// 4 reads for a real auto-join target (the resolver's check, the validator's existence check, and
        /// ApplyOrganizationDefaultsAsync twice -- the last three are the existing CreateUserAsync path), and 0 when
        /// auto-join is off or the target is "default".
        /// </summary>
        [Theory]
        [InlineData(true, TargetOrgId, 4)]
        [InlineData(false, TargetOrgId, 0)]
        [InlineData(true, "default", 0)]
        public async Task B1_C16_Signup_RealCreatePath_ReadsFourTimesForARealTarget_ZeroOtherwise(bool autoJoin, string target, int expectedReads)
        {
            // Anonymous, as on the hosted sign-up page.
            BlocksContext.SetContext(null);
            var config = MultiOrgConfig(autoJoin: autoJoin, target: target);
            _repositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(config);
            _repositoryMock.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User)null!);
            _resourceRepositoryMock.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(config);
            _resourceRepositoryMock.Setup(r => r.GetOrganizationById(TargetOrgId)).ReturnsAsync(EnabledTarget());

            var userRepository = new Mock<IUserRepository>();
            userRepository.Setup(r => r.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((User)null!);
            User? stored = null;
            userRepository.Setup(r => r.CreateUserAsync(It.IsAny<User>())).Callback<User>(u => stored = u).ReturnsAsync(true);
            var messages = new Mock<IMessageClient>();
            messages.Setup(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<UserMutationEvent>>())).Returns(Task.CompletedTask);

            var realMutation = new UserManagementMutationService(
                NullLogger<UserManagementMutationService>.Instance,
                new CreateUserValidator(userRepository.Object, Mock.Of<Iam.DomainService.Configurations.IIamConfigurationRepository>(), _resourceRepositoryMock.Object, XUnitTest.IamTests.Users.EmailPolicyStub.Blocking().Object),
                Mock.Of<IValidator<UpdateUserRequest>>(),
                Mock.Of<IValidator<UpdateMyAccountRequest>>(),
                _iamServiceMock.Object,
                userRepository.Object,
                messages.Object,
                _cacheClientMock.Object,
                _tenantsMock.Object,
                _userActivityDispatcherMock.Object,
                null,
                _resourceRepositoryMock.Object);
            var service = new AccountService(
                _loggerMock.Object, _repositoryMock.Object, _iamServiceMock.Object, _cacheClientMock.Object, _tenantsMock.Object,
                _accountValidatorMock.Object, _changePasswordValidatorMock.Object, _recoverValidatorMock.Object,
                realMutation, _resourceMutationMock.Object, _captchaServiceMock.Object, _captchaConfigurationServiceMock.Object,
                _userActivityDispatcherMock.Object,
                new SignupOrganizationResolver(_resourceRepositoryMock.Object));

            var result = await service.SignupAccountAsync(new SignupUserRequest { Email = "a@x.io" });

            result.IsSuccess.Should().BeTrue(string.Join(",", result.Errors?.Keys ?? Enumerable.Empty<string>()));
            stored.Should().NotBeNull();
            _resourceRepositoryMock.Verify(r => r.GetOrganizationById(It.IsAny<string>()), Times.Exactly(expectedReads));
        }

        #endregion
    }
}