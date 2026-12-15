namespace Authentication.DomainService.Authentication.RequestModel
{
    public sealed class UpdateAuthenticationConfigurationRequest
    {
        public string ItemId { get; set; }

        public int RefreshTokenValidForNumberMinutes { get; set; }

        public int AbsoluteRefreshTokenValidForNumberMinutes { get; set; }

        public int AccessTokenValidForNumberMinutes { get; set; }

        public int RememberMeRefreshTokenValidForNumberMinutes { get; set; }

        public int GetNumberOfWrongAttemptsToLockTheAccount { get; set; }

        public int AccountLockDurationInMinutes { get; set; }

        public string PublicCertificatePath { get; set; }

        public string AccountActivationPath { get; set; }

        public string AccountVerificationPath { get; set; }

        public string RecoverAccountPath { get; set; }

        public bool? IsOidcEnabled { get; set; }

        public string AccountActionBaseUrl { get; set; }

        public bool? UseAccountActionBaseUrlAsDefault { get; set; }

        public int ActivationUrlLifetimeInMinutes { get; set; }

        public int RecoverAccountUrlLifetimeInMinutes { get; set; }

        public bool? LogoutOnPasswordChange { get; set; }

        public string? PasswordStrengthCheckerRegex { get; set; }

        /// <summary>Short plain-text explanation of the password rule. Empty means no message written.</summary>
        public string PasswordStrengthCheckerMessage { get; set; } = string.Empty;

        public int PasswordPolicyMinLength { get; set; }

        public int PasswordPolicyMaxLength { get; set; }

        public bool? PasswordPolicyRequireUppercase { get; set; }

        public bool? PasswordPolicyRequireLowercase { get; set; }

        public bool? PasswordPolicyRequireNumbers { get; set; }

        public bool? PasswordPolicyRequireSpecialChars { get; set; }

        /// <summary>Short plain-text explanation of the password rule. Empty means no message written.</summary>
        public string PasswordPolicyMessage { get; set; } = string.Empty;

        public bool? CollectPasswordOnActivation { get; set; }

        /// <summary>
        /// Project default language, for example "de-CH". Null or blank keeps the stored value.
        /// </summary>
        public string? DefaultLanguage { get; set; }

        /// <summary>
        /// Whether a hosted SSO sign-in that finds no account asks before creating one. Null keeps the
        /// stored value. An unset value allows automatic creation.
        /// </summary>
        public bool? ConfirmSsoSignUp { get; set; }

        /// <summary>
        /// "Ask for the email first on the IAM login page". Null keeps the stored value; never saved reads as false.
        /// </summary>
        public bool? EmailFirstSignIn { get; set; }
    }
}