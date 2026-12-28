using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Entities;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Users.ResponseModel;
using Blocks.Genesis.Entities.Iam;

namespace Iam.DomainService.Accounts
{
    public interface IAccountService
    {
        Task<BaseAccountResponse> ActivateAccountAsync(ActivateUserRequest activateUserRequest);
        Task<BaseAccountResponse> SignupAccountAsync(SignupUserRequest signupUserRequest);
        Task<BaseAccountResponse> RecoverAccountAsync(RecoveryUserRequest recoveryRequest);
        Task<BaseAccountResponse> ResetAccountPasswordAsync(ResetPasswordRequest resetPasswordRequest);
        Task<BaseAccountResponse> ChangePasswordAsync(ChangePasswordRequest changePasswordRequest);
        Task<BaseAccountResponse> ResendActivationAsync(ResendActivationRequest resendActivationRequest);
        Task<ActivationCodeValidationResponse> ValidateAccountActivationCodeAsync(ValidateActivationCodeRequest validateActivationCodeRequest);
        Task<SaveSignUpSettingResponse> SaveSignUpSettingAsync(SaveSignUpSettingRequest request);
        Task<Dictionary<string, object>> GetSignUpSettingAsync();
        Task<BaseAccountResponse> UnlockAccountAsync(string userId); // Admin method to unlock a locked account
        /// <summary>
        /// Announces a lock that this request applied: <c>UserLocked</c> at once; the rate-limited mail and
        /// in-app notice afterwards, off the request path.
        /// </summary>
        Task NotifyAccountLockedAsync(User lockedUser, AccountLockNotice notice);
        Task<BaseAccountResponse> ActivateAndLinkSocialIdentityAsync(ActivateAndLinkSocialIdentityRequest request);
        /// <summary>Issues a reset code and queues the reset mail; true only when the mail was queued.</summary>
        Task<bool> ProcessRecoverAccountAsync(User user, string emailPurpose, string? clientId = null, string? redirectUri = null);
    }
}

namespace Iam.DomainService.Accounts
{
    /// <summary>What the lock notice says about the lock; the device and IP come from the locking request.</summary>
    public sealed record AccountLockNotice(string Reason, string DeviceInformation, string IpAddress)
    {
        /// <summary><c>UserLocked</c> reason for locks after wrong passwords.</summary>
        public const string FailedLogins = "failed_logins";

        /// <summary><c>UserLocked</c> reason for locks after wrong MFA codes.</summary>
        public const string FailedMfa = "failed_mfa";
    }
}
