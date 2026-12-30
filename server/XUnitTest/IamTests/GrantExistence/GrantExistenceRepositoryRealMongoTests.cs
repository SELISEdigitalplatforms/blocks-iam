using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.GrantExistence;
using Iam.DomainService.Services;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.IamTests.GrantExistence
{
    /// <summary>The queries of the shared check against a real Mongo, including documents written before a field existed.</summary>
    public sealed class GrantExistenceRepositoryRealMongoTests : IDisposable
    {
        private const string Org = "org-acme";
        private const string Default = "default";
        private static readonly DateTime Since = new(2026, 12, 30, 11, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Before = Since.AddDays(-30);
        private static readonly DateTime After = Since.AddMinutes(30);

        private readonly RealMongo? _mongo = RealMongo.IsAvailable ? new RealMongo() : null;

        public void Dispose() => _mongo?.Dispose();

        private IMongoCollection<T> Collection<T>() => _mongo!.Database.GetCollection<T>(typeof(T).Name + "s");

        private GrantExistenceRepository Sut()
        {
            var collections = new Mock<IIdentityAccessManagementRepository>();
            collections.Setup(r => r.GetCollection<Role>()).Returns(Collection<Role>());
            collections.Setup(r => r.GetCollection<Permission>()).Returns(Collection<Permission>());
            collections.Setup(r => r.GetCollection<Organization>()).Returns(Collection<Organization>());
            return new GrantExistenceRepository(collections.Object);
        }

        private static Role RoleOf(string slug, string org, bool archived = false, DateTime? created = null) => new()
        {
            ItemId = $"{org}-{slug}", Slug = slug, Name = slug, OrganizationId = org, IsArchived = archived, CreatedDate = created ?? Before
        };

        private static Permission PermissionOf(string resource, string org, bool archived = false, DateTime? created = null, params string[] roles) => new()
        {
            ItemId = $"{org}-{resource}", Resource = resource, Name = resource, OrganizationId = org, IsArchived = archived,
            CreatedDate = created ?? Before, Roles = [.. roles]
        };

        [RealMongoFact]
        public async Task GetLive_FindsLiveNamesOfTheOrganization_OrOfTheWholeProject()
        {
            await Collection<Role>().InsertManyAsync(
                [RoleOf("known", Org), RoleOf("archived", Org, archived: true), RoleOf("elsewhere", "org-b"), RoleOf("archived", "org-b"), RoleOf("both", Org), RoleOf("both", "org-b")]);
            await Collection<Permission>().InsertManyAsync(
                [PermissionOf("known", Org), PermissionOf("archived", Org, archived: true), PermissionOf("elsewhere", "org-b")]);
            string[] wanted = ["known", "archived", "elsewhere", "both", "ghost", "KNOWN", $"{Org}-known"];

            (await Sut().GetLiveAsync(GrantKind.Role, wanted, Org)).Should().BeEquivalentTo("known", "both");
            (await Sut().GetLiveAsync(GrantKind.Role, wanted, null)).Should().BeEquivalentTo("known", "archived", "elsewhere", "both");
            (await Sut().GetLiveAsync(GrantKind.Permission, wanted, Org)).Should().BeEquivalentTo("known");
            (await Sut().GetLiveAsync(GrantKind.Permission, wanted, null)).Should().BeEquivalentTo("known", "elsewhere");
        }

        [RealMongoFact]
        public async Task ADocumentWithoutTheArchivedField_IsLive()
        {
            await Collection<Role>().InsertOneAsync(RoleOf("old", Org));
            await _mongo!.Database.GetCollection<BsonDocument>("Roles").UpdateOneAsync(
                Builders<BsonDocument>.Filter.Empty, Builders<BsonDocument>.Update.Unset("IsArchived"));

            (await Sut().GetLiveAsync(GrantKind.Role, ["old"], Org)).Should().BeEquivalentTo("old");
        }

        [RealMongoFact]
        public async Task GetAwaitingCopy_NewOrganization_GetsTheLiveDefaultsItHasNoCopyOf()
        {
            await Collection<Organization>().InsertOneAsync(new Organization { ItemId = Org, Name = "Acme", CreatedDate = After });
            await Collection<Role>().InsertManyAsync(
                [RoleOf("base", Default), RoleOf("retired", Default, archived: true), RoleOf("copied", Default), RoleOf("copied", Org, archived: true)]);
            await Collection<Permission>().InsertManyAsync([PermissionOf("read", Default), PermissionOf("copied", Default), PermissionOf("copied", Org)]);

            (await Sut().GetAwaitingCopyAsync(GrantKind.Role, ["base", "retired", "copied", "ghost"], Org, Since)).Should().BeEquivalentTo("base");
            (await Sut().GetAwaitingCopyAsync(GrantKind.Permission, ["read", "copied"], Org, Since)).Should().BeEquivalentTo("read");
        }

        [RealMongoFact]
        public async Task GetAwaitingCopy_OldOrganization_GetsOnlyWhatWasJustCreatedInDefault()
        {
            await Collection<Organization>().InsertOneAsync(new Organization { ItemId = Org, Name = "Acme", CreatedDate = Before });
            await Collection<Role>().InsertManyAsync([RoleOf("old", Default), RoleOf("fresh", Default, created: After)]);
            await Collection<Permission>().InsertManyAsync([PermissionOf("old", Default), PermissionOf("fresh", Default, created: After)]);

            (await Sut().GetAwaitingCopyAsync(GrantKind.Role, ["old", "fresh"], Org, Since)).Should().BeEquivalentTo("fresh");
            (await Sut().GetAwaitingCopyAsync(GrantKind.Permission, ["old", "fresh"], Org, Since)).Should().BeEquivalentTo("fresh");
        }

        [RealMongoFact]
        public async Task GetAssignablePermissionIds_AreLiveInTheOrganization_OrAlreadyOnTheRole()
        {
            await Collection<Permission>().InsertManyAsync(
            [
                PermissionOf("known", Org), PermissionOf("archived", Org, archived: true),
                PermissionOf("bound", Org, archived: true, roles: "editor"), PermissionOf("elsewhere", "org-b", roles: "editor")
            ]);

            (await Sut().GetAssignablePermissionIdsAsync([$"{Org}-known", $"{Org}-archived", $"{Org}-bound", "org-b-elsewhere", "known"], Org, "editor"))
                .Should().BeEquivalentTo($"{Org}-known", $"{Org}-bound");
        }
    }
}
