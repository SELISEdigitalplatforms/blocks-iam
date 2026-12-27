namespace Iam.DomainService.Users
{
    /// <summary>The public throwaway domain lists and the Public Suffix List, as downloaded for one refresh.</summary>
    public sealed record EmailDomainSources(IReadOnlyList<IReadOnlySet<string>> Lists, IReadOnlySet<string> PublicSuffixes);

    public interface IEmailDomainSourceClient
    {
        /// <summary>Downloads every source. Throws when any one fails: a refresh never runs on part of the data.</summary>
        Task<EmailDomainSources> DownloadAsync(CancellationToken ct);
    }

    /// <summary>
    /// Downloads the five licensed public lists the stored list was built from (see the migration tool's NOTICE:
    /// CC0-1.0, MIT, BSD-3-Clause) and the Public Suffix List. ivolo and amieiro are not used: they have no licence.
    /// </summary>
    public sealed class EmailDomainSourceClient : IEmailDomainSourceClient
    {
        public const string HttpClientName = "email-domain-sources";

        public static readonly IReadOnlyList<Uri> ListUris =
        [
            new("https://raw.githubusercontent.com/disposable-email-domains/disposable-email-domains/main/disposable_email_blocklist.conf"),
            new("https://raw.githubusercontent.com/disposable/disposable-email-domains/master/domains.txt"),
            new("https://raw.githubusercontent.com/FGRibreau/mailchecker/master/list.txt"),
            new("https://raw.githubusercontent.com/wesbos/burner-email-providers/master/emails.txt"),
            new("https://raw.githubusercontent.com/7c/fakefilter/main/txt/data.txt")
        ];

        public static readonly Uri PublicSuffixListUri = new("https://publicsuffix.org/list/public_suffix_list.dat");

        private readonly IHttpClientFactory _httpClients;

        public EmailDomainSourceClient(IHttpClientFactory httpClients)
        {
            _httpClients = httpClients;
        }

        public async Task<EmailDomainSources> DownloadAsync(CancellationToken ct)
        {
            var client = _httpClients.CreateClient(HttpClientName);
            var lists = new List<IReadOnlySet<string>>(ListUris.Count);
            foreach (var uri in ListUris)
            {
                lists.Add(ParseDomainList(await client.GetStringAsync(uri, ct)));
            }

            return new EmailDomainSources(lists, ParsePublicSuffixes(await client.GetStringAsync(PublicSuffixListUri, ct)));
        }

        /// <summary>One domain per line; "#" comment lines and anything after the first space or comma are ignored.</summary>
        public static IReadOnlySet<string> ParseDomainList(string text) =>
            Lines(text)
                .Select(line => line.Split([' ', '\t', ','], 2)[0])
                .Select(EmailDomainRules.NormalizeDomain)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);

        /// <summary>The suffix rules of the Public Suffix List, without their "*." or "!" marks, in stored form.</summary>
        public static IReadOnlySet<string> ParsePublicSuffixes(string text) =>
            Lines(text)
                .Where(line => !line.StartsWith("//", StringComparison.Ordinal))
                .Select(line => line.TrimStart('!').Replace("*.", string.Empty, StringComparison.Ordinal))
                .Select(rule => EmailDomainRules.NormalizeDomain(rule) ?? rule.ToLowerInvariant())
                .ToHashSet(StringComparer.Ordinal);

        private static IEnumerable<string> Lines(string text) =>
            text.Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && line[0] != '#');
    }
}
