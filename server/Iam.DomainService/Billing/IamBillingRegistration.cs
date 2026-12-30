using Blocks.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Iam.DomainService.Billing
{
    /// <summary>
    /// Billing in-process for the IAM Api, as Release's Worker and OS's Api do: registered on the database of
    /// the root tenant, when <c>Billing:Enabled</c> is true (the service's settings document in <c>KeyValueStores</c>). Without that setting nothing of billing is registered and every
    /// billing check proceeds (<see cref="NoOpBillingGuardClient"/>).
    /// </summary>
    public static class IamBillingRegistration
    {
        /// <summary>The switch of billing in this host, in its settings document (<c>KeyValueStores</c>); off unless it is true.</summary>
        public const string EnabledKey = "Billing:Enabled";

        public static bool IsConfigured(IConfiguration? configuration) => bool.TryParse(configuration?[EnabledKey], out var enabled) && enabled;

        /// <summary>The defaults every host gets: no billing, every check proceeds.</summary>
        public static IServiceCollection AddIamBillingGuardDefaults(this IServiceCollection services)
        {
            services.TryAddSingleton<IBillingGuardClient, NoOpBillingGuardClient>();
            services.TryAddSingleton<IIamBillingGuard, IamBillingGuard>();
            return services;
        }

        /// <summary>
        /// Registers billing and the real guard when <c>Billing:Enabled</c> is true. Call after Genesis's registrations (billing
        /// needs its <c>IDbContextProvider</c>). Registrations only, so it completes synchronously.
        /// </summary>
        public static IServiceCollection AddIamBilling(this IServiceCollection services, IConfiguration configuration)
        {
            services.AddIamBillingGuardDefaults();
            if (!IsConfigured(configuration))
            {
                return services;
            }

            services.RegisterBlocksBillingServicesAsync(configuration).GetAwaiter().GetResult();
            services.Replace(ServiceDescriptor.Singleton<IBillingGuardClient, BillingGuardClient>());
            return services;
        }

        /// <summary>
        /// Billing's start-up, once the host is built. A failure is logged and IAM still starts: billing must never stop IAM;
        /// checks then fail open and are logged per call.
        /// </summary>
        public static async Task StartIamBillingAsync(this IServiceProvider services)
        {
            ArgumentNullException.ThrowIfNull(services);
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Iam.Billing");
            if (!IsConfigured(services.GetService<IConfiguration>()))
            {
                logger.LogInformation("{Key} is not true: billing is not registered and billing checks always proceed.", EnabledKey);
                return;
            }

            try
            {
                await services.StartBlocksBillingAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Billing start-up failed: billing checks proceed (fail open) until it is fixed.");
            }
        }
    }
}
