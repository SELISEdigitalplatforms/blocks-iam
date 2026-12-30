using Blocks.Genesis;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users.ResponseModel;

namespace Iam.DomainService.Users
{
    /// <summary>The tenant's email rule lists, as the admin screen reads them.</summary>
    public class GetTenantEmailRulesResponse : BaseResponse
    {
        public TenantEmailRules EmailRules { get; set; } = new();
    }

    public interface ITenantEmailRulesService
    {
        /// <summary>The tenant's email rules; three empty lists when it never saved any.</summary>
        Task<GetTenantEmailRulesResponse> GetAsync();

        /// <summary>
        /// Replaces the tenant's email rules. Every entry is checked and stored in compare form; one bad entry refuses
        /// the whole save and names it, so nothing is half applied.
        /// </summary>
        Task<BaseResponse> SaveAsync(TenantEmailRules request);
    }

    public sealed class TenantEmailRulesService : ITenantEmailRulesService
    {
        public const int MaxEntriesPerList = 500;
        public const string InvalidEntryError = "email_rule_invalid_entry";
        public const string TooManyEntriesError = "email_rule_too_many_entries";
        public const string NotSavedError = "email_rule_not_saved";

        private readonly IIdentityAccessManagementRepository _repository;
        private readonly IAccessGrantService? _accessGrant;

        public TenantEmailRulesService(IIdentityAccessManagementRepository repository, IAccessGrantService? accessGrant = null)
        {
            _repository = repository;
            _accessGrant = accessGrant;
        }

        public async Task<GetTenantEmailRulesResponse> GetAsync() => new()
        {
            IsSuccess = true,
            EmailRules = await _repository.GetTenantEmailRulesAsync() ?? new TenantEmailRules()
        };

        public async Task<BaseResponse> SaveAsync(TenantEmailRules request)
        {
            // Tenant-wide, like the sign-up settings and the login policy, so it belongs to the system user.
            if (!await _accessGrant.AuthorizeSystemOnlyIfWiredAsync("email-rules"))
            {
                return new BaseResponse { IsSuccess = false, Errors = AccessGrantErrors.Create() };
            }

            var errors = new Dictionary<string, string>();
            var rules = new TenantEmailRules
            {
                AllowedEmailDomains = Clean(request.AllowedEmailDomains, nameof(TenantEmailRules.AllowedEmailDomains), EmailDomainRules.NormalizeDomain, errors),
                AllowedEmails = Clean(request.AllowedEmails, nameof(TenantEmailRules.AllowedEmails), EmailDomainRules.CanonicalAddress, errors),
                OnlyEmailDomains = Clean(request.OnlyEmailDomains, nameof(TenantEmailRules.OnlyEmailDomains), EmailDomainRules.NormalizeDomain, errors)
            };
            if (errors.Count > 0)
            {
                return new BaseResponse { IsSuccess = false, Errors = errors };
            }

            if (!await _repository.SaveTenantEmailRulesAsync(rules, BlocksContext.GetContext()?.UserId))
            {
                return new BaseResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string> { { NotSavedError, "The email rules could not be saved." } }
                };
            }

            return new BaseResponse { IsSuccess = true };
        }

        /// <summary>The entries in compare form, sorted and without duplicates; a bad entry or too many go into errors.</summary>
        private static List<string> Clean(List<string>? entries, string listName, Func<string?, string?> normalize, Dictionary<string, string> errors)
        {
            var list = entries ?? [];
            var invalid = list.Where(e => normalize(e) is null).ToList();
            if (invalid.Count > 0)
            {
                errors[$"{InvalidEntryError}:{listName}"] = $"Not a valid entry in {listName}: {string.Join(", ", invalid.Take(10))}";
            }

            var clean = list.Select(normalize).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (clean.Count > MaxEntriesPerList)
            {
                errors[$"{TooManyEntriesError}:{listName}"] = $"{listName} can hold at most {MaxEntriesPerList} entries.";
            }

            return clean;
        }
    }
}
