using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.IamTests.Shared;

/// <summary>
/// Spec #822 §6 Settings against the local test Mongo: the two email code switches are stored in the tenant
/// configuration field, read as false from documents written before them, and saved without touching each other.
/// </summary>
public sealed class EmailOtpTenantSettingsRealMongoTests : IDisposable
{
    private readonly RealMongo _mongo = new();

    public void Dispose() => _mongo.Dispose();

    private IdentityAccessManagementRepository Iam() =>
        new(_mongo.ProviderFor(), new Mock<IBlocksSecret>().Object, NullLogger<IdentityAccessManagementRepository>.Instance, new XUnitTest.TestDoubles.PassThroughIamDataAccess());

    private IMongoCollection<BsonDocument> Identity => _mongo.Database.GetCollection<BsonDocument>("IdentityConfigurations");

    private Task SeedAsync(BsonDocument tenantConfiguration) =>
        Identity.InsertOneAsync(new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "TenantConfiguration", tenantConfiguration }
        });

    private async Task<BsonDocument> StoredAsync() =>
        (await Identity.Find(Builders<BsonDocument>.Filter.Empty).FirstAsync())["TenantConfiguration"].AsBsonDocument;

    [RealMongoFact]
    public async Task H1_C16_ADocumentWrittenBeforeTheSwitches_ReadsBothFalse()
    {
        await SeedAsync(new BsonDocument { { "_id", "tc" }, { "IsEmailPasswordSignUpEnabled", true } });

        var configuration = await Iam().GetTenantConfigurationAsync();

        configuration.IsEmailOtpSignUpEnabled.Should().BeFalse();
        configuration.IsEmailOtpSignInEnabled.Should().BeFalse();
        configuration.IsEmailPasswordSignUpEnabled.Should().BeTrue();
    }

    [RealMongoFact]
    public async Task H2_SaveSignUpSetting_StoresTheSignUpSwitch_AndLeavesTheSignInSwitch()
    {
        await SeedAsync(new BsonDocument { { "_id", "tc" }, { "IsEmailOtpSignInEnabled", true } });

        await Iam().SaveSignUpSettingAsync(new IamTenantConfiguration { IsEmailOtpSignUpEnabled = true, IsEmailPasswordSignUpEnabled = true });

        var stored = await StoredAsync();
        stored["IsEmailOtpSignUpEnabled"].AsBoolean.Should().BeTrue();
        stored["IsEmailOtpSignInEnabled"].AsBoolean.Should().BeTrue();
        var read = await Iam().GetTenantConfigurationAsync();
        read.IsEmailOtpSignUpEnabled.Should().BeTrue();
        read.IsEmailOtpSignInEnabled.Should().BeTrue();
    }

    [RealMongoFact]
    public async Task H2_SaveLoginPolicy_WithTheSwitch_StoresBoth_AndLeavesTheSignUpSwitch()
    {
        await SeedAsync(new BsonDocument { { "_id", "tc" }, { "IsEmailOtpSignUpEnabled", true } });

        await Iam().SaveLoginPolicyAsync(new TenantLoginPolicy { AllowSocial = false }, true, "admin-1");

        var read = await Iam().GetTenantConfigurationAsync();
        read.IsEmailOtpSignInEnabled.Should().BeTrue();
        read.IsEmailOtpSignUpEnabled.Should().BeTrue();
        read.LoginPolicy!.AllowSocial.Should().BeFalse();
        read.LastUpdatedBy.Should().Be("admin-1");

        await Iam().SaveLoginPolicyAsync(new TenantLoginPolicy(), false, "admin-2");
        (await Iam().GetTenantConfigurationAsync()).IsEmailOtpSignInEnabled.Should().BeFalse();
    }

    [RealMongoFact]
    public async Task C16_SaveLoginPolicy_WithoutTheSwitch_KeepsTheStoredValue()
    {
        await SeedAsync(new BsonDocument { { "_id", "tc" }, { "IsEmailOtpSignInEnabled", true } });

        await Iam().SaveLoginPolicyAsync(new TenantLoginPolicy { AllowOidc = false }, "admin-1");

        var read = await Iam().GetTenantConfigurationAsync();
        read.IsEmailOtpSignInEnabled.Should().BeTrue();
        read.LoginPolicy!.AllowOidc.Should().BeFalse();
    }
}
