using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Api.Controllers;
using Api.Security;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.Authentication.RequestModel;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.ResponseModel;
using Authentication.DomainService.SignupLinks;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Accounts;
using Iam.DomainService.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using AuthenticationService = Authentication.DomainService.Authentication.AuthenticationService;
using IAuthenticationService = Authentication.DomainService.Authentication.IAuthenticationService;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace XUnitTest.ApiTests;

/// <summary>
/// #753 email-domain routing over HTTP: routing, model binding, [ApiController] validation, the API's JSON
/// options (camelCase plus <see cref="SecretFieldsJsonModifier"/>, as Program.cs sets them) and authorization,
/// which the controller unit tests skip. Only <see cref="AuthenticationController"/> is hosted; every
/// constructor dependency is a mock.
/// </summary>
public sealed class EmailDomainRoutingHttpTests : IAsyncDisposable
{
    private readonly Mock<IAuthenticationService> _authService = new();
    private readonly Mock<IAccountService> _accountService = new();
    private readonly Mock<IAuthenticationFlowService> _flowService = new();
    private readonly Mock<IAuthenticationConfigurationService> _configService = new();
    private readonly Mock<IAuthenticationDomainService> _domainService = new();
    private readonly Mock<ISignupLinkRedemptionOrchestrator> _signupLinkRedemption = new();
    private readonly Mock<IClientCredentialGrantGuard> _clientCredentialGuard = new();
    private WebApplication? _app;

    public EmailDomainRoutingHttpTests()
    {
        _authService.Setup(s => s.GetLoginOptionsByEmailAsync(It.IsAny<LoginOptionsByEmailRequest?>()))
            .ReturnsAsync(new OkObjectResult(new { method = "password", providers = Array.Empty<object>() }));
        _authService.Setup(s => s.InitiateSocialAuthenticationAsync(It.IsAny<InitiateSocialAuthenticationRequest>()))
            .ReturnsAsync(new OkObjectResult(new { authorizationUrl = "https://idp.example.com/auth", requirePkce = false }));
        _authService.Setup(s => s.GetSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new OkObjectResult(new { authorizationUrl = "https://idp.example.com/auth", requirePkce = false }));
    }

    public async ValueTask DisposeAsync()
    {
        if (_app != null)
        {
            await _app.DisposeAsync();
        }
    }

    // ---------- POST auth/login-options/by-email ----------

    [Fact]
    public async Task Lookup_EmptyBody_ReachesTheServiceWithNull_A5()
    {
        var client = await StartAsync();

        var response = await client.PostAsync("/auth/login-options/by-email", Json(string.Empty));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _authService.Verify(s => s.GetLoginOptionsByEmailAsync(null), Times.Once);
    }

    [Fact]
    public async Task Lookup_EmptyBody_WithTheRealService_IsTheGenericInvalidRequest_NotTheFrameworkBody_A5()
    {
        var client = await StartAsync(RealAuthenticationService());

        var response = await client.PostAsync("/auth/login-options/by-email", Json(string.Empty));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("error").GetString().Should().Be("invalid_request");
        body.TryGetProperty("errors", out _).Should().BeFalse("the empty body is the service's invalid_request, not model validation");
    }

