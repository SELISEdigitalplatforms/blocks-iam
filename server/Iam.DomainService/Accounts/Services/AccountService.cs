
#pragma warning disable CA1303

using Blocks.CaptchaDriver;
using Blocks.Genesis;
using FluentValidation;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Actions;
using Iam.DomainService.Utilities;
using Iam.DomainService.Dtos;
using Iam.DomainService.Notifications;
using Iam.DomainService.Entities;
using Iam.DomainService.GrantExistence;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Shared.Serialization;
using Iam.DomainService.Users;
using Iam.DomainService.Users.RequestModel;
using Iam.DomainService.Users.ResponseModel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Blocks.Genesis.Entities.Iam;

namespace Iam.DomainService.Accounts
{
    /// <summary>
    /// Constants used to identify account activity event types. Centralised so the
    /// string literals are not duplicated across the service and its consumers.
    /// </summary>
    internal static class AccountEvents
    {
        public const string ActivateAccount = "Activate_Account";
        public const string ResetPassword = "Reset_Password";
        public const string ChangePassword = "Change_Password";
    }

    /// <summary>
    /// Defaults applied when an email purpose is not supplied by the caller.
    /// </summary>
    internal static class AccountMailPurposes
    {
        public const string AccountActivation = "AccountActivation";
        public const string RecoverAccount = "RecoverAccount";
    }

    /// <summary>
    /// Application service implementing the public account lifecycle:
    /// signup, activation, recovery, password reset/change, reactivation,
    /// activation-code validation, signup settings, admin unlock and
    /// account locked/unlocked notifications.
    /// </summary>
    public class AccountService : IAccountService
    {
        private const string DefaultOrganizationId = "default";

        private readonly ILogger<AccountService> _logger;
        private readonly IIdentityAccessManagementRepository _repository;
        private readonly IIdentityAccessManagementService _identityAccessManagementService;
        private readonly ICacheClient _cacheClient;
        private readonly ITenants _tenants;
        private readonly IValidator<BaseAccountRequest> _accountValidator;
        private readonly IValidator<ChangePasswordRequest> _changePasswordValidator;
        private readonly IValidator<RecoveryUserRequest> _recoverUserValidator;
        private readonly IUserManagementMutationService _userManagementMutationService;
        private readonly IResourceMutationService _resourceMutationService;
        private readonly ICaptchaService _captchaService;
        private readonly ICaptchaConfigurationService _captchaConfigurationService;
        private readonly IHttpContextAccessor? _httpContextAccessor;
        private readonly IUserActivityDispatcher _userActivityDispatcher;
        private readonly IDefaultOidcClientResolver? _defaultOidcClientResolver;
        private readonly IUserSessionTerminator? _userSessionTerminator;
        private readonly IFailedLoginTracker? _failedLoginTracker;
        private readonly IAccessGrantService? _accessGrant;
        private readonly IGrantExistenceCheck? _grantExistence;
        private readonly IValidator<SignupOrganizationInfo>? _signupOrganizationValidator;
        private readonly IOrganizationNameResolver? _organizationNameResolver;
        private readonly IConfiguration? _configuration;
        private readonly ISignupOrganizationResolver _signupOrganizationResolver;
        private readonly IBuiltInNotificationSender? _notificationSender;

        private readonly IActionPublisher? _actionPublisher;
        private readonly IAccountLockNoticeLimiter _lockNoticeLimiter;
        private readonly IRequestClientInfoProvider? _requestClientInfo;

        public AccountService( // NOSONAR S107 — already 24 dependencies on dev; #781 adds the optional lock-notice limiter and request-info provider its spec requires
            ILogger<AccountService> logger,
            IIdentityAccessManagementRepository repository,
            IIdentityAccessManagementService identityAccessManagementService,
            ICacheClient cacheClient,
            ITenants tenants,
            IValidator<BaseAccountRequest> accountValidator,
            IValidator<ChangePasswordRequest> changePasswordValidator,
            IValidator<RecoveryUserRequest> recoverUserValidator,
            IUserManagementMutationService userManagementMutationService,
            IResourceMutationService resourceMutationService,
            ICaptchaService captchaService,
            ICaptchaConfigurationService captchaConfigurationService,
            IUserActivityDispatcher userActivityDispatcher,
            // Required, unlike the optional trailing dependencies: without it a sign-up cannot be placed.
            ISignupOrganizationResolver signupOrganizationResolver,
            IHttpContextAccessor? httpContextAccessor = null,
            IDefaultOidcClientResolver? defaultOidcClientResolver = null,
            // Trailing and optional, matching the two above, so the many existing call sites and
            // test fixtures that construct this service keep compiling. DI supplies both.
            IValidator<SignupOrganizationInfo>? signupOrganizationValidator = null,
            IOrganizationNameResolver? organizationNameResolver = null,
            IConfiguration? configuration = null,
            IUserSessionTerminator? userSessionTerminator = null,
            IFailedLoginTracker? failedLoginTracker = null,
            IAccessGrantService? accessGrant = null,
            IBuiltInNotificationSender? notificationSender = null,
            IActionPublisher? actionPublisher = null,
            IAccountLockNoticeLimiter? lockNoticeLimiter = null,
            IRequestClientInfoProvider? requestClientInfo = null,
            IGrantExistenceCheck? grantExistence = null)
        {
            _grantExistence = grantExistence;
            _actionPublisher = actionPublisher;
            _lockNoticeLimiter = lockNoticeLimiter ?? new AccountLockNoticeLimiter(cacheClient, null);
            _requestClientInfo = requestClientInfo;
            _notificationSender = notificationSender;
            _logger = logger;
            _repository = repository;
            _identityAccessManagementService = identityAccessManagementService;
            _cacheClient = cacheClient;
            _tenants = tenants;
            _accountValidator = accountValidator;
            _changePasswordValidator = changePasswordValidator;
            _recoverUserValidator = recoverUserValidator;
            _userManagementMutationService = userManagementMutationService;
            _resourceMutationService = resourceMutationService;
            _captchaService = captchaService;
            _captchaConfigurationService = captchaConfigurationService;
            _userActivityDispatcher = userActivityDispatcher;
            _signupOrganizationResolver = signupOrganizationResolver;
            _httpContextAccessor = httpContextAccessor;
            _defaultOidcClientResolver = defaultOidcClientResolver;
            _signupOrganizationValidator = signupOrganizationValidator;
            _organizationNameResolver = organizationNameResolver;
            _configuration = configuration;
            _userSessionTerminator = userSessionTerminator;
            _failedLoginTracker = failedLoginTracker;
            _accessGrant = accessGrant;
        }

