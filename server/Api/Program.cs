using Api.Middleware;
using Api.Security;
using Iam.DomainService.Utilities;
using Iam.DomainService.Billing;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using System.Text.Json.Serialization.Metadata;


var builder = WebApplication.CreateBuilder(args);
ApplicationConfigurations.ConfigureApiEnv(builder, args);

// Register IHttpContextAccessor for static DomainResolver
builder.Services.AddHttpContextAccessor();

var serviceName = ResolveRequiredServiceName(builder.Configuration);
var vaultType = ApplicationConfigurations.ResolveVaultType();
Console.WriteLine($"Using Genesis vault type: {vaultType}");
var secret = await ApplicationConfigurations.ConfigureLogAndSecretsAsync(serviceName, vaultType);

Console.WriteLine(secret.AllowedCorsOrigins);

var messageConfiguration = IdpConstants.GetMessageConfiguration(secret.MessageConnectionString);
messageConfiguration.ServiceName = serviceName;
ApplicationConfigurations.ConfigureServices(builder.Services, messageConfiguration);
builder.Configuration.AddKeyValueConfiguration(secret, "blocks-secret-iam");
// Root tenant guard mode from the key-value store document or appsettings; a pod environment variable still wins.
RootTenantGuardModeSetting.Apply(builder.Configuration);
MemberAccessModeSetting.Apply(builder.Configuration);
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 15 * 1024 * 1024; // 15 MB
});

var services = builder.Services;
var apiRoutePrefix = builder.Configuration["ApiRouting:Prefix"];

services.AddHealthChecks();

// Request logs never carry a query string (authorization codes, state, emails).
RequestLogSetup.Configure(services);

// A system schema's validation rules refusing a save: 400 with the failed properties.
services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options => options.Filters.Add<DataValidationExceptionFilter>());

// No response ever carries a client secret or private key of the client/IdP entities.
services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(options =>
    options.JsonSerializerOptions.TypeInfoResolver =
        (options.JsonSerializerOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver())
            .WithAddedModifier(SecretFieldsJsonModifier.Apply));

ApplicationConfigurations.ConfigureApi(
    services,
    serviceName: serviceName,
    apiRoutePrefix: apiRoutePrefix);

var wwwrootPath = Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
Directory.CreateDirectory(wwwrootPath);

ApplyFrontendRuntimeSettings(builder.Configuration, wwwrootPath);

services.RegisterAllServices();

// The shared captcha and MFA check of Genesis for named APIs, in this host only (Genesis adds its middleware), and a
// Swagger document that stays without operation IDs although the protected APIs now have route names.
ApiVerificationSetup.Configure(services);
SwaggerOperationIdSetup.Configure(services);

// Billing in-process (SeliseBlocks.BillingDriver.OS), after Genesis: billing decides plan-limited operations (iam.identity-provider.create)
// on the root tenant's database, when Billing:Enabled is true. Without that setting nothing of billing is registered and
// every billing check proceeds.
services.AddIamBilling(builder.Configuration);

// Built before the host so an invalid ForwardedHeaders:KnownNetworks entry fails startup.
var forwardedHeadersOptions = Blocks.Api.ForwardedHeadersSetup.BuildOptions(builder.Configuration);

var app = builder.Build();

// Billing's start-up; a failure is logged and IAM still serves (billing checks then fail open).
await app.Services.StartIamBillingAsync();

// Forwarded headers run before every other middleware so that each later reader of
// Connection.RemoteIpAddress (sessions, refresh tokens, audits) sees the client address
// supplied by a trusted gateway. Not registered at all when no network is configured.
Blocks.Api.ForwardedHeadersSetup.Apply(app, forwardedHeadersOptions);

// Before the rest of the pipeline so that every response, short-circuited ones included, gets its request line.
app.UseHttpLogging();

// Configure DomainResolver with IHttpContextAccessor instance
DomainResolver.Configure(app.Services.GetRequiredService<IHttpContextAccessor>());

