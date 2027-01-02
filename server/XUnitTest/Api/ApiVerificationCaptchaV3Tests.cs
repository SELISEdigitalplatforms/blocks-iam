using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Api.Controllers;
using Api.Security;
using Authentication.DomainService.ApiVerification;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Os;
using Blocks.Secrets;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using XUnitTest.Auth.ApiVerification;
using XUnitTest.TestSupport;

namespace XUnitTest.ApiTests;

/// <summary>
/// #827 §6.2, §7 and §12: with the Genesis version that contains S1, the shared check of the API host applies the
/// environment's reCAPTCHA v3 settings to the protected IAM APIs. Real: <see cref="ApiVerificationSetup"/>,
/// <see cref="ApiVerificationCaptchaSecret"/> and <see cref="MongoKeyValueStore"/> on a local test Mongo, so the
/// settings rows have the store's own format. Simulated: Blocks Secrets (<see cref="ISecretService"/>) and Google,
/// which is never called for real. Every test also checks that no log line carries the token or a secret value.
/// </summary>
public sealed class ApiVerificationCaptchaV3Tests : IAsyncDisposable
{
    private const string ApiName = "iam.user.create";
    private const string Action = "iam_user_create";
    private const string SiteKey = "site-v3";
    private const double Threshold = 0.5;
    private const string V3SecretId = "v3-secret-id";
    private const string V2SecretId = "v2-secret-id";
    private const string Token = "fictitious-captcha-token-827";

    /// <summary>
    /// The whole 403 body of a captcha rule without a token, recorded on the base commit d126049c (Genesis 4.7.9)
    /// with this host (H2).
    /// </summary>
    private const string BodyBeforeUpgrade =
        "{\"Errors\":{\"Message\":\"Forbidden: Verification_Required\",\"Code\":\"verification_required\",\"RequiredChecks\":\"captcha\"},\"IsSuccess\":false}";

    private static readonly Uri GoogleAddress = new("https://www.google.com/recaptcha/api/siteverify");

    // Fictitious stored values; the names say what they stand for without looking like credentials.
    private static readonly string V3StoredValue = "v3-stored-value-" + Guid.NewGuid().ToString("n");
    private static readonly string V2StoredValue = "v2-stored-value-" + Guid.NewGuid().ToString("n");

    private readonly ApiVerificationMfaKit _kit = new();
    private readonly RealMongo? _mongo = RealMongo.IsAvailable ? new RealMongo() : null;
    private readonly Mock<ISecretService> _secrets = new();
    private readonly ConcurrentQueue<(string Id, string? TenantId)> _secretReads = new();
    private readonly FakeGoogle _google = new();
    private readonly LogCapture _logs = new();
    private WebApplication? _app;
    private int _controllerRuns;

