using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Api.Controllers;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.SignupLinks;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace XUnitTest.ApiTests;

/// <summary>blocks-iam#758 part D: a missing tenant is reported under the name the endpoint reads.</summary>
public sealed class ImpersonateRequestHttpTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "TargetTenantId": "x" }""")]
    [InlineData("""{ "targeted_tenant_id": null }""")]
    [InlineData("""{ "targeted_tenant_id": " " }""")]
    public async Task MissingTenant_Is400NamingTheFieldTheEndpointReads(string body)
    {
        var flow = new Mock<IAuthenticationFlowService>();

        var response = await PostAsync(flow, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["errors"]!.AsObject();
        errors.Select(error => error.Key).Should().Equal("targeted_tenant_id");
        errors["targeted_tenant_id"]!.AsArray().Select(message => message!.GetValue<string>())
            .Should().Equal("targeted_tenant_id is required.");
        flow.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GivenTenant_ReachesTheFlowAsBefore()
    {
        ImpersonateRequest? received = null;
        var flow = new Mock<IAuthenticationFlowService>();
        flow.Setup(f => f.ExecuteImpersonateAsync(It.IsAny<ImpersonateRequest>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
            .Callback<ImpersonateRequest, HttpRequest, HttpResponse>((request, _, _) => received = request)
            .ReturnsAsync(new OkResult());

        var response = await PostAsync(flow, """{ "targeted_tenant_id": "tenant-1", "organization_id": "org-a" }""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        received!.TargetTenantId.Should().Be("tenant-1");
        received.OrganizationId.Should().Be("org-a");
    }

    private static async Task<HttpResponseMessage> PostAsync(Mock<IAuthenticationFlowService> flow, string body)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(AuthenticationController).Assembly)
            .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyAuthenticationController()));
        builder.Services.AddSingleton(flow.Object);
        builder.Services.AddSingleton(Mock.Of<IAuthenticationService>());
        builder.Services.AddSingleton(Mock.Of<IAccountService>());
        builder.Services.AddSingleton(Mock.Of<IAuthenticationConfigurationService>());
        builder.Services.AddSingleton(Mock.Of<IAuthenticationDomainService>());
        builder.Services.AddSingleton(Mock.Of<ISignupLinkRedemptionOrchestrator>());
        builder.Services.AddSingleton(Mock.Of<IClientCredentialGrantGuard>());
        builder.Services.AddAuthorization(options =>
        {
            options.DefaultPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAssertion(_ => true).Build();
            options.AddPolicy("Protected", policy => policy.RequireAssertion(_ => true));
        });
        await using var app = builder.Build();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        var response = await app.GetTestClient().PostAsync(ImpersonatePath, new StringContent(body, Encoding.UTF8, "application/json"));
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    private static string ImpersonatePath =>
        "/" + typeof(AuthenticationController).GetCustomAttribute<RouteAttribute>()!.Template.Replace("[controller]", "authentication") + "/impersonate";

    private sealed class OnlyAuthenticationController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(AuthenticationController).GetTypeInfo());
        }
    }
}
