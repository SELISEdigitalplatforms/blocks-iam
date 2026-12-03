using System.Text.RegularExpressions;
using Iam.DomainService.Dtos;

namespace Iam.DomainService.Utilities
{
    /// <summary>
    /// The project default language (<see cref="IamConfiguration.DefaultLanguage"/>) and how a
    /// language is chosen when a caller gives none: the requested value, then the project
    /// default, then <see cref="Fallback"/>.
    /// </summary>
    public static class LanguageDefaults
    {
        public const string Fallback = "en-US";

        /// <summary>Same shape the Localization module accepts for a language code.</summary>
        private static readonly Regex CodeFormat = new(
            @"^([a-z]{2,3}-[A-Z]{2,10}|[a-z]{2,3}-x-[A-Za-z]{1,8})$",
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

        public static bool IsValidCode(string? code) =>
            !string.IsNullOrWhiteSpace(code) && CodeFormat.IsMatch(code);

        /// <summary>The project default, or <see cref="Fallback"/> when none is set.</summary>
        public static string ProjectDefault(IamConfiguration? configuration) =>
            string.IsNullOrWhiteSpace(configuration?.DefaultLanguage)
                ? Fallback
                : configuration.DefaultLanguage.Trim();

        public static string Resolve(string? requested, IamConfiguration? configuration) =>
            string.IsNullOrWhiteSpace(requested)
                ? ProjectDefault(configuration)
                : requested.Trim();
    }
}
