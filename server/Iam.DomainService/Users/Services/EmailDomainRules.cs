using System.Globalization;

namespace Iam.DomainService.Users
{
    /// <summary>
    /// Pure rules for the email sign-up check, shared by every path that creates a user (users/create,
    /// self signup, signup links, batch, invite events, SSO) and by the tenant's email rule lists, so all
    /// of them compare emails and domains in the same form. The migration tool
    /// (blocks-spec/output/email-domain-blacklist) stores entries in exactly this form.
    /// </summary>
    public static class EmailDomainRules
    {
        public const string BlockedEmailMessage = "This email can not be used. Contact support.";
        public const string TenantOnlyDomainsMessage = "This email can not be used here. Use your company email.";

        private const string Gmail = "gmail.com";
        private const string GoogleMail = "googlemail.com";
        private const int MaxDomainLength = 253;
        private const int MaxLabelLength = 63;

        private static readonly IdnMapping Idn = new();


        /// <summary>
        /// The domain of the email and each parent domain, most specific first, in stored form:
        /// lower-case ASCII (punycode), no leading or trailing dot. "x@Mail.Temp.COM." gives
        /// ["mail.temp.com", "temp.com"]; the top-level label alone ("com") is never returned, so one
        /// entry can never block a whole TLD. Empty when there is no usable domain: the email format
        /// rules reject that case, not this one.
        /// </summary>
        public static IReadOnlyList<string> DomainCandidates(string? email)
        {
            var at = email?.LastIndexOf('@') ?? -1;
            return at < 0 ? [] : ParentDomains(ToAsciiDomain(email![(at + 1)..]));
        }

        /// <summary>A stored-form domain and each parent domain, most specific first, never the TLD alone.</summary>
        public static IReadOnlyList<string> ParentDomains(string? domain)
        {
            if (string.IsNullOrEmpty(domain))
            {
                return [];
            }

            var labels = domain.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var candidates = new List<string>(labels.Length);
            for (var start = 0; start < labels.Length - 1; start++)
            {
                candidates.Add(string.Join('.', labels[start..]));
            }

            return candidates;
        }

        /// <summary>
        /// The one form an address is compared in, so a ban or an allow entry also matches its variants:
        /// lower case, punycode domain, everything from the first "+" in the local part dropped, and for
        /// Gmail the dots dropped and googlemail.com read as gmail.com. " J.o.h.n+x@GoogleMail.com " gives
        /// "john@gmail.com". Null when it is not a usable address. Only for comparing; the user's email is
        /// stored as typed.
        /// </summary>
        public static string? CanonicalAddress(string? email)
        {
            var trimmed = email?.Trim();
            var at = trimmed?.LastIndexOf('@') ?? -1;
            if (at <= 0)
            {
                return null;
            }

            var domain = NormalizeDomain(trimmed![(at + 1)..]);
            var local = trimmed[..at].ToLowerInvariant();
            var plus = local.IndexOf('+');
            if (plus >= 0)
            {
                local = local[..plus];
            }

            if (domain == GoogleMail)
            {
                domain = Gmail;
            }

            if (domain == Gmail)
            {
                local = local.Replace(".", string.Empty, StringComparison.Ordinal);
            }

            return domain is null || local.Length == 0 ? null : $"{local}@{domain}";
        }

        /// <summary>
        /// A domain entry (tenant list, ban, refresh) in stored form, or null when it is not a usable
        /// domain: wildcards, paths, ports, spaces, a lone TLD and over-long names are refused rather than
        /// guessed at. A leading "@" ("@company.com") and outer dots are dropped.
        /// </summary>
        public static string? NormalizeDomain(string? entry)
        {
            var value = entry?.Trim();
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }

            if (value[0] == '@')
            {
                value = value[1..];
            }

            if (value.IndexOfAny(['*', '/', ':', '@', ' ', '\t']) >= 0)
            {
                return null;
            }

            var ascii = ToAsciiDomain(value);
            return ascii is { Length: <= MaxDomainLength } && HasStoredLabels(ascii) ? ascii : null;
        }

        // At least two labels, each 1-63 letters, digits or hyphens with no hyphen at either end.
        private static bool HasStoredLabels(string domain)
        {
            var labels = domain.Split('.');
            return labels.Length >= 2 && labels.All(IsStoredLabel);
        }

        private static bool IsStoredLabel(string label) =>
            label.Length is > 0 and <= MaxLabelLength
            && label[0] != '-'
            && label[^1] != '-'
            && label.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

        private static string? ToAsciiDomain(string domainPart)
        {
            var domain = domainPart.Trim().Trim('.');
            if (domain.Length == 0)
            {
                return null;
            }

            try
            {
                // A look-alike Unicode domain is compared in its punycode form, the form mail servers use.
                return Idn.GetAscii(domain).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                // Not a valid domain name, so it cannot receive mail and the email format rules reject it.
                return null;
            }
        }
    }
}
