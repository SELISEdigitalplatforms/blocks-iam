using System.Net;
using System.Reflection;
using Api.Controllers;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;

namespace XUnitTest.ApiTests;

/// <summary>
/// Genesis' root tenant guard refuses a token of the root tenant (a console user's own sign-in, not an
/// impersonation into a project) on every endpoint that is not marked <see cref="RootConsoleApiAttribute"/>.
/// IAM marks exactly the endpoints the consoles call with that token, each of which acts only on the caller.
/// </summary>
public sealed class RootTenantGuardAdoptionTests : IAsyncDisposable
{
    private const string RootTenant = "root-tenant";
    private const string ProjectTenant = "project-tenant";

    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        BlocksContext.SetContext(null);
        if (_app != null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>
    /// The endpoints a console calls with the console user's own root token. Every one answers for the caller only
    /// (its own account, sign-in, MFA, sessions and activity), except GET mfa/config, which reads the root tenant's
    /// MFA policy (no secrets) for the profile page. Adding one here widens what a plain root token reaches.
    /// </summary>
    private static readonly string[] ConsoleEndpoints =
    [
        "AuthenticationController.ExecuteGlobalLogout",
        "AuthenticationController.ExecuteLogout",
        "AuthenticationController.GetImpersonationStatus",
        "AuthenticationController.InitiateImpersonation",
        "AuthenticationController.RetrieveUserInformation",
        "AuthenticationController.UpdatePassword",
        "IamController.GetMyAccount",
        "IamController.GetMyOrganization",
        "IamController.UpdateMyAccount",
        "MfaController.DisableMfa",
        "MfaController.GenerateOtp",
        "MfaController.GetMfaConfig",
        "MfaController.SetupTotp",
        "MfaController.VerifyOtp",
        "MfaController.VerifyTotpSetup",
        "SecurityController.GetActivity",
        "SecurityController.GetSessionDetails",
        "SecurityController.GetUserSessions",
        "SecurityController.RevokeSession",
    ];

    [Fact]
    public void Exactly_the_console_endpoints_carry_RootConsoleApi()
    {
        var controllers = typeof(AuthenticationController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        controllers.Should().NotBeEmpty();
        controllers.Where(c => c.GetCustomAttribute<RootConsoleApiAttribute>() != null)
            .Should().BeEmpty("a whole controller is never opened to a plain root token");

        var marked = controllers
            .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<RootConsoleApiAttribute>() != null)
                .Select(m => $"{c.Name}.{m.Name}"))
            .ToList();

        marked.Should().BeEquivalentTo(ConsoleEndpoints);
    }

    /// <summary>
    /// The endpoints a console session needs to end itself. They answer a session that was removed from its
    /// environment, or whose environment was deleted, so none of them may read or change the environment's data.
    /// </summary>
    private static readonly string[] ExitEndpoints =
    [
        "AuthenticationController.ExecuteLogout",
        "AuthenticationController.GetImpersonationStatus",
        "AuthenticationController.RetrieveUserInformation",
        "AuthenticationController.StopImpersonation",
    ];

    [Fact]
    public void Exactly_the_exit_endpoints_carry_EnvironmentExitApi()
    {
        var controllers = typeof(AuthenticationController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        controllers.Where(c => c.GetCustomAttribute<EnvironmentExitApiAttribute>() != null).Should().BeEmpty();
        controllers
            .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<EnvironmentExitApiAttribute>() != null)
                .Select(m => $"{c.Name}.{m.Name}"))
            .Should().BeEquivalentTo(ExitEndpoints);
    }

    [Theory]
    [InlineData("GET", "/auth/me")]
    [InlineData("POST", "/auth/logout-all")]
    [InlineData("POST", "/auth/impersonate")]
    [InlineData("POST", "/auth/impersonation/status")]
    [InlineData("GET", "/iam/me")]
    [InlineData("GET", "/iam/organizations/my")]
    [InlineData("GET", "/mfa/config")]
    [InlineData("GET", "/security/sessions")]
    [InlineData("POST", "/security/sessions/s-1/revoke")]
    public async Task A_console_endpoint_takes_the_console_users_own_root_token(string method, string path)
    {
        var client = await StartAsync(PlainRoot());

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("POST", "/iam/users")]
    [InlineData("GET", "/iam/users/u-2")]
    [InlineData("POST", "/auth/client-credentials")]
    [InlineData("GET", "/iam/organizations/config/admin")]
    [InlineData("POST", "/security/users/u-2/sessions/revoke")]
    public async Task Root_tenant_data_refuses_the_console_users_own_root_token(string method, string path)
    {
        var client = await StartAsync(PlainRoot());

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Root_Tenant_Token_Not_Allowed");
    }

    [Fact]
    public async Task Root_tenant_data_refuses_a_root_client_credential()
    {
        var client = await StartAsync(Context(RootTenant, RootTenant, userId: null, impersonated: false, clientId: "client-1"));

        var response = await client.PostAsync("/iam/users", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_project_reached_by_impersonation_is_untouched()
    {
        // The console sends the root tenant as the request tenant inside a project too; the token is the project's.
        var client = await StartAsync(Context(ProjectTenant, RootTenant, userId: "u-1", impersonated: true));

        var response = await client.PostAsync("/iam/users", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // ---------- host: IAM's routes, the real guard in Enforce, and no endpoint execution ----------

    private async Task<HttpClient> StartAsync(BlocksContext caller)
    {
        var tenants = new Mock<ITenants>();
        tenants.Setup(t => t.GetTenantByID(RootTenant)).Returns(TenantOf(RootTenant, isRoot: true));
        tenants.Setup(t => t.GetTenantByID(ProjectTenant)).Returns(TenantOf(ProjectTenant, isRoot: false));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(AuthenticationController).Assembly);
        builder.Services.AddSingleton(tenants.Object);
        builder.Services.AddSingleton(new RootTenantGuardSettings(RootTenantGuardMode.Enforce, "test"));

        _app = builder.Build();
        _app.UseRouting();
        // What Genesis does for a real token: the caller's BlocksContext for the rest of the request.
        _app.Use(async (_, next) =>
        {
            BlocksContext.SetContext(caller);
            await next();
        });
        _app.UseRootTenantGuard();
        // The guard let the request through: answer here so no controller (and none of its services) runs.
        _app.Use((HttpContext context, RequestDelegate _) =>
        {
            context.Response.StatusCode = context.GetEndpoint() == null ? StatusCodes.Status404NotFound : StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        _app.MapControllers();
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static Tenant TenantOf(string tenantId, bool isRoot) => new()
    {
        TenantId = tenantId,
        IsRootTenant = isRoot,
        DbConnectionString = string.Empty,
        JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow },
    };

    private static BlocksContext PlainRoot() => Context(RootTenant, RootTenant, userId: "u-1", impersonated: false);

    private static BlocksContext Context(string tenantId, string requestTenantId, string? userId, bool impersonated, string? clientId = null) =>
        BlocksContext.Create(
            tenantId: tenantId, roles: null, userId: userId, isAuthenticated: true,
            requestUri: "https://test", organizationId: "default", expireOn: DateTime.UtcNow.AddHours(1),
            email: null, permissions: null, userName: null, phoneNumber: null, displayName: null,
            oauthToken: null, originalTenantId: requestTenantId, applicationDomain: "test",
            impersonated: impersonated, clientId: clientId);
}
