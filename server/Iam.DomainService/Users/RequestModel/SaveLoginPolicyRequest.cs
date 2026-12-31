using Blocks.Genesis.Entities.Iam;

namespace Iam.DomainService.Users.RequestModel
{
    /// <summary>
    /// The body of <c>POST iam/login-policy</c>: the four switches of the shared <see cref="TenantLoginPolicy"/>, with
    /// the same defaults (on), plus the IAM-only email code sign-in switch.
    /// </summary>
    public class SaveLoginPolicyRequest
    {
        public bool AllowEmbedded { get; set; } = true;
        public bool AllowOidc { get; set; } = true;
        public bool AllowPassword { get; set; } = true;
        public bool AllowSocial { get; set; } = true;

        /// <summary>
        /// Email code (OTP) sign-in, stored as <c>IsEmailOtpSignInEnabled</c>. Omitted or null keeps the stored value.
        /// It never counts as the method that must stay on: the hosted login page does not offer it.
        /// </summary>
        public bool? AllowEmailOtp { get; set; }

        public TenantLoginPolicy ToTenantLoginPolicy() => new()
        {
            AllowEmbedded = AllowEmbedded,
            AllowOidc = AllowOidc,
            AllowPassword = AllowPassword,
            AllowSocial = AllowSocial
        };
    }
}
