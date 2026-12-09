using Blocks.Genesis;
using Iam.DomainService.Entities;
using Iam.DomainService.Enums;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using XUnitTest.TestSupport;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.IamTests.Resources;

public partial class TenantPermissionPropagatorTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("dev-caller")]
    [InlineData("stg-caller")]
    public async Task GetTargetsAsync_AlwaysDiscoversFromMain_RegardlessOfAmbientContext(string? caller)
    {
        SetContext(caller);
        var tenant = MakeTenant("target", "Target", false, false, "mongodb://dev", "same-db");
        _rootDb.Setup(d => d.GetCollection<Tenant>("Tenants", null)).Returns(MongoMock.Collection(new[] { tenant }).Object);

        var targets = await CreateSut().GetTargetsAsync(caller);

        Assert.Equal("mongodb://dev", Assert.Single(targets).DbConnectionString);
        _dbContextProvider.Verify(p => p.GetDatabase(_secret.DatabaseConnectionString, _secret.RootDatabaseName, false), Times.Once);
        _dbContextProvider.Verify(p => p.GetCollection<Tenant>(It.IsAny<string>()), Times.Never);
        _dbContextProvider.Verify(p => p.GetDatabase(), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PropagateAsync_UsesEveryStoredPlacement_AndReportsIndividualFailures(bool devUnavailable)
    {
        _resourceRepo.Setup(r => r.GetPermissionByIdAsync("perm-1"))
            .ReturnsAsync(new Permission { ItemId = "perm-1", Resource = "shared.read", IsBuiltIn = true });
        var placements = new[] { _secret.DatabaseConnectionString, "mongodb://dev", "mongodb://other" };
        var targets = placements.Select((connection, index) => MakeTenant($"target-{index}", "Target", false, false, connection, "same-db")).ToList();
        // Even a stale root document must never redirect shared templates to another cluster.
        targets.Add(MakeTenant("root", "Root", true, false, "mongodb://wrong-root", "wrong-db"));
        _rootDb.Setup(d => d.GetCollection<Tenant>("Tenants", null)).Returns(MongoMock.Collection(targets).Object);
        var collections = new Dictionary<string, Mock<IMongoCollection<BsonDocument>>>();
        foreach (var target in targets)
        {
            var connection = target.IsRootTenant ? _secret.DatabaseConnectionString : target.DbConnectionString;
            var name = target.IsRootTenant ? "BlocksConfiguration" : target.DBName;
            var database = MongoMock.Database();
            var permissions = MongoMock.Collection<BsonDocument>();
            MongoMock.OnDatabase(database, "Permissions", permissions);
            collections.Add(target.TenantId, permissions);
            _dbContextProvider.Setup(p => p.GetDatabase(connection, name, false)).Returns(database.Object);
        }
        if (devUnavailable)
            _dbContextProvider.Setup(p => p.GetDatabase("mongodb://dev", "same-db", false)).Throws(new TimeoutException("Unavailable"));

        var summary = await CreateSut().PropagateAsync(Event(MutationEventType.Update));

        Assert.Equal(4, summary.TenantsAttempted);
        Assert.Equal(devUnavailable ? 3 : 4, summary.TenantsSucceeded);
        Assert.Equal(devUnavailable ? 1 : 0, summary.TenantsFailed);
        foreach (var target in targets)
        {
            var failed = devUnavailable && target.TenantId == "target-1";
            Assert.Equal(!failed, summary.Results.Single(r => r.TenantId == target.TenantId).Success);
            collections[target.TenantId].Verify(c => c.UpdateManyAsync(It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<UpdateDefinition<BsonDocument>>(), It.IsAny<UpdateOptions>(), default), failed ? Times.Never() : Times.Once());
        }
        _dbContextProvider.Verify(p => p.GetDatabase("mongodb://wrong-root", It.IsAny<string>(), false), Times.Never);
    }

    // Since Genesis 4.6.9 the OS backend stores Tenant.DbConnectionString encrypted (enc:v1:...). Discovery reads the
    // raw Tenants rows, so the stored form must be decrypted before a connection is opened (dev 500s, 2026-12-09).
    [Fact]
    public async Task PropagateAsync_EncryptedPlacement_IsDecryptedBeforeTheDatabaseIsOpened()
    {
        _resourceRepo.Setup(r => r.GetPermissionByIdAsync("perm-1"))
            .ReturnsAsync(new Permission { ItemId = "perm-1", Resource = "shared.read", IsBuiltIn = true });
        var encrypted = _protector.Encrypt("target-enc", "mongodb://other");
        Assert.StartsWith("enc:v1:k1:", encrypted);
        var targets = new List<Tenant>
        {
            MakeTenant("target-enc", "Encrypted", false, false, encrypted, "enc-db"),
            MakeTenant("target-plain", "Plain", false, false, "mongodb://dev", "plain-db")
        };
        _rootDb.Setup(d => d.GetCollection<Tenant>("Tenants", null)).Returns(MongoMock.Collection(targets).Object);
        var collections = new Dictionary<string, Mock<IMongoCollection<BsonDocument>>>();
        foreach (var (tenantId, connection, name) in new[] { ("target-enc", "mongodb://other", "enc-db"), ("target-plain", "mongodb://dev", "plain-db") })
        {
            var database = MongoMock.Database();
            var permissions = MongoMock.Collection<BsonDocument>();
            MongoMock.OnDatabase(database, "Permissions", permissions);
            collections.Add(tenantId, permissions);
            _dbContextProvider.Setup(p => p.GetDatabase(connection, name, false)).Returns(database.Object);
        }

        var summary = await CreateSut().PropagateAsync(Event(MutationEventType.Update));

        Assert.Equal(2, summary.TenantsSucceeded);
        Assert.Equal(0, summary.TenantsFailed);
        foreach (var permissions in collections.Values)
        {
            permissions.Verify(c => c.UpdateManyAsync(It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<UpdateDefinition<BsonDocument>>(), It.IsAny<UpdateOptions>(), default), Times.Once());
        }
        _dbContextProvider.Verify(p => p.GetDatabase(encrypted, It.IsAny<string>(), false), Times.Never);
    }

    [Theory]
    [InlineData("other-tenant")] // encrypted for another tenant: the tenant id is bound into the value
    [InlineData("unknown-key")]  // encrypted with a key this service does not hold
    public async Task PropagateAsync_PlacementThatCannotBeDecrypted_FailsThatTenantOnly_WithoutRevealingTheValue(string why)
    {
        _resourceRepo.Setup(r => r.GetPermissionByIdAsync("perm-1"))
            .ReturnsAsync(new Permission { ItemId = "perm-1", Resource = "shared.read", IsBuiltIn = true });
        var stored = why == "other-tenant"
            ? _protector.Encrypt("someone-else", "mongodb://secret-host")
            : new TenantDbConnectionProtector("k9:" + Convert.ToBase64String(new byte[32])).Encrypt("target-bad", "mongodb://secret-host");
        var targets = new List<Tenant>
        {
            MakeTenant("target-bad", "Bad", false, false, stored, "bad-db"),
            MakeTenant("target-plain", "Plain", false, false, "mongodb://dev", "plain-db")
        };
        _rootDb.Setup(d => d.GetCollection<Tenant>("Tenants", null)).Returns(MongoMock.Collection(targets).Object);
        var database = MongoMock.Database();
        var permissions = MongoMock.Collection<BsonDocument>();
        MongoMock.OnDatabase(database, "Permissions", permissions);
        _dbContextProvider.Setup(p => p.GetDatabase("mongodb://dev", "plain-db", false)).Returns(database.Object);

        var summary = await CreateSut().PropagateAsync(Event(MutationEventType.Update));

        Assert.Equal(1, summary.TenantsSucceeded);
        var failed = Assert.Single(summary.Results, r => !r.Success);
        Assert.Equal("target-bad", failed.TenantId);
        Assert.DoesNotContain("secret-host", failed.ErrorMessage ?? string.Empty);
        Assert.DoesNotContain("enc:v1", failed.ErrorMessage ?? string.Empty);
        _dbContextProvider.Verify(p => p.GetDatabase(It.Is<string>(c => c.Contains("secret-host") || c.StartsWith("enc:")), It.IsAny<string>(), false), Times.Never);
    }

    [Fact]
    public async Task GetTargetsAsync_KeepsTheStoredForm_DecryptionHappensPerTenant()
    {
        var encrypted = _protector.Encrypt("target-enc", "mongodb://other");
        _rootDb.Setup(d => d.GetCollection<Tenant>("Tenants", null))
            .Returns(MongoMock.Collection(new[] { MakeTenant("target-enc", "Encrypted", false, false, encrypted, "enc-db") }).Object);

        var targets = await CreateSut().GetTargetsAsync(null);

        Assert.Equal(encrypted, Assert.Single(targets).DbConnectionString);
    }
}
