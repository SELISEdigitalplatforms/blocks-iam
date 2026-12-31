using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;

namespace Iam.DomainService.Users.ResponseModel
{
    public class GetLoginPolicyResponse : BaseResponse
    {
        public LoginPolicyModel LoginPolicy { get; set; } = new();
    }

    /// <summary>
    /// The tenant's sign-in policy as <c>GET iam/login-policy</c> returns it: the four switches of the shared
    /// <see cref="TenantLoginPolicy"/>, unchanged, plus <see cref="AllowEmailOtp"/>.
    /// </summary>
    public class LoginPolicyModel
    {
        public bool AllowEmbedded { get; set; } = true;
        public bool AllowOidc { get; set; } = true;
        public bool AllowPassword { get; set; } = true;
        public bool AllowSocial { get; set; } = true;

        /// <summary>Email code (OTP) sign-in. Off until an admin turns it on.</summary>
        public bool AllowEmailOtp { get; set; }

        public static LoginPolicyModel From(TenantLoginPolicy? policy, bool allowEmailOtp)
        {
            var source = policy ?? new TenantLoginPolicy();
            return new LoginPolicyModel
            {
                AllowEmbedded = source.AllowEmbedded,
                AllowOidc = source.AllowOidc,
                AllowPassword = source.AllowPassword,
                AllowSocial = source.AllowSocial,
                AllowEmailOtp = allowEmailOtp
            };
        }
    }
}
