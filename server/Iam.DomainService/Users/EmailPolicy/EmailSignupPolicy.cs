using Iam.DomainService.Services;
using Microsoft.Extensions.Logging;

namespace Iam.DomainService.Users
{
    public interface IEmailSignupPolicy
    {
        /// <summary>
        /// Decides for each email whether a new account may use it, keyed by the email as given. One read of the tenant
        /// rules, one query of the global lists and one mail server lookup per distinct domain, however many emails.
        /// Throws when a database fails: the caller's request fails rather than letting a blocked email through.
        /// </summary>
        Task<IReadOnlyDictionary<string, EmailDecision>> CheckAsync(
            IReadOnlyCollection<string> emails, EmailCheckScope scope, CancellationToken ct = default);
    }

    public static class EmailSignupPolicyExtensions
    {
        public static async Task<EmailDecision> CheckAsync(
            this IEmailSignupPolicy policy, string email, EmailCheckScope scope, CancellationToken ct = default) =>
            (await policy.CheckAsync([email], scope, ct))[email];
    }

    /// <summary>
    /// The email check for new accounts and email changes. Tenant part first (allowed lists, only-these-domains),
    /// global part last: hard blocks always refuse; an email the tenant trusts skips the soft blocks; then the
    /// throwaway domain list and the mail server check. Design: blocks-brain decisions/iam.md "Email sign-up check v2".
    /// </summary>
    public sealed class EmailSignupPolicy : IEmailSignupPolicy
    {
        private static readonly string[] ListKeys = [EmailBlockKeys.BannedAddress, EmailBlockKeys.BannedDomain, EmailBlockKeys.Domain];
        private static readonly string[] MailServerKeys = [EmailBlockKeys.MailServer];
        private const int ParallelLookups = 16;

        private readonly IIdentityAccessManagementRepository _tenantRules;
        private readonly IEmailBlockListRepository _blockList;
        private readonly IMailServerLookup _mailServers;
        private readonly IEmailWeakSignalMonitor _weakSignals;
        private readonly ILogger<EmailSignupPolicy> _logger;

        public EmailSignupPolicy(
            IIdentityAccessManagementRepository tenantRules,
            IEmailBlockListRepository blockList,
            IMailServerLookup mailServers,
            IEmailWeakSignalMonitor weakSignals,
            ILogger<EmailSignupPolicy> logger)
        {
            _tenantRules = tenantRules;
            _blockList = blockList;
            _mailServers = mailServers;
            _weakSignals = weakSignals;
            _logger = logger;
        }

        public async Task<IReadOnlyDictionary<string, EmailDecision>> CheckAsync(
            IReadOnlyCollection<string> emails, EmailCheckScope scope, CancellationToken ct = default)
        {
            var decisions = new Dictionary<string, EmailDecision>(StringComparer.Ordinal);
            var parsed = emails.Distinct(StringComparer.Ordinal).Select(ParsedEmail.From).ToList();
            foreach (var email in parsed.Where(e => !e.IsUsable))
            {
                decisions[email.Input] = EmailDecision.Allowed;
            }

            var usable = parsed.Where(e => e.IsUsable).ToList();
            if (usable.Count == 0)
            {
                return decisions;
            }

            var tenant = TenantEmailStage.From(await _tenantRules.GetTenantEmailRulesAsync(ct));
            var verdicts = usable.ToDictionary(e => e, tenant.Evaluate);
            var global = new List<ParsedEmail>();
            foreach (var (email, verdict) in verdicts)
            {
                if (verdict == TenantVerdict.Refused)
                {
                    Decide(decisions, email, EmailRefusal.NotInTenantDomains);
                }
                else if (scope == EmailCheckScope.TenantOnly)
                {
                    decisions[email.Input] = EmailDecision.Allowed;
                }
                else
                {
                    global.Add(email);
                }
            }

            if (global.Count > 0)
            {
                await DecideGlobalAsync(global, verdicts, decisions, ct);
            }

            return decisions;
        }

