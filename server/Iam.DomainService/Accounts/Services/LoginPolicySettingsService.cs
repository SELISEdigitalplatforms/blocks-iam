using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Services;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Users.ResponseModel;

namespace Iam.DomainService.Accounts
{
    public interface ILoginPolicySettingsService
    {
        /// <summary>The tenant's sign-in policy; everything on when it never saved one.</summary>
        Task<GetLoginPolicyResponse> GetAsync();

        /// <summary>Saves the tenant's sign-in policy. Refuses a policy that would let nobody sign in.</summary>
        Task<BaseResponse> SaveAsync(TenantLoginPolicy request);

        /// <summary>
        /// As <see cref="SaveAsync(TenantLoginPolicy)"/>, plus the email code sign-in switch when it is sent (null keeps
        /// the stored value). The switch does not count towards "one method must stay on".
        /// </summary>
        Task<BaseResponse> SaveAsync(SaveLoginPolicyRequest request);
    }

    public sealed class LoginPolicySettingsService : ILoginPolicySettingsService
    {
        public const string LocksEveryoneError = "login_policy_locks_everyone";

        private readonly IIdentityAccessManagementRepository _repository;
        private readonly IAccessGrantService? _accessGrant;

        public LoginPolicySettingsService(IIdentityAccessManagementRepository repository, IAccessGrantService? accessGrant = null)
        {
            _repository = repository;
            _accessGrant = accessGrant;
        }

        public async Task<GetLoginPolicyResponse> GetAsync()
        {
            var configuration = await _repository.GetTenantConfigurationAsync();
            return new GetLoginPolicyResponse
            {
                IsSuccess = true,
                LoginPolicy = LoginPolicyModel.From(configuration?.LoginPolicy, configuration?.IsEmailOtpSignInEnabled ?? false)
            };
        }

        public Task<BaseResponse> SaveAsync(TenantLoginPolicy request) => SaveAsync(request, emailOtpSignIn: null);

        public Task<BaseResponse> SaveAsync(SaveLoginPolicyRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return SaveAsync(request.ToTenantLoginPolicy(), request.AllowEmailOtp);
        }

        private async Task<BaseResponse> SaveAsync(TenantLoginPolicy request, bool? emailOtpSignIn)
        {
            // Tenant-wide, like the signup settings next to it, so it belongs to the system user.
            if (!await _accessGrant.AuthorizeSystemOnlyIfWiredAsync("login-policy"))
            {
                return new BaseResponse { IsSuccess = false, Errors = AccessGrantErrors.Create() };
            }

            if (!request.AllowsAnySignIn())
            {
                return new BaseResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { LocksEveryoneError, "At least one place (embedded or OIDC) and one method (password or social) must stay on." }
                    }
                };
            }

            var policy = new TenantLoginPolicy
            {
                AllowEmbedded = request.AllowEmbedded,
                AllowOidc = request.AllowOidc,
                AllowPassword = request.AllowPassword,
                AllowSocial = request.AllowSocial
            };

            var updatedBy = BlocksContext.GetContext()?.UserId;
            if (emailOtpSignIn.HasValue)
            {
                await _repository.SaveLoginPolicyAsync(policy, emailOtpSignIn.Value, updatedBy);
            }
            else
            {
                await _repository.SaveLoginPolicyAsync(policy, updatedBy);
            }
            return new BaseResponse { IsSuccess = true };
        }
    }
}
