using Authentication.DomainService.Authentication;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.Captcha;

/// <summary>
/// #827 §6.3, H9 and C7: sign-in and the account APIs read only the key <c>captcha</c> and the older <c>Secrets</c>
/// document, never the reCAPTCHA v3 settings (<c>captcha-v3</c>). Real <see cref="CaptchaConfigurationRepository"/>
/// and <see cref="MongoKeyValueStore"/> on a local test Mongo; rows are added with the store's own <c>AddAsync</c>,
/// so item IDs follow the order of insertion.
/// </summary>
public sealed class CaptchaV3SettingsIsolationTests : IDisposable
{
    private const string V3Key = "captcha-v3";

    private readonly RealMongo? _mongo = RealMongo.IsAvailable ? new RealMongo() : null;

    public void Dispose() => _mongo?.Dispose();

    [RealMongoFact] // C7, example 5
    public async Task With_only_an_enabled_v3_row_sign_in_has_no_captcha_configuration()
    {
        await AddV3();

        (await Repository().GetCaptchaConfigurationAsync()).Should().BeNull();
        (await Evaluator().GetEnforcedConfigurationAsync()).Should().BeNull();
        (await Evaluator().GetConfigurationAsync()).Should().BeNull("the sign-in options never show v3 settings");
    }

    [RealMongoTheory] // H9: both orders of item ID
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_v3_and_captcha_rows_sign_in_uses_the_captcha_row(bool v3First)
    {
        if (v3First)
        {
            await AddV3();
            await AddCaptchaRow();
        }
        else
        {
            await AddCaptchaRow();
            await AddV3();
        }

        var configuration = await Repository().GetCaptchaConfigurationAsync();
        var enforced = await Evaluator().GetEnforcedConfigurationAsync();

        foreach (var c in new[] { configuration, enforced })
        {
            c.Should().NotBeNull();
            c!.Provider.Should().Be("recaptcha");
            c.CaptchaKey.Should().Be("site-v2");
            c.SecretId.Should().Be("v2-secret-id");
        }
    }

    [RealMongoFact] // H9: the older document
    public async Task With_a_v3_row_and_the_older_document_sign_in_uses_the_older_document()
    {
        await AddV3();
        await _mongo!.Database.GetCollection<Secret>("Secrets").InsertOneAsync(new Secret
        {
            ItemId = Guid.NewGuid().ToString(),
            SecretKey = "captcha",
            KeyValuePairs = new Dictionary<string, string>
            {
                ["isEnable"] = "true",
                ["provider"] = "recaptcha",
                ["captchaKey"] = "older-site-key",
                ["captchaSecret"] = "older-stored-value",
                ["captchaGenerator"] = "HardCaptchaGenerator"
            }
        });

        var enforced = await Evaluator().GetEnforcedConfigurationAsync();

        enforced.Should().NotBeNull();
        enforced!.CaptchaKey.Should().Be("older-site-key");
        enforced.SecretId.Should().BeNull();
        (await Repository().GetByProviderAsync("recaptcha"))!.CaptchaKey.Should().Be("older-site-key");
    }

    private MongoKeyValueStore Store()
    {
        var blocksSecret = new Mock<IBlocksSecret>();
        blocksSecret.SetupGet(s => s.ServiceName).Returns("blocks-iam");
        return new MongoKeyValueStore(_mongo!.ProviderFor(), blocksSecret.Object);
    }

    private CaptchaConfigurationRepository Repository() =>
        new(_mongo!.ProviderFor(), Store(), NullLogger<CaptchaConfigurationRepository>.Instance);

    private CaptchaEvaluator Evaluator() =>
        new(Mock.Of<ICaptchaService>(), new CaptchaConfigurationService(Repository()));

    private Task<string> AddV3() =>
        Store().AddAsync(V3Key, new BsonDocument
        {
            ["IsEnable"] = true,
            ["CaptchaKey"] = "site-v3",
            ["SecretId"] = "v3-secret-id",
            ["Threshold"] = 0.5,
            // Fields a captcha row would have, so only the key can keep it out.
            ["Provider"] = "recaptcha",
        });

    private Task<string> AddCaptchaRow() =>
        Store().AddAsync("captcha", new BsonDocument
        {
            ["IsEnable"] = true,
            ["Provider"] = "recaptcha",
            ["CaptchaKey"] = "site-v2",
            ["SecretId"] = "v2-secret-id",
        });
}
