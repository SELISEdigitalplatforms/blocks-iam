using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Oidc.Contracts;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Dtos;
using Authentication.DomainService.Shared.Services;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.Oidc.Services
{
    /// <summary>
    /// The "No account for this email yet" step of a hosted SSO sign-in. When a sign-in started from the log in page
    /// finds no account and the project asks first, the provider-verified identity and the OIDC request are held here,
    /// nothing is written, and the person chooses: create the account, use a different account, or go back.
    ///
    /// <para>
    /// A pending sign-up is bound to the browser that started it: the confirmation id travels in the page URL, a random
    /// secret only in an HttpOnly cookie, and only the secret's SHA-256 is cached. It is single use (the cache key's
    /// delete decides who consumed it) and lives as long as the OIDC request it resumes.
    /// </para>
    /// </summary>
    public interface ISsoSignupConfirmationService
    {
        /// <summary>
        /// Whether a sign-in for this OIDC request asks before creating an account: started from the log in page
        /// (not the sign-up page) and the project's identity configuration asks (the default).
        /// </summary>
        Task<bool> ShouldAskAsync(OidcContext context);

        /// <summary>Holds a sign-in that would create an account until the person decides. Writes no user.</summary>
        Task<SsoSignupPause> PauseAsync(IExternalUserData externalUser, string provider, OidcContext context, SsoSignupPreview preview);

        /// <summary>Sets the cookie that binds a pause to this browser.</summary>
        void WriteBrowserBinding(HttpRequest request, HttpResponse response, string secret);

        /// <summary>What the page shows, for the browser that holds the pause's cookie.</summary>
        Task<SsoSignupConfirmationOutcome<SsoSignupConfirmationResponse>> GetAsync(string confirmationId, HttpRequest request);

        /// <summary>"Create account": provisions the user and hands back the OIDC request to resume.</summary>
        Task<SsoSignupConfirmationOutcome<SsoSignupConfirmed>> ConfirmAsync(
            string confirmationId, string? organizationName, HttpRequest request, HttpResponse response);

        /// <summary>
        /// "Use a different account": drops the pause and starts the same provider again for the same OIDC request,
        /// asking it for its account chooser. Answers the provider authorization URL as the initiate call does.
        /// </summary>
        Task<SsoSignupConfirmationOutcome<IActionResult>> SwitchAccountAsync(string confirmationId, HttpRequest request, HttpResponse response);

        /// <summary>"Back to log in": drops the pause. An already expired pause counts as dropped.</summary>
        Task<SsoSignupConfirmationOutcome<bool>> CancelAsync(string confirmationId, HttpRequest request, HttpResponse response);
    }

    public sealed class SsoSignupPause
    {
        public required string ConfirmationId { get; init; }
        public required string Secret { get; init; }
        public string? TenantId { get; init; }
    }

    public sealed class SsoSignupConfirmed
    {
        /// <summary>The account to sign in. Empty when <see cref="AccountLink"/> is set.</summary>
        public string UserId { get; init; } = string.Empty;

        public required OidcContext Context { get; init; }

        /// <summary>
        /// Set when a Microsoft account for this email appeared meanwhile and is not linked to this identity: no account
        /// was created, nobody is signed in, and the person goes on to prove that account ("This email already has an
        /// account"). The controller binds this pause to the browser and sends the page there.
        /// </summary>
        public SsoAccountLinkPause? AccountLink { get; init; }
    }

    /// <summary>Why a confirmation call stopped. <see cref="None"/> means it went through.</summary>
    public enum SsoSignupConfirmationError
    {
        None = 0,

        /// <summary>Unknown, expired, or already used.</summary>
        Expired,

        /// <summary>Not this browser's (no or wrong cookie), or another tenant's.</summary>
        NotThisBrowser,

        LoginNotAllowed,
        SignupDisabled,
        OrganizationUnavailable,
        OrganizationNameTaken,
        UserInactive,
        ProvisioningFailed,

        /// <summary>The email has an account not linked to this identity, and it cannot be proven here.</summary>
        AccountLinkRequired,

        /// <summary>The tenant's email rules refuse this email.</summary>
        EmailNotAllowed
    }

    public sealed class SsoSignupConfirmationOutcome<T>
    {
        public SsoSignupConfirmationError Error { get; init; }
        public string? Message { get; init; }
        public T? Value { get; init; }

        public bool IsSuccess => Error == SsoSignupConfirmationError.None;

        public static SsoSignupConfirmationOutcome<T> Success(T value) => new() { Value = value };

        public static SsoSignupConfirmationOutcome<T> Failure(SsoSignupConfirmationError error, string? message = null) =>
            new() { Error = error, Message = message };
    }

    public sealed class SsoSignupConfirmationService : ISsoSignupConfirmationService
    {
        private const string CacheKeyPrefix = "oidc_sso_signup:";

        private readonly ICacheClient _cacheClient;
        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly ISsoUserProvisioningService _ssoUserProvisioningService;
        private readonly IAuthenticationService _authenticationService;
        private readonly ILoginPolicyService _loginPolicy;
        private readonly ITenants _tenants;
        private readonly ILogger<SsoSignupConfirmationService> _logger;
        private readonly ISsoAccountLinkService? _accountLinks;

        public SsoSignupConfirmationService(
            ICacheClient cacheClient,
            IAuthenticationRepository authenticationRepository,
            ISsoUserProvisioningService ssoUserProvisioningService,
            IAuthenticationService authenticationService,
            ILoginPolicyService loginPolicy,
            ITenants tenants,
            ILogger<SsoSignupConfirmationService> logger,
            ISsoAccountLinkService? accountLinks = null)
        {
            _cacheClient = cacheClient;
            _authenticationRepository = authenticationRepository;
            _ssoUserProvisioningService = ssoUserProvisioningService;
            _authenticationService = authenticationService;
            _loginPolicy = loginPolicy;
            _tenants = tenants;
            _logger = logger;
            _accountLinks = accountLinks;
        }

        public static string CacheKey(string confirmationId) => CacheKeyPrefix + confirmationId;

        public async Task<bool> ShouldAskAsync(OidcContext context)
        {
            if (SsoSignInIntent.IsSignUp(context.Intent))
            {
                return false;
            }

            return await _authenticationRepository.GetConfirmSsoSignUpAsync();
        }

        public async Task<SsoSignupPause> PauseAsync(
            IExternalUserData externalUser, string provider, OidcContext context, SsoSignupPreview preview)
        {
            var confirmationId = Guid.NewGuid().ToString("n");
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var tenantId = CurrentTenantId() ?? context.TenantId;

            var pending = new PendingSsoSignup
            {
                SecretHash = Hash(secret),
                TenantId = tenantId,
                Provider = provider,
                ExternalUser = PendingExternalUser.From(externalUser),
                Context = context,
                CreatesOrganization = preview.CreatesOrganization,
                SuggestedOrganizationName = preview.SuggestedOrganizationName,
                CreatedAt = DateTime.UtcNow
            };

            await _cacheClient.AddStringValueAsync(
                CacheKey(confirmationId),
                JsonSerializer.Serialize(pending),
                IdpConstants.OidcSsoSignupConfirmationCacheTtlSeconds);

            _logger.LogInformation(
                "SSO sign-in from {Provider} found no account; asking before creating one (confirmation {ConfirmationId})",
                provider,
                confirmationId);

            return new SsoSignupPause { ConfirmationId = confirmationId, Secret = secret, TenantId = tenantId };
        }

        public void WriteBrowserBinding(HttpRequest request, HttpResponse response, string secret)
        {
            var tenantId = CurrentTenantId();
            SsoSignupCookie.Append(
                request,
                response,
                _tenants.GetTenantByID(tenantId ?? string.Empty),
                tenantId,
                secret,
                DateTime.UtcNow.AddSeconds(IdpConstants.OidcSsoSignupConfirmationCacheTtlSeconds));
        }

        public async Task<SsoSignupConfirmationOutcome<SsoSignupConfirmationResponse>> GetAsync(string confirmationId, HttpRequest request)
        {
            var lookup = await LookUpAsync(confirmationId, request);
            if (!lookup.IsSuccess)
            {
                return SsoSignupConfirmationOutcome<SsoSignupConfirmationResponse>.Failure(lookup.Error);
            }

            var pending = lookup.Value!.Pending;
            var context = pending.Context;
            return SsoSignupConfirmationOutcome<SsoSignupConfirmationResponse>.Success(new SsoSignupConfirmationResponse
            {
                Provider = pending.Provider,
                Email = pending.ExternalUser.Email,
                DisplayName = string.IsNullOrWhiteSpace(pending.ExternalUser.DisplayName)
                    ? JoinName(pending.ExternalUser.FirstName, pending.ExternalUser.LastName)
                    : pending.ExternalUser.DisplayName,
                AsksOrganizationName = pending.CreatesOrganization,
                SuggestedOrganizationName = pending.SuggestedOrganizationName,
                LoginUrl = BuildLoginUrl(context)
            });
        }

        public async Task<SsoSignupConfirmationOutcome<SsoSignupConfirmed>> ConfirmAsync(
            string confirmationId, string? organizationName, HttpRequest request, HttpResponse response)
        {
            var lookup = await LookUpAsync(confirmationId, request);
            if (!lookup.IsSuccess)
            {
                return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(lookup.Error);
            }

            var (pending, pendingJson) = (lookup.Value!.Pending, lookup.Value.Json);
            var context = pending.Context;

            // The policy may have changed while the person read the page; checked before anything is consumed.
            var oidcClient = string.IsNullOrWhiteSpace(context.ClientId)
                ? null
                : await _authenticationRepository.GetOidcClientRegistrationAsync(context.ClientId);
            var identityProvider = string.IsNullOrWhiteSpace(context.ProviderClientId)
                ? null
                : await _authenticationRepository.GetIdentityProviderByClientIdAsync(context.ProviderClientId);
            var policy = await _loginPolicy.CheckAsync(LoginChannel.Oidc, LoginMethods.Social, oidcClient, identityProvider);
            if (!policy.IsAllowed)
            {
                return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.LoginNotAllowed, policy.Message);
            }

            var requestedName = pending.CreatesOrganization ? organizationName?.Trim() : null;

            // A taken name leaves the pause in place, so the person can pick another one.
            if (!await _ssoUserProvisioningService.IsOrganizationNameAvailableAsync(requestedName))
            {
                return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.OrganizationNameTaken);
            }

            // Single use: of two clicks (or two tabs) only the one whose delete removed the key goes on.
            if (!await _cacheClient.RemoveKeyAsync(CacheKey(confirmationId)))
            {
                return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.Expired);
            }

            // Re-runs every decision, the email lookup included: an account made for this email meanwhile is
            // signed in rather than duplicated (for Microsoft only when it is linked to this identity).
            var externalUser = pending.ExternalUser.ToExternalUserData();
            var provisioning = await _ssoUserProvisioningService.ResolveOrProvisionAsync(
                externalUser, pending.Provider, requestedName);

            if (provisioning.Outcome == SsoProvisioningOutcome.OrganizationNameTaken)
            {
                // Taken between the check above and the write: put the pause back for another try.
                await RestoreAsync(confirmationId, pending, pendingJson);
                return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.OrganizationNameTaken);
            }

            ClearBrowserBinding(request, response);

            switch (provisioning.Outcome)
            {
                case SsoProvisioningOutcome.SignupDisabled:
                    return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.SignupDisabled);
                case SsoProvisioningOutcome.OrganizationUnavailable:
                    return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.OrganizationUnavailable);
                case SsoProvisioningOutcome.EmailNotAllowed:
                    return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.EmailNotAllowed);
                case SsoProvisioningOutcome.LinkRequired when provisioning.User != null && _accountLinks != null:
                    // An account for this email appeared while the person read the page, and it is not linked to this
                    // Microsoft identity: never signed in by the email. The person proves it instead.
                    var link = await _accountLinks.PauseAsync(externalUser, pending.Provider, context, provisioning.User);
                    return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Success(new SsoSignupConfirmed { Context = context, AccountLink = link });
                case SsoProvisioningOutcome.LinkRequired:
                    return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.AccountLinkRequired);
            }

            var user = provisioning.User;
            if (user == null || string.IsNullOrWhiteSpace(user.ItemId))
            {
                _logger.LogError("Confirmed SSO sign-up from {Provider} could not create the user", pending.Provider);
                return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.ProvisioningFailed);
            }

            if (!user.Active)
            {
                return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Failure(SsoSignupConfirmationError.UserInactive);
            }

            return SsoSignupConfirmationOutcome<SsoSignupConfirmed>.Success(new SsoSignupConfirmed { UserId = user.ItemId, Context = context });
        }

        public async Task<SsoSignupConfirmationOutcome<IActionResult>> SwitchAccountAsync(
            string confirmationId, HttpRequest request, HttpResponse response)
        {
            var lookup = await LookUpAsync(confirmationId, request);
            if (!lookup.IsSuccess)
            {
                return SsoSignupConfirmationOutcome<IActionResult>.Failure(lookup.Error);
            }

            if (!await _cacheClient.RemoveKeyAsync(CacheKey(confirmationId)))
            {
                return SsoSignupConfirmationOutcome<IActionResult>.Failure(SsoSignupConfirmationError.Expired);
            }

            ClearBrowserBinding(request, response);

            // A fresh OIDC context for the same request, so the provider callback resumes it exactly as the first
            // attempt would have, this time with the provider asked for its account chooser.
            var original = lookup.Value!.Pending.Context;
            var oidcState = Guid.NewGuid().ToString("n");
            var restarted = JsonSerializer.Deserialize<OidcContext>(JsonSerializer.Serialize(original))!;
            restarted.ProviderPrompt = SsoSignInIntent.SelectAccountPrompt;
            // The person wants another account: the typed email is no longer a hint.
            restarted.LoginHint = null;
            restarted.CreatedAt = DateTime.UtcNow;

            await _cacheClient.AddStringValueAsync(
                $"oidc_context:{oidcState}",
                JsonSerializer.Serialize(restarted),
                IdpConstants.OidcAuthorizationCodeCacheTtlSeconds);

            var started = await _authenticationService.GetOidcSocialAuthorizationUrlAsync(
                restarted.ProviderClientId, oidcState, restarted.ProviderRedirectUri);
            return SsoSignupConfirmationOutcome<IActionResult>.Success(started);
        }

        public async Task<SsoSignupConfirmationOutcome<bool>> CancelAsync(string confirmationId, HttpRequest request, HttpResponse response)
        {
            var lookup = await LookUpAsync(confirmationId, request);
            if (lookup.Error == SsoSignupConfirmationError.NotThisBrowser)
            {
                // Someone else's pause: left alone.
                return SsoSignupConfirmationOutcome<bool>.Failure(lookup.Error);
            }

            if (lookup.IsSuccess)
            {
                await _cacheClient.RemoveKeyAsync(CacheKey(confirmationId));
            }

            ClearBrowserBinding(request, response);
            return SsoSignupConfirmationOutcome<bool>.Success(true);
        }

        private sealed record PendingLookup(PendingSsoSignup Pending, string Json);

        /// <summary>The pause behind an id, checked against this browser's cookie and this request's tenant.</summary>
        private async Task<SsoSignupConfirmationOutcome<PendingLookup>> LookUpAsync(string confirmationId, HttpRequest request)
        {
            if (!IsWellFormedId(confirmationId))
            {
                return SsoSignupConfirmationOutcome<PendingLookup>.Failure(SsoSignupConfirmationError.Expired);
            }

            var json = await _cacheClient.GetStringValueAsync(CacheKey(confirmationId));
            if (string.IsNullOrWhiteSpace(json))
            {
                return SsoSignupConfirmationOutcome<PendingLookup>.Failure(SsoSignupConfirmationError.Expired);
            }

            PendingSsoSignup? pending;
            try
            {
                pending = JsonSerializer.Deserialize<PendingSsoSignup>(json);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Unreadable pending SSO sign-up {ConfirmationId}", LogText.Clean(confirmationId));
                pending = null;
            }

            if (pending?.Context == null || pending.ExternalUser == null || string.IsNullOrEmpty(pending.SecretHash))
            {
                return SsoSignupConfirmationOutcome<PendingLookup>.Failure(SsoSignupConfirmationError.Expired);
            }

            var tenantId = CurrentTenantId();
            if (!string.Equals(Blank(pending.TenantId), Blank(tenantId), StringComparison.Ordinal))
            {
                _logger.LogWarning("Pending SSO sign-up {ConfirmationId} was asked for from another tenant", LogText.Clean(confirmationId));
                return SsoSignupConfirmationOutcome<PendingLookup>.Failure(SsoSignupConfirmationError.NotThisBrowser);
            }

            var secret = SsoSignupCookie.Read(request, tenantId);
            if (string.IsNullOrEmpty(secret) || !HashMatches(secret, pending.SecretHash))
            {
                _logger.LogWarning("Pending SSO sign-up {ConfirmationId} was asked for without its browser cookie", LogText.Clean(confirmationId));
                return SsoSignupConfirmationOutcome<PendingLookup>.Failure(SsoSignupConfirmationError.NotThisBrowser);
            }

            return SsoSignupConfirmationOutcome<PendingLookup>.Success(new PendingLookup(pending, json));
        }

        private async Task RestoreAsync(string confirmationId, PendingSsoSignup pending, string json)
        {
            var remaining = IdpConstants.OidcSsoSignupConfirmationCacheTtlSeconds - (long)(DateTime.UtcNow - pending.CreatedAt).TotalSeconds;
            if (remaining > 0)
            {
                await _cacheClient.AddStringValueAsync(CacheKey(confirmationId), json, remaining);
            }
        }

        private void ClearBrowserBinding(HttpRequest request, HttpResponse response)
        {
            var tenantId = CurrentTenantId();
            SsoSignupCookie.Clear(request, response, _tenants.GetTenantByID(tenantId ?? string.Empty), tenantId);
        }

        internal static string BuildLoginUrl(OidcContext context) =>
            OidcRedirectUrlBuilder.BuildLoginUrl(
                context.ClientId,
                "code",
                context.RedirectUri,
                string.IsNullOrWhiteSpace(context.Scope) ? "openid profile email offline_access" : context.Scope!,
                context.State,
                context.Nonce ?? string.Empty,
                context.CodeChallenge ?? string.Empty,
                string.IsNullOrWhiteSpace(context.CodeChallengeMethod) ? IdpConstants.PkceMethodS256 : context.CodeChallengeMethod!,
                context.TenantId);

        private static string? CurrentTenantId() => BlocksContext.GetContext()?.TenantId;

        private static string Blank(string? value) => string.IsNullOrWhiteSpace(value) ? string.Empty : value;

        private static string? JoinName(string? first, string? last)
        {
            var name = string.Join(" ", new[] { first, last }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
            return name.Length == 0 ? null : name;
        }

        internal static bool IsWellFormedId(string? confirmationId) =>
            confirmationId is { Length: 32 } && confirmationId.All(Uri.IsHexDigit);

        /// <summary>What the cache keeps instead of the browser secret.</summary>
        public static string Hash(string secret) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

        internal static bool HashMatches(string secret, string storedHash) =>
            CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Hash(secret)),
                Encoding.ASCII.GetBytes(storedHash));
    }

    /// <summary>Cache payload for <c>oidc_sso_signup:{confirmationId}</c>.</summary>
    public sealed class PendingSsoSignup
    {
        [JsonPropertyName("secretHash")]
        public string SecretHash { get; set; } = string.Empty;

        [JsonPropertyName("tenantId")]
        public string? TenantId { get; set; }

        [JsonPropertyName("provider")]
        public string Provider { get; set; } = string.Empty;

        [JsonPropertyName("externalUser")]
        public PendingExternalUser ExternalUser { get; set; } = new();

        /// <summary>The OIDC request to resume once the person decides.</summary>
        [JsonPropertyName("context")]
        public OidcContext Context { get; set; } = new();

        [JsonPropertyName("createsOrganization")]
        public bool CreatesOrganization { get; set; }

        [JsonPropertyName("suggestedOrganizationName")]
        public string? SuggestedOrganizationName { get; set; }

        [JsonPropertyName("createdAt")]
        public DateTime CreatedAt { get; set; }
    }

    /// <summary>
    /// The provider-verified identity, as the provider callback produced it (roles and permissions already resolved
    /// from the identity provider). Kept in a plain shape because the provider-specific classes rename their JSON.
    /// </summary>
    public sealed class PendingExternalUser
    {
        [JsonPropertyName("platform")] public string? Platform { get; set; }
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
        [JsonPropertyName("firstName")] public string? FirstName { get; set; }
        [JsonPropertyName("lastName")] public string? LastName { get; set; }
        [JsonPropertyName("email")] public string Email { get; set; } = string.Empty;
        [JsonPropertyName("externalProviderUserId")] public string? ExternalProviderUserId { get; set; }

        /// <summary>The verified issuer (Microsoft: tenant-specific), so a resumed sign-in still names the same identity.</summary>
        [JsonPropertyName("externalIssuer")] public string? ExternalIssuer { get; set; }
        [JsonPropertyName("phoneNumber")] public string? PhoneNumber { get; set; }
        [JsonPropertyName("profileImageUrl")] public string? ProfileImageUrl { get; set; }
        [JsonPropertyName("userPrincipalName")] public string? UserPrincipalName { get; set; }
        [JsonPropertyName("department")] public string? Department { get; set; }
        [JsonPropertyName("employeeId")] public string? EmployeeId { get; set; }
        [JsonPropertyName("roles")] public List<string> Roles { get; set; } = [];
        [JsonPropertyName("permissions")] public List<string> Permissions { get; set; } = [];

        public static PendingExternalUser From(IExternalUserData user) => new()
        {
            Platform = user.Platform,
            DisplayName = user.DisplayName,
            FirstName = user.FirstName,
            LastName = user.LastName,
            Email = user.Email ?? string.Empty,
            ExternalProviderUserId = user.ExternalProviderUserId,
            ExternalIssuer = user.ExternalIssuer,
            PhoneNumber = user.PhoneNumber,
            ProfileImageUrl = user.ProfileImageUrl,
            UserPrincipalName = user.UserPrincipalName,
            Department = user.Department,
            EmployeeId = user.EmployeeId,
            Roles = new List<string>(user.Roles ?? []),
            Permissions = new List<string>(user.Permissions ?? [])
        };

        /// <summary>
        /// Back to the shape provisioning reads. Values are handed back exactly as the provider gave them, nulls
        /// included: provisioning falls back with <c>??</c> (FirstName to DisplayName), which an empty string would
        /// silently stop.
        /// </summary>
        public IExternalUserData ToExternalUserData()
        {
            IExternalUserData user = new BYOSsoUserData
            {
                Platform = Platform!,
                DisplayName = DisplayName!,
                FirstName = FirstName!,
                LastName = LastName!,
                Email = Email,
                ExternalProviderUserId = ExternalProviderUserId!,
                ExternalIssuer = ExternalIssuer,
                PhoneNumber = PhoneNumber!,
                ProfileImageUrl = ProfileImageUrl!,
                UserPrincipalName = UserPrincipalName!,
                Roles = new List<string>(Roles),
                Permissions = new List<string>(Permissions)
            };
            user.Department = Department!;
            user.EmployeeId = EmployeeId!;
            return user;
        }
    }
}
