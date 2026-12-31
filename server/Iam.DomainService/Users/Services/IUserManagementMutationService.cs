using Blocks.Genesis;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users.RequestModel;
using Blocks.Genesis.Entities.Iam;

namespace Iam.DomainService.Users
{
    public interface IUserManagementMutationService
    {
        Task<BaseMutationResponse> CreateUserAsync(CreateUserRequest command);

        /// <summary>
        /// users/create, the admin endpoint. As <see cref="CreateUserAsync"/>, except that an email
        /// whose account already belongs to the organization is refused (<c>user_already_member</c>)
        /// instead of having its roles replaced: changing a member's roles is users/access, under its
        /// own permission. An existing account that is not yet a member is still added. Every role and permission
        /// sent must exist in the organization.
        /// </summary>
        Task<BaseMutationResponse> CreateUserByAdminAsync(CreateUserRequest command);

        /// <summary>
        /// Sign-up only: creates a new account that belongs to no organization (empty <c>OrganizationIds</c>,
        /// <c>Roles</c> and <c>Permissions</c>), so its tokens carry <c>"no-org"</c>. Ignores any organization, roles
        /// or permissions on <paramref name="command"/>. Called only by <c>AccountService.SignupAccountAsync</c>;
        /// admin creation, gRPC and queue consumers go through <see cref="CreateUserAsync"/>, which cannot produce
        /// this shape.
        /// </summary>
        Task<BaseMutationResponse> CreateSignupUserWithoutOrganizationAsync(CreateUserRequest command);
        User MapUser(CreateUserRequest command);

        /// <summary>
        /// Tells the tenant a self-signup finished (<c>iam.user.signed_up</c>). Call once, only after the new
        /// user was saved. <paramref name="method"/> is one of <c>IamActionNames.SignupMethods</c>. Never throws.
        /// </summary>
        Task PublishUserSignedUpAsync(User user, string method);

        /// <summary>
        /// For a self-signup that wrote the user directly (email code sign-up): the user-created action, with the
        /// roles and permissions of the user's organization, then <see cref="PublishUserSignedUpAsync"/>. Call once,
        /// only after the new user was saved.
        /// </summary>
        Task PublishSelfSignupCreatedAsync(User user, string method);
        Task<BaseMutationResponse> UpdateUserAsync(UpdateUserRequest command);

        Task<BaseMutationResponse> UpdateMyAccountAsync(UpdateMyAccountRequest command);
        Task ExecuteUserMutationCommandAsync(UserMutationEvent command);
        Task<bool> CreateUserByEmailAsync(CreateUserByEmailEvent @event);
        Task<BaseMutationResponse> CreateUserFromSsoAsync(CreateUserViaSsoRequest command);
        Task ExecuteUserMutationViaSsoCommandAsync(CreateUserViaSsoEvent command);
        Task<bool> ProcessCreateUserByEmailAfterActionAsync(CreateUserByEmailEvent @event, string userId);
        Task<BaseResponse> DeactivateUserAsync(DeactivateUserRequest request);
        Task<BaseMutationResponse> ActivateUserAsync(ActivateUserByAdminRequest request);
        Task<BaseMutationResponse> ActivateAndLinkSocialIdentityAsync(ActivateAndLinkSocialIdentityRequest request);
        Task<BaseMutationResponse> UpdateUserAccessControlAsync(UpdateUserAccessControlRequest command);

        /// <summary>
        /// users/access, the admin endpoint. As <see cref="UpdateUserAccessControlAsync"/>, which the queue worker
        /// runs, except that a role or permission the user does not have yet must exist in the organization.
        /// </summary>
        Task<BaseMutationResponse> UpdateUserAccessControlByAdminAsync(UpdateUserAccessControlRequest command);
        Task<BaseMutationResponse> RevokeUserAccessControlAsync(RevokeUserAccessControlRequest command);

        /// <summary>
        /// Dry-run a bulk role delta: resolve the target and report how many users would change,
        /// writing nothing. The only safety gate before <see cref="SubmitBulkRoleChangeAsync"/>.
        /// </summary>
        Task<BulkRoleChangePreviewResponse> PreviewBulkRoleChangeAsync(BulkRoleChangeRequest command);

        /// <summary>
        /// Validate, resolve and queue a bulk role delta. Returns as soon as the work is on the
        /// queue -- nothing is written in the request path.
        /// </summary>
        Task<BulkRoleChangeSubmitResponse> SubmitBulkRoleChangeAsync(BulkRoleChangeRequest command);

        /// <summary>
        /// Apply one queued chunk. Called by the worker consumer only; per-user failures are logged
        /// and swallowed so one bad id cannot cause the whole chunk to be redelivered.
        /// </summary>
        Task ApplyBulkRoleChangeAsync(BulkUserRoleChangeEvent command);

        /// <summary>
        /// The user created action users/create publishes for a new account, for an account the batch upsert
        /// inserted, with the roles and permissions of <paramref name="organizationId"/>. The batch writes the
        /// account's timeline entry itself, in bulk, and sends no create <see cref="UserMutationEvent"/>: its only
        /// effect without the activation mail is that entry, and batch mails go through the job's mail phase.
        /// </summary>
        Task PublishBatchUserCreatedActionAsync(User user, string organizationId);
        Task<TenantConfiguration> GetTenantConfigurationAsync();
    }
}
