using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Dtos;
using Iam.DomainService.GrantExistence;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Utilities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.TestDoubles;
using XUnitTest.TestSupport;

namespace XUnitTest.IamTests.GrantExistence
{
    /// <summary>
    /// users/create, users/access and users/roles/bulk (with its preview) save only roles and permissions that
    /// exist in the organization. The caller is the console acting on a project (a system caller, which the access
    /// grant rules skip) unless a test signs in somebody else.
    /// </summary>
    public sealed class UserGrantExistenceTests : IDisposable
    {
        private const string Org = AccessGrantTestKit.Org;

        private readonly AccessGrantTestKit _kit = new AccessGrantTestKit().WithStandardTree();
        private readonly InMemoryGrantExistenceRepository _grants = InMemoryGrantExistenceRepository.Standard(Org);
        private readonly Mock<IValidator<CreateUserRequest>> _createValidator = new();
        private readonly Mock<IUserRepository> _userRepo = new();
        private readonly Mock<IMessageClient> _message = new();
        private readonly Mock<IResourceRepository> _resourceRepo = new();
        private readonly Dictionary<string, Organization> _organizations = new() { [Org] = new Organization { ItemId = Org, Name = Org } };
        private readonly List<User> _created = [];
        private readonly List<User> _updated = [];
        private readonly List<BulkUserRoleChangeEvent> _bulk = [];

