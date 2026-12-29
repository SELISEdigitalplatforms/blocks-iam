using System.Text.Json;
using Blocks.Genesis;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Iam.DomainService.Dtos;
using Iam.DomainService.Notifications;
using XUnitTest.IamTests.Notifications;
using Iam.DomainService.Entities;
using Iam.DomainService.Enums;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Dtos;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Utilities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.IamTests.Users
{
    public class UserManagementMutationServiceTests : IDisposable
    {
        private readonly Mock<IValidator<CreateUserRequest>> _createValidator = new();
        private readonly Mock<IValidator<UpdateUserRequest>> _updateValidator = new();
        private readonly Mock<IValidator<UpdateMyAccountRequest>> _myAccountValidator = new();
        private readonly Mock<IIdentityAccessManagementService> _iam = new();
        private readonly Mock<IUserRepository> _userRepo = new();
        private readonly Mock<IMessageClient> _message = new();
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly Mock<IUserActivityDispatcher> _activity = new();
        private readonly Mock<IResourceRepository> _resourceRepo = new();

        public UserManagementMutationServiceTests()
        {
            BlocksContext.IsTestMode = true;
            InstallContext();
            _createValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            _updateValidator.Setup(v => v.Validate(It.IsAny<UpdateUserRequest>()))
                .Returns(new ValidationResult());
            _myAccountValidator.Setup(v => v.Validate(It.IsAny<UpdateMyAccountRequest>()))
                .Returns(new ValidationResult());
            _message.Setup(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<UserMutationEvent>>())).Returns(Task.CompletedTask);
            _message.Setup(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<UserStatusChangedEvent>>())).Returns(Task.CompletedTask);
            _message.Setup(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<CreateUserViaSsoEvent>>())).Returns(Task.CompletedTask);
            _activity.Setup(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>())).Returns(Task.CompletedTask);
            _iam.Setup(i => i.HashPassword(It.IsAny<string>(), It.IsAny<string>())).Returns((string p, string s) => "hash:" + p);
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration());
            _userRepo.Setup(r => r.CreateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _userRepo.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
        }

        private static void InstallContext(string userId = "actor-1", string orgId = "default")
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: userId, impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: orgId,
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private UserManagementMutationService Create() =>
            new(NullLogger<UserManagementMutationService>.Instance, _createValidator.Object, _updateValidator.Object, _myAccountValidator.Object,
                _iam.Object, _userRepo.Object, _message.Object, _cache.Object, _tenants.Object, _activity.Object,
                null, _resourceRepo.Object, null, emailPolicy: _emailPolicy.Object);

        private Mock<IEmailSignupPolicy> _emailPolicy = EmailPolicyStub.Blocking();

        private static ValidationResult Invalid(string prop = "Email", string msg = "required") =>
            new(new[] { new ValidationFailure(prop, msg) });

        // ---------- CreateUserAsync ----------

        [Fact]
        public async Task CreateUser_ValidatorThrows_FailsTheRequestRatherThanAllowingIt()
        {
            // This service mocks its validator, so the assertion here is narrow but still worth
            // pinning: whatever escapes validation must fail the request rather than be converted
            // into a success or an ordinary validation error. The blacklist lookup itself is
            // exercised against the real validator in CreateUserValidatorTests.
            _createValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateUserRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException("root database unreachable"));

            var act = async () => await Create().CreateUserAsync(new CreateUserRequest { Email = "a@b.com", Password = "Passw0rd!" });

            await act.Should().ThrowAsync<TimeoutException>();
        }

        [Fact]
        public async Task CreateUser_ValidationFails_ReturnsErrors()
        {
            _createValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Invalid());

            var result = await Create().CreateUserAsync(new CreateUserRequest { Email = "" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("Email");
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task CreateUser_HappyPath_CreatesUser_SendsEvent()
        {
            var result = await Create().CreateUserAsync(new CreateUserRequest { Email = " New@Test.com ", Password = "pw" });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().NotBeNullOrWhiteSpace();
            _userRepo.Verify(r => r.CreateUserAsync(It.Is<User>(u => u.Email == "new@test.com")), Times.Once);
            _message.Verify(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<UserMutationEvent>>()), Times.Once);
        }

        [Fact]
        public async Task CreateUser_SendMailOmitted_EventAsksForActivationMail()
        {
            await Create().CreateUserAsync(new CreateUserRequest { Email = "new@test.com", Password = "pw" });

            _message.Verify(m => m.SendToConsumerAsync(
                It.Is<ConsumerMessage<UserMutationEvent>>(c => c.Payload.SendMail)), Times.Once);
        }

        [Fact]
        public async Task CreateUser_EventCarriesTheInviterAndOrganization()
        {
            await Create().CreateUserAsync(new CreateUserRequest { Email = "new@test.com", Password = "pw", OrganizationId = "org-1" });

            _message.Verify(m => m.SendToConsumerAsync(
                It.Is<ConsumerMessage<UserMutationEvent>>(c => c.Payload.InvitedBy == "actor-1" && c.Payload.OrganizationId != null)), Times.Once);
        }

        [Fact]
        public async Task CreateUser_SendMailFalse_StillCreates_EventSuppressesActivationMail()
        {
            var result = await Create().CreateUserAsync(new CreateUserRequest { Email = "new@test.com", Password = "pw", SendMail = false });

            result.IsSuccess.Should().BeTrue();
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Once);
            _message.Verify(m => m.SendToConsumerAsync(
                It.Is<ConsumerMessage<UserMutationEvent>>(c => !c.Payload.SendMail)), Times.Once);
        }

        [Fact]
        public void CreateUserRequest_SendMailAbsentFromJson_DefaultsToTrue()
        {
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

            System.Text.Json.JsonSerializer.Deserialize<CreateUserRequest>("""{"email":"a@b.com"}""", options)!
                .SendMail.Should().BeTrue();
            System.Text.Json.JsonSerializer.Deserialize<CreateUserRequest>("""{"email":"a@b.com","sendMail":false}""", options)!
                .SendMail.Should().BeFalse();
        }

        [Fact]
        public void UserMutationEvent_QueuedBeforeSendMailExisted_StillSendsActivationMail()
        {
            // A message published by the previous build carries no SendMail field at all.
            var queued = System.Text.Json.JsonSerializer.Deserialize<UserMutationEvent>(
                $$"""{"ItemId":"u1","Action":{{(int)MutationEventType.Create}}}""");

            queued!.SendMail.Should().BeTrue();
        }

        [Fact]
        public async Task CreateUser_EmailIsInAnotherOrganization_GrantsTheOrganizationInsteadOfDuplicating()
        {
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-2")).ReturnsAsync(new Organization { Name = "Org2" });
            var existing = new User
            {
                ItemId = "existing-1",
                Email = "dupe@test.com",
                OrganizationIds = new List<string> { "org-1" },
                Roles = new Dictionary<string, List<string>> { ["org-1"] = new() { "admin" } }
            };
            _userRepo.Setup(r => r.GetUserByEmailAsync("dupe@test.com")).ReturnsAsync(existing);

            var result = await Create().CreateUserAsync(new CreateUserRequest
            {
                Email = "dupe@test.com", OrganizationId = "org-2", Roles = new List<string> { "member" }
            });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().Be("existing-1");
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            _userRepo.Verify(r => r.UpdateUserAsync(existing), Times.Once);
            existing.OrganizationIds.Should().BeEquivalentTo(new[] { "org-1", "org-2" });
            existing.Roles["org-1"].Should().BeEquivalentTo(new[] { "admin" }, "the org they already belonged to is untouched");
            existing.Roles["org-2"].Should().BeEquivalentTo(new[] { "member" });
        }

        [Fact]
        public async Task CreateUser_EmailBelongsToAnAccountWithNoOrganizations_GrantsTheOrganizationInsteadOfDuplicating()
        {
            // The shape that actually produced a duplicate in production: an SSO-provisioned
            // account with an empty OrganizationIds list. No organization id can ever match an
            // empty list, so an organization-scoped lookup answers "not found" for every invite.
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-2")).ReturnsAsync(new Organization { Name = "Org2" });
            var orphan = new User { ItemId = "orphan-1", Email = "orphan@test.com", OrganizationIds = new List<string>() };
            _userRepo.Setup(r => r.GetUserByEmailAsync("orphan@test.com")).ReturnsAsync(orphan);

            var result = await Create().CreateUserAsync(new CreateUserRequest
            {
                Email = "orphan@test.com", OrganizationId = "org-2", Roles = new List<string> { "member" }
            });

            result.ItemId.Should().Be("orphan-1");
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            orphan.OrganizationIds.Should().BeEquivalentTo(new[] { "org-2" });
        }

        [Fact]
        public async Task CreateUser_EmailAlreadyInTheTargetOrganization_UpdatesAccessWithoutDuplicating()
        {
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-1")).ReturnsAsync(new Organization { Name = "Org1" });
            var existing = new User
            {
                ItemId = "existing-1",
                Email = "member@test.com",
                OrganizationIds = new List<string> { "org-1" },
                Roles = new Dictionary<string, List<string>> { ["org-1"] = new() { "member" } }
            };
            _userRepo.Setup(r => r.GetUserByEmailAsync("member@test.com")).ReturnsAsync(existing);

            var result = await Create().CreateUserAsync(new CreateUserRequest
            {
                Email = "member@test.com", OrganizationId = "org-1", Roles = new List<string> { "admin" }
            });

            result.ItemId.Should().Be("existing-1");
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            existing.OrganizationIds.Should().BeEquivalentTo(new[] { "org-1" }, "re-inviting must not list the organization twice");
            existing.Roles["org-1"].Should().BeEquivalentTo(new[] { "admin" });
        }

        [Fact]
        public async Task CreateUser_MembershipHeldOnlyViaRolesKey_KeepsThoseRolesInsteadOfWipingThem()
        {
            // Membership is a three-way test (OrganizationIds / Roles keys / Permissions keys).
            // Reading OrganizationIds alone sees this account as a new joiner and overwrites the
            // roles it already holds with an empty list.
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-1")).ReturnsAsync(new Organization { Name = "Org1" });
            var existing = new User
            {
                ItemId = "existing-1",
                Email = "skewed@test.com",
                OrganizationIds = new List<string>(),
                Roles = new Dictionary<string, List<string>> { ["org-1"] = new() { "admin" } }
            };
            _userRepo.Setup(r => r.GetUserByEmailAsync("skewed@test.com")).ReturnsAsync(existing);

            var result = await Create().CreateUserAsync(new CreateUserRequest
            {
                Email = "skewed@test.com", OrganizationId = "org-1", Roles = new List<string>()
            });

            result.ItemId.Should().Be("existing-1");
            existing.Roles["org-1"].Should().BeEquivalentTo(new[] { "admin" });
            existing.OrganizationIds.Should().BeEquivalentTo(new[] { "org-1" }, "the record is brought back in step while we are here");
        }

        [Fact]
        public async Task CreateUser_GrantingAnExistingAccount_StillHonoursThePermissionCap()
        {
            // The cap lives in ProcessCreateUserAsync, which the grant path skips -- without a
            // check of its own an invite would be a way around it.
            var existing = new User { ItemId = "existing-1", Email = "capped@test.com", OrganizationIds = new List<string>() };
            _userRepo.Setup(r => r.GetUserByEmailAsync("capped@test.com")).ReturnsAsync(existing);

            var result = await Create().CreateUserAsync(new CreateUserRequest
            {
                Email = "capped@test.com",
                Permissions = new List<string> { "p1", "p2", "p3", "p4", "p5", "p6" }
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey(nameof(CreateUserRequest.Permissions));
            _userRepo.Verify(r => r.UpdateUserAsync(It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task UpdateUserAccessControl_NoOrganizationAnywhere_IsRefusedRatherThanThrowing()
        {
            InstallContext(orgId: null!);
            _userRepo.Setup(r => r.GetUserByIdAsync("u-1"))
                .ReturnsAsync(new User { ItemId = "u-1", OrganizationIds = new List<string>() });

            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "u-1", OrganizationId = null
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey(nameof(UpdateUserAccessControlRequest.OrganizationId));
        }

        [Fact]
        public async Task CreateUser_CallerScopedToAnotherOrganization_IsRefused()
        {
            // Without this the merge above becomes an escalation route: org-1's admin could name
            // org-2 in the body and hand roles inside org-2 to an account they do not administer.
            InstallContext(orgId: "org-1");
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-2")).ReturnsAsync(new Organization { Name = "Org2" });

            var result = await Create().CreateUserAsync(new CreateUserRequest
            {
                Email = "victim@test.com", OrganizationId = "org-2", Roles = new List<string> { "admin" }
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey(nameof(CreateUserRequest.OrganizationId));
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            _userRepo.Verify(r => r.UpdateUserAsync(It.IsAny<User>()), Times.Never);
        }

        [Theory]
        [InlineData("no-org")]
        [InlineData("")]
        [InlineData(null)]
        public async Task CreateUser_AuthenticatedCallerWithoutARealOrganization_IsRefused(string? tokenOrganizationId)
        {
            // "no-org" and a missing org claim must not read as tenant-wide reach. Only the
            // explicit "default" scope may name an arbitrary organization.
            InstallContext(orgId: tokenOrganizationId!);
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-2")).ReturnsAsync(new Organization { Name = "Org2" });

            var result = await Create().CreateUserAsync(new CreateUserRequest
            {
                Email = "victim@test.com", OrganizationId = "org-2", Roles = new List<string> { "admin" }
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey(nameof(CreateUserRequest.OrganizationId));
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            _userRepo.Verify(r => r.UpdateUserAsync(It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task CreateUser_UnauthenticatedCaller_IsAllowed_SoAnonymousSignupStillWorks()
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: null,
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));

            var result = await Create().CreateUserAsync(new CreateUserRequest { Email = "signup@test.com" });

            result.IsSuccess.Should().BeTrue();
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Once);
        }

        [Fact]
        public async Task CreateUser_TooManyPermissions_ReturnsValidationError()
        {
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            var command = new CreateUserRequest
            {
                Email = "x@test.com",
                OrganizationId = "org-9",
                Permissions = new List<string> { "p1", "p2", "p3", "p4", "p5", "p6" }
            };
            _resourceRepo.Setup(r => r.GetOrganizationById("org-9")).ReturnsAsync((Organization)null!);

            var result = await Create().CreateUserAsync(command);

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey(nameof(command.Permissions));
        }

        [Fact]
        public async Task ProcessCreateUser_MultiOrg_UsesOrgDefaultsForRolesAndPermissions()
        {
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-5")).ReturnsAsync(new Organization
            {
                Name = "Org5",
                DefaultRoleForMembers = new List<string> { "member" },
                DefaultPermissionsForMembers = new List<string> { "read" }
            });

            var command = new CreateUserRequest { Email = "y@test.com", OrganizationId = "org-5", Roles = new(), Permissions = null! };
            var id = await Create().ProcessCreateUserAsync(command);

            id.Should().NotBeNullOrWhiteSpace();
            command.Roles.Should().Contain("member");
            command.Permissions.Should().Contain("read");
        }

        [Theory]
        [InlineData(null, "de-CH", "de-CH")]
        [InlineData("  ", "de-CH", "de-CH")]
        [InlineData(null, null, "en-US")]
        [InlineData("fr-FR", "de-CH", "fr-FR")]
        public async Task ProcessCreateUser_Language_FallsBackToProjectDefault(string? requested, string? projectDefault, string expected)
        {
            _userRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration { DefaultLanguage = projectDefault });

            await Create().ProcessCreateUserAsync(new CreateUserRequest { Email = "lang@test.com", Language = requested });

            _userRepo.Verify(r => r.CreateUserAsync(It.Is<User>(u => u.Language == expected)), Times.Once);
        }

        [Fact]
        public async Task ProcessSsoUser_NoLanguage_UsesProjectDefaultLanguage()
        {
            _userRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration { DefaultLanguage = "de-CH" });

            await Create().ProcessSsoUserAsync(new CreateUserViaSsoRequest
            {
                Email = "sso-lang@test.com", Platform = "github", OrganizationId = "default"
            });

            _userRepo.Verify(r => r.CreateUserAsync(It.Is<User>(u => u.Language == "de-CH")), Times.Once);
        }

        [Fact]
        public void MapUser_NoPassword_LeavesPasswordEmpty_AndPendingVerification()
        {
            var user = Create().MapUser(new CreateUserRequest { Email = " Z@Test.com ", Password = null, VerifiedType = UserVerifiedType.None });

            user.Password.Should().BeEmpty();
            user.Status.Should().Be(UserLifecycleStatus.PendingVerification);
            user.Email.Should().Be("z@test.com");
            user.UserName.Should().Be("z@test.com");
        }

        [Fact]
        public void MapUser_WithPassword_HashesAndPendingVerification()
        {
            var user = Create().MapUser(new CreateUserRequest { Email = "z@test.com", Password = "secret", VerifiedType = UserVerifiedType.Email });

            user.Password.Should().Be("hash:secret");
            user.Status.Should().Be(UserLifecycleStatus.PendingVerification);
            user.EmailVerifiedAtUtc.Should().NotBeNull();
        }

        [Theory]
        [InlineData(null, UserVerifiedType.Email)] // the invite form
        [InlineData("Passw0rd!", UserVerifiedType.Email)]
        [InlineData("Passw0rd!", UserVerifiedType.None)]
        public async Task CreateUser_IsStoredPending_UntilActivated(string? password, UserVerifiedType verifiedType)
        {
            // #752
            User? stored = null;
            _userRepo.Setup(r => r.CreateUserAsync(It.IsAny<User>())).Callback<User>(u => stored = u).ReturnsAsync(true);

            var result = await Create().CreateUserAsync(new CreateUserRequest { Email = "new@test.com", Password = password, VerifiedType = verifiedType });

            result.IsSuccess.Should().BeTrue();
            stored!.Status.Should().Be(UserLifecycleStatus.PendingVerification);
            stored.Active.Should().BeFalse();
            stored.IsVerified.Should().BeFalse();
            stored.VerifiedType.Should().Be(verifiedType);
            UserAccountStates.Resolve(stored.Active, stored.Status, stored.IsVerified).ToString().Should().Be("PendingVerification");
        }

        // ---------- CreateSignupUserWithoutOrganizationAsync ----------

        [Fact]
        public async Task H8_CreateSignupUserWithoutOrganization_StoresNoMembership_AndTokenIsNoOrg()
        {
            BlocksContext.SetContext(null);
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            User? created = null;
            _userRepo.Setup(r => r.CreateUserAsync(It.IsAny<User>()))
                .Callback<User>(u => created = u)
                .ReturnsAsync(true);

            // Whatever organization, roles and permissions arrive are ignored on this path.
            var result = await Create().CreateSignupUserWithoutOrganizationAsync(new CreateUserRequest
            {
                Email = "New@Test.com",
                VerifiedType = UserVerifiedType.None,
                OrganizationId = "default",
                Roles = ["user"],
                Permissions = ["perm.read"],
                ClientId = "client-1",
                RedirectUri = "https://app/cb"
            });

            result.IsSuccess.Should().BeTrue();
            created.Should().NotBeNull();
            result.ItemId.Should().Be(created!.ItemId);
            created.Email.Should().Be("new@test.com");
            created.OrganizationIds.Should().BeEmpty();
            created.Roles.Should().BeEmpty();
            created.Permissions.Should().BeEmpty();
            created.Status.Should().Be(UserLifecycleStatus.PendingVerification);
            _message.Verify(m => m.SendToConsumerAsync(It.Is<ConsumerMessage<UserMutationEvent>>(e =>
                e.Payload.ItemId == created.ItemId && e.Payload.ClientId == "client-1")), Times.Once);
            _resourceRepo.Verify(r => r.GetOrganizationById(It.IsAny<string>()), Times.Never);

            OrganizationScopeResolver.Resolve(true, created, null, (u, org) =>
                    !string.IsNullOrWhiteSpace(org) && (u.OrganizationIds.Contains(org) || u.Roles.ContainsKey(org) || u.Permissions.ContainsKey(org)))
                .ClaimValue.Should().Be(IdpConstants.NoOrganizationId);
        }

        [Fact]
        public async Task CreateSignupUserWithoutOrganization_IgnoresOnlyTheOrganizationRule()
        {
            _createValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult(new[]
                {
                    new ValidationFailure(nameof(CreateUserRequest.OrganizationId), "Organization id is required when multi organization is enabled")
                }));

            var accepted = await Create().CreateSignupUserWithoutOrganizationAsync(new CreateUserRequest { Email = "a@test.com" });

            accepted.IsSuccess.Should().BeTrue();

            _createValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateUserRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult(new[]
                {
                    new ValidationFailure(nameof(CreateUserRequest.OrganizationId), "required"),
                    new ValidationFailure("Email", "Email invalid")
                }));

            var rejected = await Create().CreateSignupUserWithoutOrganizationAsync(new CreateUserRequest { Email = "not-an-email" });

            rejected.IsSuccess.Should().BeFalse();
            rejected.Errors.Should().ContainKey("Email");
            rejected.Errors.Should().NotContainKey(nameof(CreateUserRequest.OrganizationId));
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Once, "only the accepted request writes a user");
        }

        [Fact]
        public async Task C10_CreateSignupUserWithoutOrganization_ExistingEmail_ChangesNothing()
        {
            var existing = new User
            {
                ItemId = "existing-1",
                Email = "dupe@test.com",
                OrganizationIds = ["org-1"],
                Roles = new Dictionary<string, List<string>> { ["org-1"] = ["admin"] }
            };
            _userRepo.Setup(r => r.GetUserByEmailAsync("dupe@test.com")).ReturnsAsync(existing);

            var result = await Create().CreateSignupUserWithoutOrganizationAsync(new CreateUserRequest { Email = "dupe@test.com" });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().Be("existing-1");
            existing.OrganizationIds.Should().Equal("org-1");
            existing.Roles.Keys.Should().Equal("org-1");
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            _userRepo.Verify(r => r.UpdateUserAsync(It.IsAny<User>()), Times.Never);
            _message.Verify(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<UserMutationEvent>>()), Times.Never);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task C14_CreateUser_BlankOrganizationOnMultiOrg_StillLandsInDefault_NeverNoOrganization(string? organizationId)
        {
            // The admin, gRPC and queue paths all go through CreateUserAsync; ApplyOrganizationDefaultsAsync keeps
            // filling a blank organization with "default", so none of them can produce the sign-up-only shape.
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            User? created = null;
            _userRepo.Setup(r => r.CreateUserAsync(It.IsAny<User>()))
                .Callback<User>(u => created = u)
                .ReturnsAsync(true);

            var result = await Create().CreateUserAsync(new CreateUserRequest { Email = "admin-made@test.com", OrganizationId = organizationId });

            result.IsSuccess.Should().BeTrue();
            created!.OrganizationIds.Should().Equal("default");
            created.Roles.Keys.Should().Equal("default");
        }

        [Fact]
        public void C14_NoOrganizationPath_IsNotSelectableFromTheCreateRequest()
        {
            // Nothing on the request body that admin create, gRPC or queue messages bind to can ask for "no
            // organization": the only way in is the separate sign-up-only method.
            typeof(CreateUserRequest).GetProperties()
                .Select(p => p.Name)
                .Should().NotContain(name => name.Contains("NoOrganization", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("WithoutOrganization", StringComparison.OrdinalIgnoreCase));
            typeof(UserManagementMutationService).GetMethod(nameof(UserManagementMutationService.CreateUserAsync))!
                .GetParameters().Should().ContainSingle();
        }

        // ---------- UpdateUserAsync ----------

        [Fact]
        public async Task UpdateUser_ValidationFails_ReturnsErrors()
        {
            _updateValidator.Setup(v => v.Validate(It.IsAny<UpdateUserRequest>())).Returns(Invalid("ItemId"));

            var result = await Create().UpdateUserAsync(new UpdateUserRequest { ItemId = "" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("ItemId");
        }

        [Fact]
        public async Task UpdateUser_NotFound_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync((User)null!);

            var result = await Create().UpdateUserAsync(new UpdateUserRequest { ItemId = "u1" });

            result.Errors.Should().ContainKey("ItemId");
        }

        [Fact]
        public async Task UpdateUser_RepositoryFails_ReturnsUnsuccessful()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(new User { ItemId = "u1", OrganizationIds = new List<string> { "default" } });
            _userRepo.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(false);

            var result = await Create().UpdateUserAsync(new UpdateUserRequest { ItemId = "u1", OrganizationId = "default" });

            result.IsSuccess.Should().BeFalse();
        }

        // ---------- UpdateUserAsync: attributes ----------
        //
        // Attributes were previously write-once: UpdateUserRequest had no such field at all, so
        // Construct could not edit a user's bag once created. The tri-state below is what the FE
        // relies on to render and save that bag.

        private static Dictionary<string, object> Bind(string json) =>
            JsonSerializer.Deserialize<Dictionary<string, object>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        private User ExistingUser(Dictionary<string, object>? attributes = null)
        {
            var user = new User
            {
                ItemId = "u1",
                OrganizationIds = new List<string> { "default" },
                Attributes = attributes ?? new Dictionary<string, object> { { "existing", "kept" } }
            };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);
            return user;
        }

        [Fact]
        public async Task UpdateUser_AttributesOmitted_LeavesStoredBagUntouched()
        {
            var user = ExistingUser();

            await Create().UpdateUserAsync(new UpdateUserRequest { ItemId = "u1", OrganizationId = "default" });

            user.Attributes.Should().ContainKey("existing");
        }

        [Fact]
        public async Task UpdateUser_AttributesEmpty_ClearsBag()
        {
            var user = ExistingUser();

            await Create().UpdateUserAsync(new UpdateUserRequest
            {
                ItemId = "u1",
                OrganizationId = "default",
                Attributes = new Dictionary<string, object>()
            });

            user.Attributes.Should().BeEmpty();
        }

        [Fact]
        public async Task UpdateUser_AttributesProvided_ReplaceBagWholesale()
        {
            var user = ExistingUser();

            await Create().UpdateUserAsync(new UpdateUserRequest
            {
                ItemId = "u1",
                OrganizationId = "default",
                Attributes = Bind("{\"plan\":\"pro\",\"seats\":10}")
            });

            // Wholesale replace, not a per-key merge: "existing" is gone.
            user.Attributes.Should().NotContainKey("existing");
            user.Attributes["plan"].Should().Be("pro");
            user.Attributes["seats"].Should().Be(10L);
        }

        [Fact]
        public async Task UpdateUser_AttributesAreNormalized_NotStoredAsJsonElement()
        {
            // The regression: an unnormalized bag persists as { "_t": "JsonElement" } and then
            // throws "Unknown discriminator value" on every subsequent read.
            var user = ExistingUser();

            await Create().UpdateUserAsync(new UpdateUserRequest
            {
                ItemId = "u1",
                OrganizationId = "default",
                Attributes = Bind("{\"meta\":{\"region\":\"eu\"}}")
            });

            user.Attributes.Values.Should().NotContain(v => v is JsonElement);
            ((Dictionary<string, object>)user.Attributes["meta"])["region"].Should().Be("eu");
        }

        // ---------- DeactivateUserAsync ----------

        [Fact]
        public async Task Deactivate_NotFound_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("missing")).ReturnsAsync((User)null!);

            var result = await Create().DeactivateUserAsync(new DeactivateUserRequest { UserId = "missing" });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey("user_not_found");
        }

        [Fact]
        public async Task Deactivate_HappyPath_DisablesUser()
        {
            var user = new User { ItemId = "u1", Active = true };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            var result = await Create().DeactivateUserAsync(new DeactivateUserRequest { UserId = "u1" });

            result.IsSuccess.Should().BeTrue();
            user.Active.Should().BeFalse();
            user.Status.Should().Be(UserLifecycleStatus.Disabled);
            _message.Verify(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<UserStatusChangedEvent>>()), Times.Once);
        }

        private UserManagementMutationService CreateWithTerminator(IUserSessionTerminator? terminator) =>
            new(NullLogger<UserManagementMutationService>.Instance, _createValidator.Object, _updateValidator.Object, _myAccountValidator.Object,
                _iam.Object, _userRepo.Object, _message.Object, _cache.Object, _tenants.Object, _activity.Object,
                null, _resourceRepo.Object, null, userSessionTerminator: terminator);

        [Fact]
        public async Task Deactivate_EndsAllSessionsOfTheUserInline()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(new User { ItemId = "u1", Active = true });
            var terminator = new Mock<IUserSessionTerminator>();

            var result = await CreateWithTerminator(terminator.Object).DeactivateUserAsync(new DeactivateUserRequest { UserId = "u1" });

            result.IsSuccess.Should().BeTrue();
            terminator.Verify(t => t.EndAllSessionsAsync("u1", "user_deactivated"), Times.Once);
            _iam.Verify(i => i.SendToQueueAsync(It.IsAny<string>(), It.IsAny<LogoutAllEvent>()), Times.Never);
        }

        [Fact]
        public async Task Deactivate_InlineSessionEndFails_QueuesLogoutAllAndStillSucceeds()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(new User { ItemId = "u1", Active = true });
            var terminator = new Mock<IUserSessionTerminator>();
            terminator.Setup(t => t.EndAllSessionsAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ThrowsAsync(new InvalidOperationException("store down"));

            var result = await CreateWithTerminator(terminator.Object).DeactivateUserAsync(new DeactivateUserRequest { UserId = "u1" });

            result.IsSuccess.Should().BeTrue();
            _iam.Verify(i => i.SendToQueueAsync(IdpConstants.AuthenticationQueue, It.Is<LogoutAllEvent>(e => e.UserId == "u1")), Times.Once);
        }

        [Fact]
        public async Task Deactivate_NoTerminatorWired_QueuesLogoutAll()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(new User { ItemId = "u1", Active = true });

            var result = await CreateWithTerminator(null).DeactivateUserAsync(new DeactivateUserRequest { UserId = "u1" });

            result.IsSuccess.Should().BeTrue();
            _iam.Verify(i => i.SendToQueueAsync(IdpConstants.AuthenticationQueue, It.Is<LogoutAllEvent>(e => e.UserId == "u1")), Times.Once);
        }

        // ---------- ActivateUserAsync ----------

        [Fact]
        public async Task Activate_MissingUserId_ReturnsError()
        {
            var result = await Create().ActivateUserAsync(new ActivateUserByAdminRequest { UserId = "", Reason = "valid reason" });
            result.Errors.Should().ContainKey(nameof(ActivateUserByAdminRequest.UserId));
        }

        [Fact]
        public async Task Activate_ShortReason_ReturnsError()
        {
            var result = await Create().ActivateUserAsync(new ActivateUserByAdminRequest { UserId = "u1", Reason = "hi" });
            result.Errors.Should().ContainKey(nameof(ActivateUserByAdminRequest.Reason));
        }

        [Fact]
        public async Task Activate_UserNotFound_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync((User)null!);
            var result = await Create().ActivateUserAsync(new ActivateUserByAdminRequest { UserId = "u1", Reason = "reinstate now" });
            result.Errors.Should().ContainKey(nameof(ActivateUserByAdminRequest.UserId));
        }

        [Fact]
        public async Task Activate_AlreadyActive_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1"))
                .ReturnsAsync(new User { ItemId = "u1", Active = true, Status = UserLifecycleStatus.Active });
            var result = await Create().ActivateUserAsync(new ActivateUserByAdminRequest { UserId = "u1", Reason = "reinstate now" });
            result.Errors.Should().ContainKey(nameof(ActivateUserByAdminRequest.UserId));
        }

        [Fact]
        public async Task Activate_HappyPath_ActivatesAndAudits()
        {
            var user = new User { ItemId = "u1", Active = false, Status = UserLifecycleStatus.Disabled };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            var result = await Create().ActivateUserAsync(new ActivateUserByAdminRequest { UserId = "u1", Reason = "reinstate now" });

            result.IsSuccess.Should().BeTrue();
            user.Active.Should().BeTrue();
            user.Status.Should().Be(UserLifecycleStatus.Active);
            _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Event == "USER_ACTIVATED")), Times.Once);
        }

        [Fact]
        public async Task Activate_NewUserStoredPending_EndsActive()
        {
            // #752
            var user = Create().MapUser(new CreateUserRequest { Email = "new@test.com", VerifiedType = UserVerifiedType.Email });
            _userRepo.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);

            var result = await Create().ActivateUserAsync(new ActivateUserByAdminRequest { UserId = user.ItemId, Reason = "joined by phone" });

            result.IsSuccess.Should().BeTrue();
            user.Active.Should().BeTrue();
            user.Status.Should().Be(UserLifecycleStatus.Active);
        }

        // ---------- ActivateAndLinkSocialIdentityAsync ----------

        [Fact]
        public async Task ActivateAndLink_MissingFields_ReturnErrors()
        {
            var svc = Create();
            (await svc.ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest { UserId = "", Provider = "google", ProviderUserId = "p" }))
                .Errors.Should().ContainKey("UserId");
            (await svc.ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest { UserId = "u1", Provider = "", ProviderUserId = "p" }))
                .Errors.Should().ContainKey("Provider");
            (await svc.ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest { UserId = "u1", Provider = "google", ProviderUserId = "" }))
                .Errors.Should().ContainKey("ProviderUserId");
        }

        [Fact]
        public async Task ActivateAndLink_UserNotFound_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync((User)null!);
            var result = await Create().ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest { UserId = "u1", Provider = "google", ProviderUserId = "p" });
            result.Errors.Should().ContainKey("UserId");
        }

        [Fact]
        public async Task ActivateAndLink_AlreadyActiveVerified_ReturnsSuccessNoChange()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(new User { ItemId = "u1", Active = true, IsVerified = true });
            var result = await Create().ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest { UserId = "u1", Provider = "google", ProviderUserId = "p" });
            result.IsSuccess.Should().BeTrue();
            _userRepo.Verify(r => r.UpdateUserAsync(It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task ActivateAndLink_Disabled_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(new User { ItemId = "u1", Status = UserLifecycleStatus.Disabled });
            var result = await Create().ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest { UserId = "u1", Provider = "google", ProviderUserId = "p" });
            result.Errors.Should().ContainKey("account_disabled");
        }

        [Fact]
        public async Task ActivateAndLink_HappyPath_LinksIdentity()
        {
            var user = new User { ItemId = "u1", Active = false, IsVerified = false, Status = UserLifecycleStatus.PendingVerification, ExternalIdentities = null! };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            var result = await Create().ActivateAndLinkSocialIdentityAsync(new ActivateAndLinkSocialIdentityRequest { UserId = "u1", Provider = "google", ProviderUserId = "pid" });

            result.IsSuccess.Should().BeTrue();
            user.Active.Should().BeTrue();
            user.ExternalIdentities.Should().ContainSingle(e => e.Provider == "google" && e.ProviderUserId == "pid");
        }

        // ---------- UpdateUserAccessControlAsync ----------

        [Fact]
        public async Task UpdateAccessControl_NotFound_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync((User)null!);
            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest { UserId = "u1" });
            result.Errors.Should().ContainKey("UserId");
        }

        [Fact]
        public async Task UpdateAccessControl_OtherOrgActor_Denied()
        {
            InstallContext(orgId: "org-actor");
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(new User { ItemId = "u1" });
            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest { UserId = "u1", OrganizationId = "org-other" });
            result.Errors.Should().ContainKey("OrganizationId");
        }

        [Fact]
        public async Task UpdateAccessControl_OrgNotFound_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(new User { ItemId = "u1" });
            _resourceRepo.Setup(r => r.GetOrganizationById("org-5")).ReturnsAsync((Organization)null!);
            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest { UserId = "u1", OrganizationId = "org-5" });
            result.Errors.Should().ContainKey("OrganizationId");
        }

        [Fact]
        public async Task UpdateAccessControl_TooManyPermissions_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(new User { ItemId = "u1" });
            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "u1", OrganizationId = "default",
                Permissions = new List<string> { "1", "2", "3", "4", "5", "6" }
            });
            result.Errors.Should().ContainKey("Permissions");
        }

        [Fact]
        public async Task UpdateAccessControl_AddToOrg_HappyPath()
        {
            var user = new User { ItemId = "u1", OrganizationIds = new List<string>() };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "u1", OrganizationId = "default",
                Roles = new List<string> { "admin" }, Permissions = new List<string> { "read" }
            });

            result.IsSuccess.Should().BeTrue();
            user.OrganizationIds.Should().Contain("default");
            user.Roles["default"].Should().Contain("admin");
        }

        private static User MemberOfDefault(List<string> roles, List<string> permissions) => new()
        {
            ItemId = "u1",
            OrganizationIds = ["default"],
            Roles = new Dictionary<string, List<string>> { ["default"] = roles },
            Permissions = new Dictionary<string, List<string>> { ["default"] = permissions }
        };

        [Fact]
        public async Task UpdateAccessControl_LastPermissionSentEmpty_IsRemoved()
        {
            // The OS console sends the whole list, so unticking the last permission sends [].
            var user = MemberOfDefault(["admin"], ["read"]);
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "u1", OrganizationId = "default", Roles = ["admin"], Permissions = []
            });

            result.IsSuccess.Should().BeTrue();
            user.Roles["default"].Should().Equal("admin");
            user.Permissions["default"].Should().BeEmpty();
        }

        [Fact]
        public async Task UpdateAccessControl_RolesSentEmptyAlongsidePermissions_ClearsTheRoles()
        {
            var user = MemberOfDefault(["admin"], ["read"]);
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "u1", OrganizationId = "default", Roles = [], Permissions = ["write"]
            });

            user.Roles["default"].Should().BeEmpty();
            user.Permissions["default"].Should().Equal("write");
        }

        [Fact]
        public async Task UpdateAccessControl_OmittedList_IsKept()
        {
            // blocks-cli `users access-grant --roles editor` sends no permissions field at all.
            var user = MemberOfDefault(["admin"], ["read"]);
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "u1", OrganizationId = "default", Roles = ["editor"]
            });

            user.Roles["default"].Should().Equal("editor");
            user.Permissions["default"].Should().Equal("read");
        }

        [Fact]
        public async Task UpdateAccessControl_BothListsEmpty_OnAMember_ClearsAccessAndKeepsMembership()
        {
            // The console sends the whole lists; taking away a user's last role and last permission
            // sends roles [] and permissions []. The user stays in the organization with no access.
            var user = MemberOfDefault(["admin"], ["read"]);
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "u1", OrganizationId = "default", Roles = [], Permissions = []
            });

            result.IsSuccess.Should().BeTrue();
            user.Roles["default"].Should().BeEmpty();
            user.Permissions["default"].Should().BeEmpty();
            user.OrganizationIds.Should().Contain("default");
        }

        [Fact]
        public async Task UpdateAccessControl_LastRoleSentEmpty_WithNoPermissions_IsRemoved()
        {
            var user = MemberOfDefault(["admin"], []);
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "u1", OrganizationId = "default", Roles = [], Permissions = []
            });

            result.IsSuccess.Should().BeTrue();
            user.Roles["default"].Should().BeEmpty();
        }

        [Fact]
        public async Task UpdateAccessControl_BothListsOmitted_OnAMember_KeepsEverything()
        {
            var user = MemberOfDefault(["admin"], ["read"]);
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            var result = await Create().UpdateUserAccessControlAsync(new UpdateUserAccessControlRequest
            {
                UserId = "u1", OrganizationId = "default"
            });

            result.IsSuccess.Should().BeTrue();
            user.Roles["default"].Should().Equal("admin");
            user.Permissions["default"].Should().Equal("read");
        }

        // ---------- RevokeUserAccessControlAsync ----------

        [Fact]
        public async Task Revoke_MissingUserId_ReturnsError()
        {
            var result = await Create().RevokeUserAccessControlAsync(new RevokeUserAccessControlRequest { UserId = "" });
            result.Errors.Should().ContainKey("UserId");
        }

        [Fact]
        public async Task Revoke_NotFound_ReturnsError()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync((User)null!);
            var result = await Create().RevokeUserAccessControlAsync(new RevokeUserAccessControlRequest { UserId = "u1", OrganizationId = "default" });
            result.Errors.Should().ContainKey("UserId");
        }

        [Fact]
        public async Task Revoke_SelfRevoke_Denied()
        {
            _userRepo.Setup(r => r.GetUserByIdAsync("actor-1")).ReturnsAsync(new User { ItemId = "actor-1" });
            var result = await Create().RevokeUserAccessControlAsync(new RevokeUserAccessControlRequest { UserId = "actor-1", OrganizationId = "default" });
            result.Errors.Should().ContainKey("UserId");
        }

        [Fact]
        public async Task Revoke_HappyPath_RemovesOrg()
        {
            var user = new User
            {
                ItemId = "u1",
                OrganizationIds = new List<string> { "default", "org-2" },
                Roles = new Dictionary<string, List<string>> { ["default"] = new() { "r" } },
                Permissions = new Dictionary<string, List<string>> { ["default"] = new() { "p" } }
            };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            var result = await Create().RevokeUserAccessControlAsync(new RevokeUserAccessControlRequest { UserId = "u1", OrganizationId = "default" });

            result.IsSuccess.Should().BeTrue();
            user.OrganizationIds.Should().NotContain("default");
            user.Roles.Should().NotContainKey("default");
        }

        // ---------- CreateUserByEmailAsync ----------

        [Fact]
        public async Task CreateUserByEmail_HappyPath_CreatesAndDispatches()
        {
            var user = new User { ItemId = "new-id", Language = "en-US" };
            _userRepo.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(user);
            _userRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration { ActivationUrlLifetimeInMinutes = 60 });
            _userRepo.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iam.Setup(i => i.SendToQueueAsync(It.IsAny<string>(), It.IsAny<CreateUserByEmailPostEvent>())).Returns(Task.CompletedTask);

            var ok = await Create().CreateUserByEmailAsync(new CreateUserByEmailEvent
            {
                Email = "emailed@test.com", EventType = "AccountActivation", EventQueue = "q", OrganizationId = "default"
            });

            ok.Should().BeTrue();
            // Tenant-wide, not organization-scoped: an organization-scoped lookup reports "no such
            // user" for an account that lives in a different organization, which is what allowed
            // one email to end up with several accounts.
            _userRepo.Verify(r => r.GetUserByEmailAsync("emailed@test.com"), Times.Once);
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Once);
        }

        [Fact]
        public async Task CreateUserByEmail_EmailIsInAnotherOrganization_GrantsTheInvitedOrgInsteadOfDuplicating()
        {
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            var existing = new User
            {
                ItemId = "existing-1",
                Email = "emailed@test.com",
                Active = true,
                IsVerified = true,
                OrganizationIds = new List<string> { "org-1" }
            };
            _userRepo.Setup(r => r.GetUserByEmailAsync("emailed@test.com")).ReturnsAsync(existing);
            _iam.Setup(i => i.SendToQueueAsync(It.IsAny<string>(), It.IsAny<CreateUserByEmailPostEvent>())).Returns(Task.CompletedTask);

            var ok = await Create().CreateUserByEmailAsync(new CreateUserByEmailEvent
            {
                Email = "emailed@test.com", EventType = "AccountActivation", EventQueue = "q",
                OrganizationId = "org-2", Roles = new List<string> { "member" }
            });

            ok.Should().BeTrue();
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            existing.OrganizationIds.Should().BeEquivalentTo(new[] { "org-1", "org-2" });
            existing.Roles["org-2"].Should().BeEquivalentTo(new[] { "member" });
        }

        [Fact]
        public async Task CreateUserByEmail_RefusedEmail_CreatesNoAccount()
        {
            _emailPolicy = EmailPolicyStub.Blocking("mailinator.com");

            var ok = await Create().CreateUserByEmailAsync(new CreateUserByEmailEvent
            {
                Email = "invited@mailinator.com", EventType = "AccountActivation", EventQueue = "q", OrganizationId = "default"
            });

            ok.Should().BeFalse();
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            _iam.Verify(i => i.SendToQueueAsync(It.IsAny<string>(), It.IsAny<CreateUserByEmailPostEvent>()), Times.Never);
        }

        private const string RefusalDetail = "detail that must stay in this service";

        private CreateUserByEmailEvent RefusedInvitation(string reason, bool reportFailure)
        {
            if (reason == "email_not_allowed")
            {
                _emailPolicy = EmailPolicyStub.Blocking("blocked.test");
            }
            else if (reason == "signup_policy_not_met")
            {
                _userRepo.Setup(r => r.CreateUserAsync(It.IsAny<User>())).ThrowsAsync(new ValidationException(RefusalDetail));
            }

            return new CreateUserByEmailEvent
            {
                Email = "Invited@Blocked.test",
                EventType = "ProjectInvitation",
                EventQueue = "answers",
                OrganizationId = "default",
                TenantId = "t-1;t-2",
                ForceInvitation = true,
                Permissions = reason == "too_many_permissions" ? ["p1", "p2", "p3", "p4", "p5", "p6"] : null!,
                ReportFailure = reportFailure,
                RequestedByUserId = "owner-1"
            };
        }

        [Theory]
        [InlineData("too_many_permissions")]
        [InlineData("email_not_allowed")]
        [InlineData("signup_policy_not_met")]
        public async Task CreateUserByEmail_Refused_AnswersASenderThatAskedForRefusals(string reason)
        {
            var sent = new List<(string Queue, CreateUserByEmailPostEvent Event)>();
            _iam.Setup(i => i.SendToQueueAsync(It.IsAny<string>(), It.IsAny<CreateUserByEmailPostEvent>()))
                .Callback<string, CreateUserByEmailPostEvent>((queue, e) => sent.Add((queue, e)))
                .Returns(Task.CompletedTask);

            var invitation = RefusedInvitation(reason, reportFailure: true);
            var ok = await Create().CreateUserByEmailAsync(invitation);

            ok.Should().BeFalse();
            var (queue, answer) = sent.Should().ContainSingle().Subject;
            queue.Should().Be("answers");
            answer.Should().BeEquivalentTo(new CreateUserByEmailPostEvent
            {
                Key = "",
                UserId = "",
                EventType = "ProjectInvitation",
                TenantId = "t-1;t-2",
                ForceInvitation = true,
                KeyExpiresAtUtc = null,
                Success = false,
                FailureReason = reason,
                Email = "Invited@Blocked.test",
                RequestedByUserId = "owner-1"
            });
        }

        // A sender that does not know the Success field would take a refusal for a success.
        [Theory]
        [InlineData("too_many_permissions")]
        [InlineData("email_not_allowed")]
        [InlineData("signup_policy_not_met")]
        public async Task CreateUserByEmail_Refused_SendsNothingToASenderThatDidNotAsk(string reason)
        {
            var invitation = RefusedInvitation(reason, reportFailure: false);
            var ok = await Create().CreateUserByEmailAsync(invitation);

            ok.Should().BeFalse();
            _iam.Verify(i => i.SendToQueueAsync(It.IsAny<string>(), It.IsAny<CreateUserByEmailPostEvent>()), Times.Never);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CreateUserByEmail_Accepted_AnswersSuccessForTheRequester(bool reportFailure)
        {
            _userRepo.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(new User { ItemId = "new-id", Language = "en-US" });
            _userRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration { ActivationUrlLifetimeInMinutes = 60 });
            _userRepo.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);

            var ok = await Create().CreateUserByEmailAsync(new CreateUserByEmailEvent
            {
                Email = "emailed@test.com", EventType = "ProjectInvitation", EventQueue = "answers", TenantId = "t-1",
                ReportFailure = reportFailure, RequestedByUserId = "owner-1"
            });

            ok.Should().BeTrue();
            _iam.Verify(i => i.SendToQueueAsync("answers", It.Is<CreateUserByEmailPostEvent>(p =>
                p.Success == true && p.FailureReason == null && p.RequestedByUserId == "owner-1"
                && p.TenantId == "t-1" && !string.IsNullOrEmpty(p.UserId) && !string.IsNullOrEmpty(p.Key))), Times.Once);
        }

        // ---------- CreateUserFromSsoAsync ----------

        [Fact]
        public async Task CreateUserFromSso_RefusedByTheTenantsEmailRules_CreatesNoAccount()
        {
            _emailPolicy = EmailPolicyStub.Refusing(EmailRefusal.NotInTenantDomains, "test.com");

            var result = await Create().CreateUserFromSsoAsync(new CreateUserViaSsoRequest
            {
                Email = "sso@test.com", Platform = "google", OrganizationId = "default", ExternalUserId = "ext-1"
            });

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().ContainKey(UserManagementMutationService.EmailNotAllowedError);
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            _emailPolicy.Verify(p => p.CheckAsync(It.IsAny<IReadOnlyCollection<string>>(), EmailCheckScope.TenantOnly, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task CreateUserFromSso_HappyPath_CreatesUser()
        {
            var result = await Create().CreateUserFromSsoAsync(new CreateUserViaSsoRequest
            {
                Email = " Sso@Test.com ", Platform = "google", OrganizationId = "default", ExternalUserId = "ext-1"
            });

            result.IsSuccess.Should().BeTrue();
            _userRepo.Verify(r => r.CreateUserAsync(It.Is<User>(u => u.Email == "sso@test.com" && u.UserName == "sso@test.com" && u.ProvisioningSource == UserProvisioningSource.Social)), Times.Once);
            _message.Verify(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<CreateUserViaSsoEvent>>()), Times.Once);
        }

        [Fact]
        public async Task CreateUserFromSso_EmailAlreadyHasAnAccount_GrantsTheOrganizationInsteadOfDuplicating()
        {
            // SSO consent calls this on every exchange, not only for unknown emails, so without a
            // lookup each sign-in minted another account for the same person.
            var existing = new User
            {
                ItemId = "existing-1",
                Email = "sso@test.com",
                OrganizationIds = new List<string> { "default" }
            };
            _userRepo.Setup(r => r.GetUserByEmailAsync("sso@test.com")).ReturnsAsync(existing);

            var result = await Create().CreateUserFromSsoAsync(new CreateUserViaSsoRequest
            {
                Email = "sso@test.com", Platform = "microsoft", OrganizationId = "default", ExternalUserId = "ext-1"
            });

            result.IsSuccess.Should().BeTrue();
            result.ItemId.Should().Be("existing-1");
            _userRepo.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
            _message.Verify(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<CreateUserViaSsoEvent>>()), Times.Never,
                "an existing account is signing in, not signing up, so no welcome mail is due");
        }

        [Fact]
        public async Task ProcessSsoUser_LinksExternalIdentity_WhenExternalUserId()
        {
            var id = await Create().ProcessSsoUserAsync(new CreateUserViaSsoRequest
            {
                Email = "sso@test.com", Platform = "github", OrganizationId = "default", ExternalUserId = "gh-1"
            });
            id.Should().NotBeNullOrWhiteSpace();
            _userRepo.Verify(r => r.CreateUserAsync(It.Is<User>(u => u.ExternalIdentities.Any(e => e.ProviderUserId == "gh-1"))), Times.Once);
        }

        // ---------- Event executors ----------

        [Fact]
        public async Task ExecuteUserMutationViaSso_SendsWelcomeMail_WhenFlagged()
        {
            var user = new User { ItemId = "u1", Active = true };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);
            _iam.Setup(i => i.SendAccountActivationEmailAsync(user, "Welcome")).ReturnsAsync(true);

            await Create().ExecuteUserMutationViaSsoCommandAsync(new CreateUserViaSsoEvent
            {
                ItemId = "u1", Action = MutationEventType.Create, SendWelcomeMail = true, MailPurpose = "Welcome"
            });

            _iam.Verify(i => i.SendAccountActivationEmailAsync(user, "Welcome"), Times.Once);
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Once);
        }

        [Fact]
        public async Task ExecuteUserMutationCommand_SendsActivationAndActivity()
        {
            var user = new User { ItemId = "u1", Language = "en-US", MailPurpose = "AccountActivation" };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);
            _userRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration
            {
                ActivationUrlLifetimeInMinutes = 30,
                UseAccountActionBaseUrlAsDefault = true,
                AccountActionBaseUrl = "https://app.test"
            });
            _userRepo.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _iam.Setup(i => i.SendActivationToEmailAsync(user, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            await Create().ExecuteUserMutationCommandAsync(new UserMutationEvent { ItemId = "u1", Action = MutationEventType.Create });

            _iam.Verify(i => i.SendActivationToEmailAsync(user, It.Is<string>(s => s.StartsWith("https://app.test")), It.IsAny<string>()), Times.Once);
            _userRepo.Verify(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>()), Times.Once);
        }

        [Fact]
        public async Task ExecuteUserMutationCommand_CreateWithSendMailFalse_RecordsActivityWithoutActivationMail()
        {
            var user = new User { ItemId = "u1", Language = "en-US", MailPurpose = "AccountActivation" };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            await Create().ExecuteUserMutationCommandAsync(
                new UserMutationEvent { ItemId = "u1", Action = MutationEventType.Create, SendMail = false });

            _iam.Verify(i => i.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
            _userRepo.Verify(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>()), Times.Never);
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Once);
        }

        private User ArrangeInvitationUser(bool mailQueued)
        {
            var user = new User { ItemId = "u1", Email = "invitee@example.com", Language = "en-US", MailPurpose = "AccountActivation" };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);
            _userRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration
            {
                ActivationUrlLifetimeInMinutes = 30,
                UseAccountActionBaseUrlAsDefault = true,
                AccountActionBaseUrl = "https://app.test"
            });
            _userRepo.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);
            _iam.Setup(i => i.SendActivationToEmailAsync(user, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(mailQueued);
            return user;
        }

        private static UserMutationEvent InvitationEvent() => new()
        {
            ItemId = "u1", Action = MutationEventType.Create, InvitedBy = "admin-1", OrganizationId = "org-1"
        };

        [Fact]
        public async Task InvitationMail_NotQueued_TellsTheInviterWithIdsAndReasonOnly()
        {
            var user = ArrangeInvitationUser(mailQueued: false);
            var sender = new RecordingSender();

            await CreateWithSender(sender).ExecuteUserMutationCommandAsync(InvitationEvent());

            var sent = sender.Sent.Should().ContainSingle().Subject;
            sent.ConfigurationName.Should().Be("iam-invitation-mail-failed");
            sent.UserIds.Should().Equal("admin-1");
            sent.OrganizationId.Should().Be("org-1");
            var json = RecordingSender.PayloadJson(sent);
            json.Should().Contain("\"invitedUserId\":\"u1\"").And.Contain("\"reason\":\"not_queued\"");
            json.Should().NotContain(user.Email);
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Once);
        }

        [Fact]
        public async Task InvitationMail_Queued_SendsNoNotification()
        {
            ArrangeInvitationUser(mailQueued: true);
            var sender = new RecordingSender();

            await CreateWithSender(sender).ExecuteUserMutationCommandAsync(InvitationEvent());

            sender.Sent.Should().BeEmpty();
        }

        [Fact]
        public async Task InvitationMail_QueueThrows_TellsTheInviterAndStillThrowsForRetry()
        {
            ArrangeInvitationUser(mailQueued: true);
            _iam.Setup(i => i.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ThrowsAsync(new InvalidOperationException("broker down for invitee@example.com"));
            var sender = new RecordingSender();

            var act = async () => await CreateWithSender(sender).ExecuteUserMutationCommandAsync(InvitationEvent());

            await act.Should().ThrowAsync<InvalidOperationException>();
            var json = RecordingSender.PayloadJson(sender.Sent.Should().ContainSingle().Subject);
            json.Should().Contain("\"reason\":\"queue_error\"").And.NotContain("broker").And.NotContain("invitee@");
        }

        [Fact]
        public async Task InvitationMail_NotQueuedWithoutInviter_SendsNoNotification()
        {
            ArrangeInvitationUser(mailQueued: false);
            var sender = new RecordingSender();

            await CreateWithSender(sender).ExecuteUserMutationCommandAsync(
                new UserMutationEvent { ItemId = "u1", Action = MutationEventType.Create });

            sender.Sent.Should().BeEmpty();
        }

        private UserManagementMutationService CreateWithSender(IBuiltInNotificationSender sender) =>
            new(NullLogger<UserManagementMutationService>.Instance, _createValidator.Object, _updateValidator.Object, _myAccountValidator.Object,
                _iam.Object, _userRepo.Object, _message.Object, _cache.Object, _tenants.Object, _activity.Object,
                null, _resourceRepo.Object, null, notificationSender: sender);

        [Theory]
        [InlineData(MutationEventType.Update)]
        [InlineData(MutationEventType.Delete)]
        public async Task ExecuteUserMutationCommand_NonCreate_RecordsActivityWithoutActivationMail(MutationEventType action)
        {
            // Revoke-access and the activate paths raise Update for existing users; they must
            // not be sent a new activation link.
            var user = new User { ItemId = "u1", Language = "en-US", MailPurpose = "AccountActivation", Active = true };
            _userRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(user);

            await Create().ExecuteUserMutationCommandAsync(new UserMutationEvent { ItemId = "u1", Action = action });

            _iam.Verify(i => i.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _cache.Verify(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never);
            _userRepo.Verify(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>()), Times.Never);
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Once);
        }
    }
}
