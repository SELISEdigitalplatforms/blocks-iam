using Iam.DomainService.Notifications;
﻿using Blocks.Genesis;
using FluentValidation;
using Iam.DomainService.Accounts;
using Iam.DomainService.Actions;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Enums;
using Iam.DomainService.GrantExistence;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Dtos;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Shared.Serialization;
using Iam.DomainService.Utilities;
using Iam.DomainService.Users.RequestModel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Blocks.Genesis.Entities.Iam;

namespace Iam.DomainService.Users
{
    public class UserManagementMutationService : IUserManagementMutationService
    {
        private const string DefaultOrganizationId = "default";
        private const string NotFoundMessage = "Not found";
        private const string OrganizationIdKey = "organizationId";
        private const string RolesKey = "Roles";
        private const int MaxPermissionsPerUser = UserIdentityRules.MaxPermissionsPerUser;
        private const string ActionByAdmin = "admin";

        /// <summary>The log target for a user that has no id yet; the email is kept out of the log.</summary>
        private const string NewUserTarget = "(new user)";
        private readonly ILogger<UserManagementMutationService> _logger;
        private readonly IValidator<CreateUserRequest> _createValidator;
        private readonly IValidator<UpdateUserRequest> _updateValidator;
        private readonly IValidator<UpdateMyAccountRequest> _myAccountValidator;
        private readonly IIdentityAccessManagementService _identityAccessManagementService;
        private readonly IUserRepository _userRepository;
        private readonly IIdentityAccessManagementRepository? _identityAccessManagementRepository;
        private readonly IResourceRepository? _resourceRepository;
        private readonly IMessageClient _messageClient;
        private readonly ICacheClient _cacheClient;
        private readonly ITenants _tenants;
        private readonly IHttpContextAccessor? _httpContextAccessor;
        private readonly IUserActivityDispatcher _userActivityDispatcher;
        private readonly IDefaultOidcClientResolver? _defaultOidcClientResolver;
        private readonly IConfiguration? _configuration;
        private readonly IUserSessionTerminator? _userSessionTerminator;
        private readonly IBuiltInNotificationSender? _notificationSender;
        private readonly IAccessGrantService? _accessGrant;
        private readonly IActionPublisher? _actionPublisher;
        private readonly IEmailSignupPolicy? _emailPolicy;
        private readonly IGrantExistenceCheck? _grantExistence;
        public UserManagementMutationService(
            ILogger<UserManagementMutationService> logger,
            IValidator<CreateUserRequest> createValidator,
            IValidator<UpdateUserRequest> updateValidator,
            IValidator<UpdateMyAccountRequest> myAccountValidator,
            IIdentityAccessManagementService identityAccessManagementService,
            IUserRepository userRepository,
            IMessageClient messageClient,
            ICacheClient cacheClient,
            ITenants tenants,
            IUserActivityDispatcher userActivityDispatcher,
            IIdentityAccessManagementRepository? identityAccessManagementRepository = null,
            IResourceRepository? resourceRepository = null,
            IHttpContextAccessor? httpContextAccessor = null,
            IDefaultOidcClientResolver? defaultOidcClientResolver = null,
            IConfiguration? configuration = null,
            IUserSessionTerminator? userSessionTerminator = null,
            IBuiltInNotificationSender? notificationSender = null,
            // Trailing and optional like the dependencies above; DI always supplies it. Without it
            // no access grant rule runs.
            IAccessGrantService? accessGrant = null,
            // Trailing and optional like the dependencies above; DI always supplies it.
            IActionPublisher? actionPublisher = null,
            // Trailing and optional like the dependencies above; DI always supplies it. Without it the
            // invite and SSO paths run no email rule (the validator paths still do).
            IEmailSignupPolicy? emailPolicy = null,
            // Trailing and optional like the dependencies above; DI always supplies it. Without it the admin
            // endpoints do not check that a role or permission exists.
            IGrantExistenceCheck? grantExistence = null
        )
        {
            _grantExistence = grantExistence;
            _actionPublisher = actionPublisher;
            _emailPolicy = emailPolicy;
            _logger = logger;
            _createValidator = createValidator;
            _updateValidator = updateValidator;
            _myAccountValidator = myAccountValidator;
            _identityAccessManagementService = identityAccessManagementService;
            _userRepository = userRepository;
            _messageClient = messageClient;
            _cacheClient = cacheClient;
            _tenants = tenants;
            _userActivityDispatcher = userActivityDispatcher;
            _identityAccessManagementRepository = identityAccessManagementRepository;
            _resourceRepository = resourceRepository;
            _httpContextAccessor = httpContextAccessor;
            _defaultOidcClientResolver = defaultOidcClientResolver;
            _configuration = configuration;
            _userSessionTerminator = userSessionTerminator;
            _notificationSender = notificationSender;
            _accessGrant = accessGrant;
        }

        public Task<BaseMutationResponse> CreateUserAsync(CreateUserRequest command) =>
            CreateUserCoreAsync(command, byAdmin: false);

        public Task<BaseMutationResponse> CreateUserByAdminAsync(CreateUserRequest command) =>
            CreateUserCoreAsync(command, byAdmin: true);

        /// <summary>The refusal users/create answers for an email that is already a member of the organization.</summary>
        public const string UserAlreadyMemberError = "user_already_member";
        public const string EmailNotAllowedError = "email_not_allowed";

        private async Task<BaseMutationResponse> CreateUserCoreAsync(CreateUserRequest command, bool byAdmin)
        {
            _logger.LogInformation("User creation start");

            var validationResult = await _createValidator.ValidateAsync(command);
            if (!validationResult.IsValid)
            {
                _logger.LogInformation("User creation end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = validationResult.Errors.ToDictionary(x => x.PropertyName, x => x.ErrorMessage)
                };
            }

            // What the caller sent, before the organization's stored member defaults fill in for an empty list.
            var (requestedRoles, requestedPermissions) = (command.Roles, command.Permissions);

            // Resolved before the existence check because both the caller guard and the merge below
            // need the normalized organization and its member defaults.
            await ApplyOrganizationDefaultsAsync(command);
            var organizationId = command.OrganizationId ?? DefaultOrganizationId;

            var organizationGuardFailure = ValidateCallerMayWriteToOrganization(organizationId);
            if (organizationGuardFailure != null)
            {
                _logger.LogInformation("User creation end -- Organization Guard Error");
                return organizationGuardFailure;
            }

            var permissionCountFailure = ValidatePermissionCount(command.Permissions);
            if (permissionCountFailure != null)
            {
                _logger.LogInformation("User creation end -- Permission Count Error");
                return permissionCountFailure;
            }

            // Inviting someone who is already in the organization used to replace their roles there,
            // which made the invite permission a role-change permission. The admin endpoint refuses it;
            // gRPC, queue and signup callers keep the old behaviour.
            User? existing = null;
            if (byAdmin)
            {
                existing = await _userRepository.GetUserByEmailAsync(command.Email);
                if (existing != null && IsOrganizationMember(existing, organizationId))
                {
                    _logger.LogInformation(
                        "User creation end -- email already belongs to organization {OrganizationId}", LogText.Clean(organizationId));
                    return new BaseMutationResponse
                    {
                        Errors = new Dictionary<string, string>
                        {
                            {
                                UserAlreadyMemberError,
                                "This user is already a member of the organization. Change their roles with users/access."
                            }
                        }
                    };
                }
            }

            var grantScope = await _accessGrant.GetScopeIfWiredAsync().ConfigureAwait(false);
            if (!await AuthorizeCreateUserAsync(grantScope, command).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }

            // The admin endpoint only: gRPC, queue and signup callers must not start failing on an unknown value.
            if (byAdmin)
            {
                var unknownGrants = await CheckGrantsExistAsync(existing, organizationId, requestedRoles, requestedPermissions).ConfigureAwait(false);
                if (unknownGrants != null)
                {
                    return new BaseMutationResponse { Errors = unknownGrants };
                }
            }

            var (existingUser, addedToOrganization, removedAccess) = await TryGrantOrganizationToExistingUserAsync(
                command.Email,
                organizationId,
                command.Roles,
                command.Permissions);

            if (existingUser != null)
            {
                await EndSessionsIfAccessRemovedAsync(grantScope, existingUser.ItemId, removedAccess, "access_replaced").ConfigureAwait(false);

                _logger.LogInformation(
                    "User creation end -- email already has an account; granted organization {OrganizationId} instead of creating a duplicate",
                    LogText.Clean(organizationId));

                // Only for an admin acting through the API. Anonymous signup and queue consumers also
                // land here, and an "added to organization" mail would be noise on those paths.
                if (command.NotifyUser && addedToOrganization && BlocksContext.GetContext()?.IsAuthenticated == true)
                {
                    await NotifyOrganizationMembershipChangedAsync(
                        existingUser, organizationId, null, IdpConstants.OrganizationMemberAddedMailPurpose);
                }

                return new BaseMutationResponse
                {
                    IsSuccess = true,
                    ItemId = existingUser.ItemId
                };
            }

            User createdUser;
            try
            {
                createdUser = await SaveNewUserAsync(command);
            }
            catch (ValidationException ex)
            {
                _logger.LogInformation("User creation end -- Signup Policy Validation Error");
                return new BaseMutationResponse
                {
                    Errors = ex.Errors.ToDictionary(x => x.PropertyName, x => x.ErrorMessage)
                };
            }

            var itemId = createdUser.ItemId;

            var inviter = BlocksContext.GetContext();
            await SendEvent(
                itemId, MutationEventType.Create, command.ClientId, command.RedirectUri, command.SendMail,
                inviter is { IsAuthenticated: true } ? inviter.UserId : null, organizationId);
            await PublishUserCreatedAsync(itemId, command);
            if (command.IsSelfSignup)
            {
                await PublishUserSignedUpAsync(createdUser, IamActionNames.SignupMethods.Email);
            }
            var bc = BlocksContext.GetContext();

            _logger.LogInformation("User creation end -- Success");
            return new BaseMutationResponse
            {
                IsSuccess = true,
                ItemId = itemId
            };
        }

        /// <summary>
        /// The errors for the roles and permissions a request gives <paramref name="user"/> (null for a new account)
        /// that do not exist in the organization; null when there are none. What the user already has there is
        /// not checked. Runs after the access grant check.
        /// </summary>
        private Task<Dictionary<string, string>?> CheckGrantsExistAsync(
            User? user, string organizationId, List<string>? roles, List<string>? permissions) =>
            _grantExistence.CheckIfWiredAsync(
                GrantLookup.InOrganization(organizationId),
                GrantField.Roles(nameof(CreateUserRequest.Roles), roles, user?.Roles?.GetValueOrDefault(organizationId)),
                GrantField.Permissions(nameof(CreateUserRequest.Permissions), permissions, user?.Permissions?.GetValueOrDefault(organizationId)));

        public async Task<BaseMutationResponse> CreateSignupUserWithoutOrganizationAsync(CreateUserRequest command)
        {
            ArgumentNullException.ThrowIfNull(command);
            _logger.LogInformation("Signup user creation without organization start");

            // The organization rule is the only one skipped: on a multi-org tenant it insists on an organization,
            // and having none is the whole point of this path. Every other rule (email, password, names) applies.
            var validationResult = await _createValidator.ValidateAsync(command);
            var validationErrors = validationResult.Errors
                .Where(x => x.PropertyName != nameof(CreateUserRequest.OrganizationId))
                .ToList();
            if (validationErrors.Count > 0)
            {
                _logger.LogInformation("Signup user creation without organization end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = validationErrors
                        .GroupBy(x => x.PropertyName)
                        .ToDictionary(g => g.Key, g => g.First().ErrorMessage)
                };
            }

            await ApplyDefaultLanguageAsync(command);

            // An account that appeared since the caller's own lookup is left exactly as it is: nothing is granted
            // and no second document is written for the email.
            var existingUser = await _userRepository.GetUserByEmailAsync(command.Email);
            if (existingUser != null)
            {
                _logger.LogInformation("Signup user creation without organization end -- email already has an account; nothing changed");
                return new BaseMutationResponse
                {
                    IsSuccess = true,
                    ItemId = existingUser.ItemId
                };
            }

            // MapUser keys roles and permissions by OrganizationId and cannot take a null key, so it is given an
            // empty one and the three membership collections are then cleared together.
            command.OrganizationId = string.Empty;
            command.Roles = [];
            command.Permissions = [];

            var user = MapUser(command);
            user.OrganizationIds = [];
            user.Roles = new Dictionary<string, List<string>>();
            user.Permissions = new Dictionary<string, List<string>>();

            await _userRepository.CreateUserAsync(user);
            await SendEvent(user.ItemId, MutationEventType.Create, command.ClientId, command.RedirectUri, command.SendMail);
            await PublishUserCreatedAsync(user.ItemId, command);
            if (command.IsSelfSignup)
            {
                await PublishUserSignedUpAsync(user, IamActionNames.SignupMethods.Email);
            }

            _logger.LogInformation("Signup user creation without organization end -- Success");
            return new BaseMutationResponse
            {
                IsSuccess = true,
                ItemId = user.ItemId
            };
        }


        /// <summary>Publishes an action after its change was saved. The publisher never throws and keeps only the payload fields the tenant listed.</summary>
        private Task PublishActionAsync(string action, object data, string? organizationId = null) =>
            _actionPublisher is null ? Task.CompletedTask : _actionPublisher.PublishAsync(action, data, organizationId);

        private Task PublishUserCreatedAsync(string userId, CreateUserRequest command) =>
            PublishUserCreatedAsync(userId, command.Roles, command.Permissions, command.UserCreationType, command.MfaEnabled);

        private Task PublishUserCreatedAsync(
            string userId, List<string> roles, List<string> permissions, UserCreationType creationType, bool mfaEnabled) =>
            PublishActionAsync(IamActionNames.UserCreated, new
            {
                userId,
                roles,
                permissions,
                creationType = creationType.ToString(),
                mfaEnabled
            });