        public UserGrantExistenceTests()
        {
            AccessGrantTestKit.SignIn("console", organizationId: "default", impersonated: true);
            _createValidator.Setup(v => v.ValidateAsync(It.IsAny<CreateUserRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
            _userRepo.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).Callback<User>(_updated.Add).ReturnsAsync(true);
            _userRepo.Setup(r => r.CreateUserAsync(It.IsAny<User>())).Callback<User>(_created.Add).ReturnsAsync(true);
            _resourceRepo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true });
            _resourceRepo.Setup(r => r.GetOrganizationById(It.IsAny<string>())).ReturnsAsync((string id) => _organizations.GetValueOrDefault(id)!);
            _message.Setup(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<BulkUserRoleChangeEvent>>()))
                .Callback<ConsumerMessage<BulkUserRoleChangeEvent>>(m => _bulk.Add(m.Payload))
                .Returns(Task.CompletedTask);
        }

        public void Dispose() => AccessGrantTestKit.SignOut();

        private UserManagementMutationService Create() =>
            new(NullLogger<UserManagementMutationService>.Instance, _createValidator.Object, Mock.Of<IValidator<UpdateUserRequest>>(),
                Mock.Of<IValidator<UpdateMyAccountRequest>>(), Mock.Of<IIdentityAccessManagementService>(), _userRepo.Object, _message.Object,
                Mock.Of<ICacheClient>(), Mock.Of<ITenants>(), Mock.Of<IUserActivityDispatcher>(), null, _resourceRepo.Object,
                accessGrant: _kit.Service(), grantExistence: new GrantExistenceCheck(_grants));

        /// <summary>A stored user who belongs to the organization with these roles and permissions.</summary>
        private void Stored(List<string> roles, List<string> permissions)
        {
            var user = new User
            {
                ItemId = "member",
                Email = "member@example.com",
                Active = true,
                OrganizationIds = [Org],
                Roles = new() { [Org] = roles },
                Permissions = new() { [Org] = permissions }
            };
            _userRepo.Setup(r => r.GetUserByIdAsync("member")).ReturnsAsync(user);
            _userRepo.Setup(r => r.GetUserByEmailAsync(user.Email)).ReturnsAsync(user);
        }

        private static CreateUserRequest New(List<string>? roles = null, List<string>? permissions = null, string organizationId = Org) =>
            new() { Email = "new@example.com", OrganizationId = organizationId, Roles = roles ?? [], Permissions = permissions ?? [] };

        private static UpdateUserAccessControlRequest Access(List<string>? roles, List<string>? permissions) =>
            new() { UserId = "member", OrganizationId = Org, Roles = roles, Permissions = permissions };

        private static BulkRoleChangeRequest Bulk(List<string> add, List<string>? remove = null) =>
            new() { OrganizationId = Org, AddRoles = add, RemoveRoles = remove ?? [], Target = new BulkRoleTarget { UserIds = ["member"] } };

        // ---------- users/create ----------

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        [InlineData("elsewhere")]
        [InlineData("role-id-org-acme-known")]
        public async Task CreateUser_UnknownRole_IsRefusedAndNothingIsSaved(string role)
        {
            var result = await Create().CreateUserByAdminAsync(New(roles: ["known", role]));

            result.IsSuccess.Should().BeFalse();
            result.Errors.Should().Equal(new Dictionary<string, string> { ["Roles"] = "Unknown role: " + role });
            _created.Should().BeEmpty();
        }

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        [InlineData("elsewhere")]
        public async Task CreateUser_UnknownPermission_IsRefusedAndNothingIsSaved(string permission)
        {
            var result = await Create().CreateUserByAdminAsync(New(permissions: [permission]));

            result.Errors.Should().Equal(new Dictionary<string, string> { ["Permissions"] = "Unknown permission: " + permission });
            _created.Should().BeEmpty();
        }

        [Fact]
        public async Task CreateUser_ExistingRoleAndPermission_IsSaved()
        {
            (await Create().CreateUserByAdminAsync(New(["known"], ["known"]))).IsSuccess.Should().BeTrue();

            _created.Should().ContainSingle().Which.Roles[Org].Should().Equal("known");
        }

        [Fact]
        public async Task CreateUser_AnOrganizationsOldBadDefaultRole_DoesNotBlockTheInvite()
        {
            _organizations[Org].DefaultRoleForMembers = ["ghost"];

            (await Create().CreateUserByAdminAsync(New())).IsSuccess.Should().BeTrue();

            _created.Should().ContainSingle().Which.Roles[Org].Should().Equal("ghost");
        }

        [Fact]
        public async Task CreateUser_RightAfterItsOrganizationWasCreated_WorksBeforeTheRolesAreCopied()
        {
            _organizations["org-new"] = new Organization { ItemId = "org-new", Name = "org-new" };
            _grants.WithOrganization("org-new", DateTime.UtcNow).WithRole("base").WithPermission("read");

            (await Create().CreateUserByAdminAsync(New(["base"], ["read"], "org-new"))).IsSuccess.Should().BeTrue();
            (await Create().CreateUserByAdminAsync(New(["ghost"], [], "org-new"))).Errors.Should().ContainKey("Roles");
        }

        [Fact]
        public async Task CreateUser_TheOtherCallers_GrpcQueueAndSignup_KeepSavingAnUnknownRole()
        {
            (await Create().CreateUserAsync(New(["ghost"], ["ghost"]))).IsSuccess.Should().BeTrue();

            _created.Should().ContainSingle().Which.Roles[Org].Should().Equal("ghost");
            _grants.LiveReads.Should().BeEmpty();
        }

        // ---------- users/access ----------

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        [InlineData("elsewhere")]
        public async Task UserAccess_UnknownRoleOrPermission_IsRefusedAndNothingIsSaved(string value)
        {
            Stored(["known"], ["known"]);

            (await Create().UpdateUserAccessControlByAdminAsync(Access([value], null)))
                .Errors.Should().Equal(new Dictionary<string, string> { ["Roles"] = "Unknown role: " + value });
            (await Create().UpdateUserAccessControlByAdminAsync(Access(null, [value])))
                .Errors.Should().Equal(new Dictionary<string, string> { ["Permissions"] = "Unknown permission: " + value });

            _updated.Should().BeEmpty();
        }

        [Fact]
        public async Task UserAccess_ValidValues_AreSaved()
        {
            Stored([], []);

            (await Create().UpdateUserAccessControlByAdminAsync(Access(["known"], ["known"]))).IsSuccess.Should().BeTrue();

            _updated.Should().ContainSingle().Which.Roles[Org].Should().Equal("known");
        }

        [Fact]
        public async Task UserAccess_AnOldBadValueStaysOrGoes_WithoutBlockingTheEdit()
        {
            Stored(["ghost", "archived"], ["ghost"]);

            (await Create().UpdateUserAccessControlByAdminAsync(Access(["ghost", "archived", "known"], ["ghost"]))).IsSuccess.Should().BeTrue();
            (await Create().UpdateUserAccessControlByAdminAsync(Access(["known"], []))).IsSuccess.Should().BeTrue();

            _updated[^1].Roles[Org].Should().Equal("known");
            _updated[^1].Permissions[Org].Should().BeEmpty();
        }

        [Fact]
        public async Task UserAccess_TheQueueWorker_KeepsSavingAnUnknownRole()
        {
            Stored([], []);

            (await Create().UpdateUserAccessControlAsync(Access(["ghost"], ["ghost"]))).IsSuccess.Should().BeTrue();

            _grants.LiveReads.Should().BeEmpty();
        }

        // ---------- users/roles/bulk + /preview ----------

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        [InlineData("elsewhere")]
        public async Task Bulk_UnknownAddedRole_IsRefusedByPreviewAndSubmit(string role)
        {
            var expected = new Dictionary<string, string> { ["AddRoles"] = "Unknown role: " + role };

            (await Create().PreviewBulkRoleChangeAsync(Bulk([role]))).Errors.Should().Equal(expected);
            (await Create().SubmitBulkRoleChangeAsync(Bulk([role]))).Errors.Should().Equal(expected);

            _bulk.Should().BeEmpty();
        }

        [Fact]
        public async Task Bulk_AddingAnExistingRole_AndRemovingAnOldBadOne_IsQueued()
        {
            Stored(["ghost"], []);
            _userRepo.Setup(r => r.GetUsersAsync<User, GetUsersRequest>(It.IsAny<GetUsersRequest>(), It.IsAny<UserListScope>()))
                .ReturnsAsync(() => (new List<User> { _userRepo.Object.GetUserByIdAsync("member").Result }.AsQueryable(), 1));

            (await Create().PreviewBulkRoleChangeAsync(Bulk(["known"], ["ghost"]))).Errors.Should().BeNullOrEmpty();
            (await Create().SubmitBulkRoleChangeAsync(Bulk(["known"], ["ghost"]))).IsSuccess.Should().BeTrue();

            _bulk.Should().ContainSingle();
        }

        // ---------- after the access grant check ----------

        [Fact]
        public async Task ACallerTheAccessGrantCheckRefuses_GetsItsGenericAnswer_ForExistingAndUnknownRolesAlike()
        {
            _kit.WithUser("caller", ["viewer"]);
            AccessGrantTestKit.SignIn("caller");
            Stored([], []);
            _grants.WithRole("owner", Org);

            foreach (var role in new[] { "owner", "ghost" })
            {
                var answers = new[]
                {
                    (await Create().CreateUserByAdminAsync(New([role]))).Errors,
                    (await Create().UpdateUserAccessControlByAdminAsync(Access([role], null))).Errors,
                    (await Create().PreviewBulkRoleChangeAsync(Bulk([role]))).Errors,
                    (await Create().SubmitBulkRoleChangeAsync(Bulk([role]))).Errors
                };

                answers.Should().AllSatisfy(errors => errors.Should().Equal(AccessGrantErrors.Create()));
            }

            _grants.LiveReads.Should().BeEmpty();
        }
    }
}
