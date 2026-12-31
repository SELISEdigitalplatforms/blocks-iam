namespace Authentication.DomainService.OAuth
{
    public static class GrantTypes
    {
        public const string RefreshToken = "refresh_token";
        public const string Password = "password";
        public const string MfaCode = "mfa_code";
        public const string Social = "social";

        /// <summary>
        /// Internal label for an embedded signup-link redemption. It is never accepted by the
        /// public token endpoint -- nothing dispatches on it -- and exists so the token and
        /// its refresh record say how the session was actually established.
        /// </summary>
        public const string SignupLink = "signup_link";

        /// <summary>
        /// Internal label for a sign-in proven by an emailed code (<c>POST auth/otp/verify</c>). Never accepted by
        /// the public token endpoint and never listed in <c>allowedGrantTypes</c>. Not MFA-exempt: a user with a second
        /// factor still has to give it.
        /// </summary>
        public const string EmailOtp = "email_otp";
        public const string AuthCode = "authorization_code";
        public const string BiometricAuthorization = "biometric_authorization";
        public const string ClientCredential = "client_credentials";
        public const string SwitchOrganization = "switch_organization";
        public const string SsoConsentCode = "sso_consent";
        public const string ImpersonationCloud = "impersonation_cloud";
        public const string DeviceCode = "urn:ietf:params:oauth:grant-type:device_code";

        /// <summary>
        /// RFC 8693. Used by background workers to redeem a delegation grant for a short-lived
        /// access token carrying the originating user's context.
        /// </summary>
        public const string TokenExchange = "urn:ietf:params:oauth:grant-type:token-exchange";
    }
}