// Browser-facing security headers first so even short-circuit 404s carry HSTS/CSP.
// The CSP origins come from configuration (FrontendRuntime + Csp:Extra*), not from a
// compiled-in host list -- see Api.Security.ContentSecurityPolicy.
var contentSecurityPolicy = ContentSecurityPolicy.Build(app.Configuration);
app.UseMiddleware<SecurityHeadersMiddleware>(contentSecurityPolicy, StyleNonce.CreateWithRandomKey());

// Configure API routes FIRST (before static files) so JSON endpoints return JSON not HTML
var normalizedApiRoutePrefix = ApplicationConfigurations.NormalizeApiRoutePrefixValue(apiRoutePrefix);
ApplicationConfigurations.ConfigureMiddleware(
    app,
    tenantValidationPrefixes: new[] { normalizedApiRoutePrefix });

// The SPA shell carries the response's style nonce (meta[name=csp-nonce]), so it is rendered
// rather than sent verbatim. Read after ApplyFrontendRuntimeSettings filled the runtime
// placeholders.
var indexHtml = Path.Combine(app.Environment.WebRootPath ?? "", "index.html");
var indexHtmlTemplate = File.Exists(indexHtml) ? await File.ReadAllTextAsync(indexHtml) : null;

if (indexHtmlTemplate is not null)
{
    // "/" and "/index.html" would otherwise be served verbatim by the static file
    // middleware, with the nonce placeholder still in them.
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path.Value;
        if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && (path is "/" or "" || string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase)))
        {
            await WriteSpaShell(context, indexHtmlTemplate);
            return;
        }

        await next();
    });
}

// THEN serve static files
app.UseDefaultFiles();
app.UseStaticFiles();

// Finally, fallback to index.html for React SPA routing (non-API, non-file routes)
if (indexHtmlTemplate is not null)
{
    app.MapFallback(context => WriteSpaShell(context, indexHtmlTemplate));
}

await app.RunAsync();

static async Task WriteSpaShell(HttpContext context, string indexHtmlTemplate)
{
    // Same methods the static file fallback answered before; anything else is not a page.
    if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var nonce = (string)context.Items[SecurityHeadersMiddleware.StyleNonceItemKey]!;
    context.Response.ContentType = "text/html; charset=utf-8";
    // The shell is a page, never a cookie-issuing auth response, so it is not cached on any path.
    SecurityHeadersMiddleware.DisableCaching(context.Response.Headers);
    await context.Response.WriteAsync(ContentSecurityPolicy.RenderIndex(indexHtmlTemplate, nonce));
}

