using System.Text.Json;
using Api.Controllers;
using Api.Security;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace XUnitTest.ApiTests;

/// <summary>
/// #819 §6.7 (H9): API names must not change the Swagger document. The document is built twice at test time, as
/// shipped and with every route name cleared, and both texts must be identical, without any <c>operationId</c>.
/// Controllers never run, so no database or cache is needed.
/// </summary>
public sealed class SwaggerNamesTests
{
    /// <summary>Test-only: removes every route name, which gives the document as it was before the names.</summary>
    private sealed class ClearRouteNames : IApplicationModelConvention
    {
        public void Apply(ApplicationModel application)
        {
            foreach (var selector in application.Controllers.SelectMany(c => c.Actions).SelectMany(a => a.Selectors))
            {
                if (selector.AttributeRouteModel != null)
                {
                    selector.AttributeRouteModel.Name = null;
                }
            }
        }
    }

    private static BlocksSwaggerOptions SwaggerOptionsOfAppSettings()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(FindApiDirectory(), "appsettings.json"), optional: false)
            .Build();
        return configuration.GetSection("SwaggerOptions").Get<BlocksSwaggerOptions>()!;
    }

    private static string FindApiDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Api", "appsettings.json")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory!.FullName, "Api");
    }

    internal static async Task<string> BuildDocumentAsync(bool clearNames)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        ApplicationConfigurations.ConfigureApi(builder.Services, "blocks-iam", "api");
        builder.Services.AddControllers().AddApplicationPart(typeof(AuthenticationController).Assembly);
        if (clearNames)
        {
            builder.Services.Configure<MvcOptions>(o => o.Conventions.Add(new ClearRouteNames()));
        }

        builder.Services.AddBlocksSwagger(SwaggerOptionsOfAppSettings());
        SwaggerOperationIdSetup.Configure(builder.Services);

        await using var app = builder.Build();
        app.UseSwagger();
        await app.StartAsync();

        var response = await app.GetTestClient().GetAsync("/swagger/v1/swagger.json");
        response.EnsureSuccessStatusCode();
        var document = await response.Content.ReadAsStringAsync();
        await app.StopAsync();
        return document;
    }

    [Fact] // H9
    public async Task The_document_is_identical_with_and_without_names_and_has_no_operation_id()
    {
        var shipped = await BuildDocumentAsync(clearNames: false);
        var withoutNames = await BuildDocumentAsync(clearNames: true);

        shipped.Should().Be(withoutNames);

        using var json = JsonDocument.Parse(shipped);
        var operations = json.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(p => p.Value.EnumerateObject())
            .ToList();
        operations.Should().NotBeEmpty();
        operations.Where(o => o.Value.TryGetProperty("operationId", out var _)).Should().BeEmpty();
    }

    [Fact] // H9: the named routes and the two new paths are in the document
    public async Task The_document_lists_the_named_routes_and_the_two_new_paths()
    {
        using var json = JsonDocument.Parse(await BuildDocumentAsync(clearNames: false));
        var paths = json.RootElement.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();

        paths.Should().Contain("/api/mfa/api-verification/status").And.Contain("/api/mfa/api-verification/verify");
        paths.Should().Contain(ApiNameTests.Expected.Select(e => e.Route));
    }
}
