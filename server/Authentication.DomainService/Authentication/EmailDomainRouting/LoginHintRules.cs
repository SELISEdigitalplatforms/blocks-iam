using System.Text.RegularExpressions;
using Iam.DomainService.Users;

namespace Authentication.DomainService.Authentication.EmailDomainRouting
{
    /// <summary>
    /// What a social sign-in start accepts as a login hint and a provider prompt. Both are checked
    /// before any read or cache write, and both are only ever sent on to Google and Microsoft.
    /// </summary>
    public static class LoginHintRules
    {
        public const int MaxHintLength = 254;

        public const string InvalidRequest = "invalid_request";
        public const string InvalidLoginHintMessage = "loginHint must be a valid email address of at most 254 characters.";
        public const string InvalidOidcLoginHintMessage = "login_hint must be a valid email address of at most 254 characters.";
        public const string InvalidPromptMessage = "prompt supports only select_account.";
        public const string SelectAccount = "select_account";

        /// <summary>Null and "" mean no hint.</summary>
        public static bool IsAbsent(string? value) => string.IsNullOrEmpty(value);

        /// <summary>
        /// Absent, or an email users/create would accept, of at most 254 characters. A regular
        /// expression timeout counts as invalid.
        /// </summary>
        public static bool IsValidHint(string? hint)
        {
            if (IsAbsent(hint))
                return true;

            if (hint!.Length > MaxHintLength)
                return false;

            try
            {
                return UserIdentityRules.IsValidEmail(hint);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        /// <summary>Absent, or exactly <see cref="SelectAccount"/>.</summary>
        public static bool IsValidPrompt(string? prompt) =>
            IsAbsent(prompt) || string.Equals(prompt, SelectAccount, StringComparison.Ordinal);
    }
}