static void ApplyFrontendRuntimeSettings(IConfiguration configuration, string webRootPath)
{
    // ACTIVE path: read frontend runtime values from the "FrontendRuntime" section in
    // appsettings.{Environment}.json. Standard .NET config layering still applies, so
    // env vars named "FrontendRuntime__BLOCKS_*" override individual keys at deploy time.
    var section = configuration.GetSection("FrontendRuntime");
    var replacements = new Dictionary<string, string?>
    {
        ["__BLOCKS_X_BLOCKS_KEY__"] = section["BLOCKS_X_BLOCKS_KEY"],
        ["__BLOCKS_GOOGLE_SITE_KEY__"] = section["BLOCKS_GOOGLE_SITE_KEY"],
        ["__BLOCKS_CONSTRUCT_URL__"] = section["BLOCKS_CONSTRUCT_URL"],
        ["__BLOCKS_GITHUB_SSO_CLIENT_ID__"] = section["BLOCKS_GITHUB_SSO_CLIENT_ID"],
        ["__BLOCKS_IAM_BASE_URL__"] = section["BLOCKS_IAM_BASE_URL"],
        ["__BLOCKS_OIDC_CLIENT_ID__"] = section["BLOCKS_OIDC_CLIENT_ID"],
        ["__BLOCKS_BASE_DOMAIN__"] = section["BLOCKS_BASE_DOMAIN"],
        ["__BLOCKS_IAM_CALLBACK_URL__"] = section["BLOCKS_IAM_CALLBACK_URL"],
        ["__BLOCKS_LOCALIZATION_BASE_URL__"] = section["BLOCKS_LOCALIZATION_BASE_URL"],
        ["__BLOCKS_LOCALIZATION_CALLBACK_URL__"] = section["BLOCKS_LOCALIZATION_CALLBACK_URL"],
        ["__BLOCKS_AGENTS_BASE_URL__"] = section["BLOCKS_AGENTS_BASE_URL"],
        ["__BLOCKS_AGENTS_CALLBACK_URL__"] = section["BLOCKS_AGENTS_CALLBACK_URL"],
        ["__BLOCKS_DATA_BASE_URL__"] = section["BLOCKS_DATA_BASE_URL"],
        ["__BLOCKS_DATA_CALLBACK_URL__"] = section["BLOCKS_DATA_CALLBACK_URL"],
        ["__BLOCKS_OS_BASE_URL__"] = section["BLOCKS_OS_BASE_URL"],
        ["__BLOCKS_OS_CALLBACK_URL__"] = section["BLOCKS_OS_CALLBACK_URL"],
        ["__BLOCKS_UTILITIES_BASE_URL__"] = section["BLOCKS_UTILITIES_BASE_URL"],
        ["__BLOCKS_UTILITIES_CALLBACK_URL__"] = section["BLOCKS_UTILITIES_CALLBACK_URL"],
        ["__BLOCKS_LOGIC_BASE_URL__"] = section["BLOCKS_LOGIC_BASE_URL"],
        ["__BLOCKS_LOGIC_CALLBACK_URL__"] = section["BLOCKS_LOGIC_CALLBACK_URL"],
        ["__BLOCKS_MONITOR_BASE_URL__"] = section["BLOCKS_MONITOR_BASE_URL"],
        ["__BLOCKS_MONITOR_CALLBACK_URL__"] = section["BLOCKS_MONITOR_CALLBACK_URL"],
        ["__BLOCKS_RELEASE_BASE_URL__"] = section["BLOCKS_RELEASE_BASE_URL"],
        ["__BLOCKS_RELEASE_CALLBACK_URL__"] = section["BLOCKS_RELEASE_CALLBACK_URL"],
        ["__BLOCKS_STUDIO_BASE_URL__"] = section["BLOCKS_STUDIO_BASE_URL"],
        ["__BLOCKS_STUDIO_CALLBACK_URL__"] = section["BLOCKS_STUDIO_CALLBACK_URL"],
        ["__BLOCKS_DATA_CLIENT_ID__"] = section["BLOCKS_DATA_CLIENT_ID"],
        ["__BLOCKS_IAM_CLIENT_ID__"] = section["BLOCKS_IAM_CLIENT_ID"],
        ["__BLOCKS_LOCALIZATION_CLIENT_ID__"] = section["BLOCKS_LOCALIZATION_CLIENT_ID"],
        ["__BLOCKS_AGENTS_CLIENT_ID__"] = section["BLOCKS_AGENTS_CLIENT_ID"],
        ["__BLOCKS_OS_CLIENT_ID__"] = section["BLOCKS_OS_CLIENT_ID"],
        ["__BLOCKS_UTILITIES_CLIENT_ID__"] = section["BLOCKS_UTILITIES_CLIENT_ID"],
        ["__BLOCKS_LOGIC_CLIENT_ID__"] = section["BLOCKS_LOGIC_CLIENT_ID"],
        ["__BLOCKS_RELEASE_CLIENT_ID__"] = section["BLOCKS_RELEASE_CLIENT_ID"],
        ["__BLOCKS_MONITOR_CLIENT_ID__"] = section["BLOCKS_MONITOR_CLIENT_ID"],
        ["__BLOCKS_STUDIO_CLIENT_ID__"] = section["BLOCKS_STUDIO_CLIENT_ID"],
        ["__BLOCKS_ROLLBAR_CLIENT_TOKEN__"] = section["BLOCKS_ROLLBAR_CLIENT_TOKEN"],
        ["__BLOCKS_ROLLBAR_ENV__"] = section["BLOCKS_ROLLBAR_ENV"],
        ["__BLOCKS_ALLOWED_SERVICES__"] = section["BLOCKS_ALLOWED_SERVICES"],
    };

    var files = Directory.EnumerateFiles(webRootPath, "*", SearchOption.AllDirectories)
        .Where(path =>
        {
            var ext = Path.GetExtension(path);
            return ext.Equals(".html", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".js", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".css", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
        });

    foreach (var filePath in files)
    {
        var content = File.ReadAllText(filePath);
        var updated = content;

        foreach (var (token, value) in replacements)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                updated = updated.Replace(token, value, StringComparison.Ordinal);
            }
        }

        if (!ReferenceEquals(content, updated) && !content.Equals(updated, StringComparison.Ordinal))
        {
            File.WriteAllText(filePath, updated);
        }
    }
}

