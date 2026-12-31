using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Actions;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Utilities;
using Microsoft.Extensions.Logging;

namespace Iam.DomainService.Accounts
{
    /// <summary>What an email code (OTP) sign-in may do with the account behind a proven email.</summary>
    public enum EmailOtpAccountKind
    {
        /// <summary>No account has this email.</summary>
        None = 0,

        /// <summary>Active, verified and not blocked or locked: it may sign in.</summary>
        Usable = 1,

        /// <summary>Created and never activated. A proven email may activate it.</summary>
        Pending = 2,

        /// <summary>A lock from failed attempts is still running.</summary>
        Locked = 3,

        /// <summary>Blocked by an administrator, or inactive for any other reason than a pending activation.</summary>
        NotAllowed = 4
    }

    /// <summary>
    /// The account side of email code sign-up and sign-in: classifying the account behind a proven email, activating a
    /// pending one and creating a new one. Only ever called after the code was verified.
    /// </summary>
    public interface IEmailOtpAccountService
    {
        /// <summary>The account with this normalized email, or null.</summary>
        Task<User?> FindByEmailAsync(string normalizedEmail);

        /// <summary>
        /// Activates a pending account the way the activation email would: active, verified, email verified now, any
        /// stored password cleared, every activation key retired. Organizations, roles and permissions are kept.
        /// </summary>
        Task<bool> ActivatePendingAsync(User user);

        /// <summary>
        /// Creates an active, verified user without a password in <paramref name="organizationId"/> (null: no
        /// organization), with the project's sign-up roles and permissions and <paramref name="language"/>. Publishes
        /// the user-created and signed-up actions once (method <c>email</c>). Sends no mail. Null when the user could
        /// not be saved.
        /// </summary>
        Task<User?> CreateVerifiedUserAsync(
            string normalizedEmail,
            TenantConfiguration tenantConfiguration,
            string? organizationId,
            string? language);
    }

    public sealed class EmailOtpAccountService : IEmailOtpAccountService
    {
        /// <summary>The activity source and the status reason a code-proven email leaves behind.</summary>
        public const string Source = "email-otp";

        private readonly IIdentityAccessManagementRepository _repository;
        private readonly IUserRepository _users;
        private readonly IUserManagementMutationService _mutations;
        private readonly ICacheClient _cacheClient;
        private readonly IUserActivityDispatcher _userActivity;
        private readonly ILogger<EmailOtpAccountService> _logger;

        public EmailOtpAccountService(
            IIdentityAccessManagementRepository repository,
            IUserRepository users,
            IUserManagementMutationService mutations,
            ICacheClient cacheClient,
            IUserActivityDispatcher userActivity,
            ILogger<EmailOtpAccountService> logger)
        {
            _repository = repository;
            _users = users;
            _mutations = mutations;
            _cacheClient = cacheClient;
            _userActivity = userActivity;
            _logger = logger;
        }

        /// <summary>
        /// The row of the account table that applies. Blocked comes before locked, so a blocked account never tells
        /// whether it is also locked.
        /// </summary>
        public static EmailOtpAccountKind Classify(User? user, DateTime nowUtc)
        {
            if (user == null)
            {
                return EmailOtpAccountKind.None;
            }

            if (AccountCodes.IsBlocked(user))
            {
                return EmailOtpAccountKind.NotAllowed;
            }

            if (user.LockoutUntilUtc.HasValue && user.LockoutUntilUtc.Value > nowUtc)
            {
                return EmailOtpAccountKind.Locked;
            }

            return UserAccountStates.Resolve(user.Active, user.Status, user.IsVerified) switch
            {
                UserAccountState.Active when user.IsVerified => EmailOtpAccountKind.Usable,
                UserAccountState.PendingVerification => EmailOtpAccountKind.Pending,
                _ => EmailOtpAccountKind.NotAllowed
            };
        }

        public async Task<User?> FindByEmailAsync(string normalizedEmail) =>
            await _repository.GetUserByEmailAsync(normalizedEmail);

        public async Task<bool> ActivatePendingAsync(User user)
        {
            ArgumentNullException.ThrowIfNull(user);

            var now = DateTime.UtcNow;
            user.Active = true;
            user.IsVerified = true;
            user.Status = UserLifecycleStatus.Active;
            user.StatusReason = "email_verified";
            user.VerifiedType = UserVerifiedType.Email;
            user.EmailVerifiedAtUtc ??= now;
            user.ActivatedAtUtc = now;
            user.ActivatedBy = user.ItemId;
            // The code proved the inbox, not a password someone typed at sign-up: that one is dropped.
            user.Password = string.Empty;
            user.LastUpdatedDate = now;
            user.LastUpdatedBy = user.ItemId;

            if (!await _repository.UpdateUserAsync(user))
            {
                _logger.LogWarning("Email code could not activate pending user {UserId}", user.ItemId);
                return false;
            }

            try
            {
                await AccountActivation.RetireActivationKeysAsync(_repository, _cacheClient, user.ItemId);
                await _userActivity.SendUserActivityAsync(AccountActivation.ActivatedEvent(user.ItemId, Source));
            }
            catch (Exception ex)
            {
                // The account is already active; the sign-in it is committed to goes on.
                _logger.LogWarning(ex, "Email code activated user {UserId} but could not retire its activation keys", user.ItemId);
            }

            return true;
        }

        public async Task<User?> CreateVerifiedUserAsync(
            string normalizedEmail,
            TenantConfiguration tenantConfiguration,
            string? organizationId,
            string? language)
        {
            ArgumentNullException.ThrowIfNull(tenantConfiguration);

            var user = _mutations.MapUser(new CreateUserRequest
            {
                Email = normalizedEmail,
                UserName = normalizedEmail,
                Language = language,
                // MapUser needs an organization key; a sign-up placed in no organization is emptied below.
                OrganizationId = organizationId ?? IdpConstants.DefaultOrganizationId,
                Roles = new List<string>(tenantConfiguration.DefaultRolesForNewUserOnSignUp ?? []),
                Permissions = new List<string>(tenantConfiguration.DefaultPermissionsForNewUserOnSignUp ?? []),
                Password = string.Empty,
                UserPassType = UserPassType.None,
                UserCreationType = UserCreationType.Portal,
                VerifiedType = UserVerifiedType.Email,
                MfaEnabled = false,
                UserMfaType = UserMfaType.None
            });

            if (organizationId == null)
            {
                user.OrganizationIds = new List<string>();
                user.Roles = new Dictionary<string, List<string>>();
                user.Permissions = new Dictionary<string, List<string>>();
            }

            var now = DateTime.UtcNow;
            user.Active = true;
            user.IsVerified = true;
            user.Status = UserLifecycleStatus.Active;
            user.StatusReason = "email_verified";
            user.EmailVerifiedAtUtc = now;
            user.ActivatedAtUtc = now;
            user.ActivatedBy = user.ItemId;
            user.Password = string.Empty;
            user.CreatedBy = user.ItemId;
            user.LastUpdatedBy = user.ItemId;

            if (!await _users.CreateUserAsync(user))
            {
                _logger.LogError("Email code sign-up could not save the user for {EmailFingerprint}", LogText.Fingerprint(normalizedEmail));
                return null;
            }

            await _mutations.PublishSelfSignupCreatedAsync(user, IamActionNames.SignupMethods.Email);
            return user;
        }
    }
}
