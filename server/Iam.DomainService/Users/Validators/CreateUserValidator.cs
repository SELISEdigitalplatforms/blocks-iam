using Blocks.Genesis;
using FluentValidation;
using Iam.DomainService.Configurations;
using Iam.DomainService.Resources;

namespace Iam.DomainService.Users
{
    public class CreateUserValidator : AbstractValidator<CreateUserRequest>
    {
        private readonly IUserRepository _userRepository;
        private readonly IIamConfigurationRepository _configurationRepository;
        private readonly IResourceRepository _resourceRepository;
        private readonly IEmailSignupPolicy _emailPolicy;

        public CreateUserValidator(
            IUserRepository userRepository,
            IIamConfigurationRepository configurationRepository,
            IResourceRepository resourceRepository,
            IEmailSignupPolicy emailPolicy)
        {
            _userRepository = userRepository;
            _configurationRepository = configurationRepository;
            _resourceRepository = resourceRepository;
            _emailPolicy = emailPolicy;

            RuleFor(u => u.FirstName).MaximumLength(150).WithMessage("Maximum character limit 150 exceeded").When(u => !string.IsNullOrWhiteSpace(u.FirstName));
            RuleFor(u => u.LastName).MaximumLength(150).WithMessage("Maximum character limit 150 exceeded").When(u => !string.IsNullOrWhiteSpace(u.LastName));
            RuleFor(u => u.UserName)
               .Cascade(CascadeMode.Stop)
               .Length(4, 100)
               .WithMessage("User name must be within 4 to 40 characters in length")
               .MustAsync(NotAnExistingUser)
               .WithMessage("User name already exists")
               .When(u => !string.IsNullOrWhiteSpace(u.UserName));
            RuleFor(u => u.Password)
                .Cascade(CascadeMode.Stop)
                .MustAsync(BeAStrongPassword)
                .WithMessage("Does not meet project's password requirements")
                .MustAsync(CheckBlackListPassword).WithMessage("This password can not be used.")
                .When(u => !string.IsNullOrWhiteSpace(u.Password));

            // No uniqueness rule here on purpose. An email that already has an account is not an
            // error: UserManagementMutationService grants the requested organization to that
            // account instead of writing a second one. A validator can only reject, so the
            // decision has to live where the merge can happen.
            RuleFor(u => u.Email)
                .Cascade(CascadeMode.Stop)
                .NotEmpty()
                .NotNull()
                .WithMessage("Email require")
                .Must(BeAValidEmail)
                .WithMessage("Email invalid")
                .CustomAsync(BeAnAllowedEmail);
            RuleFor(u => u.PhoneNumber)
                .Must(BeStartedWithPlusCharacter)
                .WithMessage("Phone number must start with a plus (+) character. E.g: +88017********")
                .MaximumLength(20).WithMessage("Maximum character limit 20 exceeded")
                .When(u => !string.IsNullOrWhiteSpace(u.PhoneNumber));
            RuleFor(u => u.UserPassType)
                .NotEmpty()
                .NotNull()
                .IsInEnum();
            RuleFor(u => u.UserMfaType)
                .NotEmpty()
                .NotNull()
                .IsInEnum()
                .When(x => x.MfaEnabled);
            RuleFor(u => u.UserCreationType)
                .NotEmpty()
                .NotNull()
                .IsInEnum();
            RuleFor(u => u.OrganizationId)
                .Cascade(CascadeMode.Stop)
                .NotEmpty()
                .NotNull()
                .WithMessage("Organization id is required when multi organization is enabled")
                .MustAsync(BeAnExistingOrganization)
                .WithMessage("Organization does not exist")
                .WhenAsync(async (_, cancellationToken) => await IsMultiOrgEnabledAsync(cancellationToken));
        }

        private async Task<bool> IsMultiOrgEnabledAsync(CancellationToken cancellationToken)
        {
            var tenantConfig = await _resourceRepository.GetTenantConfigurationAsync();
            return tenantConfig?.IsMultiOrgEnabled ?? false;
        }

        private async Task<bool> BeAnExistingOrganization(string? organizationId, CancellationToken cancellationToken)
        {
            if (organizationId == "default")
            {
                return true;
            }

            var organization = await _resourceRepository.GetOrganizationById(organizationId);
            return organization != null;
        }

        private async Task<bool> NotAnExistingUser(CreateUserRequest model, string userName, CancellationToken cancellationToken)
        {
            var organizationId = ResolveOrganizationId(model);
            var user = await _userRepository.GetUserByUserNameOrgIdAsync(userName, organizationId);

            return user == null;
        }

        private async Task<bool> BeAStrongPassword(string password, CancellationToken cancellationToken)
        {
            var config = await _configurationRepository.GetConfigurationAsync();

            return PasswordStrengthEvaluator.IsStrongPassword(config, password);
        }

        private async Task<bool> CheckBlackListPassword(string password, CancellationToken cancellationToken)
        {
            // No tenant is read: the blacklist is global, so the check must run even on paths that
            // have no tenant context rather than treating the password as safe.
            var isExist = await _userRepository.CheckPasswordBlackListedAsync(password);
            return !isExist;
        }

        // The tenant's email rules and the global block lists; the message says which side refused.
        private async Task BeAnAllowedEmail(string email, ValidationContext<CreateUserRequest> context, CancellationToken cancellationToken)
        {
            var decision = await _emailPolicy.CheckAsync(email, EmailCheckScope.Full, cancellationToken);
            if (!decision.IsAllowed)
            {
                context.AddFailure(nameof(CreateUserRequest.Email), decision.Message!);
            }
        }

        private static bool BeAValidEmail(string email) => UserIdentityRules.IsValidEmail(email);

        private static string ResolveOrganizationId(CreateUserRequest model)
        {
            if (!string.IsNullOrWhiteSpace(model.OrganizationId))
            {
                return model.OrganizationId;
            }

            var orgIdFromRoles = model.Roles.FirstOrDefault(key => !string.IsNullOrWhiteSpace(key));
            if (!string.IsNullOrWhiteSpace(orgIdFromRoles))
            {
                return orgIdFromRoles;
            }

            var orgIdFromPermissions = model.Permissions.FirstOrDefault(key => !string.IsNullOrWhiteSpace(key));
            if (!string.IsNullOrWhiteSpace(orgIdFromPermissions))
            {
                return orgIdFromPermissions;
            }

            return "default";
        }

        private static bool BeStartedWithPlusCharacter(string phoneNumber)
        {
            var startedWithPlusCharacter = phoneNumber.StartsWith("+", StringComparison.InvariantCultureIgnoreCase);

            return startedWithPlusCharacter;
        }
    }
}
