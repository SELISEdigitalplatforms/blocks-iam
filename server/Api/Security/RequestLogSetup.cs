using Microsoft.AspNetCore.HttpLogging;

namespace Api.Security;

/// <summary>
/// Keeps query strings out of the request logs. IAM's URLs carry authorization codes, state values and email
/// addresses, and ASP.NET Core logs full URLs at Information level: the target of every redirect, and the URL of
/// every request when it starts and when it finishes. Those lines are switched off, and one line per request with
/// the method, path, status code and duration takes their place.
/// </summary>
public static class RequestLogSetup
{
    /// <summary>Logs the full target of a redirect, including the authorization code sent to the application.</summary>
    public const string RedirectCategory = "Microsoft.AspNetCore.Mvc.Infrastructure.RedirectResultExecutor";

    /// <summary>Logs "Request starting" and "Request finished" with the full request URL.</summary>
    public const string HostingCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    /// <summary>Logs the replacement line.</summary>
    public const string HttpLoggingCategory = "Microsoft.AspNetCore.HttpLogging.HttpLoggingMiddleware";

    /// <summary>
    /// Registers the filters and the replacement line. The filters are added in code, after the ones from
    /// configuration, so a log level setting cannot bring the URLs back.
    /// </summary>
    public static void Configure(IServiceCollection services)
    {
        services.AddLogging(logging => logging
            .AddFilter(RedirectCategory, LogLevel.Warning)
            .AddFilter(HostingCategory, LogLevel.Warning)
            .AddFilter(HttpLoggingCategory, LogLevel.Information));

        services.AddHttpLogging(options =>
        {
            // RequestPath leaves the query string out; RequestQuery is the field that would add it.
            options.LoggingFields = HttpLoggingFields.RequestMethod
                | HttpLoggingFields.RequestPath
                | HttpLoggingFields.ResponseStatusCode
                | HttpLoggingFields.Duration;
            options.CombineLogs = true;
        });
    }
}
