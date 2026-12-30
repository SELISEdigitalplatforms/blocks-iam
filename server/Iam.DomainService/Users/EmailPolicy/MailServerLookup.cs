using System.Collections.Concurrent;
using DnsClient;
using DnsClient.Protocol;

namespace Iam.DomainService.Users
{
    public enum MailServerStatus
    {
        /// <summary>The domain names mail servers (MX), or has an address that takes mail by default.</summary>
        Found,

        /// <summary>The domain does not exist, or has neither MX nor an address: it cannot receive mail.</summary>
        NoMailServer,

        /// <summary>The lookup timed out or the DNS server failed: nothing is known.</summary>
        Failed
    }

    /// <summary>The result of a mail server lookup. <see cref="Hosts"/> are stored-form host names, only for Found.</summary>
    public sealed record MailServerLookupResult(MailServerStatus Status, IReadOnlyList<string> Hosts)
    {
        public static readonly MailServerLookupResult NoMailServer = new(MailServerStatus.NoMailServer, []);
        public static readonly MailServerLookupResult Failed = new(MailServerStatus.Failed, []);
    }

    public interface IMailServerLookup
    {
        /// <summary>The mail servers of a stored-form domain. Never throws: a DNS problem is <see cref="MailServerStatus.Failed"/>.</summary>
        Task<MailServerLookupResult> LookupAsync(string domain, CancellationToken ct = default);
    }

    /// <summary>
    /// DNS mail server lookup with a short timeout and an in-memory cache, so a domain is asked at most once a day
    /// (an hour for "no mail server", which a new company may fix soon; failures are not cached).
    /// </summary>
    public sealed class DnsMailServerLookup : IMailServerLookup
    {
        private static readonly TimeSpan FoundLifetime = TimeSpan.FromHours(24);
        private static readonly TimeSpan NoMailServerLifetime = TimeSpan.FromHours(1);
        private const int MaxCachedDomains = 50_000;

        private readonly ILookupClient _dns;
        private readonly ConcurrentDictionary<string, (MailServerLookupResult Result, DateTime ExpiresUtc)> _cache = new(StringComparer.Ordinal);

        public DnsMailServerLookup()
            : this(new LookupClient(new LookupClientOptions
            {
                Timeout = TimeSpan.FromSeconds(2),
                Retries = 0,
                UseCache = false,
                ThrowDnsErrors = false
            }))
        {
        }

        public DnsMailServerLookup(ILookupClient dns)
        {
            _dns = dns;
        }

        public async Task<MailServerLookupResult> LookupAsync(string domain, CancellationToken ct = default)
        {
            if (_cache.TryGetValue(domain, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
            {
                return cached.Result;
            }

            var result = await QueryAsync(domain, ct);
            Remember(domain, result);
            return result;
        }

        private async Task<MailServerLookupResult> QueryAsync(string domain, CancellationToken ct)
        {
            try
            {
                var mx = await _dns.QueryAsync(domain, QueryType.MX, cancellationToken: ct);
                if (mx.HasError)
                {
                    return mx.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain
                        ? MailServerLookupResult.NoMailServer
                        : MailServerLookupResult.Failed;
                }

                var hosts = mx.Answers.MxRecords()
                    .Select(r => r.Exchange.Value.TrimEnd('.').ToLowerInvariant())
                    .Where(h => h.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (hosts.Count > 0)
                {
                    return new MailServerLookupResult(MailServerStatus.Found, hosts);
                }

                // RFC 5321 5.1: with no MX, mail goes to the domain's own address, so an A record still takes mail.
                return await HasAddressAsync(domain, ct) switch
                {
                    true => new MailServerLookupResult(MailServerStatus.Found, [domain]),
                    false => MailServerLookupResult.NoMailServer,
                    null => MailServerLookupResult.Failed
                };
            }
            catch (Exception ex) when (ex is DnsResponseException or OperationCanceledException or System.Net.Sockets.SocketException)
            {
                // A slow or broken DNS must not refuse a real user: the caller lets the email through and logs it.
                return MailServerLookupResult.Failed;
            }
        }

        /// <summary>Whether the domain has an IPv4 address; null when the DNS answered with an error.</summary>
        private async Task<bool?> HasAddressAsync(string domain, CancellationToken ct)
        {
            var a = await _dns.QueryAsync(domain, QueryType.A, cancellationToken: ct);
            return a.HasError ? null : a.Answers.OfType<ARecord>().Any();
        }

        private void Remember(string domain, MailServerLookupResult result)
        {
            var lifetime = result.Status switch
            {
                MailServerStatus.Found => FoundLifetime,
                MailServerStatus.NoMailServer => NoMailServerLifetime,
                _ => TimeSpan.Zero
            };
            if (lifetime == TimeSpan.Zero)
            {
                return;
            }

            if (_cache.Count >= MaxCachedDomains)
            {
                // Bounded memory: drop everything rather than track ages; the next lookups refill it.
                _cache.Clear();
            }

            _cache[domain] = (result, DateTime.UtcNow + lifetime);
        }
    }
}
