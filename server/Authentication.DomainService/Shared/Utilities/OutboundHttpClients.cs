using Authentication.DomainService.Shared.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.Utilities
{
    /// <summary>The HTTP clients that call a URL a tenant user configured. Both connect through <see cref="OutboundAddressGuard"/>.</summary>
    public static class OutboundHttpClients
    {
        public const string BackchannelLogout = "backchannel-logout";

        /// <summary>
        /// Exact <c>host:port</c> entries OIDC discovery may call although they are not public, for a
        /// deployment whose own discovery document is served on an internal address. Empty by default.
        /// </summary>
        public const string AllowedInternalHostsKey = "OidcDiscovery:AllowedInternalHosts";

        private const int MaxResponseBytes = 1024 * 1024;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

        public static IServiceCollection AddGuardedOutboundHttpClients(this IServiceCollection services)
        {
            AddGuarded(services, OidcDiscoveryClient.HttpClientName, provider =>
                provider.GetService<IConfiguration>()?.GetSection(AllowedInternalHostsKey).Get<string[]>());

            // No exceptions here: a logout notice always goes to a client application outside IAM.
            AddGuarded(services, BackchannelLogout, _ => null);
            return services;
        }

        private static void AddGuarded(IServiceCollection services, string name, Func<IServiceProvider, string[]?> allowedInternalHosts) =>
            services
                .AddHttpClient(name, client =>
                {
                    client.Timeout = RequestTimeout;
                    client.MaxResponseContentBufferSize = MaxResponseBytes;
                })
                .ConfigurePrimaryHttpMessageHandler(provider => new OutboundAddressGuard(
                    allowedInternalHosts(provider),
                    provider.GetService<ILoggerFactory>()?.CreateLogger<OutboundAddressGuard>()).CreateHandler());
    }
}