    [Fact]
    public async Task Lookup_NonStringEmail_IsTheFrameworkModelValidation400_ServiceNotCalled_A8()
    {
        var client = await StartAsync();

        var response = await client.PostAsync("/auth/login-options/by-email", Json("""{"email": 5}"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.TryGetProperty("errors", out _).Should().BeTrue(await response.Content.ReadAsStringAsync());
        _authService.Verify(s => s.GetLoginOptionsByEmailAsync(It.IsAny<LoginOptionsByEmailRequest?>()), Times.Never);
    }

    [Fact]
    public async Task Lookup_EmailInTheQueryString_IsIgnored_C21()
    {
        var client = await StartAsync();

        var response = await client.PostAsync("/auth/login-options/by-email?email=alice%40example.com&domain=example.com", Json(string.Empty));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _authService.Verify(s => s.GetLoginOptionsByEmailAsync(null), Times.Once);
        _authService.Verify(s => s.GetLoginOptionsByEmailAsync(It.IsNotNull<LoginOptionsByEmailRequest>()), Times.Never);
    }

    [Fact]
    public async Task Lookup_EmailInTheQueryString_WithTheRealService_IsInvalidRequest_A5_C21()
    {
        var client = await StartAsync(RealAuthenticationService());

        var response = await client.PostAsync("/auth/login-options/by-email?email=alice%40example.com", Json(string.Empty));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorOf(response)).Should().Be("invalid_request");
    }

    [Fact]
    public async Task Lookup_BodyIsBoundWithItsJsonNames()
    {
        var client = await StartAsync();

        var response = await client.PostAsync("/auth/login-options/by-email",
            Json("""{"email":"alice@example.com","client_id":"iam-page"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _authService.Verify(s => s.GetLoginOptionsByEmailAsync(It.Is<LoginOptionsByEmailRequest?>(r =>
            r != null && r.Email == "alice@example.com" && r.ClientId == "iam-page" && r.Domain == null && r.OidcClientId == null)), Times.Once);
    }

    // ---------- POST auth/social/initiate ----------

    [Fact]
    public async Task PostInitiate_WithoutRedirectUri_IsTheFrameworkModelValidation400NamingRedirectUri_C13()
    {
        var client = await StartAsync();

        var response = await client.PostAsync("/auth/social/initiate", Json("""{"clientId":"google-client"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        errors.ToString().Should().Contain("RedirectUri");
        VerifyInitiateNeverReachedTheService();
    }

    [Fact]
    public async Task PostInitiate_WithoutClientId_IsTheFrameworkModelValidation400NamingClientId_C13()
    {
        var client = await StartAsync();

        var response = await client.PostAsync("/auth/social/initiate", Json("""{"redirectUri":"https://example.com/cb"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        errors.ToString().Should().Contain("ClientId");
        VerifyInitiateNeverReachedTheService();
    }

    [Theory]
    [InlineData("""{"clientId":"  ","redirectUri":"https://example.com/cb"}""", "ClientId")]
    [InlineData("""{"clientId":"","redirectUri":"https://example.com/cb"}""", "ClientId")]
    [InlineData("""{"clientId":"google-client","redirectUri":"  "}""", "RedirectUri")]
    public async Task PostInitiate_BlankClientIdOrRedirectUri_IsTheFrameworkModelValidation400_C13(string body, string field)
    {
        var client = await StartAsync();

        var response = await client.PostAsync("/auth/social/initiate", Json(body));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").ToString().Should().Contain(field);
        VerifyInitiateNeverReachedTheService();
    }

    [Fact]
    public async Task PostInitiate_WithBoth_PassesEveryBodyValueToTheService_C14()
    {
        var client = await StartAsync();

        var response = await client.PostAsync("/auth/social/initiate", Json("""
            {"clientId":"google-client","redirectUri":"https://example.com/cb","oidcClientId":"app-1",
             "loginHint":"alice@example.com","prompt":"select_account"}
            """));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorizationUrl").GetString()
            .Should().Be("https://idp.example.com/auth");
        _authService.Verify(s => s.InitiateSocialAuthenticationAsync(It.Is<InitiateSocialAuthenticationRequest>(r =>
            r.ClientId == "google-client" && r.RedirectUri == "https://example.com/cb" && r.OidcClientId == "app-1"
            && r.LoginHint == "alice@example.com" && r.Prompt == "select_account")), Times.Once);
    }

    // ---------- GET auth/social/initiate ----------

    [Fact]
    public async Task GetInitiate_WithALoginHintQueryParameter_IgnoresIt_C15()
    {
        var client = await StartAsync();

        var response = await client.GetAsync(
            "/auth/social/initiate?clientId=google-client&redirectUri=https%3A%2F%2Fexample.com%2Fcb&loginHint=x");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _authService.Verify(s => s.GetSocialAuthorizationUrlAsync("google-client", "https://example.com/cb", null), Times.Once);
        _authService.Verify(s => s.InitiateSocialAuthenticationAsync(It.IsAny<InitiateSocialAuthenticationRequest>()), Times.Never);
        _authService.Invocations.SelectMany(i => i.Arguments).Should().NotContain("x", "loginHint is bound nowhere on the GET");
    }

    // ---------- GET auth/identity-providers ----------

    [Fact]
    public async Task IdentityProviderList_HasDomains_AndNoSecretKeys_H2()
    {
        _authService.Setup(s => s.GetAllIdentityProvidersAsync()).ReturnsAsync(
        [
            IdentityProviderResponse.From(Idp("idp-1"), ["example.com", "selisegroup.com"]),
            IdentityProviderResponse.From(Idp("idp-2"), null),
        ]);
        var client = await StartAsync();

        var response = await client.GetAsync("/auth/identity-providers");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var raw = await response.Content.ReadAsStringAsync();
        var data = JsonDocument.Parse(raw).RootElement.GetProperty("data");
        data.GetArrayLength().Should().Be(2);
        data[0].GetProperty("domains").EnumerateArray().Select(d => d.GetString()).Should().Equal("example.com", "selisegroup.com");
        data[1].GetProperty("domains").GetArrayLength().Should().Be(0, "no domains record reads as []");
        data[0].GetProperty("clientId").GetString().Should().Be("cid");
        foreach (var provider in data.EnumerateArray())
        {
            AssertNoSecretKeys(provider);
        }

        raw.Should().NotContain("idp-secret").And.NotContain("apple-key").And.NotContain("cs-ref").And.NotContain("pk-ref");
    }

    [Fact]
    public async Task IdentityProviderById_HasDomains_AndNoSecretKeys_H2()
    {
        _authService.Setup(s => s.GetIdentityProviderByIdAsync("idp-1"))
            .ReturnsAsync(IdentityProviderResponse.From(Idp("idp-1"), ["example.com"]));
        var client = await StartAsync();

        var response = await client.GetAsync("/auth/identity-providers/idp-1");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var raw = await response.Content.ReadAsStringAsync();
        var data = JsonDocument.Parse(raw).RootElement.GetProperty("data");
        data.GetProperty("domains").EnumerateArray().Select(d => d.GetString()).Should().Equal("example.com");
        AssertNoSecretKeys(data);
        raw.Should().NotContain("idp-secret").And.NotContain("apple-key").And.NotContain("cs-ref").And.NotContain("pk-ref");
    }

    // ---------- helpers ----------

    private void VerifyInitiateNeverReachedTheService()
    {
        _authService.Verify(s => s.InitiateSocialAuthenticationAsync(It.IsAny<InitiateSocialAuthenticationRequest>()), Times.Never);
        _authService.Verify(s => s.GetSocialAuthorizationUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    private static void AssertNoSecretKeys(JsonElement provider) =>
        provider.EnumerateObject().Select(p => p.Name).Should()
            .NotContain(["clientSecret", "privateKey", "clientSecretReference", "privateKeyReference"]);

    private static IdentityProvider Idp(string itemId) => new()
    {
        ItemId = itemId, Provider = "google", ProviderType = "social", ClientId = "cid",
        ClientSecret = "idp-secret", PrivateKey = "apple-key", ClientSecretReference = "cs-ref",
        PrivateKeyReference = "pk-ref", TokenEndpointAuthMethod = "client_secret_post"
    };

    /// <summary>The real service behind the endpoint; every one of its own dependencies is a strict-free mock.</summary>
    private static AuthenticationService RealAuthenticationService() => new(
        NullLogger<AuthenticationService>.Instance,
        Mock.Of<ICacheClient>(),
        Mock.Of<IAuthenticationRepository>(),
        Mock.Of<IAuthenticationDomainService>(),
        Mock.Of<IAuthSessionFacade>(),
        Mock.Of<ITenants>(),
        Mock.Of<IUserActivityDispatcher>(),
        Mock.Of<IRefreshTokenRepository>(),
        Mock.Of<ILoginPolicyService>(),
        Mock.Of<IHttpClientFactory>());

    private async Task<HttpClient> StartAsync(IAuthenticationService? authenticationService = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services
            .AddControllers()
            .AddApplicationPart(typeof(AuthenticationController).Assembly)
            .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyAuthenticationController()));
        // As Program.cs: the MVC defaults (camelCase) plus the secret-field filter.
        builder.Services.Configure<JsonOptions>(options =>
            options.JsonSerializerOptions.TypeInfoResolver =
                (options.JsonSerializerOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver())
                    .WithAddedModifier(SecretFieldsJsonModifier.Apply));
        builder.Services.AddSingleton(authenticationService ?? _authService.Object);
        builder.Services.AddSingleton(_accountService.Object);
        builder.Services.AddSingleton(_flowService.Object);
        builder.Services.AddSingleton(_configService.Object);
        builder.Services.AddSingleton(_domainService.Object);
        builder.Services.AddSingleton(_signupLinkRedemption.Object);
        builder.Services.AddSingleton(_clientCredentialGuard.Object);
        builder.Services.AddAuthentication(SignedIn.Scheme)
            .AddScheme<AuthenticationSchemeOptions, SignedIn>(SignedIn.Scheme, _ => { });
        // Genesis' ProtectedEndPoint is [Authorize(Policy = "Protected")]; its permission lookup is not under test.
        builder.Services.AddAuthorization(o => o.AddPolicy("Protected", p => p.RequireAuthenticatedUser()));

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<string?> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    private sealed class OnlyAuthenticationController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(AuthenticationController).GetTypeInfo());
        }
    }

    private sealed class SignedIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Scheme = "SignedIn";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(Scheme)), Scheme)));
    }
}
