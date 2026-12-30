using Microsoft.Extensions.Logging;

namespace Iam.DomainService.Users
{
    /// <summary>What one refresh did.</summary>
    public sealed record EmailDomainRefreshResult(bool Succeeded, string Summary);

    public interface IEmailDomainRefreshService
    {
        /// <summary>Downloads the public lists and adds the new throwaway domains. Never deletes.</summary>
        Task<EmailDomainRefreshResult> RefreshAsync(CancellationToken ct);
    }

    /// <summary>
    /// The daily refresh of the soft list <c>emailDomain</c>, with the rule the migration tool built it with: a domain
    /// named by at least 2 of the 5 licensed lists, minus public suffixes and real providers. It only adds; removing a
    /// domain stays a by-hand step (the tool's --prune). A refresh that would add too much at once is stopped, so a
    /// poisoned or broken source cannot flood the list.
    /// </summary>
    public sealed class EmailDomainRefreshService : IEmailDomainRefreshService
    {
        public const string AddedBy = "daily-refresh";
        public const int MinSourcesPerDomain = 2;
        public const int MinDomainsPerSource = 1000;
        public const double MaxGrowth = 0.10;

        private readonly IEmailDomainSourceClient _sources;
        private readonly IEmailBlockListRepository _blockList;
        private readonly ILogger<EmailDomainRefreshService> _logger;

        public EmailDomainRefreshService(IEmailDomainSourceClient sources, IEmailBlockListRepository blockList, ILogger<EmailDomainRefreshService> logger)
        {
            _sources = sources;
            _blockList = blockList;
            _logger = logger;
        }

        public async Task<EmailDomainRefreshResult> RefreshAsync(CancellationToken ct)
        {
            var sources = await _sources.DownloadAsync(ct);
            var thin = sources.Lists.Count(list => list.Count < MinDomainsPerSource);
            if (thin > 0)
            {
                return Stop($"{thin} source list(s) came back with fewer than {MinDomainsPerSource} domains");
            }

            var wanted = Build(sources);
            var stored = await _blockList.GetValuesAsync(EmailBlockKeys.Domain, ct);
            var missing = wanted.Where(d => !stored.Contains(d)).ToList();
            if (stored.Count > 0 && missing.Count > stored.Count * MaxGrowth)
            {
                return Stop($"{missing.Count} new domains is more than {MaxGrowth:P0} of the {stored.Count} stored");
            }

            if (missing.Count > 0)
            {
                await _blockList.AddAsync(EmailBlockKeys.Domain, missing, AddedBy, ct);
            }

            var summary = $"added {missing.Count} domains ({stored.Count} stored before, {wanted.Count} in the sources)";
            _logger.LogInformation("Email domain refresh: {Summary}", summary);
            return new EmailDomainRefreshResult(true, summary);
        }

        /// <summary>The domains the stored list should hold according to the sources.</summary>
        public static IReadOnlySet<string> Build(EmailDomainSources sources) =>
            sources.Lists
                .SelectMany(list => list)
                .GroupBy(domain => domain, StringComparer.Ordinal)
                .Where(group => group.Count() >= MinSourcesPerDomain)
                .Select(group => group.Key)
                .Where(domain => !sources.PublicSuffixes.Contains(domain) && !RealEmailProviders.Contains(domain))
                .ToHashSet(StringComparer.Ordinal);

        private EmailDomainRefreshResult Stop(string reason)
        {
            _logger.LogWarning("Email domain refresh stopped, nothing added: {Reason}", reason);
            return new EmailDomainRefreshResult(false, $"stopped: {reason}");
        }
    }
}
