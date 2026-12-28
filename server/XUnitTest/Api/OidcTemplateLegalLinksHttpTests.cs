using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Controllers;
using Authentication.DomainService.Entities;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.ResponseModel;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Moq;
using XUnitTest.Auth;

namespace XUnitTest.ApiTests;

/// <summary>blocks-iam#738: the console sends the terms and privacy addresses; IAM keeps and returns them.</summary>
public sealed class OidcTemplateLegalLinksHttpTests
{
    private const string TermsUrl = "https://tenant.example/terms";
    private const string PrivacyUrl = "https://tenant.example/privacy";

    [Fact]
    public async Task Put_ConsoleFieldNames_BindToTheTemplate()
    {
        var saved = await PutAsync(TermsUrl, PrivacyUrl);

        saved.TermsLinkUrl.Should().Be(TermsUrl);
        saved.PrivacyLinkUrl.Should().Be(PrivacyUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Put_ClearedAddress_IsKeptAsNotSet(string? cleared)
    {
        var saved = await PutAsync(cleared, cleared);

        saved.TermsLinkUrl.Should().BeNull();
        saved.PrivacyLinkUrl.Should().BeNull();
    }

    [Fact]
    public async Task Get_ReturnsTheStoredAddressesUnderTheConsoleFieldNames()
    {
        var template = OidcUiTemplateTestData.ValidTemplate();
        template.Pages!.Signup!.TermsLinkUrl = TermsUrl;
        template.Pages.Signup.PrivacyLinkUrl = PrivacyUrl;
        var service = new Mock<IAuthenticationDomainService>();
        service.Setup(s => s.GetOidcTemplateForManagementAsync()).ReturnsAsync(template);
        await using var app = await StartAsync(service);

        var json = JsonNode.Parse(await app.GetTestClient().GetStringAsync("/oidc-template"))!;

        var signup = json["template"]!["pages"]!["signup"]!;
        signup["termsLinkUrl"]!.GetValue<string>().Should().Be(TermsUrl);
        signup["privacyLinkUrl"]!.GetValue<string>().Should().Be(PrivacyUrl);
    }

    [Fact]
    public void StoredTemplate_KeepsTheAddressesThroughMongo()
    {
        var page = new OidcUiSignupPage { TermsLinkUrl = TermsUrl, PrivacyLinkUrl = PrivacyUrl };

        var read = BsonSerializer.Deserialize<OidcUiSignupPage>(page.ToBsonDocument());

        read.TermsLinkUrl.Should().Be(TermsUrl);
        read.PrivacyLinkUrl.Should().Be(PrivacyUrl);
    }

    [Fact]
    public void StoredTemplate_FromBeforeTheFields_LoadsWithBothNotSet()
    {
        var read = BsonSerializer.Deserialize<OidcUiSignupPage>(new BsonDocument("TermsLinkText", "Terms"));

        read.TermsLinkText.Should().Be("Terms");
        read.TermsLinkUrl.Should().BeNull();
        read.PrivacyLinkUrl.Should().BeNull();
    }

    private static async Task<OidcUiSignupPage> PutAsync(string? termsUrl, string? privacyUrl)
    {
        SaveOidcUiTemplateRequest? saved = null;
        var service = new Mock<IAuthenticationDomainService>();
        service.Setup(s => s.SaveOidcUiTemplateRequestAsync(It.IsAny<SaveOidcUiTemplateRequest>()))
            .Callback<SaveOidcUiTemplateRequest>(request => saved = request)
            .ReturnsAsync(new SaveOidcUiTemplateResponse { IsSuccess = true, ItemId = "saved" });
        await using var app = await StartAsync(service);
        var body = JsonSerializer.SerializeToNode(OidcUiTemplateTestData.ValidRequest(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var signup = body["pages"]!["signup"]!.AsObject();
        signup["termsLinkUrl"] = termsUrl;
        signup["privacyLinkUrl"] = privacyUrl;

        var response = await app.GetTestClient().PutAsync("/oidc-template", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return saved!.Pages!.Signup!;
    }

    private static async Task<WebApplication> StartAsync(Mock<IAuthenticationDomainService> service)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(OidcTemplateController).Assembly)
            .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyTemplateController()));
        builder.Services.AddSingleton(service.Object);
        builder.Services.AddAuthorization(options => options.AddPolicy("Protected", policy => policy.RequireAssertion(_ => true)));
        var app = builder.Build();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private sealed class OnlyTemplateController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(OidcTemplateController).GetTypeInfo());
        }
    }
}