    public ApiVerificationCaptchaV3Tests()
    {
        _secrets.Setup(s => s.GetValueAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string id, CancellationToken _) => _secretReads.Enqueue((id, BlocksContext.GetContext()?.TenantId)))
            .ReturnsAsync((string id, CancellationToken _) => id switch
            {
                V3SecretId => V3StoredValue,
                V2SecretId => V2StoredValue,
                _ => throw new SecretNotFoundException(id),
            });
        _google.Answer = _ => V3Answer(0.9);
    }

    public async ValueTask DisposeAsync()
    {
        BlocksContext.SetContext(null);
        if (_app != null)
        {
            await _app.DisposeAsync();
        }

        _mongo?.Dispose();
    }

    // ---------- §6.2 rows without v3 (H2, H3) ----------

    [RealMongoFact] // H2: no v3 row
    public async Task Without_v3_settings_a_call_without_a_token_gets_exactly_the_body_of_before()
    {
        await SaveRule(requireCaptcha: true);
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Assert.Equal(BodyBeforeUpgrade, await response.Content.ReadAsStringAsync());
        _controllerRuns.Should().Be(0);
        AssertNoSecretOrGoogleUse();
        AssertLogsAreClean();
    }

    [RealMongoFact] // H2, §6.2: v3 switched off
    public async Task With_v3_switched_off_a_call_without_a_token_gets_exactly_the_body_of_before()
    {
        await SaveRule(requireCaptcha: true);
        await AddV3(enabled: false);
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Assert.Equal(BodyBeforeUpgrade, await response.Content.ReadAsStringAsync());
        AssertNoSecretOrGoogleUse();
    }

    [RealMongoFact] // H3
    public async Task With_v3_switched_off_the_token_is_checked_with_todays_configuration()
    {
        await SaveRule(requireCaptcha: true);
        await AddV3(enabled: false);
        await AddTodaysConfiguration();
        _google.Answer = _ => Json("{\"success\":true}");
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(Token));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _controllerRuns.Should().Be(1);
        _secretReads.Select(r => r.Id).Should().Equal(V2SecretId);
        _google.Calls.Should().ContainSingle().Which.Form["secret"].Should().Be(V2StoredValue);
        _logs.Lines.Should().NotContain(l => l.Contains("captcha v3 checked", StringComparison.Ordinal));
        AssertLogsAreClean();
    }

    // ---------- v3 on (H4 to H6, C1, C2, P2, P3) ----------

    [RealMongoFact] // H4, example 1, P2
    public async Task With_v3_on_a_call_without_a_token_gets_403_with_version_site_key_and_action()
    {
        await SaveRule(requireCaptcha: true);
        await AddV3();
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var errors = await ErrorsOf(response);
        errors.Should().Contain(new Dictionary<string, string>
        {
            ["Code"] = ApiVerificationConstants.VerificationRequired,
            ["RequiredChecks"] = "captcha",
            ["CaptchaVersion"] = "v3",
            ["CaptchaSiteKey"] = SiteKey,
            ["CaptchaAction"] = Action,
        });
        _controllerRuns.Should().Be(0, "no user is created");
        AssertNoSecretOrGoogleUse();
        AssertLogsAreClean();
    }

    [RealMongoTheory] // H5, H6, example 2, P3
    [InlineData(0.5)]
    [InlineData(0.9)]
    public async Task With_v3_on_a_score_at_or_above_the_threshold_runs_the_api_after_one_secret_read_and_one_google_call(double score)
    {
        await SaveRule(requireCaptcha: true);
        await AddV3();
        await AddTodaysConfiguration();
        _google.Answer = _ => V3Answer(score);
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(Token));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _controllerRuns.Should().Be(1);
        _secretReads.Should().Equal((V3SecretId, ApiVerificationMfaKit.TenantId));
        var call = _google.Calls.Should().ContainSingle().Subject;
        call.Address.Should().Be(GoogleAddress);
        call.Form.Should().Equal(new Dictionary<string, string> { ["secret"] = V3StoredValue, ["response"] = Token });
        AssertLogsAreClean();
    }

    [RealMongoFact] // C1, example 3
    public async Task With_v3_on_a_score_below_the_threshold_is_captcha_invalid_without_score_or_threshold()
    {
        await SaveRule(requireCaptcha: true);
        await AddV3();
        _google.Answer = _ => V3Answer(0.4);
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(Token));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync();
        AssertV3Refusal(body, ApiVerificationConstants.CaptchaInvalid);
        body.Should().NotContain("0.4").And.NotContain("0.5").And.NotContainEquivalentOf("score").And.NotContainEquivalentOf("threshold");
        _controllerRuns.Should().Be(0);
        _google.Calls.Should().ContainSingle();
        AssertLogsAreClean();
    }

    public static TheoryData<string> OtherGoogleAnswers() =>
    [
        "{\"success\":true,\"action\":\"iam_user_create\"}",
        "{\"success\":true,\"score\":0.9,\"action\":\"iam_user_update\"}",
        "{\"success\":true,\"score\":0.9}",
        "{\"success\":false,\"error-codes\":[\"timeout-or-duplicate\"]}",
    ];

    [RealMongoTheory] // C2, §6.2 "any other completed Google answer"
    [MemberData(nameof(OtherGoogleAnswers))]
    public async Task With_v3_on_any_other_completed_google_answer_is_captcha_invalid(string answer)
    {
        await SaveRule(requireCaptcha: true);
        await AddV3();
        _google.Answer = _ => Json(answer);
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(Token));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        AssertV3Refusal(await response.Content.ReadAsStringAsync(), ApiVerificationConstants.CaptchaInvalid);
        _controllerRuns.Should().Be(0);
        AssertLogsAreClean();
    }

    // ---------- 503 (C3 to C5) ----------

    public static TheoryData<string> SecretFailures() => ["locked", "not-found", "empty"];

    [RealMongoTheory] // C3, example 4 (a working v2 configuration is there too)
    [MemberData(nameof(SecretFailures))]
    public async Task With_v3_on_a_missing_empty_or_locked_secret_is_503_without_v3_fields_and_without_google(string failure)
    {
        await SaveRule(requireCaptcha: true);
        await AddV3();
        await AddTodaysConfiguration();
        var setup = _secrets.Setup(s => s.GetValueAsync(V3SecretId, It.IsAny<CancellationToken>()));
        switch (failure)
        {
            case "locked": setup.ThrowsAsync(new SecretStateException(SecretStatuses.Locked, "read value")); break;
            case "not-found": setup.ThrowsAsync(new SecretNotFoundException(V3SecretId)); break;
            default: setup.ReturnsAsync(string.Empty); break;
        }

        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(Token));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        AssertUnavailableWithoutV3Fields(await ErrorsOf(response));
        _controllerRuns.Should().Be(0);
        _google.Calls.Should().BeEmpty();
        _secrets.Verify(s => s.GetValueAsync(V2SecretId, It.IsAny<CancellationToken>()), Times.Never);
        AssertLogsAreClean();
    }

    public static TheoryData<string, bool> UnusableSettings() => new()
    {
        { "incomplete", false },
        { "incomplete", true },
        { "damaged", false },
        { "damaged", true },
    };

    [RealMongoTheory] // C4, §6.2 last row
    [MemberData(nameof(UnusableSettings))]
    public async Task With_v3_on_but_unusable_settings_the_answer_is_503_and_todays_configuration_is_not_used(string kind, bool withToken)
    {
        await SaveRule(requireCaptcha: true);
        await AddTodaysConfiguration();
        if (kind == "incomplete")
        {
            await AddV3(secretId: " ");
        }
        else
        {
            await Store().AddAsync(ApiVerificationConstants.CaptchaV3ConfigurationKey,
                new BsonDocument { ["IsEnable"] = true, ["CaptchaKey"] = SiteKey, ["SecretId"] = V3SecretId, ["Threshold"] = "high" });
        }

        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(withToken ? Token : null));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        AssertUnavailableWithoutV3Fields(await ErrorsOf(response));
        _controllerRuns.Should().Be(0);
        AssertNoSecretOrGoogleUse();
        AssertLogsAreClean();
    }

    [RealMongoTheory] // C5
    [InlineData("unreachable")]
    [InlineData("status")]
    public async Task With_v3_on_google_that_cannot_be_used_is_503_after_one_try(string failure)
    {
        await SaveRule(requireCaptcha: true);
        await AddV3();
        _google.Answer = failure == "unreachable"
            ? _ => throw new HttpRequestException("connection refused")
            : _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(Token));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        AssertUnavailableWithoutV3Fields(await ErrorsOf(response));
        _google.Calls.Should().ContainSingle("a failed call is not repeated");
        _controllerRuns.Should().Be(0);
        AssertLogsAreClean();
    }

    // ---------- actions (H7) ----------

    [Fact] // H7, §6.2 "Action"
    public void The_23_protected_api_names_give_23_different_actions_that_follow_the_rule()
    {
        var actions = ApiNameTests.Expected.Select(e => ApiVerificationRule.CaptchaActionOf(e.Name)).ToList();

        actions.Should().HaveCount(23).And.OnlyHaveUniqueItems();
        foreach (var (name, _, _, _) in ApiNameTests.Expected)
        {
            ApiVerificationRule.CaptchaActionOf(name).Should().Be(Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]", "_"));
        }

        ApiVerificationRule.CaptchaActionOf("iam.account.change-password").Should().Be("iam_account_change_password");
        ApiVerificationRule.CaptchaActionOf(ApiName).Should().Be(Action);
    }

    // ---------- captcha and MFA (H8, C6) ----------

    [RealMongoFact] // H8
    public async Task With_captcha_and_mfa_both_right_v3_is_checked_first_then_the_code_in_process()
    {
        await SaveRule(requireCaptcha: true, requireMfa: true);
        await AddV3();
        var mfaId = _kit.OpenEmailChallenge("123456");
        var challengeOpenAtGoogleCall = false;
        _google.Answer = _ =>
        {
            challengeOpenAtGoogleCall = _kit.Cache.Values.ContainsKey(mfaId);
            return V3Answer(0.9);
        };
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(Token, mfaId, "123456"));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _controllerRuns.Should().Be(1);
        challengeOpenAtGoogleCall.Should().BeTrue("v3 is checked before the MFA code is used");
        _kit.Cache.Values.Should().NotContainKey(mfaId, "the in-process MFA service used up the challenge");
        _google.Calls.Should().ContainSingle();
        AssertLogsAreClean();
    }

    [RealMongoFact] // C6, §12: the challenge stays open after a rejected score; a wrong code is refused with the v3 fields
    public async Task With_captcha_and_mfa_a_rejected_score_leaves_the_challenge_unused()
    {
        await SaveRule(requireCaptcha: true, requireMfa: true);
        await AddV3();
        var mfaId = _kit.OpenEmailChallenge("123456");
        _google.Answer = _ => V3Answer(0.1);
        var client = await StartAsync();

        var rejected = await client.SendAsync(CreateUser(Token, mfaId, "123456"));

        rejected.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        AssertV3Refusal(await rejected.Content.ReadAsStringAsync(), ApiVerificationConstants.CaptchaInvalid, "captcha, mfa");
        _kit.Cache.Values.Should().ContainKey(mfaId);
        _kit.AuthRepository.Verify(r => r.TryReserveMfaAttemptAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);

        _google.Answer = _ => V3Answer(0.9);
        var wrongCode = await client.SendAsync(CreateUser(Token, mfaId, "000000"));

        wrongCode.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        AssertV3Refusal(await wrongCode.Content.ReadAsStringAsync(), ApiVerificationConstants.MfaInvalid, "captcha, mfa");
        _controllerRuns.Should().Be(0);
        AssertLogsAreClean();
    }

    // ---------- logs (C8, C9) ----------

    [RealMongoFact] // C9, C8
    public async Task A_completed_v3_check_writes_api_name_environment_result_reason_and_score_but_never_the_token_or_secret()
    {
        await SaveRule(requireCaptcha: true);
        await AddV3();
        var client = await StartAsync();

        _google.Answer = _ => V3Answer(0.9);
        (await client.SendAsync(CreateUser(Token))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _google.Answer = _ => V3Answer(0.2);
        (await client.SendAsync(CreateUser(Token))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var checks = _logs.Lines.Where(l => l.Contains("captcha v3 checked", StringComparison.Ordinal)).ToList();
        checks.Should().HaveCount(2);
        checks[0].Should().Contain(ApiName).And.Contain("TenantId=" + ApiVerificationMfaKit.TenantId).And.Contain("Result=passed")
            .And.Contain("Reason=passed").And.Contain("Score=0.9");
        checks[1].Should().Contain(ApiName).And.Contain("TenantId=" + ApiVerificationMfaKit.TenantId).And.Contain("Result=rejected")
            .And.Contain("Reason=low_score").And.Contain("Score=0.2");
        AssertLogsAreClean();
    }

    // ---------- switching (C10) and no rule (H10, P1) ----------

    [RealMongoFact] // C10
    public async Task Switching_v3_on_and_off_applies_to_the_next_call_without_a_restart()
    {
        await SaveRule(requireCaptcha: true);
        var itemId = await AddV3();
        var client = await StartAsync();

        (await ErrorsOf(await client.SendAsync(CreateUser()))).Should().ContainKey("CaptchaVersion");

        await Store().UpdateByIdAsync(itemId, new V3Row { IsEnable = false, CaptchaKey = SiteKey, SecretId = V3SecretId, Threshold = Threshold });
        Assert.Equal(BodyBeforeUpgrade, await (await client.SendAsync(CreateUser())).Content.ReadAsStringAsync());

        await Store().UpdateByIdAsync(itemId, new V3Row { IsEnable = true, CaptchaKey = SiteKey, SecretId = V3SecretId, Threshold = Threshold });
        (await ErrorsOf(await client.SendAsync(CreateUser()))).Should().Contain("CaptchaAction", Action);
        AssertNoSecretOrGoogleUse();
    }

    [RealMongoFact] // H10, P1
    public async Task Without_a_rule_an_api_runs_as_before_while_v3_is_on()
    {
        await SaveRule(requireCaptcha: true, service: "blocks-os");
        await SaveRule(requireCaptcha: true, apiName: "iam.user.update");
        await AddV3();
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser());

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _controllerRuns.Should().Be(1);
        AssertNoSecretOrGoogleUse();
        AssertLogsAreClean();
    }

    // ---------- host and helpers ----------

    private async Task<HttpClient> StartAsync()
    {
        var blocksSecret = new Mock<IBlocksSecret>();
        blocksSecret.SetupGet(s => s.ServiceName).Returns("blocks-iam");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        ApplicationConfigurations.ConfigureApi(builder.Services, "blocks-iam", "api");
        builder.Logging.AddProvider(_logs);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddControllers().AddApplicationPart(typeof(AuthenticationController).Assembly);
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, ApiVerificationMfaHttpTests.TestTokenHandler>("Test", _ => { });
        builder.Services.PostConfigure<AuthenticationOptions>(o =>
        {
            o.DefaultScheme = "Test";
            o.DefaultAuthenticateScheme = "Test";
            o.DefaultChallengeScheme = "Test";
        });

        ApiVerificationSetup.Configure(builder.Services);
        builder.Services.AddScoped<ApiVerificationMfaService>(_ => _kit.Create());
        builder.Services.AddSingleton(blocksSecret.Object);
        builder.Services.AddSingleton(_mongo!.ProviderFor());
        builder.Services.AddSingleton<IKeyValueStore>(Store());
        builder.Services.AddSingleton(_secrets.Object);
        builder.Services.AddSingleton<IHttpClientFactory>(new FakeClients(_google));

        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.Use(async (context, next) =>
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: ApiVerificationMfaKit.TenantId, roles: [], userId: context.User.FindFirst(BlocksContext.USER_ID_CLAIM)?.Value,
                isAuthenticated: context.User.Identity?.IsAuthenticated == true, requestUri: context.Request.Path, organizationId: "default",
                expireOn: DateTime.UtcNow.AddHours(1), email: null, permissions: null, userName: null, phoneNumber: null,
                displayName: null, oauthToken: null, originalTenantId: ApiVerificationMfaKit.TenantId, applicationDomain: "test"));
            await next();
        });
        _app.UseApiVerification();
        // The check let the request through: answer here so no controller (and none of its services) runs.
        _app.Use((HttpContext context, RequestDelegate _) =>
        {
            _controllerRuns++;
            context.Response.StatusCode = context.GetEndpoint() == null ? StatusCodes.Status404NotFound : StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        _app.MapControllers();
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private MongoKeyValueStore Store()
    {
        var blocksSecret = new Mock<IBlocksSecret>();
        blocksSecret.SetupGet(s => s.ServiceName).Returns("blocks-iam");
        return new MongoKeyValueStore(_mongo!.ProviderFor(), blocksSecret.Object);
    }

    private async Task SaveRule(bool requireCaptcha, bool requireMfa = false, string service = "blocks-iam", string apiName = ApiName)
    {
        await _mongo!.Database.GetCollection<ApiVerificationRule>(ApiVerificationRule.CollectionName).InsertOneAsync(new ApiVerificationRule
        {
            ItemId = Guid.NewGuid().ToString(),
            ApiName = apiName,
            ApiNameKey = ApiVerificationRule.KeyOf(apiName),
            Service = service,
            RequireMfa = requireMfa,
            RequireCaptcha = requireCaptcha
        });
    }

    /// <summary>The <c>captcha-v3</c> row, added with the store's own <c>AddAsync</c>.</summary>
    private Task<string> AddV3(bool enabled = true, string secretId = V3SecretId) =>
        Store().AddAsync(ApiVerificationConstants.CaptchaV3ConfigurationKey,
            new V3Row { IsEnable = enabled, CaptchaKey = SiteKey, SecretId = secretId, Threshold = Threshold });

    /// <summary>Today's configuration: an enabled <c>captcha</c> row with a secret ID, as blocks-os writes it.</summary>
    private Task<string> AddTodaysConfiguration() =>
        Store().AddAsync(ApiVerificationConstants.CaptchaConfigurationKey,
            new BsonDocument { ["IsEnable"] = true, ["Provider"] = "recaptcha", ["CaptchaKey"] = "site-v2", ["SecretId"] = V2SecretId });

    private static HttpRequestMessage CreateUser(string? token = null, string? mfaId = null, string? code = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/iam/users/create")
        {
            Content = new StringContent("{\"email\":\"new@example.test\"}", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Test-User", ApiVerificationMfaKit.UserId);
        if (token != null)
        {
            request.Headers.Add(ApiVerificationConstants.CaptchaTokenHeader, token);
        }

        if (mfaId != null)
        {
            request.Headers.Add(ApiVerificationConstants.MfaIdHeader, mfaId);
            request.Headers.Add(ApiVerificationConstants.MfaCodeHeader, code);
        }

        return request;
    }

    private static HttpResponseMessage V3Answer(double score) =>
        Json($"{{\"success\":true,\"score\":{score.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"action\":\"{Action}\"}}");

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<Dictionary<string, string>> ErrorsOf(HttpResponseMessage response) =>
        ErrorsOf(await response.Content.ReadAsStringAsync());

    private static Dictionary<string, string> ErrorsOf(string body) =>
        BsonDocument.Parse(body)["Errors"].AsBsonDocument.ToDictionary(e => e.Name, e => e.Value.AsString);

    private static void AssertV3Refusal(string body, string code, string requiredChecks = "captcha") =>
        ErrorsOf(body).Should().Equal(new Dictionary<string, string>
        {
            ["Message"] = ApiVerificationConstants.ForbiddenMessage,
            ["Code"] = code,
            ["RequiredChecks"] = requiredChecks,
            ["CaptchaVersion"] = "v3",
            ["CaptchaSiteKey"] = SiteKey,
            ["CaptchaAction"] = Action,
        });

    private static void AssertUnavailableWithoutV3Fields(Dictionary<string, string> errors)
    {
        errors.Should().Contain("Code", ApiVerificationConstants.VerificationUnavailable);
        errors.Keys.Should().NotContain(["CaptchaVersion", "CaptchaSiteKey", "CaptchaAction"]);
    }

    private void AssertNoSecretOrGoogleUse()
    {
        _secretReads.Should().BeEmpty();
        _google.Calls.Should().BeEmpty();
    }

    // C8: every captured line, with its structured values and exception, is free of the token and both stored values.
    private void AssertLogsAreClean()
    {
        _logs.Lines.Should().NotBeEmpty();
        foreach (var line in _logs.Lines)
        {
            line.Should().NotContain(Token).And.NotContain(V3StoredValue).And.NotContain(V2StoredValue);
        }
    }

    /// <summary>The settings row as blocks-os saves it (S3).</summary>
    private sealed class V3Row
    {
        public bool IsEnable { get; set; }

        public string CaptchaKey { get; set; } = string.Empty;

        public string SecretId { get; set; } = string.Empty;

        public double Threshold { get; set; }
    }

    /// <summary>Stands in for Google: records the address, the form body and the number of calls.</summary>
    private sealed class FakeGoogle : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

        public ConcurrentQueue<(Uri? Address, Dictionary<string, string> Form)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var form = body.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2))
                .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p.Length > 1 ? p[1].Replace('+', ' ') : string.Empty));
            Calls.Enqueue((request.RequestUri, form));
            return Answer(request);
        }
    }

    private sealed class FakeClients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>All log lines of the host: the message, its structured values and the exception.</summary>
    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" ", pairs.Select(p => $"{p.Key}={p.Value}"))
                : string.Empty;
            Lines.Enqueue($"{formatter(state, exception)} | {values} | {exception}");
        }

        public void Dispose()
        {
        }
    }
}
