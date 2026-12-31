using Authentication.DomainService.ApiVerification;
using Blocks.Genesis;

namespace Api.Security;

/// <summary>
/// Switches the shared captcha and MFA check of Genesis on for the API host (not the Worker). Genesis adds the
/// middleware to the pipeline; this class only registers what blocks-iam brings: the captcha secret from Blocks
/// Secrets, its own MFA service in place of the HTTP version (so blocks-iam never calls itself), and the rule counter
/// of <c>POST mfa/config</c>.
/// </summary>
public static class ApiVerificationSetup
{
    public static void Configure(IServiceCollection services)
    {
        services.AddApiVerification<ApiVerificationCaptchaSecret>();

        // Registered after AddApiVerification, so it wins over the HTTP version; the endpoints use the same instance.
        services.AddScoped<ApiVerificationMfaService>();
        services.AddScoped<IApiVerificationMfa>(provider => provider.GetRequiredService<ApiVerificationMfaService>());

        services.AddScoped<IApiVerificationMfaRuleCounter, ApiVerificationMfaRuleCounter>();
    }
}
