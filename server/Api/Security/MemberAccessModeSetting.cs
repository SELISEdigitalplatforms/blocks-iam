using Blocks.Genesis;
using Microsoft.Extensions.Configuration;

namespace Api.Security;

/// <summary>
/// Lets configuration set the Genesis member access check mode (<c>Off</c>, <c>Audit</c> or <c>Enforce</c>).
/// <para>
/// Genesis reads the mode only from the <c>MemberAccessMode</c> environment variable. This copies
/// <c>MemberAccessMode</c> from configuration (appsettings or the service's key-value store document) into that
/// variable, so the mode can be set per environment there. A variable that is already set wins, so the pod
/// environment stays an override. Call it after the key-value store document is added to configuration and before
/// the app is built; the mode is read once, at startup. With no value anywhere the check stays <c>Off</c>, and an
/// unknown value is copied as it is so Genesis turns it into <c>Off</c> with one warning.
/// </para>
/// </summary>
public static class MemberAccessModeSetting
{
    /// <summary>The configuration key, the same name as the environment variable Genesis reads.</summary>
    public const string Key = BlocksConstants.MemberAccessModeEnvironmentVariable;

    /// <summary>
    /// Copies the configured mode into the environment variable when that variable is not set.
    /// Returns the value copied, or <c>null</c> when nothing was copied.
    /// </summary>
    public static string? Apply(
        IConfiguration configuration,
        Func<string, string?>? readEnvironment = null,
        Action<string, string?>? writeEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var configured = configuration[Key]?.Trim();
        var alreadySet = !string.IsNullOrWhiteSpace((readEnvironment ?? Environment.GetEnvironmentVariable)(Key));
        if (alreadySet || string.IsNullOrEmpty(configured))
        {
            return null;
        }

        (writeEnvironment ?? Environment.SetEnvironmentVariable)(Key, configured);
        return configured;
    }
}
