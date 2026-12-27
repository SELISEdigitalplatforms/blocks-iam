using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Iam.DomainService.Users
{
    public static class EmailPolicyServiceCollectionExtensions
    {
        private static readonly TimeSpan SourceDownloadTimeout = TimeSpan.FromMinutes(2);

        /// <summary>
        /// The email check for new accounts, the tenant email rules, and the daily refresh of the throwaway domain list.
        /// Both hosts (Api and Worker) call it; the refresh's shared lease makes it run once a day in total.
        /// </summary>
        public static IServiceCollection AddEmailSignupPolicy(this IServiceCollection services)
        {
            services.AddHttpClient(EmailDomainSourceClient.HttpClientName, client => client.Timeout = SourceDownloadTimeout);
            services.AddHttpClient(EmailWeakSignalMonitor.RdapClientName);

            services.TryAddSingleton<IEmailBlockListRepository, EmailBlockListRepository>();
            services.TryAddSingleton<IMailServerLookup, DnsMailServerLookup>();
            services.TryAddSingleton<IEmailWeakSignalMonitor, EmailWeakSignalMonitor>();
            services.TryAddSingleton<IEmailSignupPolicy, EmailSignupPolicy>();
            services.TryAddSingleton<ITenantEmailRulesService, TenantEmailRulesService>();

            services.TryAddSingleton<IEmailDomainSourceClient, EmailDomainSourceClient>();
            services.TryAddSingleton<IEmailRefreshLeaseRepository, EmailRefreshLeaseRepository>();
            services.TryAddSingleton<IEmailDomainRefreshService, EmailDomainRefreshService>();
            services.AddHostedService<EmailDomainRefreshWorker>();
            return services;
        }
    }
}
