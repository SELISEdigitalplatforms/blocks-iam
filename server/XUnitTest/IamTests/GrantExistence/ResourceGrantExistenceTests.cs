using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.GrantExistence;
using Iam.DomainService.Resources;
using Iam.DomainService.Resources.TenantPropagation;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.TestDoubles;
using XUnitTest.TestSupport;

namespace XUnitTest.IamTests.GrantExistence
{
    /// <summary>
    /// organizations/create, organizations/{id}, roles/assign-permissions, permissions/create and permissions/{id}
    /// save only roles and permissions that exist. The caller is the console, in the default organization.
    /// </summary>
    public sealed class ResourceGrantExistenceTests : IDisposable
    {
        private const string Org = AccessGrantTestKit.Org;
        private const string Default = "default";

        private readonly AccessGrantTestKit _kit = new AccessGrantTestKit().WithStandardTree();
        private readonly Mock<IResourceRepository> _repo = new();
        private readonly Mock<IIdentityAccessManagementService> _iam = new();
        private readonly Mock<IValidator<CreatePermissionRequest>> _createPermission = new();
        private readonly Mock<IValidator<UpdatePermissionRequest>> _updatePermission = new();
        private readonly List<Organization> _savedOrganizations = [];
        private readonly List<Permission> _savedPermissions = [];
        private InMemoryGrantExistenceRepository _grants = InMemoryGrantExistenceRepository.Standard(Default);

