using Blocks.Genesis;
using Blocks.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.ApiVerification;

/// <summary>
/// The captcha secret of the shared captcha and MFA check, read from Blocks Secrets for the current environment.
/// Same pattern as the captcha driver's resolver, without using or changing it: a new scope per call, a named service
/// context, no caching, and no value in logs. Every failure returns null, which the check answers as
/// <c>verification_unavailable</c>.
/// </summary>
public sealed class ApiVerificationCaptchaSecret : IApiVerificationCaptchaSecret
{
    /// <summary>The actor of the secret read.</summary>
    internal const string ServiceUserId = "blocks-iam-api-verification";

    private const string DefaultOrganizationId = "default";
    private static readonly string ServiceRequestUri = new UriBuilder("internal", "api-verification") { Path = "captcha-secret" }.Uri.ToString();

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ApiVerificationCaptchaSecret> _logger;

    public ApiVerificationCaptchaSecret(IServiceScopeFactory scopeFactory, ILogger<ApiVerificationCaptchaSecret> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<string?> GetAsync(string secretId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(secretId))
        {
            return null;
        }

        var context = BlocksContext.GetContext();
        var tenantId = context?.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            // Fail closed: the secret store separates environments by the context alone.
            _logger.LogWarning("API verification captcha secret {SecretId} cannot be read: no environment in the context.", secretId);
            return null;
        }

        var organizationId = string.IsNullOrWhiteSpace(context!.OrganizationId) ? DefaultOrganizationId : context.OrganizationId;
        try
        {
            var value = await BlocksContext.ExecuteInContext(
                ServiceContext(tenantId, organizationId),
                () => ReadAsync(secretId, cancellationToken)).ConfigureAwait(false);
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The secret service's exceptions name the secret ID and the failure, never the value.
            _logger.LogWarning(
                ex,
                "API verification captcha secret {SecretId} in environment {TenantId} cannot be read: {Failure}",
                secretId, tenantId, ex.GetType().Name);
            return null;
        }
    }

    private async Task<string?> ReadAsync(string secretId, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var secrets = scope.ServiceProvider.GetRequiredService<ISecretService>();
        return await secrets.GetValueAsync(secretId, cancellationToken).ConfigureAwait(false);
    }

    private static BlocksContext ServiceContext(string tenantId, string organizationId) =>
        BlocksContext.Create(
            tenantId: tenantId,
            roles: [],
            userId: ServiceUserId,
            isAuthenticated: true,
            requestUri: ServiceRequestUri,
            organizationId: organizationId,
            expireOn: DateTime.UtcNow.AddMinutes(5),
            email: string.Empty,
            permissions: [],
            userName: ServiceUserId,
            phoneNumber: string.Empty,
            displayName: ServiceUserId,
            oauthToken: string.Empty,
            originalTenantId: tenantId);
}
