namespace Authentication.DomainService.OAuth
{
    public sealed class SocialCallbackResult
    {
        public IExternalUserData ExternalUserData { get; set; } = new BYOSsoUserData();
        public string? AccessToken { get; set; }
        public string? IdToken { get; set; }
        public string? RefreshToken { get; set; }

        /// <summary>
        /// Set when the provider answered but its identity could not be trusted (see <see cref="ExternalIdentityErrors"/>).
        /// Callers report it as it is instead of the generic "no email" answer an empty user would otherwise get.
        /// </summary>
        public string? ErrorCode { get; set; }

        public string? ErrorDescription { get; set; }
    }

    /// <summary>Error codes for sign-ins whose provider identity is verified and linked (Microsoft today).</summary>
    public static class ExternalIdentityErrors
    {
        public const string MicrosoftTokenInvalid = "microsoft_token_invalid";
        public const string MicrosoftTokenInvalidMessage =
            "Microsoft's sign-in answer could not be verified. Try again, or use a different sign-in method.";

        public const string MicrosoftDirectoryNotAllowed = "microsoft_directory_not_allowed";
        public const string MicrosoftDirectoryNotAllowedMessage =
            "This Microsoft account belongs to a directory that cannot sign in here. Use a different account.";

        public const string AccountLinkRequired = "account_link_required";
        public const string AccountLinkRequiredMessage =
            "This email already has an account. Sign in with your password, or use the hosted login to connect Microsoft.";

        // Same error code (apps keep working); the text says why an app's own form refused.
        public const string AccountConnectedToOtherIdentityMessage =
            "This account is already connected to a different Microsoft account. Sign in with that Microsoft account, or ask your administrator for help.";

        public const string EmailDomainNotVerifiedMessage =
            "Microsoft could not confirm that this email belongs to your organization, so it cannot sign in to this account here. Ask your administrator for help.";

        public const string IdentityLinkedElsewhere = "identity_linked_to_another_account";
        public const string IdentityLinkedElsewhereMessage =
            "This Microsoft account is already connected to a different account.";
    }
}
