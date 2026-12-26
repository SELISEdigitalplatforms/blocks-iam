using System.Globalization;

namespace Iam.DomainService.Users
{
    /// <summary>
    /// Pure rules for the disposable email domain blacklist, shared by every path that creates a user
    /// (users/create, self signup, signup links, batch, invite events) so they all block the same domains.
    /// </summary>
    public static class EmailDomainRules
    {
        public const string BlockedDomainMessage = "This email domain can not be used.";

        private static readonly IdnMapping Idn = new();

        /// <summary>
        /// The domain of the email and each parent domain, most specific first, in the form the blacklist
        /// stores: lower-case ASCII (punycode), no leading or trailing dot. "x@Mail.Temp.COM." gives
        /// ["mail.temp.com", "temp.com"]; the top-level label alone ("com") is never returned, so one
        /// entry can never block a whole TLD. Sub-domains are included because a disposable provider can
        /// hand out any sub-domain of its own domain. Empty when there is no usable domain: the email
        /// format rules reject that case, not this one.
        /// </summary>
        public static IReadOnlyList<string> DomainCandidates(string? email)
        {
            var domain = ToAsciiDomain(email);
            if (domain is null)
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

        private static string? ToAsciiDomain(string? email)
        {
            var at = email?.LastIndexOf('@') ?? -1;
            if (at < 0)
            {
                return null;
            }

            var domain = email![(at + 1)..].Trim().Trim('.');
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