static string ResolveRequiredServiceName(IConfiguration configuration)
{
    var serviceName = Environment.GetEnvironmentVariable("ServiceName") ?? configuration["ServiceName"];
    if (string.IsNullOrWhiteSpace(serviceName))
    {
        throw new InvalidOperationException("Missing required ServiceName configuration.");
    }

    return serviceName;
}

namespace Blocks.Api
{
    // Builds the forwarded-header trust configuration from ForwardedHeaders:KnownNetworks and
    // ForwardedHeaders:ForwardLimit. Only X-Forwarded-For is processed (scheme and host are left
    // unchanged), and only connections from the configured CIDR networks are trusted.
    // (Plain comments: XML docs here would change the tracked, generated Api.xml.)
    public static class ForwardedHeadersSetup
    {
        public const string KnownNetworksKey = "ForwardedHeaders:KnownNetworks";
        public const string ForwardLimitKey = "ForwardedHeaders:ForwardLimit";
        public const int MaxForwardLimit = 10;

        // Returns null when no network is configured: the middleware must then not be registered,
        // because with empty KnownProxies/KnownIPNetworks it would trust every source.
        public static ForwardedHeadersOptions? BuildOptions(IConfiguration configuration)
        {
            var section = configuration.GetSection(KnownNetworksKey);
            var networks = section.Get<string[]>();
            if (networks is null || networks.Length == 0)
            {
                // A scalar value (e.g. ForwardedHeaders__KnownNetworks=10.0.0.0/24) binds to no array
                // entries; failing here beats silently leaving the middleware unregistered.
                if (!string.IsNullOrWhiteSpace(section.Value))
                {
                    throw new InvalidOperationException(
                        $"{KnownNetworksKey} is set to a single value '{section.Value}'; configure it as indexed entries " +
                        "instead (e.g. ForwardedHeaders__KnownNetworks__0=<cidr>).");
                }


                return null;
            }

            var options = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor,
                ForwardLimit = ReadForwardLimit(configuration),
            };
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();

            foreach (var entry in networks)
            {
                if (string.IsNullOrWhiteSpace(entry) || !System.Net.IPNetwork.TryParse(entry.Trim(), out var network))
                {
                    throw new InvalidOperationException(
                        $"{KnownNetworksKey} entry '{entry}' is not a valid CIDR network.");
                }

                options.KnownIPNetworks.Add(network);
            }

            return options;
        }

        // How many X-Forwarded-For entries the middleware may walk back through, right to left.
        // 1 (the default) takes only the entry the gateway appended. A request that crossed more
        // trusted hops (a bridge proxy re-sending to the public API URL adds the gateway, the cluster's
        // outbound address and possibly a CDN edge) needs one entry per hop to reach the client. The
        // walk stops at the first address outside KnownNetworks, so entries a client wrote itself to
        // the left of its own address are never used.
        private static int ReadForwardLimit(IConfiguration configuration)
        {
            var raw = configuration[ForwardLimitKey];
            if (string.IsNullOrWhiteSpace(raw))
            {
                return 1;
            }

            if (!int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var limit)
                || limit < 1 || limit > MaxForwardLimit)
            {
                throw new InvalidOperationException(
                    $"{ForwardLimitKey} '{raw}' must be a whole number from 1 to {MaxForwardLimit}.");
            }

            return limit;
        }

        public static void Apply(IApplicationBuilder app, ForwardedHeadersOptions? options)
        {
            if (options is null)
            {
                return;
            }

            app.UseForwardedHeaders(options);
        }
    }
}
