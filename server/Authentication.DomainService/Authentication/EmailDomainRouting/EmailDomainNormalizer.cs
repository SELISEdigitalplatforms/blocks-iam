using System.Globalization;

namespace Authentication.DomainService.Authentication.EmailDomainRouting
{
    /// <summary>
    /// The one form an email domain is stored and matched in: the domains on a social identity
    /// provider and the domain a sign-in lookup asks about go through the same steps, so a stored
    /// domain and a typed email can only match when they name the same domain.
    /// </summary>
    public static class EmailDomainNormalizer
    {
        public const int MaxLength = 253;
        public const int MaxLabelLength = 63;

        /// <summary>
        /// Longer input cannot normalise to a valid domain (punycode never shortens a name by this much),
        /// so it is refused before any work: the lookup is anonymous and its body is caller-sized.
        /// </summary>
        private const int MaxInputLength = 1024;

        /// <summary>The most distinct domains one identity provider can have.</summary>
        public const int MaxDomainsPerProvider = 50;

        public const string TooManyDomainsMessage = "An identity provider can have at most 50 domains.";
        public const string NotSocialMessage = "Only social identity providers can have domains.";

        public static string InvalidDomainMessage(string? entry) =>
            $"'{entry?.Trim()}' is not a valid domain. Use a name such as example.com, without @, scheme, path, port or wildcard.";

        /// <summary>
        /// The stored form of a list whose entries are all valid: each normalised, duplicates collapsed,
        /// in the order of first appearance. Invalid entries are left out (validation refuses them first).
        /// </summary>
        public static IReadOnlyList<string> NormalizeAll(IEnumerable<string?> entries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<string>();
            foreach (var entry in entries)
            {
                if (TryNormalize(entry, out var domain) && seen.Add(domain))
                    result.Add(domain);
            }
            return result;
        }

        /// <summary>
        /// Normalises <paramref name="raw"/>: trim, lower-case, one trailing dot removed, internationalised
        /// names converted to punycode. True only when the result is a host name of at least two labels,
        /// 1-253 characters in all, each label 1-63 characters of a-z, 0-9 and '-' that neither starts nor
        /// ends with '-', and a last label that is not all digits (an IPv4 address). Null, empty and blank
        /// input are invalid. Anything else (an '@', a scheme, path, port, wildcard or whitespace) fails
        /// the label rule.
        /// </summary>
        public static bool TryNormalize(string? raw, out string domain)
        {
            domain = string.Empty;
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxInputLength)
                return false;

            var value = raw.Trim().ToLowerInvariant();
            if (value.EndsWith('.'))
                value = value[..^1];

            if (value.Length == 0)
                return false;

            string ascii;
            try
            {
                // A new mapping per call: IdnMapping does not document its instances as thread-safe.
                ascii = new IdnMapping().GetAscii(value).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                // IdnMapping refuses empty labels, over-long names and characters it cannot map.
                return false;
            }

            if (!IsHostName(ascii))
                return false;

            domain = ascii;
            return true;
        }

        private static bool IsHostName(string value)
        {
            if (value.Length is 0 or > MaxLength)
                return false;

            var labels = value.Split('.');
            if (labels.Length < 2 || !Array.TrueForAll(labels, IsLabel))
                return false;

            return !labels[^1].All(char.IsAsciiDigit);
        }

        private static bool IsLabel(string label) =>
            label.Length is > 0 and <= MaxLabelLength
            && label[0] != '-'
            && label[^1] != '-'
            && label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
    }
}
