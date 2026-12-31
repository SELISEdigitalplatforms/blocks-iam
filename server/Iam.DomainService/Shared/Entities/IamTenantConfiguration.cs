using Blocks.Genesis.Entities.Iam;
using MongoDB.Bson.Serialization.Attributes;

namespace Iam.DomainService.Shared.Entities
{
    /// <summary>
    /// The tenant configuration as blocks-iam reads and writes it: the shared Genesis
    /// <see cref="TenantConfiguration"/> plus the settings only blocks-iam uses.
    /// </summary>
    /// <remarks>
    /// Same document as the Genesis entity (the <c>TenantConfiguration</c> field of <c>IdentityConfigurations</c>,
    /// or the old <c>TenantConfigurations</c> collection); <c>TenantConfigurationStore</c> always reads into this
    /// type. The Genesis entity ignores these extra elements, so other readers of the document are unaffected.
    /// </remarks>
    [BsonIgnoreExtraElements]
    public class IamTenantConfiguration : TenantConfiguration
    {
        /// <summary>
        /// Whether every new sign-up (email or SSO first login) joins <see cref="SignupAutoJoinOrganizationId"/>.
        /// Only takes effect while multi-org is on. A document written before this field existed reads as false,
        /// so no migration is needed.
        /// </summary>
        public bool IsSignupAutoJoinEnabled { get; set; }

        /// <summary>
        /// The organization new sign-ups join while <see cref="IsSignupAutoJoinEnabled"/> is on: <c>"default"</c> or
        /// an organization ItemId. Kept when auto-join is switched off. Never exposed on the anonymous config read.
        /// </summary>
        public string? SignupAutoJoinOrganizationId { get; set; }

        /// <summary>
        /// What a user whose organizations are all disabled (or missing) gets at sign-in while multi-org is on:
        /// <c>false</c> refuses the token with 403 <c>organization_disabled</c>; <c>true</c> issues a <c>"no-org"</c>
        /// token with no roles or permissions and <c>org_status = "disabled"</c>, so apps can show their own
        /// disabled state. Ignored while multi-org is off. A document written before this field existed reads as
        /// false, so no migration is needed. Only exposed on the admin config read.
        /// </summary>
        public bool AllowNoOrgSignInForDisabledOrganizations { get; set; }

        /// <summary>
        /// The tenant's own email rules for new accounts (allowed lists, only-these-domains). Null or empty lists mean
        /// no tenant rule. A document written before this field existed reads as null, so no migration is needed.
        /// Only exposed on the admin email-rules read.
        /// </summary>
        public TenantEmailRules? EmailRules { get; set; }

        /// <summary>
        /// Whether a new user may create an account with a code mailed to their email (<c>POST auth/otp/*</c>). Off by
        /// default: a document written before this field existed reads as false, so no migration is needed.
        /// </summary>
        public bool IsEmailOtpSignUpEnabled { get; set; }

        /// <summary>
        /// Whether an existing user may sign in with a code mailed to their email, from the app's own form. Off by
        /// default, like <see cref="IsEmailOtpSignUpEnabled"/>. Saved through <c>POST iam/login-policy</c> as
        /// <c>allowEmailOtp</c>.
        /// </summary>
        public bool IsEmailOtpSignInEnabled { get; set; }
    }

    /// <summary>
    /// The tenant's email rules, checked before the global block lists (see <c>EmailSignupPolicy</c>). Every entry is
    /// stored in the form <c>EmailDomainRules</c> compares: domains lower-case punycode, addresses canonical.
    /// </summary>
    [BsonIgnoreExtraElements]
    public class TenantEmailRules
    {
        /// <summary>Domains this tenant accepts even when the global soft block lists them. Sub-domains match too.</summary>
        public List<string> AllowedEmailDomains { get; set; } = [];

        /// <summary>Addresses this tenant accepts even when the soft block or <see cref="OnlyEmailDomains"/> would refuse them.</summary>
        public List<string> AllowedEmails { get; set; } = [];

        /// <summary>When not empty, only these domains (and their sub-domains) may join this tenant.</summary>
        public List<string> OnlyEmailDomains { get; set; } = [];
    }
}
