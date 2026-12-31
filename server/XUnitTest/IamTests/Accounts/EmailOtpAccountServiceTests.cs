using System.Text.Json;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using FluentValidation;
using Iam.DomainService.Accounts;
using Iam.DomainService.Actions;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace XUnitTest.IamTests.Accounts
{
    /// <summary>
    /// Spec #822 §6 "Account decision" and "New user": classifying the account behind a proven email (C13), activating
    /// a pending one (H9) and creating a new one (H5, H6) with the real <c>MapUser</c> and action publishing.
    /// </summary>
    public sealed class EmailOtpAccountServiceTests : IDisposable
    {
        private readonly Mock<IIdentityAccessManagementRepository> _repo = new();
        private readonly Mock<IUserRepository> _users = new();
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<IUserActivityDispatcher> _activity = new();
        private readonly Mock<IActionPublisher> _actions = new();
        private readonly List<(string Action, string Json, string? Org)> _published = new();
        private readonly List<User> _created = new();

        public EmailOtpAccountServiceTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: null, impersonated: false, isAuthenticated: false,
                requestUri: "https://test", organizationId: null, permissions: null, expireOn: DateTime.UtcNow.AddHours(1),
                email: null, userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));

            _users.Setup(u => u.CreateUserAsync(It.IsAny<User>())).Callback<User>(_created.Add).ReturnsAsync(true);
            _repo.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);
            _repo.Setup(r => r.GetActiveUserKeyMapAsync(It.IsAny<string>())).ReturnsAsync(new List<UserKeyMap> { new() { Key = "activation-key-1" } });
            _repo.Setup(r => r.UpdateUserKeyMapActivationAsync(It.IsAny<string>())).ReturnsAsync(true);
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);
            _actions.Setup(a => a.PublishAsync(It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Callback<string, object?, string?, CancellationToken>((name, data, org, _) => _published.Add((name, JsonSerializer.Serialize(data), org)))
                .Returns(Task.CompletedTask);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private UserManagementMutationService Mutations() =>
            new(NullLogger<UserManagementMutationService>.Instance, new Mock<IValidator<CreateUserRequest>>().Object,
                new Mock<IValidator<UpdateUserRequest>>().Object, new Mock<IValidator<UpdateMyAccountRequest>>().Object,
                new Mock<IIdentityAccessManagementService>().Object, _users.Object, new Mock<IMessageClient>().Object,
                _cache.Object, new Mock<ITenants>().Object, new Mock<IUserActivityDispatcher>().Object, null,
                new Mock<IResourceRepository>().Object, actionPublisher: _actions.Object);

        private EmailOtpAccountService Sut() =>
            new(_repo.Object, _users.Object, Mutations(), _cache.Object, _activity.Object, NullLogger<EmailOtpAccountService>.Instance);

        private static TenantConfiguration Defaults() => new()
        {
            DefaultRolesForNewUserOnSignUp = ["member"],
            DefaultPermissionsForNewUserOnSignUp = ["notes::read"]
        };

        // ---------- classify ----------

        [Fact]
        public void Classify_FollowsTheAccountTable()
        {
            var now = DateTime.UtcNow;
            EmailOtpAccountService.Classify(null, now).Should().Be(EmailOtpAccountKind.None);
            EmailOtpAccountService.Classify(new User { Active = true, IsVerified = true, Status = UserLifecycleStatus.Active }, now).Should().Be(EmailOtpAccountKind.Usable);
            EmailOtpAccountService.Classify(new User { Active = false, IsVerified = false, Status = UserLifecycleStatus.PendingVerification }, now).Should().Be(EmailOtpAccountKind.Pending);
            EmailOtpAccountService.Classify(new User { Active = false, IsVerified = false, Status = UserLifecycleStatus.Active }, now).Should().Be(EmailOtpAccountKind.Pending);
            EmailOtpAccountService.Classify(new User { Active = true, IsVerified = true, LockoutUntilUtc = now.AddMinutes(1) }, now).Should().Be(EmailOtpAccountKind.Locked);
            EmailOtpAccountService.Classify(new User { Active = true, IsVerified = true, LockoutUntilUtc = now.AddMinutes(-1) }, now).Should().Be(EmailOtpAccountKind.Usable);
            EmailOtpAccountService.Classify(new User { Active = true, IsVerified = true, Status = UserLifecycleStatus.Suspended, LockoutUntilUtc = now.AddMinutes(1) }, now)
                .Should().Be(EmailOtpAccountKind.NotAllowed);
            EmailOtpAccountService.Classify(new User { Active = true, IsVerified = true, Status = UserLifecycleStatus.Disabled }, now).Should().Be(EmailOtpAccountKind.NotAllowed);
            EmailOtpAccountService.Classify(new User { Active = true, IsVerified = true, DeactivatedAtUtc = now }, now).Should().Be(EmailOtpAccountKind.NotAllowed);
            EmailOtpAccountService.Classify(new User { Active = false, IsVerified = true, Status = UserLifecycleStatus.Active }, now).Should().Be(EmailOtpAccountKind.NotAllowed);
            EmailOtpAccountService.Classify(new User { Active = true, IsVerified = false, Status = UserLifecycleStatus.Active }, now).Should().Be(EmailOtpAccountKind.NotAllowed);
        }

        [Fact]
        public async Task FindByEmail_ReadsTheRepository()
        {
            var user = new User { ItemId = "u1" };
            _repo.Setup(r => r.GetUserByEmailAsync("a@example.com")).ReturnsAsync(user);

            (await Sut().FindByEmailAsync("a@example.com")).Should().BeSameAs(user);
        }

        // ---------- pending ----------

        [Fact]
        public async Task H9_ActivatePending_ActivatesClearsThePasswordRetiresKeys_AndKeepsOrganizationsAndRoles()
        {
            var user = new User
            {
                ItemId = "p1",
                Active = false,
                IsVerified = false,
                Status = UserLifecycleStatus.PendingVerification,
                Password = Guid.NewGuid().ToString("n"),
                OrganizationIds = ["org-1"],
                Roles = new() { { "org-1", ["member"] } },
                Permissions = new() { { "org-1", ["notes::read"] } }
            };

            (await Sut().ActivatePendingAsync(user)).Should().BeTrue();

            user.Active.Should().BeTrue();
            user.IsVerified.Should().BeTrue();
            user.Status.Should().Be(UserLifecycleStatus.Active);
            user.VerifiedType.Should().Be(UserVerifiedType.Email);
            user.EmailVerifiedAtUtc.Should().NotBeNull();
            user.Password.Should().BeEmpty();
            user.OrganizationIds.Should().Equal("org-1");
            user.Roles["org-1"].Should().Equal("member");
            _repo.Verify(r => r.UpdateUserAsync(user), Times.Once);
            _cache.Verify(c => c.RemoveKeyAsync("activation-key-1"), Times.Once);
            _cache.Verify(c => c.RemoveKeyAsync(AccountCodes.LatestKey(AccountCodes.Activation, "p1")), Times.Once);
            _repo.Verify(r => r.UpdateUserKeyMapActivationAsync("p1"), Times.Once);
            _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.UserId == "p1" && e.Source == "email-otp")), Times.Once);
        }

        [Fact]
        public async Task ActivatePending_SaveFails_IsFalse_AndRetiresNothing()
        {
            _repo.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(false);

            (await Sut().ActivatePendingAsync(new User { ItemId = "p1" })).Should().BeFalse();

            _repo.Verify(r => r.UpdateUserKeyMapActivationAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ActivatePending_KeyRetirementFails_StillTrue()
        {
            _repo.Setup(r => r.GetActiveUserKeyMapAsync(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("db"));

            (await Sut().ActivatePendingAsync(new User { ItemId = "p1" })).Should().BeTrue();
        }

        // ---------- new user ----------

        [Fact]
        public async Task H5_H6_CreatesOneActiveVerifiedUserWithoutPassword_WithTheSignUpDefaults_AndPublishesOnce()
        {
            var user = await Sut().CreateVerifiedUserAsync("new@example.com", Defaults(), "org-7", "en-GB");

            user.Should().NotBeNull();
            var saved = _created.Should().ContainSingle().Subject;
            saved.Should().BeSameAs(user);
            saved.Email.Should().Be("new@example.com");
            saved.Active.Should().BeTrue();
            saved.IsVerified.Should().BeTrue();
            saved.Status.Should().Be(UserLifecycleStatus.Active);
            saved.VerifiedType.Should().Be(UserVerifiedType.Email);
            saved.EmailVerifiedAtUtc.Should().NotBeNull();
            saved.Password.Should().BeEmpty();
            saved.UserPassType.Should().Be(UserPassType.None);
            saved.Language.Should().Be("en-GB");
            saved.OrganizationIds.Should().Equal("org-7");
            saved.Roles["org-7"].Should().Equal("member");
            saved.Permissions["org-7"].Should().Equal("notes::read");

            _published.Select(p => p.Action).Should().Equal(IamActionNames.UserCreated, IamActionNames.UserSignedUp);
            _published.Should().OnlyContain(p => p.Org == "org-7");
            _published[1].Json.Should().Contain("\"method\":\"email\"").And.Contain("\"status\":\"active\"");
            string.Join("\n", _published.Select(p => p.Json)).Should().NotContain("new@example.com");
        }

        [Fact]
        public async Task NoOrganizationPlacement_CreatesAUserInNoOrganization()
        {
            var user = await Sut().CreateVerifiedUserAsync("new@example.com", Defaults(), null, null);

            user!.OrganizationIds.Should().BeEmpty();
            user.Roles.Should().BeEmpty();
            user.Permissions.Should().BeEmpty();
            _published.Should().HaveCount(2);
            _published.Should().OnlyContain(p => p.Org == null);
            _published[0].Json.Should().Contain("\"roles\":[]");
        }

        [Fact]
        public async Task SaveFails_ReturnsNull_AndPublishesNothing()
        {
            _users.Setup(u => u.CreateUserAsync(It.IsAny<User>())).ReturnsAsync(false);

            (await Sut().CreateVerifiedUserAsync("new@example.com", Defaults(), "default", null)).Should().BeNull();

            _published.Should().BeEmpty();
        }

        [Fact]
        public async Task NullArguments_Throw()
        {
            await FluentActions.Awaiting(() => Sut().ActivatePendingAsync(null!)).Should().ThrowAsync<ArgumentNullException>();
            await FluentActions.Awaiting(() => Sut().CreateVerifiedUserAsync("a@example.com", null!, null, null)).Should().ThrowAsync<ArgumentNullException>();
            await FluentActions.Awaiting(() => Mutations().PublishSelfSignupCreatedAsync(null!, "email")).Should().ThrowAsync<ArgumentNullException>();
        }
    }
}
