using Authentication.DomainService.Shared.Services;
using Blocks.Genesis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.Utilities
{
    /// <summary>The HTTP clients that call a URL a tenant user configured. All connect through <see cref="OutboundAddressGuard"/>.</summary>
    public static class OutboundHttpClients
    {
        public const string BackchannelLogout = "backchannel-logout";

        /// <summary>
        /// The client, and the keyed <see cref="IHttpService"/>, for a sign-in provider's configured
        /// <c>tokenUrl</c> and <c>userInfoUrl</c>. The default <see cref="IHttpService"/> is not guarded.
        /// </summary>
        public const string IdentityProvider = "identity-provider";

        /// <summary>
        /// Exact <c>host:port</c> entries OIDC discovery and sign-in providers may use although they are not
        /// public, for a deployment that serves its own OIDC endpoints on an internal address. Empty by default.
        /// </summary>
        public const string AllowedInternalHostsKey = "OidcDiscovery:AllowedInternalHosts";

        private const int MaxResponseBytes = 1024 * 1024;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

        public static IServiceCollection AddGuardedOutboundHttpClients(this IServiceCollection services)
        {
            AddGuarded(services, OidcDiscoveryClient.HttpClientName, ReadAllowedInternalHosts);

            // HttpService sets the time limit of each provider call, so the client adds none.
            AddGuarded(services, IdentityProvider, ReadAllowedInternalHosts, Timeout.InfiniteTimeSpan);
            services.AddKeyedSingleton<IHttpService>(IdentityProvider, (provider, _) =>
                ActivatorUtilities.CreateInstance<HttpService>(
                    provider,
                    new SingleClientFactory(provider.GetRequiredService<IHttpClientFactory>(), IdentityProvider)));

            // No exceptions here: a logout notice always goes to a client application outside IAM.
            AddGuarded(services, BackchannelLogout, _ => null);
            return services;
        }

        private static string[]? ReadAllowedInternalHosts(IServiceProvider provider) =>
            provider.GetService<IConfiguration>()?.GetSection(AllowedInternalHostsKey).Get<string[]>();

        private static void AddGuarded(
            IServiceCollection services,
            string name,
            Func<IServiceProvider, string[]?> allowedInternalHosts,
            TimeSpan? timeout = null) =>
            services
                .AddHttpClient(name, client =>
                {
                    client.Timeout = timeout ?? RequestTimeout;
                    client.MaxResponseContentBufferSize = MaxResponseBytes;
                })
                .ConfigurePrimaryHttpMessageHandler(provider => new OutboundAddressGuard(
                    allowedInternalHosts(provider),
                    provider.GetService<ILoggerFactory>()?.CreateLogger<OutboundAddressGuard>()).CreateHandler());

        /// <summary><see cref="HttpService"/> always asks for the default client; this gives it a named one.</summary>
        private sealed class SingleClientFactory(IHttpClientFactory factory, string clientName) : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => factory.CreateClient(clientName);
        }
    }
}
