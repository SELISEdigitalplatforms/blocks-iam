using System.Collections.Concurrent;
using System.Net;
using Api.Controllers;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;

namespace XUnitTest.ApiTests;

/// <summary>
/// Genesis' member access check on IAM's own routes: it narrows an environment session (a console user inside a
/// project environment) to the menus and actions the project owner chose. The host runs IAM's controllers behind the
/// real root tenant guard and the real member access check, with a small list built here (the full list lives only
/// in the root key-value store), and answers before any controller runs.
/// </summary>
public sealed class MemberAccessAdoptionTests : IAsyncDisposable
{
    private const string RootTenant = "root-tenant";
    private const string Environment = "t-prod";
    private const string Member = "u1";
    private const int RefusalEventId = 8301;
    private const int ListEventId = 8304;

    private readonly Mock<IMemberAccess> _members = new();
    private readonly Mock<IKeyValueStore> _store = new();
    private readonly LogCapture _logs = new();
    private WebApplication? _app;
    private int _endpointRuns;

    public async ValueTask DisposeAsync()
    {
        BlocksContext.SetContext(null);
        if (_app != null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>A few entries in the shape of the stored blocks-iam list (look-ups, the user list, own account).</summary>
    private static ProjectFeatureGuards SmallList() => new()
    {
        Service = "blocks-iam",
        Endpoints = new Dictionary<string, IReadOnlyList<string>>
        {
            ["blocks-iam::iam::users"] = ["users::view", "organizations::view", "secrets::access"],
            ["blocks-iam::iam::create-users"] = ["users::create"],
            ["blocks-iam::iam::roles"] = ["roles::view", "users::view", "secrets::view"],
            ["blocks-iam::auth::change-password"] = ["open"],
            // Ending one session of a user and ending all of them (#802) share this permission.
            ["blocks-iam::iam::mutate-security-audit"] = ["users::status"],
            ["GET /api/iam/me"] = ["open"],
            ["POST /api/iam/me"] = ["open"],
            ["POST /api/auth/logout"] = ["open"],
            ["POST /api/auth/switch-org"] = ["open"],
            ["POST /api/auth/impersonation/stop"] = ["open"],
            ["POST /api/mfa/totp/setup"] = ["open"],
            ["POST /api/mfa/disable"] = ["open"],
        },
    };

    // ---------- Audit: every request is answered as today, and only what Enforce would refuse is logged ----------

    [Fact]
    public async Task Example1_H6_a_member_with_users_view_lists_users_without_a_line()
    {
        var client = await StartAsync(MemberMode.Audit, EnvironmentSession(), Grants("users::view"));

        var response = await client.PostAsync("/api/iam/users", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Refusals().Should().BeEmpty();
    }

    [Fact]
    public async Task Example2_H4_H5_creating_a_user_without_users_create_passes_with_one_audited_line()
    {
        var client = await StartAsync(MemberMode.Audit, EnvironmentSession(), Grants("users::view"));

        var response = await client.PostAsync("/api/iam/users/create", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _endpointRuns.Should().Be(1);
        var line = Refusals().Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().Contain("Audited").And.Contain("POST").And.Contain("api/iam/users/create").And.Contain("users::create");
    }

    [Fact]
    public async Task Example4_secrets_view_reads_role_names_but_the_user_list_is_logged_with_its_operations()
    {
        var client = await StartAsync(MemberMode.Audit, EnvironmentSession(), Grants("secrets::view"));

        (await client.PostAsync("/api/iam/roles", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Refusals().Should().BeEmpty();

        (await client.PostAsync("/api/iam/users", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Refusals().Should().ContainSingle().Which.Message
            .Should().Contain("users::view, organizations::view, secrets::access");
    }

    [Theory]
    [InlineData("GET", "/api/iam/me")]
    [InlineData("POST", "/api/auth/logout")]
    [InlineData("POST", "/api/auth/change-password")]
    public async Task Example5_H8_an_open_endpoint_writes_no_line_for_a_member_without_grants(string method, string path)
    {
        var client = await StartAsync(MemberMode.Audit, EnvironmentSession(), Grants());

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Refusals().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, new string[] { })]
    [InlineData(false, new[] { "*" })]
    public async Task H7_an_owner_or_a_member_with_star_writes_no_line_anywhere(bool owner, string[] grants)
    {
        var client = await StartAsync(MemberMode.Audit, EnvironmentSession(), new MemberAccess(true, owner, grants));

        (await client.PostAsync("/api/iam/users/create", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/iam/users", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync("/api/iam/organizations/config/admin")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        Refusals().Should().BeEmpty();
    }

    [Fact]
    public async Task H4_an_endpoint_missing_from_the_list_is_answered_with_one_line()
    {
        var client = await StartAsync(MemberMode.Audit, EnvironmentSession(), Grants("users::view"));

        var response = await client.GetAsync("/api/iam/organizations/config/admin");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Refusals().Should().ContainSingle().Which.Message.Should().Contain("NotListed");
    }

    [Fact]
    public async Task C4_without_a_stored_list_the_service_starts_and_audit_answers_every_request()
    {
        var client = await StartAsync(MemberMode.Audit, EnvironmentSession(), Grants(), listStored: false);

        (await client.PostAsync("/api/iam/users/create", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync("/api/iam/me")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _endpointRuns.Should().Be(2);
        _logs.Lines.Should().Contain(l => l.EventId == ListEventId && l.Message.Contains("project-feature-guards:blocks-iam"));
    }

    // ---------- Enforce in a test host ----------

    [Fact]
    public async Task H11_in_Enforce_a_member_with_users_view_lists_users()
    {
        var client = await StartAsync(MemberMode.Enforce, EnvironmentSession(), Grants("users::view"));

        var response = await client.PostAsync("/api/iam/users", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _endpointRuns.Should().Be(1);
    }

    [Fact]
    public async Task Example3_C1_in_Enforce_creating_a_user_without_users_create_is_refused_before_the_endpoint()
    {
        var client = await StartAsync(MemberMode.Enforce, EnvironmentSession(), Grants("users::view"));

        var response = await client.PostAsync("/api/iam/users/create", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Feature_Access_Denied").And.Contain("RequiredAccess").And.Contain("users::create");
        _endpointRuns.Should().Be(0, "no user is created");
    }

    [Theory]
    [InlineData("")]
    [InlineData("roles::view,users::create")]
    public async Task C2_in_Enforce_the_user_list_is_refused_without_a_listed_operation(string grants)
    {
        var client = await StartAsync(MemberMode.Enforce, EnvironmentSession(), Grants(grants.Split(',', StringSplitOptions.RemoveEmptyEntries)));

        var response = await client.PostAsync("/api/iam/users", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Feature_Access_Denied");
        _endpointRuns.Should().Be(0);
    }

    [Theory]
    [InlineData("users::status", HttpStatusCode.NoContent)]
    [InlineData("users::view", HttpStatusCode.Forbidden)]
    public async Task In_Enforce_ending_all_sessions_of_a_user_needs_users_status(string grant, HttpStatusCode expected)
    {
        var client = await StartAsync(MemberMode.Enforce, EnvironmentSession(), Grants(grant));

        var response = await client.PostAsync("/api/security/users/u2/sessions/revoke", content: null);

        response.StatusCode.Should().Be(expected);
        _endpointRuns.Should().Be(expected == HttpStatusCode.NoContent ? 1 : 0);
    }

    [Theory]
    [InlineData("POST", "/api/auth/logout")]
    [InlineData("GET", "/api/iam/me")]
    [InlineData("POST", "/api/iam/me")]
    [InlineData("POST", "/api/mfa/totp/setup")]
    [InlineData("POST", "/api/mfa/disable")]
    public async Task C3_in_Enforce_a_member_without_grants_signs_out_reads_their_profile_and_manages_their_MFA(string method, string path)
    {
        var client = await StartAsync(MemberMode.Enforce, EnvironmentSession(), Grants());

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Refusals().Should().BeEmpty();
    }

    [Theory]
    [InlineData(MemberMode.Off)]
    [InlineData(MemberMode.Audit)]
    [InlineData(MemberMode.Enforce)]
    public async Task C7_refreshing_stopping_or_switching_an_environment_session_is_answered_as_today(MemberMode mode)
    {
        var client = await StartAsync(mode, EnvironmentSession(), Grants());

        (await client.PostAsync("/api/auth/refresh", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/oidc/token", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/auth/impersonation/stop", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/auth/switch-org", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _endpointRuns.Should().Be(4);
        Refusals().Should().BeEmpty();
    }

    [Theory]
    [InlineData("/app/iam/users")]
    [InlineData("/iam/users")]
    [InlineData("/")]
    public async Task Example7_C5_in_Enforce_a_web_page_is_served_to_an_environment_session(string path)
    {
        var client = await StartAsync(MemberMode.Enforce, EnvironmentSession(), Grants());

        var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _endpointRuns.Should().Be(1);
        _members.Verify(m => m.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("POST", "/api/auth/login")]
    [InlineData("POST", "/api/auth/activate")]
    [InlineData("POST", "/api/auth/recover")]
    [InlineData("GET", "/t-prod/.well-known/openid-configuration")]
    public async Task C6_in_Enforce_anonymous_endpoints_are_not_checked(string method, string path)
    {
        var client = await StartAsync(MemberMode.Enforce, EnvironmentSession(), Grants());

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _members.Verify(m => m.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task C6_in_Enforce_an_unauthenticated_request_is_not_checked()
    {
        var anonymous = BlocksContext.Create(
            tenantId: Environment, roles: null, userId: null, isAuthenticated: false,
            requestUri: "https://test", organizationId: null, expireOn: DateTime.UtcNow.AddHours(1),
            email: null, permissions: null, userName: null, phoneNumber: null, displayName: null,
            oauthToken: null, originalTenantId: Environment, applicationDomain: "test", impersonated: false);
        var client = await StartAsync(MemberMode.Enforce, anonymous, Grants());

        (await client.PostAsync("/api/iam/users/create", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _members.Verify(m => m.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Example6_H9_in_Enforce_a_project_user_with_the_projects_token_is_not_checked()
    {
        var client = await StartAsync(MemberMode.Enforce, Context(Environment, Environment, "project-admin", impersonated: false), Grants());

        (await client.PostAsync("/api/iam/users/create", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/iam/users", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _endpointRuns.Should().Be(2);
        Refusals().Should().BeEmpty();
        _members.Verify(m => m.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task C8_when_the_root_tenant_guard_refuses_its_response_is_answered()
    {
        // An impersonation token of the root tenant sent with another tenant's key: the guard refuses it first.
        var client = await StartAsync(MemberMode.Enforce, Context(RootTenant, Environment, Member, impersonated: true), Grants());

        var response = await client.PostAsync("/api/iam/users/create", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Root_Tenant_Token_Not_Allowed").And.NotContain("Feature_Access_Denied");
        _members.Verify(m => m.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---------- leaving an environment the session has lost ----------

    public static TheoryData<string, string> ExitEndpoints => new()
    {
        { "GET", "/api/auth/me" },
        { "POST", "/api/auth/impersonation/status" },
        { "POST", "/api/auth/impersonation/stop" },
        { "POST", "/api/auth/logout" },
    };

    [Theory]
    [MemberData(nameof(ExitEndpoints))]
    public async Task In_Enforce_a_person_removed_from_the_environment_can_still_leave_and_sign_out(string method, string path)
    {
        var client = await StartAsync(MemberMode.Enforce, EnvironmentSession(), MemberAccess.NotMember);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Refusals().Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(ExitEndpoints))]
    public async Task A_person_whose_environment_was_deleted_can_still_leave_and_sign_out(string method, string path)
    {
        foreach (var mode in new[] { MemberMode.Off, MemberMode.Enforce })
        {
            var client = await StartAsync(mode, DeletedEnvironmentSession(), MemberAccess.NotMember);

            var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

            response.StatusCode.Should().Be(HttpStatusCode.NoContent, "mode {0}", mode);
            await _app!.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("GET", "/api/iam/me")]
    [InlineData("POST", "/api/auth/switch-org")]
    [InlineData("POST", "/api/iam/users")]
    [InlineData("POST", "/api/iam/users/create")]
    public async Task In_Enforce_nothing_else_opens_for_a_person_removed_from_the_environment(string method, string path)
    {
        var client = await StartAsync(MemberMode.Enforce, EnvironmentSession(), MemberAccess.NotMember);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _endpointRuns.Should().Be(0);
    }

    [Theory]
    [InlineData("/api/auth/switch-org")]
    [InlineData("/api/iam/users")]
    [InlineData("/api/iam/users/create")]
    public async Task Nothing_else_opens_for_a_person_whose_environment_was_deleted(string path)
    {
        var client = await StartAsync(MemberMode.Off, DeletedEnvironmentSession(), MemberAccess.NotMember);

        var response = await client.PostAsync(path, content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Root_Tenant_Token_Not_Allowed");
        _endpointRuns.Should().Be(0);
    }

    [Fact]
    public async Task Leaving_stays_closed_to_a_console_users_own_root_token()
    {
        var client = await StartAsync(MemberMode.Enforce, Context(RootTenant, RootTenant, Member, impersonated: false), Grants());

        var response = await client.PostAsync("/api/auth/impersonation/stop", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _endpointRuns.Should().Be(0);
    }

    [Fact]
    public async Task Example8_H3_with_the_mode_off_nothing_is_read_and_nothing_is_logged()
    {
        var client = await StartAsync(MemberMode.Off, EnvironmentSession(), Grants());

        (await client.PostAsync("/api/iam/users/create", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/iam/users", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _endpointRuns.Should().Be(2);
        _logs.Lines.Should().NotContain(l => l.EventId == RefusalEventId || l.EventId == ListEventId);
        _members.VerifyNoOtherCalls();
        _store.VerifyNoOtherCalls();
    }

    // ---------- host: IAM's routes under api/, the real guard and member check, and no endpoint execution ----------

    public enum MemberMode
    {
        Off,
        Audit,
        Enforce,
    }

    private async Task<HttpClient> StartAsync(MemberMode mode, BlocksContext caller, MemberAccess access, bool listStored = true)
    {
        var list = listStored ? SmallList() : null;
        var tenants = new Mock<ITenants>();
        tenants.Setup(t => t.GetTenantByID(RootTenant)).Returns(TenantOf(RootTenant, isRoot: true));
        tenants.Setup(t => t.GetTenantByID(Environment)).Returns(TenantOf(Environment, isRoot: false));

        _members.Setup(m => m.GetAsync(Environment, Member, false, It.IsAny<CancellationToken>())).ReturnsAsync(access);
        _store.Setup(s => s.GetAsync<ProjectFeatureGuards>("project-feature-guards:blocks-iam", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(list);
        var secret = new Mock<IBlocksSecret>();
        secret.SetupGet(s => s.ServiceName).Returns("blocks-iam");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(_logs);
        builder.Services.AddControllers(o => o.Conventions.Insert(0, new ApiPrefix()))
            .AddApplicationPart(typeof(AuthenticationController).Assembly);
        builder.Services.AddSingleton(tenants.Object);
        builder.Services.AddSingleton(new RootTenantGuardSettings(RootTenantGuardMode.Enforce, "test"));
        builder.Services.AddSingleton(new MemberAccessSettings((MemberAccessMode)mode, "test"));
        builder.Services.AddSingleton(_members.Object);
        builder.Services.AddSingleton(_store.Object);
        builder.Services.AddSingleton(secret.Object);

        _app = builder.Build();
        _app.UseRouting();
        // What Genesis does for a real token: the caller's BlocksContext for the rest of the request.
        _app.Use(async (_, next) =>
        {
            BlocksContext.SetContext(caller);
            await next();
        });
        // The order ConfigureApiBranchMiddleware uses.
        _app.UseRootTenantGuard();
        _app.UseMemberAccess();
        // Both checks let the request through: answer here so no controller (and none of its services) runs.
        _app.Use((HttpContext context, RequestDelegate _) =>
        {
            Interlocked.Increment(ref _endpointRuns);
            context.Response.StatusCode = context.GetEndpoint() == null ? StatusCodes.Status404NotFound : StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        _app.MapControllers();
        // The IAM web pages: a catch-all at the end of the same pipeline.
        _app.MapFallback(() => Results.Ok());
        await _app.StartAsync();

        if (mode != MemberMode.Off)
        {
            // The list is read when the app has started; wait for its found or missing line.
            await _logs.WaitForAsync(ListEventId, TimeSpan.FromSeconds(10));
        }

        return _app.GetTestClient();
    }

    private IEnumerable<LogLine> Refusals() => _logs.Lines.Where(l => l.EventId == RefusalEventId);

    private static MemberAccess Grants(params string[] grants) => new(isMember: true, isOwner: false, grants);

    private static Tenant TenantOf(string tenantId, bool isRoot) => new()
    {
        TenantId = tenantId,
        IsRootTenant = isRoot,
        DbConnectionString = string.Empty,
        JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow },
    };

    // A console user inside the environment: the environment's token, the root tenant as the request tenant.
    private static BlocksContext EnvironmentSession() => Context(Environment, RootTenant, Member, impersonated: true);

    // The same session after the environment was deleted: the tenant lookup no longer finds it.
    private static BlocksContext DeletedEnvironmentSession() => Context("t-deleted", RootTenant, Member, impersonated: true);

    private static BlocksContext Context(string tenantId, string requestTenantId, string? userId, bool impersonated) =>
        BlocksContext.Create(
            tenantId: tenantId, roles: null, userId: userId, isAuthenticated: true,
            requestUri: "https://test", organizationId: "default", expireOn: DateTime.UtcNow.AddHours(1),
            email: null, permissions: null, userName: null, phoneNumber: null, displayName: null,
            oauthToken: null, originalTenantId: requestTenantId, applicationDomain: "test",
            impersonated: impersonated, clientId: null);

    /// <summary>The api/ prefix IAM's routes get from <c>ApiRouting:Prefix</c>, so the list's route entries match.</summary>
    private sealed class ApiPrefix : IApplicationModelConvention
    {
        private static readonly AttributeRouteModel Prefix = new(new RouteAttribute("api"));

        public void Apply(ApplicationModel application)
        {
            foreach (var selector in application.Controllers.SelectMany(c => c.Selectors).Where(s => s.AttributeRouteModel != null))
            {
                selector.AttributeRouteModel = AttributeRouteModel.CombineAttributeRouteModel(Prefix, selector.AttributeRouteModel);
            }
        }
    }

    public sealed record LogLine(string Category, LogLevel Level, int EventId, string Message);

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogLine> _lines = new();

        public IReadOnlyList<LogLine> Lines => _lines.ToArray();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _lines);

        public async Task WaitForAsync(int eventId, TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (!_lines.Any(l => l.EventId == eventId))
            {
                if (DateTime.UtcNow > until)
                {
                    throw new TimeoutException($"No log line with event id {eventId}.");
                }

                await Task.Delay(10);
            }
        }

        public void Dispose()
        {
            // Nothing to release.
        }

        private sealed class Logger(string category, ConcurrentQueue<LogLine> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue(new LogLine(category, logLevel, eventId.Id, formatter(state, exception)));
        }
    }
}
