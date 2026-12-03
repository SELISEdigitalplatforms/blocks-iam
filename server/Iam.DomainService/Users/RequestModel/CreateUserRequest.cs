using Iam.DomainService.Entities;
using Blocks.Genesis.Entities.Iam;

namespace Iam.DomainService.Users
{
    public class CreateUserRequest
    {
        public string? UserId { get; set; }
        /// <summary>Null or blank: the project default language (IdentityConfigurations.DefaultLanguage), else "en-US".</summary>
        public string? Language { get; set; }
        public List<string>? Tags { get; set; }
        public string Email { get; set; }
        public string? UserName { get; set; }
        public string? PhoneNumber { get; set; }
        public string? Password { get; set; }
        public string? Salutation { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? MailPurpose { get; set; }
        public UserPassType UserPassType { get; set; } = UserPassType.Password;
        public UserCreationType UserCreationType { get; set; } = UserCreationType.Portal;
        public UserVerifiedType VerifiedType { get; set; } = UserVerifiedType.Email;
        public string? Platform { get; set; }
        public string? ProfileImageUrl { get; set; }
        public string? ProfileImageId { get; set; }
        public UserMfaType UserMfaType { get; set; } = UserMfaType.TOTP;
        public bool MfaEnabled { get; set; }
        public List<UserLogInType> AllowedLogInType { get; set; } = new List<UserLogInType> { UserLogInType.Password };
        public List<string> Roles { get; set; } = new();
        public List<string> Permissions { get; set; } = new();
        public string? OrganizationId { get; set; } = "default";
        public Dictionary<string, object> Attributes { get; set; } = new Dictionary<string, object>(); // For any additional info that doesn't fit into existing properties

        // OIDC context of the originating application, forwarded onto the user-mutation
        // event so the activation email can link back to it. Not persisted on the user.
        public string? ClientId { get; set; }
        public string? RedirectUri { get; set; }

        // Only consulted when the email already has an account and is granted the organization
        // instead. A brand-new account's activation mail is governed by SendMail.
        public bool NotifyUser { get; set; } = true;

        // Only consulted when a brand-new account is created. False suppresses the activation mail.
        // The account is still created and can be sent one later through resend-activation.
        public bool SendMail { get; set; } = true;

        // Set only by IAM's own self-signup code, never read from a request body: it makes a
        // brand-new account also send iam.user.signed_up. Admin creation leaves it false.
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsSelfSignup { get; set; }
    }

}