        public Task PublishBatchUserCreatedActionAsync(User user, string organizationId)
        {
            ArgumentNullException.ThrowIfNull(user);
            return PublishUserCreatedAsync(
                user.ItemId,
                AccessGrantRules.GrantsIn(user.Roles, organizationId).ToList(),
                AccessGrantRules.GrantsIn(user.Permissions, organizationId).ToList(),
                user.UserCreationType,
                user.MfaEnabled);
        }

        public async Task PublishSelfSignupCreatedAsync(User user, string method)
        {
            ArgumentNullException.ThrowIfNull(user);

            // Explicit organization, as on the SSO path: BlocksContext carries none on an anonymous sign-up.
            var organizationId = user.OrganizationIds?.FirstOrDefault();
            await PublishActionAsync(IamActionNames.UserCreated, new
            {
                userId = user.ItemId,
                roles = organizationId == null ? [] : AccessGrantRules.GrantsIn(user.Roles, organizationId).ToList(),
                permissions = organizationId == null ? [] : AccessGrantRules.GrantsIn(user.Permissions, organizationId).ToList(),
                creationType = user.UserCreationType.ToString(),
                mfaEnabled = user.MfaEnabled
            }, organizationId);
            await PublishUserSignedUpAsync(user, method);
        }

        /// <summary>
        /// Anonymous signup has no organization in <c>BlocksContext</c>, so the organization the user joined is
        /// passed explicitly. The payload holds ids and flags only: no email, name, phone or secret.
        /// </summary>
        public Task PublishUserSignedUpAsync(User user, string method)
        {
            var organizationId = user.OrganizationIds?.FirstOrDefault();
            var roles = organizationId != null && user.Roles != null && user.Roles.TryGetValue(organizationId, out var orgRoles)
                ? orgRoles
                : [];

            return PublishActionAsync(IamActionNames.UserSignedUp, new
            {
                userId = user.ItemId,
                organizationId,
                method,
                status = RequiresActivation(user) ? "pending_activation" : "active",
                roles,
                mfaEnabled = user.MfaEnabled
            }, organizationId);
        }

        private async Task SendEvent(
            string itemId,
            MutationEventType mutationEventType,
            string? clientId = null,
            string? redirectUri = null,
            bool sendMail = true,
            string? invitedBy = null,
            string? organizationId = null)
        {
            _logger.LogInformation("User mutation event -- initiate");
            await _messageClient.SendToConsumerAsync(
                new ConsumerMessage<UserMutationEvent>
                {
                    ConsumerName = IdpConstants.IamUserQueue,
                    Payload = new UserMutationEvent
                    {
                        ItemId = itemId,
                        Action = mutationEventType,
                        // The email is built by the consumer, which only loads the User —
                        // so the originating app's OIDC context has to travel on the message.
                        ClientId = clientId,
                        RedirectUri = redirectUri,
                        SendMail = sendMail,
                        InvitedBy = invitedBy,
                        OrganizationId = organizationId
                    }
                }
            );
            _logger.LogInformation("User mutation event -- sent");
        }

        /// <summary>
        /// Pins the command to a concrete organization and fills in that organization's member
        /// defaults. Shared by the create path and the grant-to-existing-user path so a user ends
        /// up with the same roles whichever way they were added. Idempotent: running it twice on
        /// the same command changes nothing.
        /// </summary>
        private async Task ApplyOrganizationDefaultsAsync(CreateUserRequest command)
        {
            await ApplyDefaultLanguageAsync(command);

            var tenantConfig = await _resourceRepository.GetTenantConfigurationAsync();
            command.OrganizationId = tenantConfig?.IsMultiOrgEnabled ?? false
            ? string.IsNullOrWhiteSpace(command.OrganizationId) ? DefaultOrganizationId : command.OrganizationId
            : DefaultOrganizationId;

            var organization = null as Organization;
            if (command.OrganizationId != DefaultOrganizationId)
            {
                organization = await _resourceRepository.GetOrganizationById(command.OrganizationId);
            }

            if(command.Roles == null || command.Roles.Count == 0)
            {
                command.Roles = organization != null && organization.DefaultRoleForMembers != null && organization.DefaultRoleForMembers.Count > 0
                    ? organization.DefaultRoleForMembers
                    : [];
            }

            command.Permissions ??= organization != null && organization.DefaultPermissionsForMembers != null && organization.DefaultPermissionsForMembers.Count > 0
                    ? organization.DefaultPermissionsForMembers
                    : [];
        }

        /// <summary>A user created without a language gets the project default, else "en-US".</summary>
        private async Task ApplyDefaultLanguageAsync(CreateUserRequest command)
        {
            if (string.IsNullOrWhiteSpace(command.Language))
            {
                command.Language = LanguageDefaults.ProjectDefault(await _userRepository.GetIamConfigurationAsync());
            }
        }

        /// <summary>
        /// The single place every creation path asks "does this email already have an account?".
        /// <para>
        /// The lookup is deliberately tenant-wide rather than organization-scoped. <c>User.OrganizationIds</c>
        /// is a list and <c>Roles</c> / <c>Permissions</c> are dictionaries keyed by organization, so one
        /// account is meant to span organizations. An organization-scoped lookup answers "no such user"
        /// for an account that exists in a different organization -- and answers it for *every*
        /// organization when <c>OrganizationIds</c> is empty -- which is what produced two documents
        /// for one email.
        /// </para>
        /// <para>
        /// Returns the existing account with the requested organization granted, or <c>null</c> when the
        /// email is new and the caller should go on to create one. <c>AddedToOrganization</c> is true
        /// only when the account did not already belong to the organization.
        /// </para>
        /// <para>
        /// Account lifecycle is deliberately not consulted here. There is no way to disable an account
        /// yet, and when that feature arrives the intended answer is to reactivate on invite rather
        /// than refuse -- so the decision belongs with that feature, not with this lookup.
        /// </para>
        /// </summary>
        private async Task<(User? User, bool AddedToOrganization, bool RemovedAccess)> TryGrantOrganizationToExistingUserAsync(
            string email,
            string organizationId,
            List<string>? roles,
            List<string>? permissions)
        {
            var existingUser = await _userRepository.GetUserByEmailAsync(email);
            if (existingUser == null)
            {
                return (null, false, false);
            }

            var addedToOrganization = !IsOrganizationMember(existingUser, organizationId);
            var removedAccess = RemovesAccess(existingUser, organizationId, roles, permissions);

            GrantOrganization(existingUser, organizationId, roles, permissions);

            existingUser.LastUpdatedDate = DateTime.UtcNow;
            existingUser.LastUpdatedBy = BlocksContext.GetContext()?.UserId ?? existingUser.ItemId;

            await _userRepository.UpdateUserAsync(existingUser);

            return (existingUser, addedToOrganization, removedAccess);
        }

        /// <summary>
        /// The same three-way membership test as <c>OrganizationAccessResolver.HasOrganizationAccess</c>,
        /// which lives in the Authentication project and so cannot be called from here.
        /// </summary>
        private static bool IsOrganizationMember(User user, string organizationId) =>
            user.OrganizationIds.Contains(organizationId)
            || user.Roles.ContainsKey(organizationId)
            || user.Permissions.ContainsKey(organizationId);

        /// <summary>
        /// Tells <paramref name="user"/> they were added to or removed from an organization. It is
        /// informational and goes out after the change is saved, so it must never fail the caller:
        /// any error here is logged and swallowed. A tenant with no template for the purpose is the
        /// mail service's concern, which then sends nothing.
        /// </summary>
        private async Task NotifyOrganizationMembershipChangedAsync(
            User user,
            string organizationId,
            Organization? organization,
            string mailPurpose)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                _logger.LogInformation("Organization membership mail skipped for {UserId} -- no email", user.ItemId);
                return;
            }

