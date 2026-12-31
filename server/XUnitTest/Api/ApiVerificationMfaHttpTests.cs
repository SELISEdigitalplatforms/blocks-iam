using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Api.Controllers;
using Authentication.DomainService.ApiVerification;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using XUnitTest.Auth.ApiVerification;

namespace XUnitTest.ApiTests;

/// <summary>
/// #819 §6.3: the two endpoints for other services, over HTTP with the <c>api</c> prefix. Exact JSON, 401 without a
/// token or without a user, 400 for malformed JSON, 503 when a read fails, <c>no-store</c>, and fields in the request
/// that name another user, method or environment are ignored (C9, C11, C12).
/// </summary>
public sealed class ApiVerificationMfaHttpTests : IAsyncDisposable
{
    private const string StatusPath = "/api/mfa/api-verification/status";
    private const string VerifyPath = "/api/mfa/api-verification/verify";

    private readonly ApiVerificationMfaKit _kit = new();
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        BlocksContext.SetContext(null);
        if (_app != null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>"X-Test-User": the user ID of the token; "-" is a token without a user; no header is no token.</summary>
    internal sealed class TestTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-User", out var user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim> { new(BlocksContext.TENANT_ID_CLAIM, ApiVerificationMfaKit.TenantId) };
            if (user.ToString() != "-")
            {
                claims.Add(new Claim(BlocksContext.USER_ID_CLAIM, user.ToString()));
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "Test")));
        }
    }

    private async Task<HttpClient> StartAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        ApplicationConfigurations.ConfigureApi(builder.Services, "blocks-iam", "api");
        builder.Services.AddControllers().AddApplicationPart(typeof(AuthenticationController).Assembly);
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, TestTokenHandler>("Test", _ => { });
        builder.Services.PostConfigure<AuthenticationOptions>(o =>
        {
            o.DefaultScheme = "Test";
            o.DefaultAuthenticateScheme = "Test";
            o.DefaultChallengeScheme = "Test";
            o.DefaultForbidScheme = "Test";
        });
        builder.Services.AddScoped<IApiVerificationMfa>(_ => _kit.Create());
        // Only ASP.NET Core's own handler: [Authorize] needs a signed-in caller. Genesis' permission handlers need its
        // stores and are not what these endpoints use (no permission).
        builder.Services.RemoveAll<IAuthorizationHandler>();
        builder.Services.AddTransient<IAuthorizationHandler, PassThroughAuthorizationHandler>();

        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        // What Genesis does for a real token: the caller's context from the signed claims.
        _app.Use(async (context, next) =>
        {
            var user = context.User;
            BlocksContext.SetContext(user.Identity?.IsAuthenticated == true
                ? BlocksContext.Create(
                    tenantId: ApiVerificationMfaKit.TenantId, roles: [], userId: user.FindFirst(BlocksContext.USER_ID_CLAIM)?.Value,
                    isAuthenticated: true, requestUri: context.Request.Path, organizationId: "default",
                    expireOn: DateTime.UtcNow.AddHours(1), email: null, permissions: null, userName: null, phoneNumber: null,
                    displayName: null, oauthToken: null, originalTenantId: ApiVerificationMfaKit.TenantId, applicationDomain: "test")
                : null);
            await next();
        });
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static HttpRequestMessage Get(string? user = ApiVerificationMfaKit.UserId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, StatusPath);
        if (user != null)
        {
            request.Headers.Add("X-Test-User", user);
        }

        return request;
    }

    private static HttpRequestMessage Post(string body, string? user = ApiVerificationMfaKit.UserId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, VerifyPath) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (user != null)
        {
            request.Headers.Add("X-Test-User", user);
        }

        return request;
    }

    private static async Task<string> Body(HttpResponseMessage response) => await response.Content.ReadAsStringAsync();

    [Fact] // H4, exact JSON, no-store
    public async Task Status_answers_usable_true_with_no_store()
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Get());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(response)).Should().Be("{\"usable\":true}");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact] // C3
    public async Task Status_answers_usable_false()
    {
        _kit.User.MfaEnabled = false;
        var client = await StartAsync();

        (await Body(await client.SendAsync(Get()))).Should().Be("{\"usable\":false}");
    }

    [Fact] // H5, example 1
    public async Task Verify_answers_valid_then_invalid_for_the_same_request()
    {
        var mfaId = _kit.OpenEmailChallenge("123456");
        var client = await StartAsync();
        var body = $"{{\"mfaId\":\"{mfaId}\",\"code\":\"123456\"}}";

        var first = await client.SendAsync(Post(body));
        var second = await client.SendAsync(Post(body));

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(first)).Should().Be("{\"result\":\"valid\"}");
        first.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await Body(second)).Should().Be("{\"result\":\"invalid\"}");
    }

    [Fact] // example 2
    public async Task Verify_answers_setup_required()
    {
        _kit.User.UserMfaType = Blocks.Genesis.Entities.Iam.UserMfaType.None;
        var client = await StartAsync();

        (await Body(await client.SendAsync(Post("{\"mfaId\":\"x\",\"code\":\"1\"}")))).Should().Be("{\"result\":\"setup_required\"}");
    }

    [Fact] // C8
    public async Task Verify_answers_locked()
    {
        _kit.User.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(10);
        var client = await StartAsync();

        (await Body(await client.SendAsync(Post($"{{\"mfaId\":\"{Guid.NewGuid()}\",\"code\":\"1\"}}")))).Should().Be("{\"result\":\"locked\"}");
    }

    [Theory] // §6.3: missing or empty fields are invalid, not 400
    [InlineData("{}")]
    [InlineData("{\"mfaId\":null,\"code\":null}")]
    [InlineData("{\"mfaId\":\"\",\"code\":\"\"}")]
    [InlineData("{\"code\":\"123456\"}")]
    public async Task Verify_with_missing_fields_answers_invalid(string body)
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Post(body));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(response)).Should().Be("{\"result\":\"invalid\"}");
    }

    [Fact] // C11: another user, method or environment in the request is ignored
    public async Task Verify_ignores_a_user_method_or_environment_in_the_request()
    {
        var otherUsersChallenge = _kit.OpenEmailChallenge("123456", userId: "user-2");
        var client = await StartAsync();

        var response = await client.SendAsync(Post(
            $"{{\"mfaId\":\"{otherUsersChallenge}\",\"code\":\"123456\",\"userId\":\"user-2\",\"method\":\"TOTP\",\"tenantId\":\"tenant-2\"}}"));

        (await Body(response)).Should().Be("{\"result\":\"invalid\"}");
        _kit.AuthRepository.Verify(r => r.GetUserByIdAsync("user-2"), Times.Never);
        _kit.Cache.Values.Should().ContainKey(otherUsersChallenge);
    }

    [Theory] // C12
    [InlineData(null)]
    [InlineData("-")]
    public async Task Without_a_token_or_without_a_user_both_endpoints_answer_401(string? user)
    {
        var client = await StartAsync();

        var status = await client.SendAsync(Get(user));
        var verify = await client.SendAsync(Post("{\"mfaId\":\"x\",\"code\":\"1\"}", user));

        status.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        verify.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        if (user != null)
        {
            (await Body(status)).Should().BeEmpty();
            (await Body(verify)).Should().BeEmpty();
        }

        _kit.Settings.Verify(s => s.GetAsync(), Times.Never);
    }

    [Fact] // §6.3: malformed JSON is the framework's 400
    public async Task Malformed_json_answers_400()
    {
        var client = await StartAsync();

        (await client.SendAsync(Post("{\"mfaId\":"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact] // C9
    public async Task An_unreadable_read_answers_503_verification_unavailable_on_both_endpoints()
    {
        _kit.Settings.Setup(s => s.GetAsync()).ThrowsAsync(new TimeoutException("db down"));
        var client = await StartAsync();

        var status = await client.SendAsync(Get());
        var verify = await client.SendAsync(Post($"{{\"mfaId\":\"{Guid.NewGuid()}\",\"code\":\"1\"}}"));

        foreach (var response in new[] { status, verify })
        {
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await Body(response)).Should().Be("{\"error\":\"verification_unavailable\"}");
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
        }
    }

    [Fact] // the endpoints answer only on their own routes and methods
    public async Task The_endpoints_have_the_api_prefix()
    {
        var client = await StartAsync();

        (await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/mfa/api-verification/status") { Headers = { { "X-Test-User", "user-1" } } }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(StatusPath, new { })).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }
}
