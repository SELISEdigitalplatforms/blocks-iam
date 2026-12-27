using Iam.DomainService.Shared.Entities;

namespace Iam.DomainService.Users
{
    /// <summary>An email in the forms the check compares: canonical address, domain and parent domains.</summary>
    internal sealed record ParsedEmail(string Input, string? Address, string? Domain, IReadOnlyList<string> Candidates)
    {
        public static ParsedEmail From(string input)
        {
            var candidates = EmailDomainRules.DomainCandidates(input);
            return new ParsedEmail(input, EmailDomainRules.CanonicalAddress(input), candidates.FirstOrDefault(), candidates);
        }

        /// <summary>No usable address or domain: the email format rules reject it, so this check lets it pass.</summary>
        public bool IsUsable => Address is not null && Domain is not null;
    }

    internal enum TenantVerdict
    {
        /// <summary>No tenant rule matched and none limits the email: the global part decides.</summary>
        NotTrusted,

        /// <summary>The tenant allows it (allowed list or only-these-domains): the global soft block is skipped.</summary>
        Trusted,

        /// <summary>The tenant limits sign-ups to some domains and this email is outside them.</summary>
        Refused
    }

    /// <summary>
    /// The tenant part of the email check (steps 1 and 2): the allowed lists first, so a listed contractor passes
    /// even a company-only tenant, then only-these-domains. Pure: built once per check from the stored rules.
    /// </summary>
    internal sealed class TenantEmailStage
    {
        private readonly HashSet<string> _allowedDomains;
        private readonly HashSet<string> _allowedEmails;
        private readonly HashSet<string> _onlyDomains;

        private TenantEmailStage(HashSet<string> allowedDomains, HashSet<string> allowedEmails, HashSet<string> onlyDomains)
        {
            _allowedDomains = allowedDomains;
            _allowedEmails = allowedEmails;
            _onlyDomains = onlyDomains;
        }

        public static TenantEmailStage From(TenantEmailRules? rules) => new(
            Normalized(rules?.AllowedEmailDomains, EmailDomainRules.NormalizeDomain),
            Normalized(rules?.AllowedEmails, EmailDomainRules.CanonicalAddress),
            Normalized(rules?.OnlyEmailDomains, EmailDomainRules.NormalizeDomain));

        public TenantVerdict Evaluate(ParsedEmail email)
        {
            if (_allowedEmails.Contains(email.Address!) || email.Candidates.Any(_allowedDomains.Contains))
            {
                return TenantVerdict.Trusted;
            }

            if (_onlyDomains.Count == 0)
            {
                return TenantVerdict.NotTrusted;
            }

            return email.Candidates.Any(_onlyDomains.Contains) ? TenantVerdict.Trusted : TenantVerdict.Refused;
        }

        // Entries are stored normalized; normalizing again keeps a hand-edited document from silently not matching.
        private static HashSet<string> Normalized(IEnumerable<string>? entries, Func<string?, string?> normalize) =>
            (entries ?? [])
                .Select(normalize)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
    }
}