        private async Task DecideGlobalAsync(
            List<ParsedEmail> emails, Dictionary<ParsedEmail, TenantVerdict> verdicts, Dictionary<string, EmailDecision> decisions, CancellationToken ct)
        {
            var values = emails.SelectMany(e => e.Candidates.Prepend(e.Address!)).ToList();
            var entries = await _blockList.FindAsync(ListKeys, values, ct);
            var lists = new GlobalLists(
                Values(entries, EmailBlockKeys.BannedAddress),
                Values(entries, EmailBlockKeys.BannedDomain),
                Values(entries, EmailBlockKeys.Domain));

            var needMailServer = new List<ParsedEmail>();
            foreach (var email in emails)
            {
                var refusal = lists.Refusal(email, verdicts[email] == TenantVerdict.Trusted);
                if (refusal is null)
                {
                    needMailServer.Add(email);
                }
                else if (refusal == EmailRefusal.None)
                {
                    decisions[email.Input] = EmailDecision.Allowed;
                }
                else
                {
                    Decide(decisions, email, refusal.Value);
                }
            }

            if (needMailServer.Count > 0)
            {
                await DecideMailServersAsync(needMailServer, decisions, ct);
            }
        }

        private async Task DecideMailServersAsync(List<ParsedEmail> emails, Dictionary<string, EmailDecision> decisions, CancellationToken ct)
        {
            var lookups = await LookupAllAsync(emails.Select(e => e.Domain!).Distinct(StringComparer.Ordinal), ct);
            var hostValues = lookups.Values.SelectMany(r => r.Hosts).SelectMany(EmailDomainRules.ParentDomains).ToList();
            var throwawayServers = Values(await _blockList.FindAsync(MailServerKeys, hostValues, ct), EmailBlockKeys.MailServer);

            foreach (var email in emails)
            {
                var lookup = lookups[email.Domain!];
                if (lookup.Status == MailServerStatus.NoMailServer)
                {
                    Decide(decisions, email, EmailRefusal.NoMailServer);
                }
                else if (lookup.Hosts.SelectMany(EmailDomainRules.ParentDomains).Any(throwawayServers.Contains))
                {
                    Decide(decisions, email, EmailRefusal.ThrowawayMailServer);
                }
                else
                {
                    if (lookup.Status == MailServerStatus.Failed)
                    {
                        _logger.LogWarning("Email check: mail server lookup failed for domain {Domain}; the email is allowed", email.Domain);
                    }

                    decisions[email.Input] = EmailDecision.Allowed;
                    _weakSignals.Record(email.Domain!);
                }
            }
        }

        private async Task<Dictionary<string, MailServerLookupResult>> LookupAllAsync(IEnumerable<string> domains, CancellationToken ct)
        {
            var results = new System.Collections.Concurrent.ConcurrentDictionary<string, MailServerLookupResult>(StringComparer.Ordinal);
            await Parallel.ForEachAsync(
                domains,
                new ParallelOptions { MaxDegreeOfParallelism = ParallelLookups, CancellationToken = ct },
                async (domain, token) => results[domain] = await _mailServers.LookupAsync(domain, token));
            return new Dictionary<string, MailServerLookupResult>(results, StringComparer.Ordinal);
        }

        private void Decide(Dictionary<string, EmailDecision> decisions, ParsedEmail email, EmailRefusal refusal)
        {
            // The domain only: the address is personal data and the domain is enough to review a refusal.
            _logger.LogInformation("Email check refused an email of domain {Domain}: {Refusal}", email.Domain, refusal);
            decisions[email.Input] = new EmailDecision(refusal);
        }

        private static HashSet<string> Values(IEnumerable<Entities.BlackListInformation> entries, string key) =>
            entries.Where(e => e.Key == key).Select(e => e.Value).ToHashSet(StringComparer.Ordinal);

        /// <summary>Steps 3-5 of the check: hard blocks, then (unless the tenant trusts the email) the throwaway list.</summary>
        private sealed record GlobalLists(HashSet<string> BannedAddresses, HashSet<string> BannedDomains, HashSet<string> ThrowawayDomains)
        {
            /// <summary>The refusal, <see cref="EmailRefusal.None"/> when the tenant's trust allows it, or null for "check the mail server".</summary>
            public EmailRefusal? Refusal(ParsedEmail email, bool trusted)
            {
                if (BannedAddresses.Contains(email.Address!))
                {
                    return EmailRefusal.BannedAddress;
                }

                if (email.Candidates.Any(BannedDomains.Contains))
                {
                    return EmailRefusal.BannedDomain;
                }

                if (trusted)
                {
                    return EmailRefusal.None;
                }

                return email.Candidates.Any(ThrowawayDomains.Contains) ? EmailRefusal.ThrowawayDomain : null;
            }
        }
    }
}