        public ResourceGrantExistenceTests()
        {
            AccessGrantTestKit.SignIn("console", organizationId: Default, impersonated: true);
            _createPermission.Setup(v => v.ValidateAsync(It.IsAny<CreatePermissionRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
            _updatePermission.Setup(v => v.ValidateAsync(It.IsAny<UpdatePermissionRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
            _repo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration { IsMultiOrgEnabled = true, AllowOrgCreationFromCloud = true });
            _repo.Setup(r => r.SaveOrganizationAsync(It.IsAny<Organization>())).Callback<Organization>(_savedOrganizations.Add).Returns(Task.CompletedTask);
            _repo.Setup(r => r.InsertPermissionAsync(It.IsAny<Permission>())).Callback<Permission>(_savedPermissions.Add).ReturnsAsync(true);
            _repo.Setup(r => r.UpdatePermissionAsync(It.IsAny<Permission>())).Callback<Permission>(_savedPermissions.Add).ReturnsAsync(true);
            _repo.Setup(r => r.GetRoleBySlugAsync("editor", It.IsAny<string>()))
                .ReturnsAsync((string slug, string org) => new Role { ItemId = "role-editor", Slug = slug, Name = slug, OrganizationId = org });
            _repo.Setup(r => r.UpdateRolePermissionByIdsAsync(It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<string>())).ReturnsAsync(true);
            _repo.Setup(r => r.RemoveRolePermissionByIdsAsync(It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<string>())).ReturnsAsync(true);
            _iam.Setup(i => i.SendToQueueAsync(It.IsAny<string>(), It.IsAny<object>())).Returns(Task.CompletedTask);
        }

        public void Dispose() => AccessGrantTestKit.SignOut();

        private ResourceMutationService Create() =>
            new(NullLogger<ResourceMutationService>.Instance, _repo.Object, _iam.Object, _createPermission.Object, _updatePermission.Object,
                Mock.Of<IValidator<CreateRoleRequest>>(), Mock.Of<ITenantPermissionPropagator>(), Mock.Of<IUserActivityDispatcher>(),
                Mock.Of<IUserRepository>(), accessGrant: _kit.Service(), grantExistence: new GrantExistenceCheck(_grants));

        private Organization StoredOrganization(List<string> roles, List<string> permissions)
        {
            _grants = InMemoryGrantExistenceRepository.Standard(Org);
            var organization = new Organization { ItemId = Org, Name = "Acme", DefaultRoleForMembers = roles, DefaultPermissionsForMembers = permissions };
            _repo.Setup(r => r.GetOrganizationById(Org)).ReturnsAsync(organization);
            return organization;
        }

        // ---------- organizations/create: looked up in "default" ----------

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        [InlineData("elsewhere")]
        public async Task CreateOrganization_UnknownDefault_IsRefusedAndNothingIsSaved(string value)
        {
            (await Create().CreateOrganizationAsync(new CreateOrganizationRequest { Name = "New", DefaultRoleForMembers = [value] }))
                .Errors.Should().Equal(new Dictionary<string, string> { ["DefaultRoleForMembers"] = "Unknown role: " + value });
            (await Create().CreateOrganizationAsync(new CreateOrganizationRequest { Name = "New", DefaultPermissionsForMembers = [value] }))
                .Errors.Should().Equal(new Dictionary<string, string> { ["DefaultPermissionsForMembers"] = "Unknown permission: " + value });

            _savedOrganizations.Should().BeEmpty();
        }

        [Fact]
        public async Task CreateOrganization_DefaultsThatExistInDefault_AreSaved()
        {
            var result = await Create().CreateOrganizationAsync(new CreateOrganizationRequest
            {
                Name = "New", DefaultRoleForMembers = ["known"], DefaultPermissionsForMembers = ["known"]
            });

            result.IsSuccess.Should().BeTrue();
            _savedOrganizations.Should().ContainSingle().Which.DefaultRoleForMembers.Should().Equal("known");
            _grants.LiveReads.Should().BeEquivalentTo([(GrantKind.Role, Default), (GrantKind.Permission, Default)]);
        }

        // ---------- organizations/{id}: looked up in that organization ----------

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        [InlineData("elsewhere")]
        public async Task UpdateOrganization_UnknownDefault_IsRefusedAndNothingIsChanged(string value)
        {
            var organization = StoredOrganization(["known"], []);

            (await Create().UpdateOrganizationAsync(Org, new SaveOrganizationRequest { Name = "Renamed", DefaultRoleForMembers = ["known", value] }))
                .Errors.Should().Equal(new Dictionary<string, string> { ["DefaultRoleForMembers"] = "Unknown role: " + value });
            (await Create().UpdateOrganizationAsync(Org, new SaveOrganizationRequest { Name = "Renamed", DefaultPermissionsForMembers = [value] }))
                .Errors.Should().Equal(new Dictionary<string, string> { ["DefaultPermissionsForMembers"] = "Unknown permission: " + value });

            _savedOrganizations.Should().BeEmpty();
            organization.Name.Should().Be("Acme");
        }

        [Fact]
        public async Task UpdateOrganization_ValidDefaults_AreSaved()
        {
            StoredOrganization([], []);

            (await Create().UpdateOrganizationAsync(Org, new SaveOrganizationRequest { DefaultRoleForMembers = ["known"], DefaultPermissionsForMembers = ["known"] }))
                .IsSuccess.Should().BeTrue();

            _savedOrganizations.Should().ContainSingle().Which.DefaultPermissionsForMembers.Should().Equal("known");
        }

        [Fact]
        public async Task UpdateOrganization_AnOldBadDefault_DoesNotBlockARenameAndCanBeRemoved()
        {
            StoredOrganization(["ghost", "known"], ["ghost"]);

            (await Create().UpdateOrganizationAsync(Org, new SaveOrganizationRequest
            {
                Name = "Renamed", DefaultRoleForMembers = ["ghost", "known"], DefaultPermissionsForMembers = ["ghost"]
            })).IsSuccess.Should().BeTrue();
            (await Create().UpdateOrganizationAsync(Org, new SaveOrganizationRequest { DefaultRoleForMembers = ["known"] })).IsSuccess.Should().BeTrue();

            _savedOrganizations[^1].Name.Should().Be("Renamed");
            _savedOrganizations[^1].DefaultRoleForMembers.Should().Equal("known");
        }

        [Fact]
        public async Task UpdateOrganization_FromTheOrganizationItself_StillDropsTheDefaultsInsteadOfAnsweringForThem()
        {
            StoredOrganization(["known"], []);
            AccessGrantTestKit.SignIn("console", organizationId: Org, impersonated: true);

            (await Create().UpdateOrganizationAsync(Org, new SaveOrganizationRequest { Name = "Renamed", DefaultRoleForMembers = ["ghost"] }))
                .IsSuccess.Should().BeTrue();

            _savedOrganizations.Should().ContainSingle().Which.DefaultRoleForMembers.Should().Equal("known");
            _grants.LiveReads.Should().BeEmpty();
        }

        // ---------- roles/assign-permissions: ids of the role's organization ----------

        [Theory]
        [InlineData("ghost")]
        [InlineData("known")]
        [InlineData("permission-id-default-archived")]
        [InlineData("permission-id-org-elsewhere-elsewhere")]
        public async Task AssignPermissions_AnIdThatIsNoPermissionOfTheOrganization_IsRefusedAndNothingIsSaved(string id)
        {
            var result = await Create().SetRolesAsync(new SetRolesRequest
            {
                Slug = "editor", AddPermissions = ["permission-id-default-known", id], RemovePermissions = ["other"]
            });

            result.Success.Should().BeFalse();
            result.Errors.Should().Equal(new Dictionary<string, string> { ["AddPermissions"] = "Unknown permission: " + id });
            _repo.Verify(r => r.UpdateRolePermissionByIdsAsync(It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<string>()), Times.Never);
            _repo.Verify(r => r.RemoveRolePermissionByIdsAsync(It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task AssignPermissions_AddingAnExistingOneAndRemovingAnUnknownOne_Works()
        {
            (await Create().SetRolesAsync(new SetRolesRequest { Slug = "editor", AddPermissions = ["permission-id-default-known"] })).Success.Should().BeTrue();
            (await Create().SetRolesAsync(new SetRolesRequest { Slug = "editor", RemovePermissions = ["ghost"] })).Success.Should().BeTrue();
        }

        // ---------- permissions/create, permissions/{id} ----------

        [Theory]
        [InlineData("ghost")]
        [InlineData("archived")]
        [InlineData("elsewhere")]
        public async Task Permission_UnknownDependentPermission_IsRefusedAndNothingIsSaved(string resource)
        {
            var expected = new Dictionary<string, string> { ["DependentPermissions"] = "Unknown permission: " + resource };
            StorePermission("known");

            (await Create().CreatePermissionAsync(new CreatePermissionRequest { Name = "p", Resource = "p", DependentPermissions = ["known", resource] }))
                .Errors.Should().Equal(expected);
            (await Create().UpdatePermissionAsync("p1", new UpdatePermissionRequest { Name = "p", Resource = "p", DependentPermissions = [resource] }))
                .Errors.Should().Equal(expected);

            _savedPermissions.Should().BeEmpty();
        }

        [Fact]
        public async Task Permission_ExistingDependentPermission_IsSaved()
        {
            (await Create().CreatePermissionAsync(new CreatePermissionRequest { Name = "p", Resource = "p", DependentPermissions = ["known"] }))
                .IsSuccess.Should().BeTrue();

            _savedPermissions.Should().ContainSingle().Which.DependentPermissions.Should().Equal("known");
        }

        [Fact]
        public async Task Permission_AnOldBadDependentPermission_DoesNotBlockAnEditAndCanBeRemoved()
        {
            StorePermission("ghost");

            (await Create().UpdatePermissionAsync("p1", new UpdatePermissionRequest { Name = "renamed", Resource = "p", DependentPermissions = ["ghost"] })).IsSuccess.Should().BeTrue();
            (await Create().UpdatePermissionAsync("p1", new UpdatePermissionRequest { Name = "renamed", Resource = "p", DependentPermissions = [] })).IsSuccess.Should().BeTrue();

            _savedPermissions[^1].DependentPermissions.Should().BeEmpty();
        }

        // ---------- after the access grant check ----------

        [Fact]
        public async Task ACallerTheAccessGrantCheckRefuses_GetsItsGenericAnswer()
        {
            _kit.WithUser("caller", ["viewer"]);
            AccessGrantTestKit.SignIn("caller");
            _repo.Setup(r => r.GetOrganizationById(Org)).ReturnsAsync(new Organization { ItemId = Org, Name = "Acme" });
            StorePermission();

            (await Create().CreatePermissionAsync(new CreatePermissionRequest { Name = "p", Resource = "p", DependentPermissions = ["ghost"] }))
                .Errors.Should().Equal(AccessGrantErrors.Create());
            (await Create().UpdatePermissionAsync("p1", new UpdatePermissionRequest { Name = "p", Resource = "p", DependentPermissions = ["ghost"] }))
                .Errors.Should().Equal(AccessGrantErrors.Create());
            (await Create().SetRolesAsync(new SetRolesRequest { Slug = "editor", AddPermissions = ["ghost"] }))
                .Errors.Should().Equal(AccessGrantErrors.Create());

            _grants.LiveReads.Should().BeEmpty();
        }

        private void StorePermission(params string[] dependencies) =>
            _repo.Setup(r => r.GetPermissionByIdAsync("p1"))
                .ReturnsAsync(new Permission { ItemId = "p1", Name = "p", Resource = "p", OrganizationId = Default, DependentPermissions = [.. dependencies] });
    }
}