            try
            {
                var context = BlocksContext.GetContext();
                var isDefaultOrganization = string.Equals(organizationId, DefaultOrganizationId, StringComparison.Ordinal);

                if (organization == null && !isDefaultOrganization && _resourceRepository != null)
                {
                    organization = await _resourceRepository.GetOrganizationById(organizationId);
                }

                var applicationName = string.IsNullOrWhiteSpace(context?.TenantId)
                    ? null
                    : _tenants.GetTenantByID(context.TenantId)?.Name;

                var displayName = $"{user.FirstName} {user.LastName}".Trim();

                // BlocksContext stores an absent claim as "", so ?? alone would never reach UserName.
                var changedBy = string.IsNullOrWhiteSpace(context?.DisplayName) ? context?.UserName : context.DisplayName;

                var dataContext = new Dictionary<string, string>
                {
                    { "DisplayName", string.IsNullOrWhiteSpace(displayName) ? user.Email : displayName },
                    { "UserName", user.UserName ?? user.Email },
                    { "Email", user.Email },
                    { "OrganizationId", organizationId },
                    { "OrganizationName", organization?.Name ?? (isDefaultOrganization ? "Default" : organizationId) },
                    { "ApplicationName", applicationName ?? string.Empty },
                    { "ChangedBy", changedBy ?? string.Empty }
                };

                await _identityAccessManagementService.SendEmailAsync(new SendMail
                {
                    Cc = Array.Empty<string>(),
                    Bcc = Array.Empty<string>(),
                    SubjectDataContext = new Dictionary<string, string>(dataContext),
                    BodyDataContext = dataContext,
                    Language = user.Language ?? "en-US",
                    Purpose = mailPurpose,
                    To = new[] { NormalizeEmail(user.Email) }
                });

                _logger.LogInformation("Organization membership mail {Purpose} queued for {UserId} in {OrganizationId}",
                    mailPurpose, user.ItemId, LogText.Clean(organizationId));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Organization membership mail {Purpose} could not be queued for {UserId} in {OrganizationId}",
                    mailPurpose, user.ItemId, LogText.Clean(organizationId));
            }
        }

        /// <summary>
        /// Places <paramref name="user"/> in <paramref name="organizationId"/> and sets that
        /// organization's roles and permissions.
        /// <para>
        /// Membership is read the same three ways <c>OrganizationAccessResolver.HasOrganizationAccess</c>
        /// reads it -- an organization can have been granted through a <c>Roles</c> or <c>Permissions</c>
        /// key without ever reaching <c>OrganizationIds</c>. Testing <c>OrganizationIds</c> alone would
        /// read such a member as a new joiner and overwrite the roles they already hold with an empty
        /// list. Falling back to what is already stored means an omitted list never clears anything,
        /// and neither does an empty one unless <paramref name="emptyListClears"/> is set, while
        /// <c>OrganizationIds</c> is brought back in step with the other two.
        /// </para>
        /// </summary>
        /// <param name="emptyListClears">
        /// True only for a users/access request on a user who already belongs to the organization: a
        /// list it sends empty is the new, empty list. False on the invite and create paths, which
        /// only place the user in the organization.
        /// </param>
        private static void GrantOrganization(
            User user,
            string organizationId,
            List<string>? roles,
            List<string>? permissions,
            bool emptyListClears = false)
        {
            if (!user.OrganizationIds.Contains(organizationId))
            {
                user.OrganizationIds.Add(organizationId);
            }

            user.Roles[organizationId] = NextGrants(roles, user.Roles, organizationId, emptyListClears);
            user.Permissions[organizationId] = NextGrants(permissions, user.Permissions, organizationId, emptyListClears);
        }

        /// <summary>The list <see cref="GrantOrganization"/> stores for one organization.</summary>
        private static List<string> NextGrants(
            List<string>? requested,
            Dictionary<string, List<string>> stored,
            string organizationId,
            bool emptyListClears) =>
            requested is not null && (requested.Count > 0 || emptyListClears)
                ? requested
                : stored.GetValueOrDefault(organizationId, []);

        /// <summary>The access grant refusal; the controller answers it with 403.</summary>
        private static BaseMutationResponse GrantNotAllowed() =>
            new() { IsSuccess = false, Errors = AccessGrantErrors.Create() };

        /// <summary>
        /// Deactivate and activate switch the whole account off or on, in every organization it
        /// belongs to, so only a tenant-wide caller may run them: the default organization or a
        /// platform call. A signed-in user or client of the default organization follows the access
        /// grant rules there, and only a top user stands in for the system user, for users it may
        /// manage and never itself. An organization caller removes the user from its organization
        /// (users/revoke-access) instead. Null when allowed; otherwise the errors to answer with.
        /// </summary>
        private async Task<Dictionary<string, string>?> AccountStatusDenialAsync(string userId)
        {
            if (await _accessGrant.AuthorizeAccountStatusChangeIfWiredAsync(userId).ConfigureAwait(false))
            {
                return null;
            }

            return _accessGrant!.CurrentCaller().IsTenantWideCaller
                ? AccessGrantErrors.Create()
                : AccessGrantErrors.CreateDefaultOrganizationRequired();
        }

        /// <summary>
        /// True when writing these lists through <see cref="GrantOrganization"/> would take at least
        /// one role or permission away from the user in the organization (R12). An omitted list keeps
        /// what is stored, and so does an empty one unless <paramref name="emptyListClears"/> is set.
        /// </summary>
        private static bool RemovesAccess(
            User user,
            string organizationId,
            List<string>? roles,
            List<string>? permissions,
            bool emptyListClears = false) =>
            AccessGrantRules.Delta(AccessGrantRules.GrantsIn(user.Roles, organizationId), roles, emptyListClears).Removed.Count > 0
            || AccessGrantRules.Delta(AccessGrantRules.GrantsIn(user.Permissions, organizationId), permissions, emptyListClears).Removed.Count > 0;

        /// <summary>True when the user holds at least one role or permission in the organization.</summary>
        private static bool HoldsAccessIn(User user, string organizationId) =>
            AccessGrantRules.GrantsIn(user.Roles, organizationId).Any()
            || AccessGrantRules.GrantsIn(user.Permissions, organizationId).Any();

        /// <summary>
        /// R4 with R3 for a list replace of the user's access in the scope's organization, plus the
        /// R11 warning for the roles it adds.
        /// </summary>
        private async Task<bool> AuthorizeAccessChangeAsync(
            GrantScope? scope,
            User user,
            List<string>? roles,
            List<string>? permissions,
            bool emptyListClears = false)
        {
            if (scope is null || scope.IsSystem)
            {
                return true;
            }

            var (addedRoles, _) = AccessGrantRules.Delta(
                AccessGrantRules.GrantsIn(user.Roles, scope.OrganizationId), roles, emptyListClears);
            await _accessGrant.WarnOnPolicyPowerIfWiredAsync(scope, addedRoles).ConfigureAwait(false);
            return _accessGrant.AuthorizeScopeIfWired(scope, s =>
                AccessGrantRules.CheckAccessChange(s, user, roles, permissions, emptyListClears));
        }

        /// <summary>R12 for one user, when the write took at least one role or permission away.</summary>
        private Task EndSessionsIfAccessRemovedAsync(GrantScope? scope, string userId, bool removedAccess, string reason) =>
            removedAccess
                ? _accessGrant.EndSessionsAfterRemovalIfWiredAsync(scope, [userId], reason)
                : Task.CompletedTask;

        /// <summary>The bag exactly as it would be stored, so R10 compares what will actually land.</summary>
        private static Dictionary<string, object>? NormalizeAttributes(Dictionary<string, object>? attributes) =>
            attributes is null ? null : AttributeNormalizer.Normalize(attributes, AttributePolicy.Internal);

        /// <summary>
        /// The access grant gate for users/create. A new account is a plain grant: R1 on
        /// its roles, R2 on its permissions, R10 on its access attributes. An email that already has
        /// an account is not created but has its access in the organization replaced, so it is
        /// checked like users/access: R4 on the delta and R3 on the account as stored.
        /// </summary>
        private async Task<bool> AuthorizeCreateUserAsync(GrantScope? scope, CreateUserRequest command)
        {
            if (scope is null || scope.IsSystem)
            {
                return true;
            }

            var existing = await _userRepository.GetUserByEmailAsync(command.Email).ConfigureAwait(false);
            if (existing is not null)
            {
                return await AuthorizeAccessChangeAsync(scope, existing, command.Roles, command.Permissions).ConfigureAwait(false);
            }

            return _accessGrant.AuthorizeScopeIfWired(scope, s =>
                    AccessGrantRules.CheckAccessAttributes(s, NewUserTarget, null, NormalizeAttributes(command.Attributes)))
                && await _accessGrant.AuthorizeGrantIfWiredAsync(scope, command.Roles, command.Permissions).ConfigureAwait(false);
        }

        /// <summary>
        /// The per-organization permission cap, as a check the grant paths can run before writing.
        /// <c>ProcessCreateUserAsync</c> enforces the same rule for a brand new account by throwing;
        /// granting an organization to an existing account has to enforce it too, or an invite
        /// becomes a way around the cap.
        /// </summary>
        private static BaseMutationResponse? ValidatePermissionCount(List<string>? permissions)
        {
            if (permissions is not { Count: > MaxPermissionsPerUser })
            {
                return null;
            }

            return new BaseMutationResponse
            {
                Errors = new Dictionary<string, string>
                {
                    { nameof(CreateUserRequest.Permissions), $"A maximum of {MaxPermissionsPerUser} permissions can be added with any user permission." }
                }
            };
        }

        /// <summary>
        /// Mirrors the guard in <see cref="UpdateUserAccessControlAsync"/>: an organization-scoped
        /// caller may only place a user in its own organization, and only the tenant-wide "default"
        /// context may name any organization. Needed here because the create paths now grant access
        /// to an *existing* account, so an unchecked <c>OrganizationId</c> from a request body would
        /// let one organization's admin hand out roles inside another's.
        /// <para>
        /// A caller carrying no organization at all -- anonymous signup, queue consumers, the SSO
        /// consent exchange -- is left alone: there is no caller organization to compare against, and
        /// those paths do not take the organization from a browser-supplied body.
        /// </para>
        /// </summary>
        private static BaseMutationResponse? ValidateCallerMayWriteToOrganization(string? organizationId)
        {
            var context = BlocksContext.GetContext();

            // The exemption is keyed on having no identity at all -- anonymous signup, queue
            // consumers, the SSO consent exchange -- not on a blank organization. An *authenticated*
            // caller whose token carries no organization, or carries the "no-org" sentinel, is
            // refused like any other, so a token cannot buy tenant-wide reach by omitting the claim.
            if (context is null || !context.IsAuthenticated)
            {
                return null;
            }

            var callerOrganizationId = context.OrganizationId;

            if (string.Equals(callerOrganizationId, DefaultOrganizationId, StringComparison.Ordinal)
                || string.Equals(callerOrganizationId, organizationId, StringComparison.Ordinal))
            {
                return null;
            }

            return new BaseMutationResponse
            {
                Errors = new Dictionary<string, string>
                {
                    { nameof(CreateUserRequest.OrganizationId), "Other org user can not add/update" }
                }
            };
        }

        public async Task<string> ProcessCreateUserAsync(CreateUserRequest command) =>
            (await SaveNewUserAsync(command)).ItemId;

        private async Task<User> SaveNewUserAsync(CreateUserRequest command)
        {
            await ApplyOrganizationDefaultsAsync(command);

            if (command.Permissions != null && command.Permissions.Count > MaxPermissionsPerUser)
            {
                throw new ValidationException(new[]
                {
                    new FluentValidation.Results.ValidationFailure(
                        nameof(command.Permissions),
                        $"A maximum of {MaxPermissionsPerUser} permissions can be added with any user permission.")
                });
            }

            var user = MapUser(command);
            await _userRepository.CreateUserAsync(user);

            return user;
        }

        public User MapUser(CreateUserRequest command)
        {
            var id = string.IsNullOrWhiteSpace(command.UserId) ? Guid.NewGuid().ToString() : command.UserId;
            var bc = BlocksContext.GetContext();
            var tenantId = bc?.TenantId;
            var tenant = !string.IsNullOrWhiteSpace(tenantId) ? _tenants.GetTenantByID(tenantId) : null;

            var normalizedEmail = NormalizeEmail(command.Email);
            var normalizedUserName = NormalizeIdentity(string.IsNullOrWhiteSpace(command.UserName) ? command.Email : command.UserName);

            var user = new User
            {
                ItemId = id,
                CreatedDate = DateTime.Now,
                CreatedBy = bc?.UserId ?? id,
                LastUpdatedDate = DateTime.Now,
                LastUpdatedBy = bc?.UserId ?? id,
                Email = normalizedEmail,
                UserName = normalizedUserName,
                Password = string.IsNullOrWhiteSpace(command.Password) ? string.Empty : _identityAccessManagementService.HashPassword(command.Password, tenant?.TenantSalt),
                PasswordSetTime = string.IsNullOrWhiteSpace(command.Password) ? DateTime.MinValue : DateTime.Now,
                PasswordChangedAtUtc = string.IsNullOrWhiteSpace(command.Password) ? null : DateTime.UtcNow,
                LastCredentialRotationAtUtc = string.IsNullOrWhiteSpace(command.Password) ? null : DateTime.UtcNow,
                PhoneNumber = command.PhoneNumber ?? string.Empty,
                Language = LanguageDefaults.Resolve(command.Language, null),
                Salutation = command.Salutation ?? string.Empty,
                FirstName = command.FirstName ?? string.Empty,
                LastName = command.LastName ?? string.Empty,
                Platform = command.Platform,
                UserCreationType = command.UserCreationType,
                UserPassType = command.UserPassType,
                Tags = command.Tags ?? new List<string>(),
                VerifiedType = command.VerifiedType,
                ProfileImageUrl = command.ProfileImageUrl,
                ProfileImageId = command.ProfileImageId,
                AllowedLogInType = command.AllowedLogInType,
                MfaEnabled = command.MfaEnabled,
                UserMfaType = command.UserMfaType,
                MfaMethods = new List<UserMfaEnrollment>(),
                MailPurpose = string.IsNullOrWhiteSpace(command.MailPurpose) ? "AccountActivation" : command.MailPurpose,
                ProvisioningSource = ResolveProvisioningSource(command.UserCreationType),
                // Active is false here, so the account is pending whatever VerifiedType says; activation sets both.
                Status = UserLifecycleStatus.PendingVerification,
                EmailVerifiedAtUtc = command.VerifiedType == UserVerifiedType.Email ? DateTime.UtcNow : null,
                PhoneVerifiedAtUtc = command.VerifiedType is UserVerifiedType.Sms or UserVerifiedType.WhatsApp ? DateTime.UtcNow : null,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                TokenVersion = 1,
                FailedLoginCount = 0,
                LastFailedLoginUtc = null,
                LockoutUntilUtc = null,
                TermsAcceptedAtUtc = null,
                PrivacyAcceptedAtUtc = null,
                ExternalIdentities = new List<ExternalIdentity>(),
                Attributes = AttributeNormalizer.Normalize(command.Attributes, AttributePolicy.Internal),
            };

            if (!string.IsNullOrWhiteSpace(command.OrganizationId) && !user.OrganizationIds.Contains(command.OrganizationId)) 
                 user.OrganizationIds.Add(command.OrganizationId) ;

            user.Roles = !user.Roles.ContainsKey(command.OrganizationId)?  new Dictionary<string, List<string>> { [command.OrganizationId] = command.Roles ?? [] }: user.Roles;
            user.Permissions = !user.Permissions.ContainsKey(command.OrganizationId)?  new Dictionary<string, List<string>> { [command.OrganizationId] = command.Permissions ?? [] }: user.Permissions;

            return user;
        }

        public async Task<BaseMutationResponse> UpdateUserAsync(UpdateUserRequest command)
        {
            _logger.LogInformation("User update start");

            var validationResult = _updateValidator.Validate(command);

            if (!validationResult.IsValid)
            {
                _logger.LogInformation("User update end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = validationResult.Errors.ToDictionary(x => x.PropertyName, x => x.ErrorMessage)
                };
            }

            var user = await _userRepository.GetUserByIdAsync(command.ItemId);
            if (user == null)
            {
                _logger.LogInformation("User update end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { "ItemId", NotFoundMessage }
                    }
                };
            }

            // R3 on the user, and R10 on any access attribute the new bag would change.
            if (!await _accessGrant.AuthorizeCurrentCallerIfWiredAsync(scope =>
                    AccessGrantRules.CheckManageUser(scope, user)
                    ?? AccessGrantRules.CheckAccessAttributes(scope, user.ItemId, user.Attributes, NormalizeAttributes(command.Attributes))).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }

            var blocksContext = BlocksContext.GetContext();
            var organizationId = !string.IsNullOrWhiteSpace(command.OrganizationId) ? command.OrganizationId: blocksContext.OrganizationId;

            if (organizationId == null && (blocksContext?.OrganizationId == null || blocksContext?.OrganizationId == DefaultOrganizationId))
            {
                organizationId = DefaultOrganizationId;
            }

            if (organizationId == null)
            {
                _logger.LogInformation("User update end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { "OrganizationId", "User does not belong to the organization in context" }
                    }
                };
            }

            WarnOnRetiredFields(command.UnmappedFields, command.ItemId);

            var patch = new ProfilePatch(
                command.Salutation, command.FirstName, command.LastName, command.PhoneNumber,
                command.Language, command.ProfileImageUrl, command.ProfileImageId,
                command.Tags, command.Attributes);
            var changedFields = ChangedProfileFields(user, patch);
            ApplyProfileFields(user, patch);

            user.LastUpdatedDate = DateTime.UtcNow;
            user.LastUpdatedBy = blocksContext?.UserId ?? user.ItemId;

            // Membership is not a side effect of editing a profile. Adding the context
            // organization here enrolled users as a by-product of a name change.
            // UpdateUserAccessControlAsync owns OrganizationIds.

            var result = await _userRepository.UpdateUserAsync(user);

            if (!result)
            {
                _logger.LogInformation("User update end -- Error");
                return new BaseMutationResponse();
            }

            _logger.LogInformation("User update end -- Success");

            await PublishActionAsync(IamActionNames.UserUpdated, new { userId = user.ItemId, by = ActionByAdmin });

            await NotifyUserUpdatedAsync(user, blocksContext, changedFields);

            return new BaseMutationResponse
            {
                IsSuccess = true,
                ItemId = user.ItemId
            };
        }

        /// <summary>
        /// Tells a user an admin changed their profile. Only the field names go out, never the
        /// values. Not sent when nothing changed or the actor is the user. Best effort.
        /// </summary>
        private Task NotifyUserUpdatedAsync(User user, BlocksContext? blocksContext, IReadOnlyList<string> changedFields)
        {
            if (changedFields.Count == 0 || string.Equals(user.ItemId, blocksContext?.UserId, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            return _notificationSender.TrySendAsync(new BuiltInNotification(
                blocksContext?.TenantId,
                BuiltInNotificationNames.UserUpdated,
                BuiltInNotificationSender.Recipients(user.ItemId),
                BuiltInNotificationSender.Payload(
                    BuiltInNotificationNames.UserUpdated,
                    "Your profile was updated",
                    "An admin updated your profile.",
                    fields: new Dictionary<string, object?>
                    {
                        ["userId"] = user.ItemId,
                        ["changedFields"] = changedFields
                    }),
                blocksContext?.OrganizationId,
                IncludeImpersonatedActor: false));
        }

        /// <summary>The names (never the values) of the fields the patch really changes.</summary>
        private static List<string> ChangedProfileFields(User user, ProfilePatch patch)
        {
            var changed = new List<string>();
            AddIfChanged(changed, "salutation", patch.Salutation, user.Salutation);
            AddIfChanged(changed, "firstName", patch.FirstName, user.FirstName);
            AddIfChanged(changed, "lastName", patch.LastName, user.LastName);
            AddIfChanged(changed, "phoneNumber", patch.PhoneNumber, user.PhoneNumber);
            AddIfChanged(changed, "language", patch.Language, user.Language);
            AddIfChanged(changed, "profileImageUrl", patch.ProfileImageUrl, user.ProfileImageUrl);
            AddIfChanged(changed, "profileImageId", patch.ProfileImageId, user.ProfileImageId);

            if (patch.Tags is not null && !patch.Tags.SequenceEqual(user.Tags ?? new List<string>(), StringComparer.Ordinal))
            {
                changed.Add("tags");
            }

            if (patch.Attributes is not null
                && JsonSerializer.Serialize(AttributeNormalizer.Normalize(patch.Attributes, AttributePolicy.Internal))
                   != JsonSerializer.Serialize(user.Attributes))
            {
                changed.Add("attributes");
            }

            return changed;
        }

        private static void AddIfChanged(List<string> changed, string name, string? incoming, string? current)
        {
            if (incoming is not null && !string.Equals(incoming, current, StringComparison.Ordinal))
            {
                changed.Add(name);
            }
        }

        /// <summary>
        /// Sparse update of the caller's own profile. Same apply routine as
        /// <see cref="UpdateUserAsync"/>, so the guard semantics cannot drift between the admin and
        /// self-service surfaces; the subject is taken from the context rather than the payload.
        /// </summary>
        public async Task<BaseMutationResponse> UpdateMyAccountAsync(UpdateMyAccountRequest command)
        {
            ArgumentNullException.ThrowIfNull(command);

            _logger.LogInformation("My account update start");

            var blocksContext = BlocksContext.GetContext();
            var userId = blocksContext?.UserId;

            if (string.IsNullOrWhiteSpace(userId))
            {
                _logger.LogInformation("My account update end -- No authenticated user");
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string> { { "ItemId", NotFoundMessage } }
                };
            }

            var validationResult = _myAccountValidator.Validate(command);
            if (!validationResult.IsValid)
            {
                _logger.LogInformation("My account update end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = validationResult.Errors.ToDictionary(x => x.PropertyName, x => x.ErrorMessage)
                };
            }

            var user = await _userRepository.GetUserByIdAsync(userId);
            if (user == null)
            {
                _logger.LogInformation("My account update end -- Not found");
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string> { { "ItemId", NotFoundMessage } }
                };
            }

            // R10: the caller's own access attributes are power over data, so it may only give up
            // values here, never add ones it does not already hold.
            if (!await _accessGrant.AuthorizeCurrentCallerIfWiredAsync(scope =>
                    AccessGrantRules.CheckAccessAttributes(scope, user.ItemId, user.Attributes, NormalizeAttributes(command.Attributes))).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }

            WarnOnRetiredFields(command.UnmappedFields, userId);

            ApplyProfileFields(user, new ProfilePatch(
                command.Salutation, command.FirstName, command.LastName, command.PhoneNumber,
                command.Language, command.ProfileImageUrl, command.ProfileImageId,
                Tags: null, command.Attributes));

            user.LastUpdatedDate = DateTime.UtcNow;
            user.LastUpdatedBy = userId;

            if (!await _userRepository.UpdateUserAsync(user))
            {
                _logger.LogInformation("My account update end -- Error");
                return new BaseMutationResponse();
            }

            _logger.LogInformation("My account update end -- Success");

            await PublishActionAsync(IamActionNames.UserUpdated, new { userId = user.ItemId, by = "self" });

            return new BaseMutationResponse { IsSuccess = true, ItemId = user.ItemId };
        }

        /// <summary>
        /// One field of a sparse profile update. <c>null</c> means the caller did not mention the
        /// field; an empty string, list or dictionary means they asked for it to be cleared.
        /// </summary>
        private sealed record ProfilePatch(
            string? Salutation,
            string? FirstName,
            string? LastName,
            string? PhoneNumber,
            string? Language,
            string? ProfileImageUrl,
            string? ProfileImageId,
            List<string>? Tags,
            Dictionary<string, object>? Attributes);

        /// <summary>
        /// The single place the sparse contract is enforced. Every line is a null guard rather than
        /// a <c>?? string.Empty</c>: the coalescing form wrote an empty string over a field the
        /// caller never mentioned, which is what made an omission destructive.
        /// </summary>
        private static void ApplyProfileFields(User user, ProfilePatch patch)
        {
            if (patch.Salutation is not null) user.Salutation = patch.Salutation;
            if (patch.FirstName is not null) user.FirstName = patch.FirstName;
            if (patch.LastName is not null) user.LastName = patch.LastName;
            if (patch.PhoneNumber is not null) user.PhoneNumber = patch.PhoneNumber;
            if (patch.Language is not null) user.Language = patch.Language;
            if (patch.ProfileImageUrl is not null) user.ProfileImageUrl = patch.ProfileImageUrl;
            if (patch.ProfileImageId is not null) user.ProfileImageId = patch.ProfileImageId;
            if (patch.Tags is not null) user.Tags = patch.Tags;

            if (patch.Attributes is not null)
            {
                user.Attributes = AttributeNormalizer.Normalize(patch.Attributes, AttributePolicy.Internal);
            }
        }

        /// <summary>
        /// Roles, permissions and MFA state left this endpoint for the services that own them. The
        /// binder skips unmatched properties, so a caller still sending them would get a 200 and no
        /// change at all - this turns that silence into a log line.
        /// </summary>
        private void WarnOnRetiredFields(Dictionary<string, JsonElement>? unmapped, string? userId)
        {
            if (unmapped is null || unmapped.Count == 0)
            {
                return;
            }

            var retired = unmapped.Keys
                .Where(key => RetiredUpdateFields.Contains(key))
                .ToList();

            if (retired.Count > 0)
            {
                _logger.LogWarning(
                    "User update for {UserId} carried retired field(s) {Fields}; ignored. Roles and permissions belong to POST users/access, MFA state to the MFA endpoints.",
                    LogText.Clean(userId), LogText.Clean(string.Join(", ", retired)));
            }
        }

        private static readonly HashSet<string> RetiredUpdateFields =
            new(StringComparer.OrdinalIgnoreCase) { "roles", "permissions", "mfaEnabled", "userMfaType", "itemId", OrganizationIdKey };

        public async Task<BaseResponse> DeactivateUserAsync(DeactivateUserRequest request)
        {
            var statusDenial = await AccountStatusDenialAsync(request.UserId).ConfigureAwait(false);
            if (statusDenial is not null)
            {
                return new BaseResponse { IsSuccess = false, Errors = statusDenial };
            }

            var user = await _userRepository.GetUserByIdAsync(request.UserId);
            if (user == null)
            {
                return new BaseResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { "user_not_found", $"No user found with id {request.UserId}" } } };
            }

            user.Active = false;
            user.Status = UserLifecycleStatus.Disabled;
            user.StatusReason = "deactivated";
            user.DeactivatedAtUtc = DateTime.UtcNow;
            user.DeactivatedBy = BlocksContext.GetContext()?.UserId ?? request.UserId;
            user.LastUpdatedBy = BlocksContext.GetContext()?.UserId ?? request.UserId;
            user.LastUpdatedDate = DateTime.Now;

            var update = _userRepository.UpdateUserAsync(user);
            await Task.WhenAll(
            update,
            _messageClient.SendToConsumerAsync(new ConsumerMessage<UserStatusChangedEvent>
            {
                ConsumerName = IdpConstants.IamUserQueue,
                Payload = new UserStatusChangedEvent
                {
                    UserId = request.UserId,
                    IsActive = false
                }
            }));

            // A deactivated account keeps no live session: its refresh tokens and IdP session
            // accounts end now, the same way password reset / change end them.
            await EndAllSessionsAsync(request.UserId, "user_deactivated");

            if (update.Result)
            {
                await PublishActionAsync(IamActionNames.UserDeactivated, new { userId = user.ItemId });

                await _notificationSender.TrySendAsync(new BuiltInNotification(
                    BlocksContext.GetContext()?.TenantId,
                    BuiltInNotificationNames.UserDeactivated,
                    BuiltInNotificationSender.Recipients(user.ItemId),
                    BuiltInNotificationSender.Payload(
                        BuiltInNotificationNames.UserDeactivated,
                        "Account deactivated",
                        "An admin deactivated your account.",
                        fields: new Dictionary<string, object?> { ["userId"] = user.ItemId }),
                    BlocksContext.GetContext()?.OrganizationId));
            }

            return new BaseResponse { IsSuccess = true };
        }

        // Inline, so the sessions are dead before the response goes out; the logout-all queue is
        // only the backup for when that fails (or no terminator is wired). Same pattern as
        // AccountService.EndAllSessionsAsync.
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
                    _logger.LogError(ex, "Ending sessions inline failed for user {UserId}; queueing logout-all", LogText.Clean(userId));
                }
            }

            try
            {
                await _identityAccessManagementService.SendToQueueAsync(IdpConstants.AuthenticationQueue, new LogoutAllEvent
                {
                    UserId = userId
                });
            }
            catch (Exception ex)
            {
                // The account is already deactivated and every refresh is refused by the account-state
                // guard, so a lost logout-all only leaves dead sessions behind; it must not fail the call.
                _logger.LogError(ex, "Queueing logout-all failed for deactivated user {UserId}", LogText.Clean(userId));
            }
        }

        public async Task<BaseMutationResponse> ActivateUserAsync(ActivateUserByAdminRequest request)
        {
            var statusDenial = await AccountStatusDenialAsync(request.UserId).ConfigureAwait(false);
            if (statusDenial is not null)
            {
                return new BaseMutationResponse { Errors = statusDenial };
            }

            if (string.IsNullOrWhiteSpace(request.UserId))
            {
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(request.UserId), "UserId is required" }
                    }
                };
            }

            if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length < 3)
            {
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(request.Reason), "A reason is required (minimum 3 characters)" }
                    }
                };
            }

            var user = await _userRepository.GetUserByIdAsync(request.UserId);
            if (user == null)
            {
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(request.UserId), $"No user found with id {request.UserId}" }
                    }
                };
            }

            if (user.Active && user.Status == UserLifecycleStatus.Active)
            {
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(request.UserId), "User is already active" }
                    }
                };
            }

            var blocksContext = BlocksContext.GetContext();
            var actorUserId = blocksContext?.UserId ?? request.UserId;

            user.Active = true;
            user.IsVerified = true;
            user.Status = UserLifecycleStatus.Active;
            user.StatusReason = "activated";
            user.ActivatedAtUtc = DateTime.UtcNow;
            user.ActivatedBy = actorUserId;
            user.DeactivatedAtUtc = null;
            user.DeactivatedBy = null;
            user.LockoutUntilUtc = null;
            user.FailedLoginCount = 0;
            user.LastFailedLoginUtc = null;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.LastUpdatedBy = actorUserId;
            user.LastUpdatedDate = DateTime.Now;

            await Task.WhenAll(
                _userRepository.UpdateUserAsync(user),
                _messageClient.SendToConsumerAsync(new ConsumerMessage<UserStatusChangedEvent>
                {
                    ConsumerName = IdpConstants.IamUserQueue,
                    Payload = new UserStatusChangedEvent
                    {
                        UserId = request.UserId,
                        IsActive = true
                    }
                }));

            await SendEvent(user.ItemId, MutationEventType.Update);
            await PublishActionAsync(IamActionNames.UserActivated, new { userId = user.ItemId, via = ActionByAdmin });

            await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
            {
                UserId = user.ItemId,
                ActorUserId = actorUserId,
                Category = UserActivityCategory.Account,
                Event = "USER_ACTIVATED",
                Source = "iam-user-mutation",
                Entity = "User",
                EntityId = user.ItemId,
                ReasonCode = "ADMIN_REINSTATE",
                Metadata = new Dictionary<string, string>
                {
                    { "reason", request.Reason }
                }
            });

            _logger.LogInformation("User activation end -- Success for {Id}", user.ItemId);
            return new BaseMutationResponse
            {
                IsSuccess = true,
                ItemId = user.ItemId
            };
        }

        public async Task<BaseMutationResponse> ActivateAndLinkSocialIdentityAsync(ActivateAndLinkSocialIdentityRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.UserId))
            {
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(request.UserId), "UserId is required" }
                    }
                };
            }

            if (string.IsNullOrWhiteSpace(request.Provider))
            {
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(request.Provider), "Provider is required" }
                    }
                };
            }

            if (string.IsNullOrWhiteSpace(request.ProviderUserId))
            {
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(request.ProviderUserId), "ProviderUserId is required" }
                    }
                };
            }

            var user = await _userRepository.GetUserByIdAsync(request.UserId);
            if (user == null)
            {
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(request.UserId), $"No user found with id {request.UserId}" }
                    }
                };
            }

            if (user.Active && user.IsVerified)
            {
                return new BaseMutationResponse
                {
                    IsSuccess = true,
                    ItemId = user.ItemId
                };
            }

            if (user.Status == UserLifecycleStatus.Disabled)
            {
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { "account_disabled", "This account has been disabled by an administrator. Please contact support." }
                    }
                };
            }

            var blocksContext = BlocksContext.GetContext();
            var actorUserId = blocksContext?.UserId ?? request.UserId;

            user.Active = true;
            user.IsVerified = true;
            user.Status = UserLifecycleStatus.Active;
            user.StatusReason = "activated_via_social_link";
            user.ActivatedAtUtc = DateTime.UtcNow;
            user.ActivatedBy = actorUserId;
            user.EmailVerifiedAtUtc = DateTime.UtcNow;
            user.VerifiedType = user.VerifiedType == UserVerifiedType.None
                ? UserVerifiedType.Email
                : user.VerifiedType;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.FailedLoginCount = 0;
            user.LastFailedLoginUtc = null;
            user.LockoutUntilUtc = null;
            user.LastUpdatedBy = actorUserId;
            user.LastUpdatedDate = DateTime.Now;

            if (user.ExternalIdentities == null)
            {
                user.ExternalIdentities = new List<ExternalIdentity>();
            }

            var alreadyLinked = user.ExternalIdentities.Any(ei =>
                string.Equals(ei.Provider, request.Provider, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ei.ProviderUserId, request.ProviderUserId, StringComparison.OrdinalIgnoreCase));

            if (!alreadyLinked)
            {
                user.ExternalIdentities.Add(new ExternalIdentity
                {
                    Provider = request.Provider,
                    ProviderUserId = request.ProviderUserId,
                    Issuer = request.Issuer ?? request.Provider,
                    LinkedAtUtc = DateTime.UtcNow
                });
            }

            var updated = await _userRepository.UpdateUserAsync(user);
            if (!updated)
            {
                _logger.LogError("ActivateAndLinkSocialIdentityAsync -- Repository update failed for user {Id}", user.ItemId);
                return new BaseMutationResponse();
            }

            await Task.WhenAll(
                _messageClient.SendToConsumerAsync(new ConsumerMessage<UserStatusChangedEvent>
                {
                    ConsumerName = IdpConstants.IamUserQueue,
                    Payload = new UserStatusChangedEvent
                    {
                        UserId = user.ItemId,
                        IsActive = true
                    }
                }));

            await SendEvent(user.ItemId, MutationEventType.Update);
            await PublishActionAsync(IamActionNames.UserActivated, new { userId = user.ItemId, via = "social" });

            await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
            {
                UserId = user.ItemId,
                ActorUserId = actorUserId,
                Category = UserActivityCategory.Account,
                Event = "USER_ACTIVATED_VIA_SOCIAL_LINK",
                Source = "iam-user-mutation",
                Entity = "User",
                EntityId = user.ItemId,
                ReasonCode = "SOCIAL_SIGNUP_RECOVERY",
                Metadata = new Dictionary<string, string>
                {
                    { "provider", request.Provider },
                    { "issuer", request.Issuer ?? request.Provider }
                }
            });

            _logger.LogInformation("User activation via social link -- Success for {Id} provider={Provider}", user.ItemId, LogText.Clean(request.Provider));
            return new BaseMutationResponse
            {
                IsSuccess = true,
                ItemId = user.ItemId
            };
        }

        public async Task ExecuteUserMutationCommandAsync(UserMutationEvent command)
        {
            _logger.LogInformation("User Mutation event -- initiate");

            var user = await _userRepository.GetUserByIdAsync(command.ItemId);

            // The activation mail belongs to account creation only. Update is also raised by
            // revoke-access and the activate paths, for users who already exist (and are
            // usually active), and mailing them a fresh activation link there reads as a
            // re-invitation. A caller can also opt out of it on create with SendMail = false; the
            // activity event below is published either way.
            if (command.Action == MutationEventType.Create && command.SendMail)
            {
                await SendInvitationMailAsync(user, command);
            }

            await PublishUserActivityAsync(user, command.Action);
        }

        /// <summary>
        /// Sends the activation mail and, when it cannot be queued, tells the inviter. The notification is
        /// fire-and-forget and never changes the outcome: a queue error still reaches the consumer's retry.
        /// </summary>
        private async Task SendInvitationMailAsync(User user, UserMutationEvent command)
        {
            string? failure;
            try
            {
                failure = await SendActivationAsync(user, command.ClientId, command.RedirectUri);
            }
            catch
            {
                await NotifyInvitationMailFailedAsync(user, command, InvitationMailFailureReasons.QueueError);
                throw;
            }

            if (failure != null)
            {
                await NotifyInvitationMailFailedAsync(user, command, failure);
            }
        }

        private Task NotifyInvitationMailFailedAsync(User user, UserMutationEvent command, string reason) =>
            _notificationSender.InvitationMailFailedAsync(
                BlocksContext.GetContext()?.TenantId, command.InvitedBy, command.OrganizationId, user.ItemId, reason);

        /// <returns>Null when the mail was queued, otherwise the failure reason code.</returns>
        private async Task<string?> SendActivationAsync(User user, string? clientId = null, string? redirectUri = null)
        {
            _logger.LogInformation("Send Activation for {Id}", user.ItemId);
            var config = await _userRepository.GetIamConfigurationAsync();
            var key = Guid.NewGuid().ToString("n");
            var bc = BlocksContext.GetContext();
            var path = $"{(config.IsOidcEnabled ? IdpConstants.OidcActivateRoute + bc.TenantId : config.AccountActivationPath)}?code={key}&lang={user.Language}";

            // Only the OIDC flow has a client to return to; the legacy activation path is
            // left exactly as it was.
            if (config.IsOidcEnabled)
            {
                path = await IamHelper.AppendOidcReturnContextAsync(path, clientId, redirectUri, _defaultOidcClientResolver);
            }

            if (!IamHelper.TryBuildUserActionUrl(
                    config, path, out var accountActivationUri, _httpContextAccessor,
                    logger: _logger, appConfiguration: _configuration))
            {
                _logger.LogWarning("Activation URL could not be built for user {Id}", user.ItemId);
                return InvitationMailFailureReasons.LinkNotBuilt;
            }

            await AccountCodes.IssueAsync(_cacheClient, AccountCodes.Activation, key, user.ItemId, config.ActivationUrlLifetimeInMinutes * 60);

            var mailPurpose = string.IsNullOrWhiteSpace(user.MailPurpose) ? "AccountActivation" : user.MailPurpose;
            var result = await _identityAccessManagementService.SendActivationToEmailAsync(user, accountActivationUri, mailPurpose);

            await _userRepository.InsertUserKeyMapAsync(new UserKeyMap
            {
                ItemId = Guid.NewGuid().ToString(),
                Key = key,
                UserId = user.ItemId,
                IssueDate = DateTime.Now,
                ExpireDate = DateTime.Now.AddMinutes(config.ActivationUrlLifetimeInMinutes),
                Value = accountActivationUri,
                MailPurpose = mailPurpose
            });

            _logger.LogInformation("Send Activation for {Id} is {Send}", user.ItemId, result ? "sent" : "not sent");
            if (result)
            {
                return null;
            }

            return string.IsNullOrWhiteSpace(user.Email)
                ? InvitationMailFailureReasons.NoEmailAddress
                : InvitationMailFailureReasons.NotQueued;
        }

        private async Task<bool> PublishUserActivityAsync(User user, MutationEventType mutationEventType)
        {
            await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
            {
                UserId = user.ItemId,
                Category = UserActivityCategory.Resource,
                Event = ResolveTimelineEvent(user, mutationEventType),
                Source = "iam-user-mutation",
                Entity = "User",
                EntityId = user.ItemId
            });
            return true;
        }

        public Task<BaseMutationResponse> UpdateUserAccessControlAsync(UpdateUserAccessControlRequest command) =>
            UpdateUserAccessControlCoreAsync(command, byAdmin: false);

        public Task<BaseMutationResponse> UpdateUserAccessControlByAdminAsync(UpdateUserAccessControlRequest command)
        {
            ArgumentNullException.ThrowIfNull(command);
            return UpdateUserAccessControlCoreAsync(command, byAdmin: true);
        }

        private async Task<BaseMutationResponse> UpdateUserAccessControlCoreAsync(UpdateUserAccessControlRequest command, bool byAdmin)
        {
            _logger.LogInformation("Update User Access Control start");

            var user = await _userRepository.GetUserByIdAsync(command.UserId);
            if (user == null)
            {
                _logger.LogInformation("Update User Access Control end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(command.UserId), NotFoundMessage }
                    }
                };
            }

            var blocksContext = BlocksContext.GetContext();
            var organizationId = string.IsNullOrWhiteSpace(command.OrganizationId)
                ? blocksContext?.OrganizationId
                : command.OrganizationId;

            // Named explicitly, the way the revoke side already does. Without it a caller carrying
            // no organization reaches the write with a null key and the roles dictionary throws.
            if (string.IsNullOrWhiteSpace(organizationId))
            {
                _logger.LogInformation("Update User Access Control end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(command.OrganizationId), "OrganizationId is required" }
                    }
                };
            }

            if (!string.Equals(blocksContext?.OrganizationId, DefaultOrganizationId, StringComparison.Ordinal)
                && !string.Equals(blocksContext?.OrganizationId, organizationId, StringComparison.Ordinal))
            {
                _logger.LogInformation("Update User Access Control end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(command.OrganizationId), "Other org user can not add/update" }
                    }
                };
            }

            Organization? organization = null;
            if (!string.Equals(organizationId, DefaultOrganizationId, StringComparison.Ordinal))
            {
                organization = await _resourceRepository.GetOrganizationById(organizationId);
                if (organization == null)
                {
                    _logger.LogInformation("Update User Access Control end -- Validation Error");
                    return new BaseMutationResponse
                    {
                        Errors = new Dictionary<string, string>
                        {
                            { nameof(command.OrganizationId), "Organization not found" }
                        }
                    };
                }
            }

            if (command.Permissions != null && command.Permissions.Count > MaxPermissionsPerUser)
            {
                _logger.LogInformation("Update User Access Control end -- Validation Error");
                return new BaseMutationResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(command.Permissions), $"A maximum of {MaxPermissionsPerUser} permissions can be added with any user permission." }
                    }
                };
            }

            // For a user who already belongs to the organization this request edits their access: a list
            // it sends is stored exactly as sent, so [] takes the last role or permission away, and both
            // lists empty leaves the user in the organization with no access. For a user who does not
            // belong yet it adds them (the invite dialogs send [] and []), and the lists start as sent.
            // An omitted (null) list keeps what is stored either way.
            var emptyListClears = IsOrganizationMember(user, organizationId);

            var grantScope = await _accessGrant.GetScopeIfWiredAsync().ConfigureAwait(false);
            if (!await AuthorizeAccessChangeAsync(grantScope, user, command.Roles, command.Permissions, emptyListClears).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }

            if (byAdmin)
            {
                var unknownGrants = await CheckGrantsExistAsync(user, organizationId, command.Roles, command.Permissions).ConfigureAwait(false);
                if (unknownGrants != null)
                {
                    return new BaseMutationResponse { Errors = unknownGrants };
                }
            }

            var addedToOrganization = !IsOrganizationMember(user, organizationId);
            var removedAccess = RemovesAccess(user, organizationId, command.Roles, command.Permissions, emptyListClears);

            GrantOrganization(user, organizationId, command.Roles, command.Permissions, emptyListClears);

            user.LastUpdatedDate = DateTime.UtcNow;
            user.LastUpdatedBy = blocksContext?.UserId ?? user.ItemId;

            var result = await _userRepository.UpdateUserAsync(user);
            if (!result)
            {
                _logger.LogError("Update User Access Control end -- Repository Error for UserId {UserId}", LogText.Clean(command.UserId));
                return new BaseMutationResponse();
            }

            await EndSessionsIfAccessRemovedAsync(grantScope, user.ItemId, removedAccess, "access_replaced").ConfigureAwait(false);

            if (command.NotifyUser && addedToOrganization)
            {
                await NotifyOrganizationMembershipChangedAsync(
                    user, organizationId, organization, IdpConstants.OrganizationMemberAddedMailPurpose);
            }

            await NotifyRolesChangedAsync(user.ItemId, blocksContext?.UserId, organizationId, "updated");

            await PublishActionAsync(IamActionNames.UserRolesChanged, new
            {
                userId = user.ItemId,
                change = "set",
                // An omitted list is null on the request now; keep the payload's array shape.
                roles = command.Roles ?? [],
                permissions = command.Permissions ?? []
            });


            _logger.LogInformation("Update User Access Control end -- Success");
            return new BaseMutationResponse
            {
                IsSuccess = true,
                ItemId = user.ItemId
            };
        }

        public async Task<BaseMutationResponse> RevokeUserAccessControlAsync(RevokeUserAccessControlRequest command)
        {
            _logger.LogInformation("Revoke User Access Control start");

            if (string.IsNullOrWhiteSpace(command.UserId))
            {
                _logger.LogInformation("Revoke User Access Control end -- Validation Error");
                return new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(command.UserId), "UserId is required" }
                    }
                };
            }

            var user = await _userRepository.GetUserByIdAsync(command.UserId);
            if (user == null)
            {
                _logger.LogInformation("Revoke User Access Control end -- Validation Error");
                return new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(command.UserId), NotFoundMessage }
                    }
                };
            }

            var blocksContext = BlocksContext.GetContext();
            var organizationId = string.IsNullOrWhiteSpace(command.OrganizationId)
                ? blocksContext?.OrganizationId
                : command.OrganizationId;

            if (string.IsNullOrWhiteSpace(organizationId))
            {
                _logger.LogInformation("Revoke User Access Control end -- Validation Error");
                return new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(command.OrganizationId), "OrganizationId is required" }
                    }
                };
            }

            if (string.Equals(command.UserId, blocksContext?.UserId, StringComparison.Ordinal))
            {
                _logger.LogInformation("Revoke User Access Control end -- Validation Error");
                return new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(command.UserId), "You cannot revoke your own access" }
                    }
                };
            }

            if (!string.Equals(blocksContext?.OrganizationId, DefaultOrganizationId, StringComparison.Ordinal)
                && !string.Equals(blocksContext?.OrganizationId, organizationId, StringComparison.Ordinal))
            {
                _logger.LogInformation("Revoke User Access Control end -- Validation Error");
                return new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { nameof(command.OrganizationId), "Other org user can not revoke" }
                    }
                };
            }

            Organization? organization = null;
            if (!string.Equals(organizationId, DefaultOrganizationId, StringComparison.Ordinal))
            {
                organization = await _resourceRepository.GetOrganizationById(organizationId);
                if (organization == null)
                {
                    _logger.LogInformation("Revoke User Access Control end -- Validation Error");
                    return new BaseMutationResponse
                    {
                        IsSuccess = false,
                        Errors = new Dictionary<string, string>
                        {
                            { nameof(command.OrganizationId), "Organization not found" }
                        }
                    };
                }
            }

            // R3: revoking takes away every role and permission the user holds here, so each must
            // be one the caller could grant. A non-member holds nothing here, so it passes.
            var grantScope = await _accessGrant.GetScopeIfWiredAsync().ConfigureAwait(false);
            if (!_accessGrant.AuthorizeScopeIfWired(grantScope, scope =>
                    AccessGrantRules.CheckManageUser(scope, user, requireMembership: false)))
            {
                return GrantNotAllowed();
            }

            // Revoking an organization the user never belonged to still succeeds, but must not tell
            // them they were removed from it.
            var wasMember = IsOrganizationMember(user, organizationId);
            var removedAccess = HoldsAccessIn(user, organizationId);

            user.OrganizationIds.Remove(organizationId);
            user.Roles.Remove(organizationId);
            user.Permissions.Remove(organizationId);

            user.LastUpdatedDate = DateTime.UtcNow;
            user.LastUpdatedBy = blocksContext?.UserId ?? user.ItemId;

            var result = await _userRepository.UpdateUserAsync(user);
            if (!result)
            {
                _logger.LogError("Revoke User Access Control end -- Repository Error for UserId {UserId}", LogText.Clean(command.UserId));
                return new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string>
                    {
                        { "Repository", "Failed to update user" }
                    }
                };
            }

            await EndSessionsIfAccessRemovedAsync(grantScope, user.ItemId, removedAccess, "access_revoked").ConfigureAwait(false);

            await SendEvent(user.ItemId, MutationEventType.Update);
            await PublishActionAsync(IamActionNames.UserRolesChanged, new
            {
                userId = user.ItemId,
                change = "revoke",
                roles = Array.Empty<string>(),
                permissions = Array.Empty<string>()
            });

            await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
            {
                UserId = user.ItemId,
                Category = UserActivityCategory.Resource,
                Event = "USER_ACCESS_REVOKED",
                Source = "iam-user-access-control",
                Entity = "User",
                EntityId = user.ItemId,
                Metadata = new Dictionary<string, string>
                {
                    { OrganizationIdKey, organizationId }
                }
            });

            if (command.NotifyUser && wasMember)
            {
                await NotifyOrganizationMembershipChangedAsync(
                    user, organizationId, organization, IdpConstants.OrganizationMemberRemovedMailPurpose);
            }

            await NotifyRolesChangedAsync(user.ItemId, blocksContext?.UserId, organizationId, "revoked");

            _logger.LogInformation("Revoke User Access Control end -- Success");
            return new BaseMutationResponse
            {
                IsSuccess = true,
                ItemId = user.ItemId
            };
        }

        public async Task<bool> CreateUserByEmailAsync(CreateUserByEmailEvent @event)
        {
            _logger.LogInformation("User creation start from CreateUserByEmail");
            var tenantConfig = await _resourceRepository.GetTenantConfigurationAsync();

            var email = NormalizeEmail(@event.Email);

            var organizationId = (tenantConfig?.IsMultiOrgEnabled ?? false)
                ? (string.IsNullOrWhiteSpace(@event.OrganizationId) ? DefaultOrganizationId : @event.OrganizationId)
                : DefaultOrganizationId;

            var roles = @event.Roles ?? tenantConfig?.DefaultRolesForNewUserOnSignUp ?? new List<string>();
            var permissions = @event.Permissions ?? tenantConfig?.DefaultPermissionsForNewUserOnSignUp ?? new List<string>();

            if (ValidatePermissionCount(permissions) != null)
            {
                _logger.LogInformation("User creation end -- Permission Count Error -- CreateUserByEmail");
                await ReportCreateUserByEmailRefusedAsync(@event, "too_many_permissions");
                return false;
            }

            // Inviting an email that already has an account is a join, not a signup: the invited
            // organization is granted on that account rather than opening a second one for the
            // same person.
            var (existingUser, _, _) = await TryGrantOrganizationToExistingUserAsync(email, organizationId, roles, permissions);

            if (existingUser != null)
            {
                _logger.LogInformation("User already exists for CreateUserByEmail; granted the invited organization instead of creating a duplicate");

                // An account that cannot sign in yet still needs an activation key, even though it exists.
                if (RequiresActivation(existingUser))
                {
                    var (existingUserKey, existingUserKeyExpiry) = await CreateUserByEmailActivationProcessAsync(existingUser, @event.EventType);
                    await SendCreateUserByEmailPostEventAsync(@event, existingUser.ItemId, existingUserKey, existingUserKeyExpiry);
                }
                else
                {
                    await SendCreateUserByEmailPostEventAsync(@event, existingUser.ItemId, string.Empty, null);
                }

                return true;
            }

            // The event carries no validator, so the email rules are checked here before a new account is made.
            if (!await IsEmailAllowedAsync(email, EmailCheckScope.Full))
            {
                _logger.LogInformation("User creation end -- Email not allowed -- CreateUserByEmail");
                await ReportCreateUserByEmailRefusedAsync(@event, "email_not_allowed");
                return false;
            }

            var command = new CreateUserRequest
            {
                Email = email,
                UserCreationType = UserCreationType.Service,
                MailPurpose = @event.EventType,
                OrganizationId = organizationId,
                Roles = roles,
                Permissions = permissions
            };

            string itemId;
            try
            {
                itemId = await ProcessCreateUserAsync(command);
            }
            catch (ValidationException)
            {
                _logger.LogInformation("User creation end -- Signup Policy Validation Error -- CreateUserByEmail");
                await ReportCreateUserByEmailRefusedAsync(@event, "signup_policy_not_met");
                return false;
            }

            await ProcessCreateUserByEmailAfterActionAsync(@event, itemId);
            await PublishUserCreatedAsync(itemId, command);

            _logger.LogInformation("User creation end -- Success -- CreateUserByEmail");
            return true;
        }

        public async Task<bool> ProcessCreateUserByEmailAfterActionAsync(CreateUserByEmailEvent @event, string userId)
        {
            var user = await _userRepository.GetUserByIdAsync(userId);

            var (key, keyExpiresAtUtc) = await CreateUserByEmailActivationProcessAsync(user, @event.EventType);

            await PublishUserActivityAsync(user, MutationEventType.Create);

            await SendCreateUserByEmailPostEventAsync(@event, userId, key, keyExpiresAtUtc);

            return true;
        }

        /// <summary>An account that is inactive or unverified cannot sign in yet, so it still needs an activation key.</summary>
        private static bool RequiresActivation(User user) => !user.Active || !user.IsVerified;

        private async Task SendCreateUserByEmailPostEventAsync(CreateUserByEmailEvent @event, string userId, string key, DateTime? keyExpiresAtUtc)
        {
            await _identityAccessManagementService.SendToQueueAsync(@event.EventQueue, new CreateUserByEmailPostEvent
            {
                Key = key,
                UserId = userId,
                EventType = @event.EventType,
                TenantId = @event.TenantId,
                ForceInvitation = @event.ForceInvitation,
                KeyExpiresAtUtc = keyExpiresAtUtc,
                Success = true,
                RequestedByUserId = @event.RequestedByUserId,
            });
        }

        /// <summary>Answers a refused request, only when its sender asked for refusals.</summary>
        private async Task ReportCreateUserByEmailRefusedAsync(CreateUserByEmailEvent @event, string failureReason)
        {
            if (!@event.ReportFailure)
            {
                return;
            }

            await _identityAccessManagementService.SendToQueueAsync(@event.EventQueue, new CreateUserByEmailPostEvent
            {
                Key = string.Empty,
                UserId = string.Empty,
                EventType = @event.EventType,
                TenantId = @event.TenantId,
                ForceInvitation = @event.ForceInvitation,
                Success = false,
                FailureReason = failureReason,
                Email = @event.Email,
                RequestedByUserId = @event.RequestedByUserId,
            });
        }

        public async Task<(string key, DateTime expiresAtUtc)> CreateUserByEmailActivationProcessAsync(User user, string eventType)
        {
            var config = await _userRepository.GetIamConfigurationAsync();

            var key = Guid.NewGuid().ToString("n");
            var expiresAtUtc = DateTime.UtcNow.AddMinutes(config.ActivationUrlLifetimeInMinutes);

            await AccountCodes.IssueAsync(_cacheClient, AccountCodes.Activation, key, user.ItemId, config.ActivationUrlLifetimeInMinutes * 60);

            await _userRepository.InsertUserKeyMapAsync(new UserKeyMap
            {
                ItemId = Guid.NewGuid().ToString(),
                Key = key,
                UserId = user.ItemId,
                IssueDate = DateTime.UtcNow,
                ExpireDate = expiresAtUtc,
                MailPurpose = eventType
            });

            return (key, expiresAtUtc);
        }

        async Task<TenantConfiguration> IUserManagementMutationService.GetTenantConfigurationAsync()
        {
            return await _resourceRepository.GetTenantConfigurationAsync();
        }

        public async Task<BaseMutationResponse> CreateUserFromSsoAsync(CreateUserViaSsoRequest command)
        {
            _logger.LogInformation("User creation start");

            var tenantConfig = await _resourceRepository.GetTenantConfigurationAsync();
            command.OrganizationId = tenantConfig?.IsMultiOrgEnabled ?? false 
            ? string.IsNullOrWhiteSpace(command.OrganizationId) ? DefaultOrganizationId : command.OrganizationId
            : DefaultOrganizationId;
            var organization = null as Organization;
            if (command.OrganizationId != DefaultOrganizationId)
            {
                organization = await _resourceRepository.GetOrganizationById(command.OrganizationId);
            }


            if(command.Roles == null || command.Roles.Count == 0)
            {
                command.Roles = organization != null && organization.DefaultRoleForMembers != null && organization.DefaultRoleForMembers.Count > 0
                    ? organization.DefaultRoleForMembers
                    : new List<string>();
            }
            
            if(command.Permissions == null)
            {
                command.Permissions = organization != null && organization.DefaultPermissionsForMembers != null && organization.DefaultPermissionsForMembers.Count > 0
                    ? organization.DefaultPermissionsForMembers
                    : new List<string>();
            }

            // SSO consent reaches this method on every exchange, not only for unknown emails, so
            // without a lookup here each sign-in minted another account. An email that already has
            // one is signing in, not signing up: grant the organization and skip the welcome mail.
            var (existingUser, _, _) = await TryGrantOrganizationToExistingUserAsync(
                command.Email,
                command.OrganizationId,
                command.Roles,
                command.Permissions);

            if (existingUser != null)
            {
                _logger.LogInformation(
                    "User creation end -- email already has an account; granted organization {OrganizationId} instead of creating a duplicate via SSO",
                    command.OrganizationId);

                return new BaseMutationResponse
                {
                    IsSuccess = true,
                    ItemId = existingUser.ItemId
                };
            }

            // SSO: the provider checked the mailbox, so only the tenant's own email rules apply.
            if (!await IsEmailAllowedAsync(command.Email, EmailCheckScope.TenantOnly))
            {
                _logger.LogInformation("User creation end -- Email not allowed by the tenant's email rules -- SSO");
                return new BaseMutationResponse
                {
                    IsSuccess = false,
                    Errors = new Dictionary<string, string> { { EmailNotAllowedError, EmailDomainRules.TenantOnlyDomainsMessage } }
                };
            }

            var ssoUser = await SaveSsoUserAsync(command);
            var itemId = ssoUser.ItemId;

            _logger.LogInformation("User mutation event -- initiate");
            await _messageClient.SendToConsumerAsync(
                new ConsumerMessage<CreateUserViaSsoEvent>
                {
                    ConsumerName = IdpConstants.IamUserQueue,
                    Payload = new CreateUserViaSsoEvent
                    {
                        ItemId = itemId,
                        Action = MutationEventType.Create,
                        MailPurpose = command.MailPurpose,
                        SendWelcomeMail = command.SendWelcomeMail
                    }
                }
            );

            // The SSO path never sent iam.user.created before; the organization is explicit because
            // BlocksContext is empty on anonymous signup and on the SSO code exchange.
            await PublishActionAsync(IamActionNames.UserCreated, new
            {
                userId = itemId,
                roles = command.Roles,
                permissions = command.Permissions,
                creationType = command.UserCreationType.ToString(),
                mfaEnabled = false
            }, command.OrganizationId);
            await PublishUserSignedUpAsync(ssoUser, IamActionNames.SignupMethods.Social);

            _logger.LogInformation("User creation end -- Success");
            return new BaseMutationResponse
            {
                IsSuccess = true,
                ItemId = itemId
            };
        }

        private async Task<bool> IsEmailAllowedAsync(string? email, EmailCheckScope scope) =>
            _emailPolicy is null
            || string.IsNullOrWhiteSpace(email)
            || (await _emailPolicy.CheckAsync(email, scope)).IsAllowed;

        public async Task<string> ProcessSsoUserAsync(CreateUserViaSsoRequest command) =>
            (await SaveSsoUserAsync(command)).ItemId;

        private async Task<User> SaveSsoUserAsync(CreateUserViaSsoRequest command)
        {
            var blocksContext = BlocksContext.GetContext();
            var id = string.IsNullOrWhiteSpace(command.UserId) ? Guid.NewGuid().ToString() : command.UserId;
            var tenantId = blocksContext?.TenantId;
            var tenant = !string.IsNullOrWhiteSpace(tenantId) ? _tenants.GetTenantByID(tenantId) : null;
            
            var normalizedEmail = NormalizeEmail(command.Email);
            var language = string.IsNullOrWhiteSpace(command.Language)
                ? LanguageDefaults.ProjectDefault(await _userRepository.GetIamConfigurationAsync())
                : command.Language.Trim();

            var user = new User
            {
                ItemId = id,
                CreatedDate = DateTime.Now,
                CreatedBy = blocksContext?.UserId ?? id,
                LastUpdatedDate = DateTime.Now,
                LastUpdatedBy = blocksContext?.UserId ?? id,
                Email = normalizedEmail,
                UserName = normalizedEmail,
                Password = _identityAccessManagementService.HashPassword(Guid.NewGuid().ToString(), tenant?.TenantSalt),
                PasswordSetTime = DateTime.Now,
                PasswordChangedAtUtc = DateTime.UtcNow,
                LastCredentialRotationAtUtc = DateTime.UtcNow,
                PhoneNumber = command.PhoneNumber ?? string.Empty,
                Language = language,
                Salutation = command.Salutation ?? string.Empty,
                FirstName = command.FirstName ?? string.Empty,
                LastName = command.LastName ?? string.Empty,
                Platform = command.Platform,
                Roles = new Dictionary<string, List<string>> { [command.OrganizationId] = command.Roles ?? new List<string>() },
                Permissions = new Dictionary<string, List<string>> { [command.OrganizationId] = command.Permissions ?? new List<string>() },
                OrganizationIds = new List<string> { command.OrganizationId },
                UserCreationType = command.UserCreationType,
                UserPassType = UserPassType.None,
                Tags = new List<string>(),
                VerifiedType = UserVerifiedType.None,
                ProfileImageUrl = command.ProfileImageUrl,
                ProfileImageId = command.ProfileImageId,
                AllowedLogInType = command.AllowedLogInType,
                MailPurpose = command.MailPurpose,
                Active = command.Active,
                IsVerified = command.IsVerified,
                Status = command.Active ? UserLifecycleStatus.Active : UserLifecycleStatus.Suspended,
                ProvisioningSource = UserProvisioningSource.Social,
                EmailVerifiedAtUtc = DateTime.UtcNow,
                FailedLoginCount = 0,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                TokenVersion = 1,
                ExternalUserId = command.ExternalUserId,
                ExternalIdentities = string.IsNullOrWhiteSpace(command.ExternalUserId)
                    ? new List<ExternalIdentity>()
                    : new List<ExternalIdentity>
                    {
                        new ExternalIdentity
                        {
                            Provider = command.Platform,
                            ProviderUserId = command.ExternalUserId,
                            Issuer = command.Platform,
                            LinkedAtUtc = DateTime.UtcNow
                        }
                    },
                Attributes = AttributeNormalizer.Normalize(command.Attributes, AttributePolicy.Internal),
            };
            await _userRepository.CreateUserAsync(user);

            return user;
        }

        private static UserProvisioningSource ResolveProvisioningSource(UserCreationType creationType)
        {
            return creationType switch
            {
                UserCreationType.Social => UserProvisioningSource.Social,
                UserCreationType.Api => UserProvisioningSource.API,
                _ => UserProvisioningSource.Manual
            };
        }

        private static string NormalizeEmail(string? email)
        {
            return string.IsNullOrWhiteSpace(email) ? string.Empty : email.Trim().ToLowerInvariant();
        }

        private static string NormalizeIdentity(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToLowerInvariant();
        }

        public async Task ExecuteUserMutationViaSsoCommandAsync(CreateUserViaSsoEvent command)
        {
            _logger.LogInformation("User Mutation event -- initiate");

            var user = await _userRepository.GetUserByIdAsync(command.ItemId);
            if (command.SendWelcomeMail)
            {
                await SendPostEventAsync(user, command.MailPurpose);
            }
            await PublishUserActivityAsync(user, command.Action);
        }

        private static string ResolveTimelineEvent(User user, MutationEventType mutationEventType)
        {
            return mutationEventType switch
            {
                MutationEventType.Create => "USER_CREATED",
                MutationEventType.Update when user.Active => "USER_UPDATED",
                MutationEventType.Update => "USER_STATUS_UPDATED",
                MutationEventType.Delete when !user.Active => "USER_DEACTIVATED",
                MutationEventType.Delete => "USER_DELETED",
                _ => "USER_ACTIVITY"
            };
        }

        #region Bulk role change

        /// <summary>Request-shape guard, not a business rule: nobody may hold "only 50" roles.</summary>
        private const int MaxRolesPerBulkRequest = 50;

        /// <summary>Upper bound on a hand-picked target, so one payload cannot be unbounded.</summary>
        private const int MaxUserIdsPerBulkRequest = 1000;

        /// <summary>
        /// The blast radius one submit may have. A truncated count would be a number the operator
        /// acts on that does not describe what would happen, so over-cap is a rejection rather than a
        /// partial success.
        /// </summary>
        private const int MaxBulkMatchedUsers = 5000;

        /// <summary>Resolved ids per queue message. Bounds message size and per-message time.</summary>
        private const int BulkRoleChunkSize = 500;

        /// <summary>Page size used while walking the matched set; an implementation detail only.</summary>
        private const int BulkResolutionPageSize = 1000;

        /// <summary>
        /// Apply a role delta to one user, in memory. <strong>Pure</strong>: it touches nothing but the
        /// <paramref name="user"/> instance handed to it and never persists.
        /// <para>
        /// The preview and the worker both call this one function, which is the only way to guarantee
        /// the count the operator approved is the change the worker writes. It is public rather than
        /// internal because the worker lives in another assembly and the test project has no
        /// <c>InternalsVisibleTo</c>.
        /// </para>
        /// <para>
        /// Idempotent by construction: applying the same add/remove lists twice produces no change
        /// the second time, so a redelivered queue message converges instead of double-writing.
        /// </para>
        /// </summary>
        /// <returns><c>true</c> when the user's role list for this organization actually changed.</returns>
        public static bool ApplyRoleDelta(
            User user,
            string organizationId,
            IReadOnlyList<string> addRoles,
            IReadOnlyList<string> removeRoles)
        {
            var current = user.Roles.TryGetValue(organizationId, out var existing) && existing is not null
                ? new List<string>(existing)
                : new List<string>();

            var next = current.Where(r => !removeRoles.Contains(r, StringComparer.Ordinal)).ToList();

            // Append-only, so a user's existing order survives and re-running the same delta is a
            // no-op rather than a reshuffle.
            foreach (var role in addRoles.Where(r => !next.Contains(r, StringComparer.Ordinal)))
            {
                next.Add(role);
            }

            if (next.SequenceEqual(current, StringComparer.Ordinal))
            {
                return false;
            }

            // Matching the single-user grant path: writing a role into an organization implies
            // membership of it, rather than silently dropping the write.
            if (!user.OrganizationIds.Contains(organizationId))
            {
                user.OrganizationIds.Add(organizationId);
            }

            user.Roles[organizationId] = next;
            return true;
        }

        public async Task<BulkRoleChangePreviewResponse> PreviewBulkRoleChangeAsync(BulkRoleChangeRequest command)
        {
            _logger.LogInformation("Bulk role change preview start");

            var (errors, plan) = await ValidateBulkRoleChangeAsync(command);
            if (errors is not null)
            {
                _logger.LogInformation("Bulk role change preview end -- Validation Error");
                return new BulkRoleChangePreviewResponse { Errors = errors };
            }

            var (users, overCap) = await ResolveBulkRoleTargetAsync(plan!);
            if (overCap)
            {
                _logger.LogInformation("Bulk role change preview end -- over the matched cap");
                return new BulkRoleChangePreviewResponse { Errors = OverMatchedCapError() };
            }

            // Safe to mutate: these are documents loaded into memory and thrown away. Nothing on
            // this path writes, which a collection diff in the E2E steps proves.
            long affected = users.Count(user => ApplyRoleDelta(user, plan!.OrganizationId, plan.AddRoles, plan.RemoveRoles));

            // Counted from the set actually evaluated rather than from CountDocuments, so the
            // matched == affected + unchanged invariant holds even if the collection moves between
            // the count and the pages.
            long matched = users.Count;

            _logger.LogInformation(
                "Bulk role change preview end -- matched {Matched}, affected {Affected}",
                matched,
                affected);

            return new BulkRoleChangePreviewResponse
            {
                IsSuccess = true,
                MatchedCount = matched,
                AffectedCount = affected,
                UnchangedCount = matched - affected
            };
        }

        public async Task<BulkRoleChangeSubmitResponse> SubmitBulkRoleChangeAsync(BulkRoleChangeRequest command)
        {
            _logger.LogInformation("Bulk role change submit start");

            // Re-run rather than trust the preview: a console may submit without previewing, and the
            // data can move between the two calls. Sharing one validator is what keeps the two
            // endpoints' error strings identical.
            var (errors, plan) = await ValidateBulkRoleChangeAsync(command);
            if (errors is not null)
            {
                _logger.LogInformation("Bulk role change submit end -- Validation Error");
                return new BulkRoleChangeSubmitResponse { Errors = errors };
            }

            var (users, overCap) = await ResolveBulkRoleTargetAsync(plan!);
            if (overCap)
            {
                _logger.LogInformation("Bulk role change submit end -- over the matched cap");
                return new BulkRoleChangeSubmitResponse { Errors = OverMatchedCapError() };
            }

            var userIds = users
                .Select(u => u.ItemId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var batchId = $"b_{Guid.NewGuid():N}"[..10];
            var tenantId = BlocksContext.GetContext()?.TenantId;
            var requestedBy = BlocksContext.GetContext()?.UserId;
            var submitter = _accessGrant?.CurrentCaller();
            var parts = (userIds.Count + BulkRoleChunkSize - 1) / BulkRoleChunkSize;

            try
            {
                for (var offset = 0; offset < userIds.Count; offset += BulkRoleChunkSize)
                {
                    var chunk = userIds.Skip(offset).Take(BulkRoleChunkSize).ToList();

                    await _messageClient.SendToConsumerAsync(
                        new ConsumerMessage<BulkUserRoleChangeEvent>
                        {
                            ConsumerName = IdpConstants.IamBulkRoleQueue,
                            Payload = new BulkUserRoleChangeEvent
                            {
                                BatchId = batchId,
                                OrganizationId = plan!.OrganizationId,
                                TenantId = tenantId,
                                AddRoles = plan.AddRoles,
                                RemoveRoles = plan.RemoveRoles,
                                UserIds = chunk,
                                RequestedBy = requestedBy,
                                RequestedByOrganizationId = submitter?.OrganizationId,
                                RequestedBySystemCaller = submitter?.IsSystem,
                                RequestedByClientId = submitter is { IsClient: true } ? submitter.ClientId : null,
                                Part = offset / BulkRoleChunkSize + 1,
                                Parts = parts
                            }
                        });
                }
            }
            catch (Exception ex)
            {
                // The console must never show "submitted" for work that was never queued. Chunks
                // already published are left to run -- they are legitimate work -- and this response
                // deliberately does not claim otherwise.
                _logger.LogError(
                    ex,
                    "Bulk role change submit end -- publishing failed for batch {BatchId}",
                    batchId);

                return new BulkRoleChangeSubmitResponse
                {
                    Errors = new Dictionary<string, string>
                    {
                        { "Queue", "The bulk role change could not be queued. Try again." }
                    }
                };
            }

            _logger.LogInformation(
                "Bulk role change submit end -- batch {BatchId} queued for {Matched} users",
                batchId,
                userIds.Count);

            return new BulkRoleChangeSubmitResponse
            {
                IsSuccess = true,
                BatchId = batchId,
                MatchedCount = userIds.Count
            };
        }

        public async Task ApplyBulkRoleChangeAsync(BulkUserRoleChangeEvent command)
        {
            _logger.LogInformation(
                "Bulk role change apply start -- batch {BatchId}, {Count} users",
                command.BatchId,
                command.UserIds.Count);

            var applied = new List<string>();
            var removedFrom = new List<string>();
            var unchanged = 0;
            var failed = 0;

            // The submitter's power is re-read now, not trusted from submit time: roles and
            // permissions can change while the batch waits in the queue.
            var grantScope = await GetBulkSubmitterScopeAsync(command).ConfigureAwait(false);
            var deltaAllowed = _accessGrant.AuthorizeScopeIfWired(grantScope, scope =>
                AccessGrantRules.CheckRoleDelta(scope, command.AddRoles, command.RemoveRoles));

            foreach (var userId in command.UserIds)
            {
                switch (await ApplyBulkRoleChangeToUserAsync(command, userId, grantScope, deltaAllowed).ConfigureAwait(false))
                {
                    case BulkUserOutcome.Applied:
                        applied.Add(userId);
                        break;
                    case BulkUserOutcome.AppliedWithRemoval:
                        applied.Add(userId);
                        removedFrom.Add(userId);
                        break;
                    case BulkUserOutcome.Unchanged:
                        unchanged++;
                        break;
                    default:
                        failed++;
                        break;
                }
            }

            await _accessGrant.EndSessionsAfterRemovalIfWiredAsync(grantScope, removedFrom, "bulk_role_change").ConfigureAwait(false);

            _logger.LogInformation("Bulk role change apply end -- batch {BatchId}", command.BatchId);

            await NotifyBulkRoleChangeAsync(command, applied, unchanged, failed);
        }

        private enum BulkUserOutcome
        {
            Applied,
            AppliedWithRemoval,
            Unchanged,
            Failed
        }

        /// <summary>
        /// The submitter as the batch recorded it. A message queued before the submitter was
        /// recorded reads as the system user, so it applies exactly as it did when it was queued.
        /// A client submitter (no user) is rebuilt on the client path: its credential is re-read,
        /// and an inactive, missing or other-organization client holds nothing.
        /// </summary>
        private async Task<GrantScope?> GetBulkSubmitterScopeAsync(BulkUserRoleChangeEvent command)
        {
            if (_accessGrant is null)
            {
                return null;
            }

            var isSystem = command.RequestedBySystemCaller != false;
            var clientId = !isSystem && string.IsNullOrWhiteSpace(command.RequestedBy)
                ? command.RequestedByClientId ?? string.Empty
                : string.Empty;
            var submitter = new GrantCaller(
                command.RequestedBy ?? string.Empty,
                command.OrganizationId,
                isSystem,
                clientId);
            return await _accessGrant.GetScopeAsync(submitter).ConfigureAwait(false);
        }

        /// <summary>
        /// One user of a chunk. Per-user failures are logged and swallowed: rethrowing would have
        /// the broker redeliver the whole chunk, re-scanning hundreds of healthy users for one bad id
        /// and looping forever on a permanently failing one.
        /// </summary>
        private async Task<BulkUserOutcome> ApplyBulkRoleChangeToUserAsync(
            BulkUserRoleChangeEvent command,
            string userId,
            GrantScope? grantScope,
            bool deltaAllowed)
        {
            try
            {
                var user = await _userRepository.GetUserByIdAsync(userId);
                if (user is null)
                {
                    _logger.LogWarning(
                        "Bulk role change -- batch {BatchId}, user {UserId}: failed (not found)",
                        command.BatchId,
                        userId);
                    return BulkUserOutcome.Failed;
                }

                // R3 per user, against the submitter's power: a user who holds more than the
                // submitter is left alone, as the single-user endpoint would leave them.
                if (!deltaAllowed || !_accessGrant.AuthorizeScopeIfWired(grantScope, scope =>
                        AccessGrantRules.CheckManageUser(scope, user, requireMembership: false)))
                {
                    return BulkUserOutcome.Failed;
                }

                var removesRole = AccessGrantRules.GrantsIn(user.Roles, command.OrganizationId)
                    .Any(role => command.RemoveRoles.Contains(role, StringComparer.Ordinal));

                if (!ApplyRoleDelta(user, command.OrganizationId, command.AddRoles, command.RemoveRoles))
                {
                    _logger.LogInformation(
                        "Bulk role change -- batch {BatchId}, user {UserId}: no-op",
                        command.BatchId,
                        userId);
                    return BulkUserOutcome.Unchanged;
                }

                user.LastUpdatedDate = DateTime.UtcNow;
                user.LastUpdatedBy = BlocksContext.GetContext()?.UserId ?? user.ItemId;

                if (!await _userRepository.UpdateUserAsync(user))
                {
                    _logger.LogWarning(
                        "Bulk role change -- batch {BatchId}, user {UserId}: failed (update rejected)",
                        command.BatchId,
                        userId);
                    return BulkUserOutcome.Failed;
                }

                _logger.LogInformation(
                    "Bulk role change -- batch {BatchId}, user {UserId}: applied",
                    command.BatchId,
                    userId);
                await PublishActionAsync(IamActionNames.UserRolesChanged, new
                {
                    userId = user.ItemId,
                    change = "bulk",
                    addRoles = command.AddRoles,
                    removeRoles = command.RemoveRoles,
                    batchId = command.BatchId
                });
                return removesRole ? BulkUserOutcome.AppliedWithRemoval : BulkUserOutcome.Applied;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Bulk role change -- batch {BatchId}, user {UserId}: failed",
                    command.BatchId,
                    userId);
                return BulkUserOutcome.Failed;
            }
        }

        /// <summary>
        /// One call for every user whose roles this chunk changed, then one "finished" call to the
        /// submitter with this chunk's counts. Best effort: never fails the chunk.
        /// </summary>
        private async Task NotifyBulkRoleChangeAsync(BulkUserRoleChangeEvent command, List<string> applied, int unchanged, int failed)
        {
            var tenantId = !string.IsNullOrWhiteSpace(command.TenantId) ? command.TenantId : BlocksContext.GetContext()?.TenantId;

            if (applied.Count > 0)
            {
                await _notificationSender.TrySendAsync(new BuiltInNotification(
                    tenantId,
                    BuiltInNotificationNames.UserRolesChanged,
                    BuiltInNotificationSender.Recipients(applied.Where(id => !string.Equals(id, command.RequestedBy, StringComparison.Ordinal))),
                    BuiltInNotificationSender.Payload(
                        BuiltInNotificationNames.UserRolesChanged,
                        "Your roles changed",
                        "An admin changed your roles.",
                        fields: new Dictionary<string, object?>
                        {
                            [OrganizationIdKey] = command.OrganizationId,
                            ["change"] = "updated",
                            ["batchId"] = command.BatchId
                        }),
                    command.OrganizationId));
            }

            if (string.IsNullOrWhiteSpace(command.RequestedBy))
            {
                _logger.LogDebug("Bulk role change -- batch {BatchId}: no submitter, finished notification skipped", command.BatchId);
                return;
            }

            var parts = command.Parts > 0 ? command.Parts : 1;
            var part = command.Part > 0 ? command.Part : 1;
            await _notificationSender.TrySendAsync(new BuiltInNotification(
                tenantId,
                BuiltInNotificationNames.BulkRoleChangeFinished,
                BuiltInNotificationSender.Recipients(command.RequestedBy),
                BuiltInNotificationSender.Payload(
                    BuiltInNotificationNames.BulkRoleChangeFinished,
                    "Bulk role change finished",
                    failed == 0
                        ? $"Part {part} of {parts}: {applied.Count} changed, {unchanged} unchanged."
                        : $"Part {part} of {parts}: {applied.Count} changed, {unchanged} unchanged, {failed} failed.",
                    isSuccess: failed == 0,
                    fields: new Dictionary<string, object?>
                    {
                        ["batchId"] = command.BatchId,
                        [OrganizationIdKey] = command.OrganizationId,
                        ["part"] = part,
                        ["parts"] = parts,
                        ["applied"] = applied.Count,
                        ["unchanged"] = unchanged,
                        ["failed"] = failed
                    }),
                command.OrganizationId));
        }

        /// <summary>
        /// Tells a user an admin changed their access in one organization. Not sent when the
        /// actor is the user. Best effort.
        /// </summary>
        private Task NotifyRolesChangedAsync(string userId, string? actorUserId, string organizationId, string change)
        {
            if (string.Equals(userId, actorUserId, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            return _notificationSender.TrySendAsync(new BuiltInNotification(
                BlocksContext.GetContext()?.TenantId,
                BuiltInNotificationNames.UserRolesChanged,
                BuiltInNotificationSender.Recipients(userId),
                BuiltInNotificationSender.Payload(
                    BuiltInNotificationNames.UserRolesChanged,
                    "Your roles changed",
                    change == "revoked"
                        ? "An admin removed your access to an organization."
                        : "An admin changed your roles.",
                    fields: new Dictionary<string, object?>
                    {
                        ["userId"] = userId,
                        [OrganizationIdKey] = organizationId,
                        ["change"] = change
                    }),
                organizationId));
        }

        /// <summary>
        /// A validated request, with the lists normalised once so the preview and the submit path
        /// cannot normalise them differently.
        /// </summary>
        private sealed record BulkRoleChangePlan(
            string OrganizationId,
            List<string> AddRoles,
            List<string> RemoveRoles,
            BulkRoleTarget Target);

        private static Dictionary<string, string> OverMatchedCapError() =>
            new()
            {
                { "Matched", $"This filter matches more than {MaxBulkMatchedUsers} users. Narrow it and try again." }
            };

        /// <summary>
        /// The single validator both bulk endpoints run. Shared rather than duplicated so the submit
        /// response can never disagree with the preview the operator approved.
        /// </summary>
        private async Task<(IDictionary<string, string>? Errors, BulkRoleChangePlan? Plan)> ValidateBulkRoleChangeAsync(
            BulkRoleChangeRequest command)
        {
            var organizationId = command.OrganizationId;

            if (string.IsNullOrWhiteSpace(organizationId))
            {
                return (BulkError(nameof(command.OrganizationId), "OrganizationId is required"), null);
            }

            // Reused verbatim from the single-user path, so the cross-organization rule cannot drift
            // between the two.
            var callerGuard = ValidateCallerMayWriteToOrganization(organizationId);
            if (callerGuard is not null)
            {
                return (callerGuard.Errors, null);
            }

            // Blank entries are dropped rather than rejected: the contract has no error string for
            // them, and an empty string is not a role anyone can hold. If dropping empties both
            // lists, the "at least one role" rule below reports it.
            var addRoles = Clean(command.AddRoles);
            var removeRoles = Clean(command.RemoveRoles);

            var rolesError = ValidateBulkRoleLists(addRoles, removeRoles);
            if (rolesError is not null)
            {
                return (rolesError, null);
            }

            // R1 on every role the batch adds or removes, with the R11 warning for the added ones.
            // Each user is checked again (R3) by the worker that applies the change.
            var grantScope = await _accessGrant.GetScopeIfWiredAsync().ConfigureAwait(false);
            await _accessGrant.WarnOnPolicyPowerIfWiredAsync(grantScope, addRoles).ConfigureAwait(false);
            if (!_accessGrant.AuthorizeScopeIfWired(grantScope, scope =>
                    AccessGrantRules.CheckRoleDelta(scope, addRoles, removeRoles)))
            {
                return (AccessGrantErrors.Create(), null);
            }

            var target = command.Target;
            var userIds = Clean(target?.UserIds);
            var hasUserIds = userIds.Count > 0;
            var hasFilter = target?.Filter is not null;

            var targetError = ValidateBulkTarget(userIds, hasUserIds, hasFilter);
            if (targetError is not null)
            {
                return (targetError, null);
            }

            // "default" is the tenant-wide organization and has no Organization document, exactly as
            // the single-user path already assumes.
            if (!string.Equals(organizationId, DefaultOrganizationId, StringComparison.Ordinal)
                && _resourceRepository is not null)
            {
                var organization = await _resourceRepository.GetOrganizationById(organizationId);
                if (organization is null)
                {
                    return (BulkError(nameof(command.OrganizationId), "Organization not found"), null);
                }
            }

            // After the grant check above, so a caller it refuses learns nothing about which roles exist. Removing
            // a role that is gone must keep working, so only the added ones are checked.
            var unknownRoles = await _grantExistence.CheckIfWiredAsync(
                GrantLookup.InOrganization(organizationId),
                GrantField.Roles(nameof(command.AddRoles), addRoles)).ConfigureAwait(false);
            if (unknownRoles is not null)
            {
                return (unknownRoles, null);
            }

            var plan = new BulkRoleChangePlan(
                organizationId,
                addRoles,
                removeRoles,
                new BulkRoleTarget { UserIds = hasUserIds ? userIds : null, Filter = target!.Filter });

            return (null, plan);

            static List<string> Clean(List<string>? values) =>
                values is null
                    ? new List<string>()
                    : values.Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        }

        private static Dictionary<string, string> BulkError(string field, string message) =>
            new() { { field, message } };

        private static bool HasDuplicates(List<string> values) =>
            values.Distinct(StringComparer.Ordinal).Count() != values.Count;

        private static Dictionary<string, string>? ValidateBulkRoleLists(List<string> addRoles, List<string> removeRoles)
        {
            if (addRoles.Count == 0 && removeRoles.Count == 0)
            {
                return BulkError(RolesKey, "At least one role to add or remove is required");
            }

            if (addRoles.Count > MaxRolesPerBulkRequest || removeRoles.Count > MaxRolesPerBulkRequest)
            {
                return BulkError(RolesKey, $"A maximum of {MaxRolesPerBulkRequest} roles is allowed per request");
            }

            if (HasDuplicates(addRoles) || HasDuplicates(removeRoles))
            {
                return BulkError(RolesKey, "Duplicate role in the same request");
            }

            if (addRoles.Intersect(removeRoles, StringComparer.Ordinal).Any())
            {
                return BulkError(RolesKey, "The same role cannot be both added and removed");
            }

            return null;
        }

        private static Dictionary<string, string>? ValidateBulkTarget(List<string> userIds, bool hasUserIds, bool hasFilter)
        {
            if (hasUserIds == hasFilter)
            {
                return BulkError("Target", "Exactly one of userIds or filter is required");
            }

            if (hasUserIds)
            {
                if (userIds.Count > MaxUserIdsPerBulkRequest)
                {
                    return BulkError("Target", $"A maximum of {MaxUserIdsPerBulkRequest} userIds is allowed per request");
                }

                if (HasDuplicates(userIds))
                {
                    return BulkError("Target", "Duplicate userId in the same request");
                }
            }

            return null;
        }

        /// <summary>
        /// Walk the matched set through the same filter/scope path the user list uses, so the console
        /// and the mutation can never disagree about who matched.
        /// </summary>
        /// <returns>
        /// Every matched user, and whether the match exceeded <see cref="MaxBulkMatchedUsers"/> -- in
        /// which case the list is deliberately empty, because partial counts are worse than none.
        /// </returns>
        private async Task<(List<User> Users, bool OverCap)> ResolveBulkRoleTargetAsync(BulkRoleChangePlan plan)
        {
            // The requested organization is passed explicitly rather than taken from the filter body,
            // so a filter can never widen the scope beyond the one organization the caller named and
            // was authorised for.
            var scope = UserListOrganizationScope.Resolve(
                BlocksContext.GetContext()?.OrganizationId,
                [plan.OrganizationId]);

            if (scope.Kind == UserListScopeKind.Denied)
            {
                // A token carrying no organization is answered without touching the database, the way
                // the user list already answers it.
                return (new List<User>(), false);
            }

            var filter = plan.Target.Filter ?? new GetUsersFilter { UserIds = plan.Target.UserIds! };

            var users = new List<User>();
            long totalCount = 0;

            var page = 0;
            while (true)
            {
                var query = new GetUsersRequest
                {
                    Filter = filter,
                    Page = page,
                    PageSize = BulkResolutionPageSize
                };

                var (data, count) = await _userRepository.GetUsersAsync<User, GetUsersRequest>(query, scope);

                if (page == 0)
                {
                    totalCount = count;
                    if (totalCount > MaxBulkMatchedUsers)
                    {
                        return (new List<User>(), true);
                    }
                }

                var items = data?.ToList() ?? new List<User>();
                users.AddRange(items);

                if (items.Count < BulkResolutionPageSize || users.Count >= totalCount)
                {
                    break;
                }

                page++;
            }

            return (users, false);
        }

        #endregion

        private async Task<bool> SendPostEventAsync(User user, string mailPurpose)
        {
            return await _identityAccessManagementService.SendAccountActivationEmailAsync(user, mailPurpose);
        }

    }
}

