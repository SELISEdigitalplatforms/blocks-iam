using Swashbuckle.AspNetCore.SwaggerGen;

namespace Api.Security;

/// <summary>
/// Keeps the Swagger document as it was before the API names of the shared check: without this, every route name
/// would become an <c>operationId</c> and change generated clients.
/// </summary>
public static class SwaggerOperationIdSetup
{
    public static void Configure(IServiceCollection services)
    {
        services.Configure<SwaggerGenOptions>(options => options.CustomOperationIds(_ => null));
    }
}
