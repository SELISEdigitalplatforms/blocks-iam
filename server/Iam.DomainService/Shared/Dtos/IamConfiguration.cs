using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Iam.DomainService.Dtos
{
    [BsonIgnoreExtraElements]
    public class IamConfiguration
    {
        [BsonId]
        public ObjectId ItemId { get; set; }
        public string AccountActivationPath { get; set; } = string.Empty;
        public string AccountVerificationPath { get; set; } = string.Empty;
        public string RecoverAccountPath { get; set; } = string.Empty;
        public bool IsOidcEnabled { get; set; } = false;
        public string AccountActionBaseUrl { get; set; } = string.Empty;
        public bool UseAccountActionBaseUrlAsDefault { get; set; } = true;
        public int ActivationUrlLifetimeInMinutes { get; set; } = 60 * 24;
        public int RecoverAccountUrlLifetimeInMinutes { get; set; } = 10;
        public bool LogoutOnPasswordChange { get; set; } = true;
        public string PasswordStrengthCheckerRegex { get; set; } = string.Empty;

        /// <summary>Short plain-text explanation of the password rule. Empty means no message written.</summary>
        public string PasswordStrengthCheckerMessage { get; set; } = string.Empty;

        /// <summary>
        /// Mirrors IdentityConfiguration's structured PasswordPolicy* fields -- both types are
        /// views over the same configuration document. When true, this is the sole authority
        /// for password strength enforcement; any stored PasswordStrengthCheckerRegex is not
        /// additionally applied.
        /// </summary>
        public int PasswordPolicyMinLength { get; set; } = 8;
        public int PasswordPolicyMaxLength { get; set; } = 64;
        public bool PasswordPolicyRequireUppercase { get; set; } = false;
        public bool PasswordPolicyRequireLowercase { get; set; } = false;
        public bool PasswordPolicyRequireNumbers { get; set; } = false;
        public bool PasswordPolicyRequireSpecialChars { get; set; } = false;

        /// <summary>Short admin-written message the structured flags don't capture. Empty means unset.</summary>
        public string PasswordPolicyMessage { get; set; } = string.Empty;

        /// <summary>
        /// Mirrors IdentityConfiguration.CollectPasswordOnActivation. Both types are views over
        /// the same configuration document, so the flag is kept readable from this side too.
        /// </summary>
        public bool CollectPasswordOnActivation { get; set; } = true;

        /// <summary>
        /// Project default language (for example "de-CH"). New users created without a language get it,
        /// and the mail service uses it when no template exists in the requested language. Null means
        /// not set: "en-US" applies. The genesis IdentityConfiguration does not map this field, so IAM
        /// reads it through this view and writes it with its own $set.
        /// </summary>
        public string? DefaultLanguage { get; set; }

        /// <summary>
        /// Whether a hosted SSO sign-in that finds no account asks the person before one is created
        /// ("No account for this email yet"). Null means never saved, which is treated as false (create automatically).
        /// Only sign-ins started from the log in page are asked; the sign-up page never is. Like
        /// <see cref="DefaultLanguage"/>, the genesis IdentityConfiguration does not map it, so IAM
        /// reads it through this view and writes it with its own $set.
        /// </summary>
        public bool? ConfirmSsoSignUp { get; set; }

        /// <summary>
        /// "Ask for the email first on the IAM login page": the login page asks for the email before the
        /// password and sends people of a mapped domain straight to their company sign-in. It takes effect
        /// only while <see cref="IsOidcEnabled"/> is on. Null means never saved, which is treated as off.
        /// Not mapped by the genesis IdentityConfiguration; read through this view and written with its own $set.
        /// </summary>
        public bool? EmailFirstSignIn { get; set; }
    }
}
