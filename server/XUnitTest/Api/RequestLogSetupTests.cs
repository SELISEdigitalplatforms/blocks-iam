using System.Collections.Concurrent;
using System.Net;
using Api.Security;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace XUnitTest.ApiTests;

/// <summary>The request logs carry no query string: neither the request's own nor the redirect target's.</summary>
public class RequestLogSetupTests
{
    [Fact]
    public async Task WithoutTheSetup_TheFrameworkLogsBothCodes()
    {
        // Proves that the test below looks at the lines that leaked.
        var messages = await LogsOfARedirectingCallback(withSetup: false);

        messages.Should().Contain(m => m.Contains("incoming-code"));
        messages.Should().Contain(m => m.Contains("outgoing-code"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Information")]
    public async Task WithTheSetup_NoQueryStringIsLogged(string? configuredLevel)
    {
        var messages = await LogsOfARedirectingCallback(withSetup: true, configuredLevel);

        messages.Should().NotContain(m => m.Contains("incoming-code") || m.Contains("outgoing-code"));
        messages.Should().NotContain(m => m.Contains("jane"));
    }

    [Fact]
    public async Task WithTheSetup_EachRequestKeepsOneLine()
    {
        var messages = await LogsOfARedirectingCallback(withSetup: true);

        var line = messages.Should().ContainSingle(m => m.Contains("/callback")).Subject;
        line.Should().Contain("GET").And.Contain("302").And.Contain("Duration");
    }

    private static async Task<IReadOnlyCollection<string>> LogsOfARedirectingCallback(bool withSetup, string? configuredLevel = null)
    {
        var logs = new CapturingLoggerProvider();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        if (configuredLevel is not null)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"Logging:LogLevel:{RequestLogSetup.RedirectCategory}"] = configuredLevel,
                [$"Logging:LogLevel:{RequestLogSetup.HostingCategory}"] = configuredLevel,
            });
        }

        builder.Services.AddControllers();
        if (withSetup)
        {
            RequestLogSetup.Configure(builder.Services);
        }

        // As Genesis does: the providers are replaced, the filters stay.
        builder.Services.AddLogging(logging => logging.ClearProviders().AddProvider(logs));

        await using var app = builder.Build();
        if (withSetup)
        {
            app.UseHttpLogging();
        }

        app.Run(context => new RedirectResult("https://app.example/cb?code=outgoing-code&state=s")
            .ExecuteResultAsync(new ActionContext(context, new(), new())));
        await app.StartAsync();

        var response = await app.GetTestClient().GetAsync("/callback?code=incoming-code&email=jane%40example.com");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.Query.Should().Contain("outgoing-code");

        // Stopping waits for the request to end, so its last line is captured.
        await app.StopAsync();
        return logs.Messages;
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }
}
