using System.Net;
using System.Text;
using Api.Controllers;
using Api.Security;
using Authentication.DomainService.ApiVerification;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Os;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Moq;
using XUnitTest.Auth.ApiVerification;
using XUnitTest.TestSupport;

namespace XUnitTest.ApiTests;

/// <summary>
/// #819 §6.1 (H1, H7, P1, P5): the API host takes the shared check of Genesis with its own MFA service, captcha
/// secret and rule counter. With a rule, a named API is refused before the controller runs and passes with a valid
/// MFA result, verified in process without any HTTP call; without a rule it runs as before.
/// </summary>
public sealed class ApiVerificationAdoptionTests : IAsyncDisposable
{
    private readonly ApiVerificationMfaKit _kit = new();
    private readonly RealMongo? _mongo = RealMongo.IsAvailable ? new RealMongo() : null;
    private readonly Mock<IHttpClientFactory> _httpClients = new();
    private WebApplication? _app;
    private int _controllerRuns;

    public async ValueTask DisposeAsync()
    {
        BlocksContext.SetContext(null);
        if (_app != null)
        {
            await _app.DisposeAsync();
        }

        _mongo?.Dispose();
    }

    [Fact] // §6.1: the host's registrations
    public void The_api_host_resolves_its_own_mfa_service_captcha_secret_and_rule_counter()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        ApiVerificationSetup.Configure(services);

        services.Should().Contain(d => d.ServiceType == typeof(IApiVerificationCaptchaSecret) && d.ImplementationType == typeof(ApiVerificationCaptchaSecret));
        services.Should().Contain(d => d.ServiceType == typeof(IApiVerificationMfaRuleCounter) && d.ImplementationType == typeof(ApiVerificationMfaRuleCounter));

        // The in-process service wins over the HTTP version of Genesis, whatever the order.
        var mfa = services.Last(d => d.ServiceType == typeof(IApiVerificationMfa));
        mfa.Lifetime.Should().Be(ServiceLifetime.Scoped);
        mfa.ImplementationFactory.Should().NotBeNull();

        var other = new ServiceCollection();
        other.AddScoped<ApiVerificationMfaService>(_ => _kit.Create());
        ApiVerificationSetup.Configure(other);
        other.AddScoped<ApiVerificationMfaService>(_ => _kit.Create());
        using var provider = other.AddLogging().BuildServiceProvider();
        using var scope = provider.CreateScope();
        var resolved = scope.ServiceProvider.GetRequiredService<IApiVerificationMfa>();
        resolved.Should().BeOfType<ApiVerificationMfaService>();
        resolved.Should().BeSameAs(scope.ServiceProvider.GetRequiredService<ApiVerificationMfaService>());
    }

    private async Task<HttpClient> StartAsync()
    {
        var secret = new Mock<IBlocksSecret>();
        secret.SetupGet(s => s.ServiceName).Returns("blocks-iam");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        ApplicationConfigurations.ConfigureApi(builder.Services, "blocks-iam", "api");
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
        builder.Services.AddSingleton(secret.Object);
        builder.Services.AddSingleton(_mongo!.ProviderFor());
        builder.Services.AddSingleton(new Mock<IKeyValueStore>().Object);
        builder.Services.AddSingleton(_httpClients.Object);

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

    private async Task SaveRule(string apiName, bool requireMfa = true, bool requireCaptcha = false, string service = "blocks-iam")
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

    private static HttpRequestMessage CreateUser(string? mfaId = null, string? code = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/iam/users/create")
        {
            Content = new StringContent("{\"email\":\"new@example.test\"}", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Test-User", ApiVerificationMfaKit.UserId);
        if (mfaId != null)
        {
            request.Headers.Add(ApiVerificationConstants.MfaIdHeader, mfaId);
            request.Headers.Add(ApiVerificationConstants.MfaCodeHeader, code);
        }

        return request;
    }

    [RealMongoFact] // H1, P1
    public async Task Without_a_rule_a_named_api_runs_as_before()
    {
        await SaveRule("iam.user.create", service: "blocks-os");
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser());

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _controllerRuns.Should().Be(1);
        _kit.Settings.Verify(s => s.GetAsync(), Times.Never);
        _kit.Cache.Client.VerifyNoOtherCalls();
    }

    [RealMongoFact] // example 6 (MFA variant)
    public async Task With_a_rule_a_named_api_without_the_values_is_refused_before_the_controller_runs()
    {
        await SaveRule("iam.user.create");
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain(ApiVerificationConstants.VerificationRequired);
        _controllerRuns.Should().Be(0);
    }

    [RealMongoFact] // H7, P5
    public async Task With_a_rule_a_valid_code_passes_in_process_without_an_http_call()
    {
        await SaveRule("IAM.User.Create");
        var mfaId = _kit.OpenEmailChallenge("123456");
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(mfaId, "123456"));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _controllerRuns.Should().Be(1);
        _kit.Cache.Values.Should().NotContainKey(mfaId, "the in-process service used up the challenge");
        _httpClients.Verify(f => f.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [RealMongoFact] // H7
    public async Task With_a_rule_a_wrong_code_is_refused_as_mfa_invalid()
    {
        await SaveRule("iam.user.create");
        var mfaId = _kit.OpenEmailChallenge("123456");
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(mfaId, "000000"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain(ApiVerificationConstants.MfaInvalid);
        _controllerRuns.Should().Be(0);
    }

    [RealMongoFact] // C9: an unavailable read in process is "unavailable", never a wrong code
    public async Task With_a_rule_an_unreadable_mfa_read_is_503()
    {
        await SaveRule("iam.user.create");
        _kit.Settings.Setup(s => s.GetAsync()).ThrowsAsync(new TimeoutException());
        var client = await StartAsync();

        var response = await client.SendAsync(CreateUser(Guid.NewGuid().ToString(), "123456"));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Contain(ApiVerificationConstants.VerificationUnavailable);
        _controllerRuns.Should().Be(0);
    }

    [RealMongoFact] // the new endpoints have no name, so the check never applies to them
    public async Task The_new_endpoints_are_not_checked()
    {
        await SaveRule("iam.user.create");
        var client = await StartAsync();

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/mfa/api-verification/status");
        request.Headers.Add("X-Test-User", ApiVerificationMfaKit.UserId);

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [RealMongoFact] // §6.8, P4: the counter of POST mfa/config counts rules that require MFA, for all services
    public async Task The_rule_counter_counts_the_rules_that_require_mfa_for_all_services()
    {
        await SaveRule("iam.user.create");
        await SaveRule("os.file.delete", service: "blocks-os");
        await SaveRule("iam.user.deactivate", requireMfa: false, requireCaptcha: true);

        (await new ApiVerificationMfaRuleCounter(_mongo!.ProviderFor()).CountMfaRulesAsync(CancellationToken.None)).Should().Be(2);
    }
}