        public async Task<BaseAccountResponse> SignupAccountAsync(SignupUserRequest signupUserRequest)
        {
            var basicValidationError = ValidateSignupRequest(signupUserRequest);
            if (basicValidationError != null)
            {
                return basicValidationError;
            }

            var tenantConfiguration = await _repository.GetTenantConfigurationAsync();

            if (tenantConfiguration == null)
            {
                _logger.LogError("Tenant configuration not found during signup.");
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "signup_configuration", "Signup configuration is not set up. Please contact support." }
                    }
                };
            }

            var policyValidation = await ValidateSignupPolicyAsync(signupUserRequest, tenantConfiguration);
            if (policyValidation != null)
            {
                return policyValidation;
            }

            var captchaValidationError = await ValidateCaptchaAsync(signupUserRequest.CaptchaCode);
            if (captchaValidationError != null)
            {
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = captchaValidationError
                };
            }

            var normalizedEmail = signupUserRequest.Email.Trim().ToLowerInvariant();

            // Organization checks run for every email, before the account lookup, so a refusal
            // (name taken, creation turned off, bad profile, auto-join organization unavailable) cannot
            // tell whether the email has an account.
            if (signupUserRequest.CreateOrganizationDuringSignup)
            {
                var organizationRefusal = await CheckSignupOrganizationAsync(signupUserRequest);
                if (organizationRefusal != null)
                {
                    return organizationRefusal;
                }
            }

            var placement = await ResolveSignupPlacementAsync(signupUserRequest, tenantConfiguration);
            if (placement.Outcome == SignupOrganizationOutcome.TargetUnavailable)
            {
                // Nothing has been written yet: no user, no organization, no mail.
                _logger.LogWarning(
                    "Signup refused: the auto-join organization {OrganizationId} is unavailable",
                    tenantConfiguration.SignupAutoJoinOrganizationId ?? "(none)");
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { IdpConstants.SignupOrganizationUnavailableError, IdpConstants.SignupOrganizationUnavailableMessage }
                    }
                };
            }

            var existingHandlingResult = await HandleExistingSignupUserAsync(signupUserRequest, tenantConfiguration, normalizedEmail);
            if (existingHandlingResult != null)
            {
                return existingHandlingResult;
            }

            return await CreateSignupUserWithPlacementAsync(signupUserRequest, tenantConfiguration, normalizedEmail, placement);
        }

        private async Task<BaseAccountResponse> CreateSignupUserWithPlacementAsync(
            SignupUserRequest signupUserRequest,
            IamTenantConfiguration tenantConfiguration,
            string normalizedEmail,
            SignupOrganizationDecision placement)
        {
            // Generate user id first so org creation can receive creator id in the same signup flow.
            var signupUserId = Guid.NewGuid().ToString();

            // Null means "no organization" (NoOrganization); otherwise "default", the auto-join target, or the
            // organization created just below.
            var organizationId = placement.OrganizationId;

            // Only an organization this sign-up created is ever rolled back. The auto-join target and "default"
            // are shared and must survive a failed sign-up.
            string? createdOrganizationId = null;
            if (placement.Outcome == SignupOrganizationOutcome.CreateOwn)
            {
                var orgResult = await CreateOrganizationForSignupAsync(signupUserRequest, signupUserId);
                if (!orgResult.IsSuccess)
                {
                    return orgResult;
                }

                organizationId = orgResult.ItemId ?? DefaultOrganizationId;
                createdOrganizationId = organizationId == DefaultOrganizationId ? null : organizationId;
            }

            var result = signupUserRequest.IsSsoSignup
                ? await CreateSsoSignupUserAsync(signupUserRequest, tenantConfiguration, normalizedEmail, signupUserId, organizationId ?? DefaultOrganizationId)
                : await CreateEmailSignupUserAsync(signupUserRequest, tenantConfiguration, normalizedEmail, signupUserId, organizationId);

            // Compensate a failed user creation: without this the org survives with no
            // members and permanently reserves the name, so the user's retry fails with
            // "name_already_exists" against their own abandoned org.
            if (!result.IsSuccess && createdOrganizationId != null)
            {
                await RollbackSignupOrganizationAsync(createdOrganizationId, normalizedEmail);
            }

            if (result.IsSuccess)
            {
                _logger.LogInformation(
                    "Signup in tenant {TenantId} placed user {UserId} by {Outcome} into {OrganizationId}",
                    BlocksContext.GetContext()?.TenantId,
                    signupUserId,
                    placement.Outcome,
                    organizationId ?? "none");
            }

            return result.IsSuccess ? SignupAccepted() : result;
        }

        /// <summary>
        /// The one success answer signup gives, for a new email and for one that already has an
        /// account alike: no user id, no organization id, no hint of which case it was. What
        /// happens next arrives by mail (activation, password reset, or nothing for a blocked account).
        /// </summary>
        private static BaseAccountResponse SignupAccepted() => new()
        {
            IsSuccess = true,
            Errors = new Dictionary<string, string>()
        };

        /// <summary>
        /// Everything that can refuse the requested organization before it is created: the profile
        /// shape, and the tenant's creation rules and name uniqueness (same checks
        /// <c>CreateOrganizationAsync</c> runs). Null when it would be accepted.
        /// </summary>
        private async Task<BaseAccountResponse?> CheckSignupOrganizationAsync(SignupUserRequest signupUserRequest)
        {
            var organizationName = signupUserRequest.ResolveOrganizationName()!;
            var validationErrors = await ValidateSignupOrganizationAsync(signupUserRequest, organizationName);
            if (validationErrors != null)
            {
                return new BaseAccountResponse { IsSuccess = false, Errors = validationErrors };
            }

            var refusal = await _resourceMutationService.CheckOrganizationCreationAsync(
                BuildSignupOrganizationRequest(signupUserRequest, organizationName));
            return refusal == null ? null : await OrganizationRefusedAsync(refusal, organizationName);
        }

        private async Task<BaseAccountResponse> OrganizationRefusedAsync(BaseMutationResponse orgResponse, string organizationName)
        {
            var errors = (orgResponse.Errors as Dictionary<string, string>) ?? new Dictionary<string, string>
            {
                { "organization_creation_failed", "Organization creation failed during signup." }
            };

            return new BaseAccountResponse
            {
                IsSuccess = false,
                Errors = errors,
                // Only for a name clash, and only as a convenience: the caller gets usable
                // alternatives instead of sending the user back to invent another name.
                OrganizationNameSuggestions = errors.ContainsKey("name_already_exists")
                    ? await SuggestOrganizationNamesAsync(organizationName)
                    : new List<string>()
            };
        }

        /// <summary>
        /// Where a new email sign-up lands, decided by the shared <see cref="ISignupOrganizationResolver"/> so
        /// the email and SSO routes cannot drift apart.
        /// <para>
        /// The <c>IsSsoSignup</c> branch is unreachable -- <c>POST auth/signup</c> forces it off -- and keeps its
        /// original placement: <c>default</c>, or the organization the caller asked to create.
        /// </para>
        /// </summary>
        private async Task<SignupOrganizationDecision> ResolveSignupPlacementAsync(
            SignupUserRequest signupUserRequest,
            IamTenantConfiguration tenantConfiguration)
        {
            if (signupUserRequest.IsSsoSignup)
            {
                return signupUserRequest.CreateOrganizationDuringSignup
                    ? new SignupOrganizationDecision(SignupOrganizationOutcome.CreateOwn)
                    : new SignupOrganizationDecision(SignupOrganizationOutcome.Default, DefaultOrganizationId);
            }

            return await _signupOrganizationResolver.ResolveAsync(
                tenantConfiguration,
                SignupRoute.Email,
                signupUserRequest.CreateOrganizationDuringSignup);
        }

        private async Task RollbackSignupOrganizationAsync(string organizationId, string email)
        {
            try
            {
                await _resourceMutationService.DeleteOrganizationAsync(organizationId);
                _logger.LogInformation(
                    "Rolled back organization {OrganizationId} after failed signup for {EmailFingerprint}",
                    LogText.Clean(organizationId),
                    LogText.Fingerprint(email));
            }
            catch (Exception ex)
            {
                // The signup already failed; a failed cleanup must not change what the
                // caller sees, so log and move on.
                _logger.LogError(
                    ex,
                    "Failed to roll back organization {OrganizationId} after failed signup for {EmailFingerprint}",
                    LogText.Clean(organizationId),
                    LogText.Fingerprint(email));
            }
        }

        private static BaseAccountResponse? ValidateSignupRequest(SignupUserRequest signupUserRequest)
        {
            if (signupUserRequest == null || string.IsNullOrWhiteSpace(signupUserRequest.Email))
            {
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "Email", "Email is required." }
                    }
                };
            }

            if (signupUserRequest.IsSsoSignup && string.IsNullOrWhiteSpace(signupUserRequest.Provider))
            {
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "Provider", "Provider is required for SSO signup." }
                    }
                };
            }

            // Reads the nested organization object as well as the legacy flat field, so a caller
            // that only sends organization.name still satisfies the requirement.
            if (signupUserRequest.CreateOrganizationDuringSignup && signupUserRequest.ResolveOrganizationName() == null)
            {
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "OrganizationName", "Organization name is required when organization creation is enabled." }
                    }
                };
            }

            return null;
        }

        private async Task<BaseAccountResponse?> ValidateSignupPolicyAsync(SignupUserRequest signupUserRequest, TenantConfiguration tenantConfiguration)
        {
            if (signupUserRequest.IsSsoSignup && !tenantConfiguration.IsSSoSignUpEnabled)
            {
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "signup_disabled", "sso sign-up is disabled." }
                    }
                };
            }

            if (!signupUserRequest.IsSsoSignup && !tenantConfiguration.IsEmailPasswordSignUpEnabled)
            {
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "signup_disabled", "sign-up is disabled." }
                    }
                };
            }

            return null;
        }

        /// <summary>
        /// Signup for an email that already has an account answers exactly like a new signup
        /// (see <see cref="SignupAccepted"/>); only the mail differs. Active account: the normal
        /// password-reset mail. Not yet activated: the activation mail again. Blocked by an
        /// administrator (<see cref="AccountCodes.IsBlocked"/>): no mail. A failure while sending is
        /// logged, never shown, so it cannot reveal the account either. Null when there is no account.
        /// </summary>
        private async Task<BaseAccountResponse?> HandleExistingSignupUserAsync(SignupUserRequest signupUserRequest, TenantConfiguration tenantConfiguration, string normalizedEmail)
        {
            var existingUser = await _repository.GetUserByEmailAsync(normalizedEmail);
            if (existingUser == null)
            {
                return null;
            }

            if (AccountCodes.IsBlocked(existingUser))
            {
                _logger.LogInformation("Signup for a blocked account {UserId}: no mail sent", existingUser.ItemId);
                return SignupAccepted();
            }

            if (signupUserRequest.IsSsoSignup
                && !string.IsNullOrWhiteSpace(signupUserRequest.Provider)
                && !string.IsNullOrWhiteSpace(signupUserRequest.ExternalUserId))
            {
                var linkResult = await _userManagementMutationService.ActivateAndLinkSocialIdentityAsync(
                    new ActivateAndLinkSocialIdentityRequest
                    {
                        UserId = existingUser.ItemId,
                        Provider = signupUserRequest.Provider,
                        ProviderUserId = signupUserRequest.ExternalUserId,
                        Issuer = signupUserRequest.Provider
                    });

                if (linkResult.IsSuccess)
                {
                    return SignupAccepted();
                }

                _logger.LogWarning("ActivateAndLink failed for {EmailFingerprint}: {Errors}", LogText.Fingerprint(normalizedEmail), LogText.Clean(string.Join(",", linkResult.Errors?.Keys ?? Enumerable.Empty<string>())));
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = (linkResult.Errors as Dictionary<string, string>) ?? new Dictionary<string, string>
                    {
                        { "social_link_failed", "Could not link social identity to the existing account." }
                    }
                };
            }

            try
            {
                if (existingUser.Active && existingUser.IsVerified)
                {
                    _logger.LogInformation("Signup for an active account {UserId}: password-reset mail sent", existingUser.ItemId);
                    await ProcessRecoverAccountAsync(
                        existingUser,
                        AccountMailPurposes.RecoverAccount,
                        signupUserRequest.ClientId,
                        signupUserRequest.RedirectUri);
                    return SignupAccepted();
                }

                // The account exists but was never activated, so this is effectively a repeat
                // signup. Honour the organization the user asked for here too, otherwise the
                // name they typed is silently discarded and they activate into "default".
                if (signupUserRequest.CreateOrganizationDuringSignup)
                {
                    var (pendingOrgFailure, _) = await AttachOrganizationToPendingUserAsync(
                        signupUserRequest,
                        tenantConfiguration,
                        existingUser);

                    // The name and the creation rules were checked before the lookup, so this is a
                    // race or an outage: the activation mail still goes out.
                    if (pendingOrgFailure != null)
                    {
                        _logger.LogWarning(
                            "Organization for pending account {UserId} not created: {Errors}",
                            existingUser.ItemId,
                            string.Join(",", pendingOrgFailure.Errors?.Keys ?? Enumerable.Empty<string>()));
                    }
                }

                // Direct call, not a queue hop: the signup request's OIDC context is still in
                // hand here, so a resend returns the user to the same application.
                var reactivationSent = await SendReActivationAsync(
                    existingUser,
                    signupUserRequest.ClientId,
                    signupUserRequest.RedirectUri);
                if (!reactivationSent)
                {
                    _logger.LogWarning("Signup for a pending account {UserId}: activation mail not sent", existingUser.ItemId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Signup mail for existing account {UserId} failed", existingUser.ItemId);
            }

            return SignupAccepted();
        }

        /// <summary>
        /// Creates the requested organization for an existing but unactivated account and
        /// moves that account into it. Returns a response only on failure; null means the
        /// caller should carry on with the normal reactivation path.
        /// </summary>
        private async Task<(BaseAccountResponse? Failure, string? OrganizationId)> AttachOrganizationToPendingUserAsync(
            SignupUserRequest signupUserRequest,
            TenantConfiguration tenantConfiguration,
            User existingUser)
        {
            // A previous attempt already placed them in a real org; creating a second one
            // would orphan the first and burn another name.
            var existingOrganizationId = existingUser.OrganizationIds?
                .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id) && id != DefaultOrganizationId);

            if (!string.IsNullOrWhiteSpace(existingOrganizationId))
            {
                // Report the org they are already in; the profile on this request is not
                // applied to it — signup creates organizations, it never updates them.
                return (null, existingOrganizationId);
            }

            var orgResult = await CreateOrganizationForSignupAsync(signupUserRequest, existingUser.ItemId);
            if (!orgResult.IsSuccess)
            {
                return (orgResult, null);
            }

            var organizationId = orgResult.ItemId;
            if (string.IsNullOrWhiteSpace(organizationId))
            {
                return (null, null);
            }

            var roles = tenantConfiguration.DefaultRolesForNewUserOnSignUp ?? new List<string>();
            var permissions = tenantConfiguration.DefaultPermissionsForNewUserOnSignUp ?? new List<string>();

            existingUser.OrganizationIds = new List<string> { organizationId };
            existingUser.Roles = new Dictionary<string, List<string>> { [organizationId] = roles };
            existingUser.Permissions = new Dictionary<string, List<string>> { [organizationId] = permissions };
            existingUser.LastUpdatedDate = DateTime.UtcNow;
            existingUser.LastUpdatedBy = existingUser.ItemId;

            var updated = await _repository.UpdateUserAsync(existingUser);
            if (!updated)
            {
                await RollbackSignupOrganizationAsync(organizationId, existingUser.Email ?? string.Empty);
                return (new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "organization_creation_failed", "Organization creation failed during signup." }
                    }
                }, null);
            }

            return (null, organizationId);
        }

        private async Task<BaseAccountResponse> CreateOrganizationForSignupAsync(SignupUserRequest signupUserRequest, string creatorUserId)
        {
            var organizationName = signupUserRequest.ResolveOrganizationName()!;

            var validationErrors = await ValidateSignupOrganizationAsync(signupUserRequest, organizationName);
            if (validationErrors != null)
            {
                return new BaseAccountResponse { IsSuccess = false, Errors = validationErrors };
            }

            var orgRequest = BuildSignupOrganizationRequest(signupUserRequest, organizationName);

            var orgResponse = await _resourceMutationService.CreateOrganizationAsync(orgRequest, creatorUserId);
            if (!orgResponse.IsSuccess)
            {
                return await OrganizationRefusedAsync(orgResponse, organizationName);
            }

            return new BaseAccountResponse
            {
                IsSuccess = true,
                ItemId = orgResponse.ItemId
            };
        }

        /// <summary>
        /// Shape/size checks on the optional organization profile. Returns null when there is
        /// nothing to validate or everything passed. Name availability is deliberately not
        /// checked here — <c>CreateOrganizationAsync</c> owns that, without a check-then-act gap.
        /// </summary>
        private async Task<Dictionary<string, string>?> ValidateSignupOrganizationAsync(
            SignupUserRequest signupUserRequest,
            string organizationName)
        {
            if (signupUserRequest.Organization == null || _signupOrganizationValidator == null)
            {
                return null;
            }

            // Validate the name that will actually be used, which may have come from the legacy
            // flat field rather than the nested object.
            var toValidate = signupUserRequest.Organization;
            toValidate.Name = organizationName;

            var result = await _signupOrganizationValidator.ValidateAsync(toValidate);
            if (result.IsValid)
            {
                return null;
            }

            return result.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.First().ErrorMessage);
        }

        private async Task<List<string>> SuggestOrganizationNamesAsync(string organizationName)
        {
            if (_organizationNameResolver == null)
            {
                return new List<string>();
            }

            try
            {
                return await _organizationNameResolver.SuggestAvailableNamesAsync(organizationName);
            }
            catch (Exception ex)
            {
                // Suggestions are a nicety layered on top of an error that is already being
                // returned; failing to produce them must not change what the caller sees.
                _logger.LogWarning(ex, "Could not generate organization name suggestions for {OrganizationName}", LogText.Clean(organizationName));
                return new List<string>();
            }
        }

        /// <summary>
        /// Maps the allowlisted signup profile onto a create request, field by field.
        /// <para>
        /// Deliberately explicit rather than a spread or an object-mapper: signup is anonymous,
        /// and <c>CreateOrganizationRequest</c> also carries <c>DefaultRoleForMembers</c> /
        /// <c>DefaultPermissionsForMembers</c>, which new members inherit. Copying wholesale —
        /// now or after someone adds a field later — would hand an unauthenticated caller the
        /// ability to set the roles every member of their new organization receives.
        /// </para>
        /// </summary>
        private static CreateOrganizationRequest BuildSignupOrganizationRequest(
            SignupUserRequest signupUserRequest,
            string organizationName)
        {
            var request = new CreateOrganizationRequest
            {
                Name = organizationName,
                Description = signupUserRequest.ResolveOrganizationDescription(),
                CreatedFrom = CreatedFrom.ConstructSignup
            };

            var profile = signupUserRequest.Organization;
            if (profile == null)
            {
                // No nested object: honour the top-level attributes bag so the legacy shape can
                // still carry extras.
                request.Attributes = AttributeNormalizer.Normalize(signupUserRequest.Attributes, AttributePolicy.Public);
                return request;
            }

            request.Email = profile.Email;
            request.PhoneNumber = profile.PhoneNumber;
            request.WebsiteUrl = profile.WebsiteUrl;
            request.Addresses = profile.Addresses ?? new List<Address>();
            request.Theme = profile.Theme;
            request.LogoUrl = profile.LogoUrl;
            request.Industry = profile.Industry;
            request.TimeZone = profile.TimeZone;
            request.Currency = profile.Currency;
            request.DateFormat = profile.DateFormat;
            request.TimeFormat = profile.TimeFormat;
            request.Locale = profile.Locale;

            // organization.attributes wins; the top-level bag is the legacy fallback.
            request.Attributes = AttributeNormalizer.Normalize(
                profile.Attributes is { Count: > 0 } ? profile.Attributes : signupUserRequest.Attributes,
                AttributePolicy.Public);

            return request;
        }

        /// <param name="organizationId">The organization to join, or null for a user with no organization.</param>
        private async Task<BaseAccountResponse> CreateEmailSignupUserAsync(
            SignupUserRequest signupUserRequest,
            TenantConfiguration tenantConfiguration,
            string normalizedEmail,
            string signupUserId,
            string? organizationId)
        {
            var createUserRequest = new CreateUserRequest
            {
                UserId = signupUserId,
                Email = normalizedEmail,
                MailPurpose = string.IsNullOrWhiteSpace(signupUserRequest.MailPurpose) ? AccountMailPurposes.AccountActivation : signupUserRequest.MailPurpose,
                UserCreationType = UserCreationType.Portal,
                UserPassType = UserPassType.Password,
                VerifiedType = UserVerifiedType.None,
                OrganizationId = organizationId,
                Roles = tenantConfiguration.DefaultRolesForNewUserOnSignUp ?? new List<string> { },
                Permissions = tenantConfiguration.DefaultPermissionsForNewUserOnSignUp ?? new List<string> { },
                FirstName = signupUserRequest.FirstName,
                LastName = signupUserRequest.LastName,
                PhoneNumber = signupUserRequest.PhoneNumber,
                // Rides the user-mutation event through to the activation email builder.
                ClientId = signupUserRequest.ClientId,
                RedirectUri = signupUserRequest.RedirectUri,
                IsSelfSignup = true
            };

            var result = organizationId == null
                ? await _userManagementMutationService.CreateSignupUserWithoutOrganizationAsync(createUserRequest)
                : await _userManagementMutationService.CreateUserAsync(createUserRequest);
            if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.ItemId))
            {
                _logger.LogWarning("Signup user creation failed for email: {EmailFingerprint}", LogText.Fingerprint(normalizedEmail));
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = result.Errors?.ToDictionary() ?? new Dictionary<string, string>
                    {
                        { "creation_failed", "User creation failed" }
                    }
                };
            }

            return new BaseAccountResponse
            {
                IsSuccess = true,
                ItemId = result.ItemId,
                Errors = null
            };
        }

        private async Task<BaseAccountResponse> CreateSsoSignupUserAsync(
            SignupUserRequest signupUserRequest,
            TenantConfiguration tenantConfiguration,
            string normalizedEmail,
            string signupUserId,
            string organizationId)
        {
            var ssoRequest = new CreateUserViaSsoRequest
            {
                UserId = signupUserId,
                Email = normalizedEmail,
                Platform = signupUserRequest.Provider!,
                MailPurpose = string.IsNullOrWhiteSpace(signupUserRequest.MailPurpose) ? AccountMailPurposes.AccountActivation : signupUserRequest.MailPurpose,
                SendWelcomeMail = true,
                UserCreationType = UserCreationType.Social,
                Active = true,
                IsVerified = true,
                ExternalUserId = signupUserRequest.ExternalUserId,
                FirstName = signupUserRequest.FirstName,
                LastName = signupUserRequest.LastName,
                PhoneNumber = signupUserRequest.PhoneNumber,
                Roles = tenantConfiguration.DefaultRolesForNewUserOnSignUp ?? new List<string> { },
                Permissions = tenantConfiguration.DefaultPermissionsForNewUserOnSignUp ?? new List<string> { },
                OrganizationId = organizationId,
                // Signup is anonymous, so the user bag gets the same treatment the organization
                // bag above already had. Passing it raw wrote { "_t": "JsonElement" } instead.
                Attributes = AttributeNormalizer.Normalize(signupUserRequest.Attributes, AttributePolicy.Public)
            };

            var result = await _userManagementMutationService.CreateUserFromSsoAsync(ssoRequest);
            if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.ItemId))
            {
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = (Dictionary<string, string>?)result.Errors ?? new Dictionary<string, string>
                    {
                        { "sso_creation_failed", "SSO user creation failed." }
                    }
                };
            }

            return new BaseAccountResponse
            {
                IsSuccess = true,
                ItemId = result.ItemId,
                Errors = null
            };
        }

        private async Task<Dictionary<string, string>?> ValidateCaptchaAsync(string? captchaCode)
        {
            // Reads through the driver, which prefers the blocks-os key/value store and falls back
            // to the legacy secret document. Previously this queried CaptchaConfigurations, a
            // collection nothing writes any more, so signup silently skipped every captcha.
            var captchaConfiguration = await _captchaConfigurationService.GetCaptchaConfigurationAsync();

            if (captchaConfiguration == null)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(captchaCode))
            {
                return new Dictionary<string, string>
                {
                    { "CaptchaCode", "Captcha verification is required. Please complete the captcha and try again." }
                };
            }

            var verifyCaptchaQueryResponse = await _captchaService.VerifyCaptchaAsync(new VerifyCaptchaRequest
            {
                VerificationCode = captchaCode,
                ConfigurationName = captchaConfiguration.Provider
            });

            if (verifyCaptchaQueryResponse.Verified)
            {
                return null;
            }

            return new Dictionary<string, string>
            {
                { "CaptchaCode", "Captcha verification is required. Please complete the captcha and try again." }
            };
        }

        public async Task<BaseAccountResponse> ActivateAccountAsync(ActivateUserRequest activateUserRequest)
        {
            var validatorResult = await _accountValidator.ValidateAsync(activateUserRequest);
            if (!validatorResult.IsValid)
            {
                return new BaseAccountResponse
                {
                    Errors = validatorResult.Errors.ToDictionary(x => x.PropertyName, x => x.ErrorMessage)
                };
            }

            var result = await ProcessActivationAsync(activateUserRequest);

            return new BaseAccountResponse
            {
                IsSuccess = result
            };

        }

        public async Task<bool> ProcessActivationAsync(ActivateUserRequest activateUserRequest)
        {
            var userId = await AccountCodes.ResolveAsync(_cacheClient, AccountCodes.Activation, activateUserRequest.Code);
            if (userId == null)
            {
                _logger.LogWarning("Activation refused: the code is not a live activation code");
                return false;
            }

            var user = await _repository.GetUserByIdAsync(userId);
            if (user == null)
            {
                _logger.LogError("User not found for user id: {Uid}", userId);
                return false;
            }

            if (AccountCodes.IsBlocked(user))
            {
                _logger.LogWarning("Activation refused for blocked user {Uid}", userId);
                return false;
            }

            user.Active = true;
            user.IsVerified = true;
            user.Status = UserLifecycleStatus.Active;
            user.StatusReason = "email_verified";
            // The user spends their own key, so they are the actor.
            user.ActivatedAtUtc = DateTime.UtcNow;
            user.ActivatedBy = user.ItemId;

            // An invited user has no name until they set one here. Only fill an empty name so a
            // user who already had one (e.g. normal signup) is never overwritten on activation.
            if (string.IsNullOrWhiteSpace(user.FirstName) && !string.IsNullOrWhiteSpace(activateUserRequest.FirstName))
                user.FirstName = activateUserRequest.FirstName.Trim();
            if (string.IsNullOrWhiteSpace(user.LastName) && !string.IsNullOrWhiteSpace(activateUserRequest.LastName))
                user.LastName = activateUserRequest.LastName.Trim();

            if (!string.IsNullOrWhiteSpace(activateUserRequest.Password))
            {
                ApplyPasswordRotation(user, activateUserRequest.Password);
            }

            user.FailedLoginCount = 0;
            user.LastFailedLoginUtc = null;
            user.LockoutUntilUtc = null;

            var result = await _repository.UpdateUserAsync(user);

            if (result)
            {
                await _cacheClient.RemoveKeyAsync(activateUserRequest.Code);
                await InvalidateActivationCacheAsync(userId, activateUserRequest.Code);
                await _userActivityDispatcher.SendUserActivityAsync(AccountActivation.ActivatedEvent(userId, "iam-account"));

                await PublishActionAsync(IamActionNames.UserActivated, new { userId, via = "email_link" });

                if (!activateUserRequest.PreventPostEvent)
                {
                    await _identityAccessManagementService.SendAccountActivationEmailAsync(user, activateUserRequest.MailPurpose!);
                }
            }


            return result;
        }

        private async Task InvalidateActivationCacheAsync(string userId, string code)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return;
            }

            await AccountActivation.RetireActivationKeysAsync(_repository, _cacheClient, userId);
        }

        /// <summary>
        /// Applies the standard password-rotation side-effects to a user record:
        /// re-hash the password with the tenant salt, set the rotation timestamps,
        /// rotate the security stamp, increment the token version and clear the
        /// failed-login / lockout counters. Centralised to keep
        /// <see cref="ProcessActivationAsync"/>, <see cref="ProcessResetPasswordAsync"/>
        /// and <see cref="ProcessChangePasswordAsync"/> behaviourally identical.
        /// </summary>
        private void ApplyPasswordRotation(User user, string plainPassword)
        {
            var bc = BlocksContext.GetContext();
            var tenantId = bc?.TenantId;
            var tenant = !string.IsNullOrWhiteSpace(tenantId) ? _tenants.GetTenantByID(tenantId) : null;
            user.Password = _identityAccessManagementService.HashPassword(plainPassword, tenant?.TenantSalt);
            user.PasswordSetTime = DateTime.Now;
            user.PasswordChangedAtUtc = DateTime.UtcNow;
            user.LastCredentialRotationAtUtc = DateTime.UtcNow;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.TokenVersion += 1;
            user.FailedLoginCount = 0;
            user.LastFailedLoginUtc = null;
            user.LockoutUntilUtc = null;
            // Same as an admin unlock: a new password starts the lockout backoff from the first step.
            user.LockoutCount = 0;
            user.LastLockoutUtc = null;
        }

        public async Task<BaseAccountResponse> RecoverAccountAsync(RecoveryUserRequest recoveryRequest)
        {
            var validationResult = await _recoverUserValidator.ValidateAsync(recoveryRequest);

            if (!validationResult.IsValid)
            {
                // One message per field: two failures on the same property must answer 400, not
                // throw a duplicate-key error (Rollbar #2126, a blank email on this public endpoint).
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = validationResult.Errors
                        .GroupBy(e => e.PropertyName)
                        .ToDictionary(g => g.Key, g => g.First().ErrorMessage)
                };
            }

            // One answer for every email: unknown, blocked, active or pending, and also when the
            // lookup, the code store or the mail queue fails. The reason is logged only.
            try
            {
                var user = await _repository.GetUserByEmailAsync(recoveryRequest.Email);

                if (user == null || AccountCodes.IsBlocked(user))
                {
                    // Same reads as the mail path (the account, then the IAM configuration), so the
                    // answer does not come back noticeably sooner. No mail: an unknown address has
                    // nobody to write to, and only an administrator unblocks a blocked account.
                    await _repository.GetIamConfigurationAsync();
                    _logger.LogInformation(
                        user == null
                            ? "Forgot password requested for unknown email"
                            : "Forgot password ignored for blocked user");
                }
                else if (user.Active)
                {
                    await ProcessRecoverAccountAsync(
                        user,
                        AccountMailPurposes.RecoverAccount,
                        recoveryRequest.ClientId,
                        recoveryRequest.RedirectUri);
                }
                else
                {
                    _logger.LogInformation("Forgot-password routed to activation for inactive user {UserId}", user.ItemId);
                    await ProcessInactiveAccountRecoveryAsync(
                        user,
                        recoveryRequest.ClientId,
                        recoveryRequest.RedirectUri);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Forgot password could not be processed");
            }

            return new BaseAccountResponse
            {
                IsSuccess = true
            };
        }

        private async Task ProcessInactiveAccountRecoveryAsync(User user, string? clientId = null, string? redirectUri = null)
        {
            await SendReActivationAsync(user, clientId, redirectUri);
        }

        public async Task<bool> ProcessRecoverAccountAsync(
            User user,
            string mailPurpose,
            string? clientId = null,
            string? redirectUri = null)
        {
            var config = await _repository.GetIamConfigurationAsync();
            var key = Guid.NewGuid().ToString("n");
            var bc = BlocksContext.GetContext();
            var path = $"{(config.IsOidcEnabled ? IdpConstants.OidcRecoverRoute + bc.TenantId : config.RecoverAccountPath)}?code={key}&lang={user.Language}";

            if (config.IsOidcEnabled)
            {
                path = await IamHelper.AppendOidcReturnContextAsync(path, clientId, redirectUri, _defaultOidcClientResolver);
            }

            if (!IamHelper.TryBuildUserActionUrl(
                    config, path, out var recoverAccountUrl, _httpContextAccessor,
                    logger: _logger, appConfiguration: _configuration))
            {
                _logger.LogWarning("Recover account URL could not be built for user {UserId}", user.ItemId);
                return false;
            }

            await AccountCodes.IssueAsync(_cacheClient, AccountCodes.Reset, key, user.ItemId, config.RecoverAccountUrlLifetimeInMinutes * 60);

            mailPurpose = string.IsNullOrWhiteSpace(mailPurpose) ? AccountMailPurposes.RecoverAccount : mailPurpose;

            // Stored before the mail goes out: a reset spends this row, so it must exist by the time the
            // link can be clicked.
            await _repository.InsertUserKeyMapAsync(new UserKeyMap
            {
                ItemId = Guid.NewGuid().ToString(),
                // Only the hash: the code and the link that carries it are never stored.
                Key = AccountCodes.Stored(AccountCodes.Reset, key),
                UserId = user.ItemId,
                IssueDate = DateTime.Now,
                ExpireDate = DateTime.Now.AddMinutes(config.RecoverAccountUrlLifetimeInMinutes),
                Value = string.Empty,
                MailPurpose = mailPurpose
            });

            var result = await SendActivationToEmailAsync(user, recoverAccountUrl, mailPurpose);

            _logger.LogInformation("Send Activation for {UserId} is {Send}", user.ItemId, result ? "sent" : "not sent");
            return result;
        }

        public async Task<bool> SendActivationToEmailAsync(User user, string recoverAccountUrl, string mailPurpose)
        {
            _logger.LogInformation("Sending recovery for {Aid} by email: {MPurpose}", user.ItemId, mailPurpose);
            var sendMailCommand = new SendMail
            {
                Cc = Array.Empty<string>(),
                Bcc = Array.Empty<string>(),
                BodyDataContext = new Dictionary<string, string>
                {
                    { "User.DisplayName" , $"{user.FirstName} {user.LastName}"},
                    { "EmailVerification.PageUrl" , recoverAccountUrl}
                },
                Language = user.Language ?? "en-US",
                Purpose = mailPurpose,
                To = new string[] { NormalizeEmail(user.Email) }
            };

            return await _identityAccessManagementService.SendEmailAsync(sendMailCommand);
        }

        public async Task<BaseAccountResponse> ResetAccountPasswordAsync(ResetPasswordRequest resetPasswordRequest)
        {
            var validatorResult = await _accountValidator.ValidateAsync(resetPasswordRequest);
            if (!validatorResult.IsValid)
            {
                return new BaseAccountResponse
                {
                    Errors = validatorResult.Errors.ToDictionary(x => x.PropertyName, x => x.ErrorMessage)
                };
            }

            var result = await ProcessResetPasswordAsync(resetPasswordRequest);

            return new BaseAccountResponse
            {
                IsSuccess = result,
            };
        }

        public async Task<bool> ProcessResetPasswordAsync(ResetPasswordRequest resetPasswordRequest)
        {
            var userId = await AccountCodes.ResolveAsync(_cacheClient, AccountCodes.Reset, resetPasswordRequest.Code);
            if (userId == null)
            {
                _logger.LogWarning("Password reset refused: the code is not a live reset code");
                return false;
            }

            var user = await _repository.GetUserByIdAsync(userId);
            if (user == null)
            {
                _logger.LogError("User not found for user id: {AccId}", userId);
                return false;
            }

            // Spend the code before the password changes, in one conditional write: of two requests
            // carrying the same code, only one gets past this line. A code that is lost here stays spent.
            if (!await _repository.TryConsumeUserKeyMapAsync(AccountCodes.Stored(AccountCodes.Reset, resetPasswordRequest.Code), userId, DateTime.UtcNow))
            {
                _logger.LogWarning("Password reset refused for user {UserId}: the code is already used or expired", userId);
                return false;
            }

            ApplyPasswordRotation(user, resetPasswordRequest.Password);

            var result = await _repository.UpdateUserAsync(user);

            if (result)
            {
                await AccountCodes.RetireAsync(_cacheClient, AccountCodes.Reset, resetPasswordRequest.Code, userId);
                await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
                {
                    UserId = userId,
                    Category = UserActivityCategory.Account,
                    Event = AccountEvents.ResetPassword,
                    Source = "iam-account"
                });

                // Always, whatever LogoutFromAllDevices says: a reset is how a user takes the account
                // back, so no session may survive it. Every Blocks reset form sends true anyway.
                await EndAllSessionsAsync(userId, "password_reset");
                await PublishActionAsync(IamActionNames.UserPasswordChanged, new { userId, via = "reset_link" });
            }


            return result;
        }

        public async Task<BaseAccountResponse> ChangePasswordAsync(ChangePasswordRequest changePasswordRequest)
        {
            var validatorResult = await _changePasswordValidator.ValidateAsync(changePasswordRequest);
            if (!validatorResult.IsValid)
            {
                return new BaseAccountResponse
                {
                    Errors = validatorResult.Errors.ToDictionary(x => x.PropertyName, x => x.ErrorMessage)
                };
            }

            var (result, locked) = await ChangePasswordCoreAsync(changePasswordRequest);

            if (locked)
            {
                return new BaseAccountResponse
                {
                    Errors = new Dictionary<string, string> { { AccountLockedErrorKey, AccountLockedMessage } }
                };
            }

            return new BaseAccountResponse
            {
                IsSuccess = result,
            };
        }

        /// <summary>Error key the API maps to HTTP 423, as login does for a locked account.</summary>
        public const string AccountLockedErrorKey = "AccountLocked";
        public const string AccountLockedMessage = "Account is temporarily locked due to failed login attempts";

        public async Task<bool> ProcessChangePasswordAsync(ChangePasswordRequest changePasswordRequest)
            => (await ChangePasswordCoreAsync(changePasswordRequest)).Result;

        private async Task<(bool Result, bool Locked)> ChangePasswordCoreAsync(ChangePasswordRequest changePasswordRequest)
        {
            var bc = BlocksContext.GetContext();

            var user = await _repository.GetUserByIdAsync(bc?.UserId);
            if (user == null)
            {
                _logger.LogError("User not found for user id: {Id}", bc?.UserId);
                return (false, false);
            }

            // Same lock and counter as login: while locked, a right and a wrong old password get
            // the same answer, and the old password is not even checked.
            if (user.LockoutUntilUtc.HasValue && user.LockoutUntilUtc.Value > DateTime.UtcNow)
            {
                _logger.LogWarning("Change password refused, account locked for user id: {Id}", user.ItemId);
                return (false, true);
            }

            var tenantId = bc?.TenantId;
            var tenant = !string.IsNullOrWhiteSpace(tenantId) ? _tenants.GetTenantByID(tenantId) : null;
            var attempt = await CheckOldPasswordAsync(user, changePasswordRequest.OldPassword, tenant?.TenantSalt);
            if (!attempt.IsValid)
            {
                _logger.LogError("Password not matched or account locked");
                await NotifyLockedNowAsync(attempt.LockedNow);
                return (false, attempt.IsLocked);
            }

            ApplyPasswordRotation(user, changePasswordRequest.NewPassword);

            var result = await _repository.UpdateUserAsync(user);

            if (result)
            {
                var config = await _repository.GetIamConfigurationAsync();
                await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
                {
                    UserId = bc?.UserId ?? string.Empty,
                    Category = UserActivityCategory.Account,
                    Event = AccountEvents.ChangePassword,
                    Source = "iam-account"
                });

                if (config.LogoutOnPasswordChange)
                {
                    await EndAllSessionsAsync(bc?.UserId ?? string.Empty, "password_change");
                }

                await PublishActionAsync(IamActionNames.UserPasswordChanged, new { userId = user.ItemId, via = "self" });
            }
            return (result, false);
        }

        /// <summary>
        /// Counts a wrong old password on the login counter (same threshold and lock time).
        /// True when this attempt locked the account.
        /// </summary>
        // Counted before it is checked, like a login password, so parallel guesses at the old
        // password get no more checks than the lock threshold.
        private async Task<GuardedAttempt> CheckOldPasswordAsync(User user, string oldPassword, string? tenantSalt)
        {
            bool IsCorrect() => _identityAccessManagementService.VerifyPassword(oldPassword, user.Password, tenantSalt);

            if (_failedLoginTracker == null)
            {
                return new GuardedAttempt(IsCorrect() ? GuardedAttemptResult.Valid : GuardedAttemptResult.Invalid);
            }

            return await _failedLoginTracker.CheckPasswordAsync(user.ItemId, IsCorrect);
        }

        /// <summary>Publishes an action after its change was saved. The publisher never throws.</summary>
        private Task PublishActionAsync(string action, object data) =>
            _actionPublisher is null ? Task.CompletedTask : _actionPublisher.PublishAsync(action, data);

        private async Task NotifyLockedNowAsync(User? lockedUser)
        {
            if (lockedUser?.LockoutUntilUtc == null)
            {
                return;
            }

            // Change password runs here, away from the HTTP helpers, so the device and IP come through the provider.
            var client = _requestClientInfo?.GetCurrent() ?? RequestClientInfo.Empty;
            await NotifyAccountLockedAsync(lockedUser, new AccountLockNotice(AccountLockNotice.FailedLogins, client.DeviceInformation, client.IpAddress));
        }

        // Inline, so the sessions are dead before the response goes out; the logout-all queue is
        // only the backup for when that fails (or no terminator is wired).
        private async Task EndAllSessionsAsync(string userId, string reason)
        {
            if (_userSessionTerminator != null)
            {
                try
                {
                    await _userSessionTerminator.EndAllSessionsAsync(userId, reason);
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Ending sessions inline failed for user {UserId}; queueing logout-all", userId);
                }
            }

            await _identityAccessManagementService.SendToQueueAsync(IdpConstants.AuthenticationQueue, new LogoutAllEvent
            {
                UserId = userId
            });
        }

        public async Task<BaseAccountResponse> ResendActivationAsync(ResendActivationRequest resendActivationRequest)
        {
            if (string.IsNullOrWhiteSpace(resendActivationRequest.UserId))
            {
                return new BaseAccountResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { "UserId", "UserId_Required" }
                    }
                };
            }

            var user = await _repository.GetUserByIdAsync(resendActivationRequest.UserId);
            if (user == null)
            {
                _logger.LogError("User not found for user id: {RuserId}", LogText.Clean(resendActivationRequest.UserId));
                return new BaseAccountResponse
                {
                    Errors = new Dictionary<string, string> { { nameof(ResendActivationRequest.UserId), "User_Not_Found" } }
                };
            }

            // Sending another user an activation link is managing that user (access
            // grant, R3). Asking for one's own is self-service.
            if (!await MayResendActivationToAsync(user).ConfigureAwait(false))
            {
                return new BaseAccountResponse { Errors = AccessGrantErrors.Create() };
            }

            // The mail is only queued here; the caller must not hear "sent" when nothing could be
            // queued (no address, or no activation link could be built).
            var failure = await TrySendReActivationAsync(user);
            if (failure != null)
            {
                await NotifyInvitationMailFailedAsync(user, failure);
                return new BaseAccountResponse
                {
                    Errors = new Dictionary<string, string> { { "ActivationMail", "ActivationMail_Not_Sent" } }
                };
            }

            return new BaseAccountResponse { IsSuccess = true };
        }

        private Task<bool> MayResendActivationToAsync(User user) =>
            string.Equals(user.ItemId, BlocksContext.GetContext()?.UserId, StringComparison.Ordinal)
                ? Task.FromResult(true)
                : _accessGrant.AuthorizeCurrentCallerIfWiredAsync(scope => AccessGrantRules.CheckManageUser(scope, user));

        public async Task<bool> SendReActivationAsync(User user, string? clientId = null, string? redirectUri = null) =>
            await TrySendReActivationAsync(user, clientId, redirectUri) == null;

        /// <summary>Tells the admin who pressed resend that the mail was not queued. Not for a user asking for their own.</summary>
        private Task NotifyInvitationMailFailedAsync(User user, string reason)
        {
            var context = BlocksContext.GetContext();
            if (string.Equals(user.ItemId, context?.UserId, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            var organizationId = string.IsNullOrWhiteSpace(context?.OrganizationId)
                ? user.OrganizationIds?.FirstOrDefault(o => !string.IsNullOrWhiteSpace(o))
                : context.OrganizationId;
            return _notificationSender.InvitationMailFailedAsync(
                context?.TenantId, context?.UserId, organizationId, user.ItemId, reason);
        }

        /// <returns>Null when the mail was queued, otherwise the failure reason code.</returns>
        private async Task<string?> TrySendReActivationAsync(User user, string? clientId = null, string? redirectUri = null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                _logger.LogWarning("Activation not sent for user {UserId}: the account has no email address", user.ItemId);
                return InvitationMailFailureReasons.NoEmailAddress;
            }

            var config = await _repository.GetIamConfigurationAsync();
            var key = Guid.NewGuid().ToString("n");
            var bc = BlocksContext.GetContext();
            var path = $"{(config.IsOidcEnabled ? IdpConstants.OidcActivateRoute + bc.TenantId : config.AccountActivationPath)}?code={key}&lang={user.Language}";

            if (config.IsOidcEnabled)
            {
                path = await IamHelper.AppendOidcReturnContextAsync(path, clientId, redirectUri, _defaultOidcClientResolver);
            }

            if (!IamHelper.TryBuildUserActionUrl(
                    config, path, out var accountActivationUri, _httpContextAccessor,
                    logger: _logger, appConfiguration: _configuration))
            {
                _logger.LogWarning("Activation URL could not be built for user {UserId}", user.ItemId);
                return InvitationMailFailureReasons.LinkNotBuilt;
            }

            await AccountCodes.IssueAsync(_cacheClient, AccountCodes.Activation, key, user.ItemId, config.ActivationUrlLifetimeInMinutes * 60);

            var mailPurpose = string.IsNullOrWhiteSpace(user.MailPurpose) ? AccountMailPurposes.AccountActivation : user.MailPurpose;
            var result = await _identityAccessManagementService.SendActivationToEmailAsync(user, accountActivationUri, mailPurpose);
            if (!result)
            {
                _logger.LogWarning("Send ReActivation for {UsId} is not sent", user.ItemId);
                return InvitationMailFailureReasons.NotQueued;
            }

            await _repository.InsertUserKeyMapAsync(new UserKeyMap
            {
                ItemId = Guid.NewGuid().ToString(),
                Key = key,
                UserId = user.ItemId,
                IssueDate = DateTime.Now,
                ExpireDate = DateTime.Now.AddMinutes(config.ActivationUrlLifetimeInMinutes),
                Value = accountActivationUri,
                MailPurpose = mailPurpose
            });

            _logger.LogInformation("Send ReActivation for {UsId} is sent", user.ItemId);
            return null;
        }

        public async Task<BaseAccountResponse> ActivateAndLinkSocialIdentityAsync(ActivateAndLinkSocialIdentityRequest request)
        {
            if (request == null)
            {
                return new BaseAccountResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "request", "Request is required" }
                    }
                };
            }

            var result = await _userManagementMutationService.ActivateAndLinkSocialIdentityAsync(request);
            if (result.IsSuccess)
            {
                return new BaseAccountResponse
                {
                    IsSuccess = true,
                    ItemId = result.ItemId,
                    Errors = null
                };
            }

            return new BaseAccountResponse
            {
                IsSuccess = false,
                ItemId = result.ItemId,
                Errors = (result.Errors as Dictionary<string, string>) ?? new Dictionary<string, string>
                {
                    { "activation_failed", "Account activation via social identity link failed." }
                }
            };
        }

        public async Task<ActivationCodeValidationResponse> ValidateAccountActivationCodeAsync(ValidateActivationCodeRequest validateActivationCodeRequest)
        {
            if (string.IsNullOrWhiteSpace(validateActivationCodeRequest.ActivationCode))
            {
                return new ActivationCodeValidationResponse
                {
                    Status = ActivationCodeStatus.Invalid,
                    Errors = new Dictionary<string, string>
                    {
                        { "ActivationCode", "ActivationCode_Required" }
                    }
                };
            }

            // The key map is the durable record and outlives the cache entry, so it still answers
            // for a code that has already been spent. Consulting it before the cache is what lets
            // a used link be told apart from one that never existed.
            var userId = await _repository.GetUserIdFromKeyMapByKeyAsync(validateActivationCodeRequest.ActivationCode);

            if (string.IsNullOrWhiteSpace(userId))
            {
                return new ActivationCodeValidationResponse
                {
                    Status = ActivationCodeStatus.Invalid,
                    Errors = new Dictionary<string, string>
                    {
                        { "ActivationCode", "Invalid_ActivationCode" }
                    }
                };
            }

            // A self-service signup already gave a name; returning it lets the activation
            // form prefill instead of asking twice. Holding the code already grants the
            // right to set this account's password, so the name is no new exposure.
            var user = await _repository.GetUserByIdAsync(userId);

            // A blocked account answers like a code that never existed: it cannot activate itself.
            if (user == null || AccountCodes.IsBlocked(user))
            {
                return new ActivationCodeValidationResponse
                {
                    Status = ActivationCodeStatus.Invalid,
                    Errors = new Dictionary<string, string>
                    {
                        { "ActivationCode", "Invalid_ActivationCode" }
                    }
                };
            }

            // The account is the authority on whether activation already happened. The key map's
            // own Activated flag is per-user rather than per-key, so it cannot say which of a
            // resent link's codes was the one spent.
            // Only a live, latest activation code returns account data. A spent, expired or
            // wrong-purpose code answers with its status alone: the key map never expires, so
            // anything more would hand out the account to whoever holds an old link.
            if (user.Active)
            {
                return new ActivationCodeValidationResponse
                {
                    Status = ActivationCodeStatus.AlreadyActivated,
                    IsSuccess = false
                };
            }

            var isCodeLive = await AccountCodes.ResolveAsync(_cacheClient, AccountCodes.Activation, validateActivationCodeRequest.ActivationCode) == userId;
            if (!isCodeLive)
            {
                return new ActivationCodeValidationResponse
                {
                    Status = ActivationCodeStatus.Expired,
                    IsSuccess = false
                };
            }

            return new ActivationCodeValidationResponse
            {
                UserId = userId,
                FirstName = user.FirstName ?? string.Empty,
                LastName = user.LastName ?? string.Empty,
                Status = ActivationCodeStatus.Valid,
                IsSuccess = true
            };
        }

        public async Task<SaveSignUpSettingResponse> SaveSignUpSettingAsync(SaveSignUpSettingRequest request)
        {
            // R6: signup settings are tenant-wide -- they hand roles to every future signup -- so
            // they belong to the system user.
            if (!await _accessGrant.AuthorizeSystemOnlyIfWiredAsync("signup-settings"))
            {
                return new SaveSignUpSettingResponse { IsSuccess = false, Errors = AccessGrantErrors.Create() };
            }

            var settings = await _repository.GetTenantConfigurationAsync();

            if (settings == null)
            {
                return new SaveSignUpSettingResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string> { { "sign_up_setting_exist", "SignUpSetting already exist" } }
                };
            }

            // Any organization: a sign-up can place the new user in any one of them.
            var unknownGrants = await _grantExistence.CheckIfWiredAsync(
                GrantLookup.AnywhereInProject,
                GrantField.Roles(nameof(request.DefaultRolesForNewUserOnSignUp), request.DefaultRolesForNewUserOnSignUp, settings.DefaultRolesForNewUserOnSignUp),
                GrantField.Permissions(nameof(request.DefaultPermissionsForNewUserOnSignUp), request.DefaultPermissionsForNewUserOnSignUp, settings.DefaultPermissionsForNewUserOnSignUp)).ConfigureAwait(false);
            if (unknownGrants != null)
            {
                return new SaveSignUpSettingResponse { IsSuccess = false, Errors = unknownGrants };
            }

            settings.IsEmailPasswordSignUpEnabled = request.IsEmailPasswordSignUpEnabled;
            settings.IsSSoSignUpEnabled = request.IsSSoSignUpEnabled;
            settings.DefaultPermissionsForNewUserOnSignUp = request.DefaultPermissionsForNewUserOnSignUp;
            settings.DefaultRolesForNewUserOnSignUp = request.DefaultRolesForNewUserOnSignUp;
            if (request.IsEmailOtpSignUpEnabled.HasValue)
            {
                settings.IsEmailOtpSignUpEnabled = request.IsEmailOtpSignUpEnabled.Value;
            }
            settings.LastUpdatedBy = BlocksContext.GetContext()?.UserId;
            settings.LastUpdatedDate = DateTime.UtcNow;

            await _repository.SaveSignUpSettingAsync(settings);

            return new SaveSignUpSettingResponse { IsSuccess = true, ItemId = settings.ItemId };
        }

        public async Task<Dictionary<string, object>> GetSignUpSettingAsync()
        {
            var tenantConfiguration = await _repository.GetTenantConfigurationAsync();
            if (tenantConfiguration == null)
            {
                return new Dictionary<string, object>
                {
                    { "isSignUpEnable", false },
                    { "isEmailPasswordSignUpEnabled", false },
                    { "isSSoSignUpEnabled", false },
                    { "isEmailOtpSignUpEnabled", false },
                    { "defaultRolesForNewUser", new List<string>() },
                    { "defaultPermissionsForNewUser", new List<string>() }
                };
            }

            return new Dictionary<string, object>
            {
                { "isSignUpEnable", tenantConfiguration.IsEmailPasswordSignUpEnabled || tenantConfiguration.IsSSoSignUpEnabled },
                { "isEmailPasswordSignUpEnabled", tenantConfiguration.IsEmailPasswordSignUpEnabled },
                { "isSSoSignUpEnabled", tenantConfiguration.IsSSoSignUpEnabled },
                // Not part of isSignUpEnable: that one drives the hosted sign-up page, which offers no email code.
                { "isEmailOtpSignUpEnabled", tenantConfiguration.IsEmailOtpSignUpEnabled },
                { "defaultRolesForNewUser", tenantConfiguration.DefaultRolesForNewUserOnSignUp },
                { "defaultPermissionsForNewUser", tenantConfiguration.DefaultPermissionsForNewUserOnSignUp }
            };
        }

        /// <summary>
        /// Admin method to unlock a locked account.
        /// Resets FailedLoginCount, LockoutUntilUtc, and LockoutCount.
        /// </summary>
        public async Task<BaseAccountResponse> UnlockAccountAsync(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return new BaseAccountResponse
                {
                    Errors = new Dictionary<string, string> { { "UserId", "UserId_Required" } }
                };
            }

            var user = await _repository.GetUserByIdAsync(userId);
            if (user == null)
            {
                _logger.LogWarning("User not found for unlock request: {UserId}", userId);
                return new BaseAccountResponse
                {
                    Errors = new Dictionary<string, string> { { "UserId", "User_Not_Found" } }
                };
            }

            // Reset lockout and failed login counters
            user.FailedLoginCount = 0;
            user.LastFailedLoginUtc = null;
            user.LockoutUntilUtc = null;
            user.LockoutCount = 0; // Reset exponential backoff counter
            user.LastUpdatedDate = DateTime.UtcNow;
            user.LastUpdatedBy = BlocksContext.GetContext()?.UserId ?? "system";

            var result = await _repository.UpdateUserAsync(user);

            if (result)
            {
                _logger.LogInformation("Account unlocked by admin for user: {UserId}", userId);
                await PublishActionAsync(IamActionNames.UserUnlocked, new { userId, by = "admin" });

                // Send notification email to user
                try
                {
                    await SendAccountUnlockedNotificationAsync(user);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to send account unlock notification for user: {UserId}", userId);
                    // Don't fail the unlock operation if email fails
                }
            }

            return new BaseAccountResponse { IsSuccess = result };
        }

        /// <summary>
        /// Announces a lock: publishes <c>UserLocked</c> at once, then, off the request path, sends the
        /// <c>AccountLockedNotification</c> mail and the in-app <c>AccountLocked</c> notice together when the
        /// account has an email and <see cref="IAccountLockNoticeLimiter"/> allows it. The returned task does
        /// not wait for the limiter, the mail or the notice; their failures are only logged.
        /// </summary>
        public async Task NotifyAccountLockedAsync(User lockedUser, AccountLockNotice notice)
        {
            ArgumentNullException.ThrowIfNull(lockedUser);
            ArgumentNullException.ThrowIfNull(notice);

            await PublishActionAsync(IamActionNames.UserLocked, new { userId = lockedUser.ItemId, reason = notice.Reason });

            if (string.IsNullOrWhiteSpace(NormalizeEmail(lockedUser.Email)) || !lockedUser.LockoutUntilUtc.HasValue)
            {
                return;
            }

            var tenantId = BlocksContext.GetContext()?.TenantId ?? string.Empty;
            var lockedAtUtc = lockedUser.LastLockoutUtc ?? DateTime.UtcNow;
            _ = Task.Run(() => SendLimitedLockNoticeAsync(lockedUser, notice, tenantId, lockedAtUtc));
        }

        /// <summary>The background half of <see cref="NotifyAccountLockedAsync"/>. Never throws.</summary>
        private async Task SendLimitedLockNoticeAsync(User user, AccountLockNotice notice, string tenantId, DateTime lockedAtUtc)
        {
            try
            {
                if (!await _lockNoticeLimiter.TryAcquireAsync(tenantId, user.ItemId, DateTime.UtcNow))
                {
                    return;
                }

                await SendAccountLockedMailAsync(user, notice, tenantId, lockedAtUtc);
                await SendAccountLockedNoticeAsync(user);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Account locked notice could not be sent for user: {UserId}", user.ItemId);
            }
        }

        private async Task SendAccountLockedMailAsync(User user, AccountLockNotice notice, string tenantId, DateTime lockedAtUtc)
        {
            var lockoutUntilUtc = user.LockoutUntilUtc!.Value;
            try
            {
                var sendMailCommand = new SendMail
                {
                    Cc = Array.Empty<string>(),
                    Bcc = Array.Empty<string>(),
                    BodyDataContext = new Dictionary<string, string>
                    {
                        { "User.DisplayName", $"{user.FirstName} {user.LastName}" },
                        { "LockoutUntil", lockoutUntilUtc.ToString("g") },
                        { "LockoutReason", "Too many failed login attempts" },
                        { "LockedAtUtc", ToIsoUtc(lockedAtUtc) },
                        { "LockoutUntilUtc", ToIsoUtc(lockoutUntilUtc) },
                        { "DeviceInformation", notice.DeviceInformation ?? string.Empty },
                        { "IpAddress", notice.IpAddress ?? string.Empty },
                        { "ResetPasswordUrl", BuildResetPasswordUrl(tenantId) }
                    },
                    Language = user.Language ?? "en-US",
                    Purpose = "AccountLockedNotification",
                    To = new[] { NormalizeEmail(user.Email) }
                };

                await _identityAccessManagementService.SendEmailAsync(sendMailCommand);
                _logger.LogInformation("Account locked notification sent to user: {UserId}", user.ItemId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send account locked notification for user: {UserId}", user.ItemId);
            }
        }

        private async Task SendAccountLockedNoticeAsync(User user)
        {
            try
            {
                await SendAccountNotificationAsync(
                    user,
                    BuiltInNotificationNames.AccountLocked,
                    "Account locked",
                    "Your account was locked after too many failed sign-in attempts.",
                    new Dictionary<string, object?>
                    {
                        ["userId"] = user.ItemId,
                        ["lockoutUntilUtc"] = user.LockoutUntilUtc,
                        ["reason"] = "too_many_failed_attempts"
                    });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send the in-app account locked notice for user: {UserId}", user.ItemId);
            }
        }

        /// <summary>
        /// The hosted forgot-password page of this IAM for the tenant, or empty (with a warning) when the
        /// IAM base URL is not configured.
        /// </summary>
        private string BuildResetPasswordUrl(string tenantId)
        {
            var baseUrl = IamHelper.GetConfiguredIamBaseUrl(_configuration).TrimEnd('/');
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                _logger.LogWarning("BLOCKS_IAM_BASE_URL is not configured; the account locked mail has no reset link");
                return string.Empty;
            }

            return $"{baseUrl}/oidc/forgot-password?tenant_id={Uri.EscapeDataString(tenantId)}";
        }

        private static string ToIsoUtc(DateTime value) =>
            DateTime.SpecifyKind(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value, DateTimeKind.Utc)
                .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// Sends email notification when account is unlocked by admin.
        /// </summary>
        public async Task SendAccountUnlockedNotificationAsync(User user)
        {
            ArgumentNullException.ThrowIfNull(user);

            try
            {
                var sendMailCommand = new SendMail
                {
                    Cc = Array.Empty<string>(),
                    Bcc = Array.Empty<string>(),
                    BodyDataContext = new Dictionary<string, string>
                    {
                        { "User.DisplayName", $"{user.FirstName} {user.LastName}" },
                        { "UnlockTime", DateTime.UtcNow.ToString("g") }
                    },
                    Language = user.Language ?? "en-US",
                    Purpose = "AccountUnlockedNotification",
                    To = new[] { NormalizeEmail(user.Email) }
                };

                var recipientEmail = sendMailCommand.To.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(recipientEmail))
                {
                    await _identityAccessManagementService.SendEmailAsync(sendMailCommand);
                    _logger.LogInformation("Account unlocked notification sent to user: {UserId}", user.ItemId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send account unlocked notification for user: {UserId}", user.ItemId);
            }

            await SendAccountNotificationAsync(
                user,
                BuiltInNotificationNames.AccountUnlocked,
                "Account unlocked",
                "Your account was unlocked.",
                new Dictionary<string, object?> { ["userId"] = user.ItemId });
        }

        /// <summary>
        /// Lock and unlock often run without a signed-in user (failed login), so there may be no context
        /// organization: then one notice goes out per organization the account belongs to.
        /// </summary>
        private async Task SendAccountNotificationAsync(
            User user, string configurationName, string title, string description, Dictionary<string, object?> fields)
        {
            var bc = BlocksContext.GetContext();
            var organizationIds = string.IsNullOrWhiteSpace(bc?.OrganizationId)
                ? (user.OrganizationIds ?? new List<string>()).Where(o => !string.IsNullOrWhiteSpace(o)).Distinct().ToList()
                : new List<string> { bc!.OrganizationId };
            if (organizationIds.Count == 0)
            {
                organizationIds.Add(string.Empty);
            }

            foreach (var organizationId in organizationIds)
            {
                await _notificationSender.TrySendAsync(new BuiltInNotification(
                    bc?.TenantId,
                    configurationName,
                    BuiltInNotificationSender.Recipients(user.ItemId),
                    BuiltInNotificationSender.Payload(configurationName, title, description, fields: fields),
                    organizationId,
                    IncludeImpersonatedActor: false));
            }
        }

        private static string NormalizeEmail(string? email)
        {
            return string.IsNullOrWhiteSpace(email) ? string.Empty : email.Trim().ToLowerInvariant();
        }
    }
}
