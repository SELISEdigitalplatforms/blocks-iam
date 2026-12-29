using Iam.DomainService.Utilities;
using System.Security.Cryptography;
using Authentication.DomainService.OAuth;
using Blocks.Genesis;
using Iam.DomainService.Accounts;
using Iam.DomainService.Entities;
using Iam.DomainService.Resources;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Microsoft.Extensions.Logging;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Shared.Services
{
    /// <summary>
    /// Why the provisioning attempt ended the way it did. The caller needs to tell a refusal
    /// apart from a failure: a refusal is the tenant's policy answering, a failure is ours.
    /// </summary>
    public enum SsoProvisioningOutcome
    {
        /// <summary>The email already had an account. This was a login, not a signup.</summary>
        ExistingUser = 0,

        /// <summary>A new account was created for the email.</summary>
        Provisioned = 1,

        /// <summary>No account existed and the tenant has SSO signup switched off.</summary>
        SignupDisabled = 2,

        /// <summary>The provider gave us nothing usable, or the write failed.</summary>
        Failed = 3,

        /// <summary>
        /// No account existed, auto-join applies, and its target organization is deleted or disabled. Nothing was
        /// written.
        /// </summary>
        OrganizationUnavailable = 4,

        /// <summary>
        /// No account existed, the new account would get its own organization, and the name the person typed for it
        /// is already used while the tenant enforces unique organization names. Nothing was written.
        /// </summary>
        OrganizationNameTaken = 5,

        /// <summary>
        /// A provider that signs in by linked identity (Microsoft): the email belongs to an account that is not linked
        /// to this identity yet, and the account must be proven before the link is made. <see cref="SsoProvisioningResult.User"/>
        /// is that account. Nothing was written, and the caller must not sign it in.
        /// </summary>
        LinkRequired = 6,

        /// <summary>No account existed and the tenant's email rules refuse this email. Nothing was written.</summary>
        EmailNotAllowed = 7
    }

    public sealed class SsoProvisioningResult
    {
        public required SsoProvisioningOutcome Outcome { get; init; }
        public User? User { get; init; }

        /// <summary>Why a <see cref="SsoProvisioningOutcome.LinkRequired"/> sign-in stopped; meaningless otherwise.</summary>
        public SsoLinkBlock LinkBlock { get; init; }

        public static SsoProvisioningResult From(SsoProvisioningOutcome outcome, User? user = null, SsoLinkBlock linkBlock = SsoLinkBlock.ProofRequired)
            => new() { Outcome = outcome, User = user, LinkBlock = linkBlock };
    }

    /// <summary>
    /// Why a linked-identity sign-in stopped at "link required". The hosted page asks for the email code in every case;
    /// an app's own form, which has no such page, refuses with the matching message.
    /// </summary>
    public enum SsoLinkBlock
    {
        /// <summary>The account's first link, and "Confirm it's you" is switched on.</summary>
        ProofRequired = 0,

        /// <summary>
        /// The account (or another record with its email) is already linked to a different verified identity, or sign-up
        /// created it from a different identity.
        /// </summary>
        OtherIdentityConnected = 1,

        /// <summary>The id_token's <c>xms_edov</c> is false: the directory does not own the email's domain.</summary>
        EmailDomainNotVerified = 2
    }

    /// <summary>What a sign-in would do, worked out without writing anything.</summary>
    public enum SsoSignupPreviewOutcome
    {
        /// <summary>The email already has an account: a log in.</summary>
        ExistingUser = 0,

        /// <summary>No account, and signing it in would create one.</summary>
        NewUser = 1,

        /// <summary>No account, and the tenant has SSO sign-up switched off.</summary>
        SignupDisabled = 2,

        /// <summary>No account, and the auto-join target organization is deleted or disabled.</summary>
        OrganizationUnavailable = 3,

        /// <summary>The provider gave no email, or the lookup failed.</summary>
        Failed = 4,

        /// <summary>
        /// Linked-identity provider (Microsoft): the email's account is not linked to this identity yet. See
        /// <see cref="SsoProvisioningOutcome.LinkRequired"/>. <see cref="SsoSignupPreview.ExistingUser"/> is that account.
        /// </summary>
        LinkRequired = 5,

        /// <summary>No account, and the tenant's email rules refuse this email.</summary>
        EmailNotAllowed = 6
    }

    public sealed class SsoSignupPreview
    {
        public required SsoSignupPreviewOutcome Outcome { get; init; }

        /// <summary>
        /// The account the sign-in resolves to, for <see cref="SsoSignupPreviewOutcome.ExistingUser"/> (by link, or by
        /// email for other providers) and <see cref="SsoSignupPreviewOutcome.LinkRequired"/> (the email's account).
        /// </summary>
        public User? ExistingUser { get; init; }

        /// <summary>A new account would also get an organization of its own (the resolver's CreatePersonal).</summary>
        public bool CreatesOrganization { get; init; }

        /// <summary>
        /// The name that organization gets when the person names none: "{First} {Last} Organization". Null when the
        /// provider sent no name (a random one is made then) or when no organization is created.
        /// </summary>
        public string? SuggestedOrganizationName { get; init; }

        public static SsoSignupPreview From(SsoSignupPreviewOutcome outcome) => new() { Outcome = outcome };
    }

    public interface ISsoUserProvisioningService
    {
        /// <summary>
        /// Resolves the Blocks user behind an external identity, creating one when the tenant
        /// allows SSO signup. Shared by both social callbacks so the two cannot drift apart.
        /// </summary>
        Task<SsoProvisioningResult> ResolveOrProvisionAsync(IExternalUserData externalUser, string provider);

        /// <summary>
        /// As <see cref="ResolveOrProvisionAsync(IExternalUserData, string)"/>, with the name the person chose for
        /// the organization a new account gets of its own. Blank keeps today's generated name. Applies only when
        /// <see cref="SsoSignupPreview.CreatesOrganization"/>; ignored for every other placement.
        /// </summary>
        Task<SsoProvisioningResult> ResolveOrProvisionAsync(IExternalUserData externalUser, string provider, string? organizationName);

        /// <summary>
        /// As <see cref="ResolveOrProvisionAsync(IExternalUserData, string)"/> for an app's own sign-in form (the
        /// embedded social grant), which cannot show "Confirm it's you". An account's first Microsoft link is made by its
        /// email (trust on first use) whatever <see cref="SsoAccountLinkSettings.RequireProof"/> says, unless sign-up
        /// created the account from a different identity. A different identity on an account already pinned or created
        /// from another identity, or a token whose xms_edov is false, is answered
        /// <see cref="SsoProvisioningOutcome.LinkRequired"/> with its <see cref="SsoLinkBlock"/>.
        /// </summary>
        Task<SsoProvisioningResult> ResolveOrProvisionEmbeddedAsync(IExternalUserData externalUser, string provider);

        /// <summary>
        /// The same decisions <see cref="ResolveOrProvisionAsync(IExternalUserData, string)"/> takes, up to the
        /// point it would write: whether the email has an account, whether sign-up is allowed, and whether a new
        /// account would get an organization. Writes nothing. The provider is the external user's
        /// <see cref="IExternalUserData.Platform"/>.
        /// </summary>
        Task<SsoSignupPreview> PreviewAsync(IExternalUserData externalUser);

        /// <summary>
        /// As <see cref="PreviewAsync(IExternalUserData)"/> for this provider. For a linked-identity provider
        /// (Microsoft) an account is found by its link first; an unlinked account with the same email answers
        /// <see cref="SsoSignupPreviewOutcome.LinkRequired"/>, unless rule (b) would link it (then ExistingUser).
        /// </summary>
        Task<SsoSignupPreview> PreviewAsync(IExternalUserData externalUser, string? provider);

        /// <summary>
        /// False only when the tenant enforces unique organization names and <paramref name="organizationName"/>
        /// is already used. A blank name is always available (the generated one is made unique itself).
        /// </summary>
        Task<bool> IsOrganizationNameAvailableAsync(string? organizationName);
    }

    /// <summary>
    /// Whether IAM's hosted sign-in pages ask a Microsoft sign-in whose email belongs to an account not yet linked to any
    /// verified Microsoft identity to prove the account first ("Confirm it's you", an email code). Off: the email match
    /// links the identity and the sign-in goes on. An app's own form never asks, because it cannot show the page
    /// (<see cref="ISsoUserProvisioningService.ResolveOrProvisionEmbeddedAsync"/>). Not registered (tests): on.
    /// </summary>
    /// <summary>
    /// The tenant rules a new SSO account must pass before it is written: where it is placed, and the tenant's email
    /// rules (only those: the provider checked the mailbox, so the global block lists do not apply to SSO).
    /// </summary>
    public sealed class SsoSignupGates
    {
        public SsoSignupGates(ISignupOrganizationResolver organizations, IEmailSignupPolicy emails)
        {
            Organizations = organizations;
            Emails = emails;
        }

        public ISignupOrganizationResolver Organizations { get; }
        public IEmailSignupPolicy Emails { get; }

        public async Task<bool> IsEmailAllowedAsync(string email) =>
            (await Emails.CheckAsync(email, EmailCheckScope.TenantOnly)).IsAllowed;
    }

    public sealed class SsoAccountLinkSettings
    {
        public bool RequireProof { get; init; } = true;
    }

    public sealed class SsoUserProvisioningService : ISsoUserProvisioningService
    {
        /// <summary>
        /// Appended to a derived organization name when the name is already taken.
        /// Ambiguous characters (0/O, 1/I) are excluded so the suffix stays readable.
        /// </summary>
        private const string OrgSuffixAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        private const int OrgSuffixLength = 5;
        private const int OrgNameMaxAttempts = 5;
        private const int MaxPersonNameLength = 60;

        private readonly ILogger<SsoUserProvisioningService> _logger;
        private readonly bool _requireLinkProof;
        private readonly IUserRepository _userRepository;
        private readonly IResourceMutationService _resourceMutationService;
        private readonly IResourceRepository _resourceRepository;
        private readonly SsoSignupGates _signupGates;
        private readonly IExternalIdentityLinkRepository _externalIdentityLinks;

        public SsoUserProvisioningService(
            ILogger<SsoUserProvisioningService> logger,
            IUserRepository userRepository,
            IResourceMutationService resourceMutationService,
            IResourceRepository resourceRepository,
            SsoSignupGates signupGates,
            IExternalIdentityLinkRepository externalIdentityLinks,
            SsoAccountLinkSettings? accountLinkSettings = null)
        {
            _logger = logger;
            _userRepository = userRepository;
            _resourceMutationService = resourceMutationService;
            _resourceRepository = resourceRepository;
            _signupGates = signupGates;
            _externalIdentityLinks = externalIdentityLinks;
            _requireLinkProof = accountLinkSettings?.RequireProof ?? true;
        }

        public Task<SsoProvisioningResult> ResolveOrProvisionAsync(IExternalUserData externalUser, string provider)
            => ResolveOrProvisionAsync(externalUser, provider, organizationName: null);

        public Task<SsoProvisioningResult> ResolveOrProvisionAsync(IExternalUserData externalUser, string provider, string? organizationName)
            => ResolveOrProvisionCoreAsync(externalUser, provider, organizationName, askForProof: _requireLinkProof);

        public Task<SsoProvisioningResult> ResolveOrProvisionEmbeddedAsync(IExternalUserData externalUser, string provider)
            => ResolveOrProvisionCoreAsync(externalUser, provider, organizationName: null, askForProof: false);

        public Task<SsoSignupPreview> PreviewAsync(IExternalUserData externalUser)
            => PreviewAsync(externalUser, externalUser.Platform);

        public async Task<SsoSignupPreview> PreviewAsync(IExternalUserData externalUser, string? provider)
        {
            try
            {
                var normalizedEmail = NormalizeEmail(externalUser.Email);
                if (string.IsNullOrWhiteSpace(normalizedEmail))
                {
                    return SsoSignupPreview.From(SsoSignupPreviewOutcome.Failed);
                }

                if (ExternalIdentityLinkPolicy.UsesLinkedIdentity(provider))
                {
                    // Only the hosted sign-in previews, so it asks for proof exactly when the hosted pages do.
                    var linked = await ResolveLinkedIdentityAsync(
                        externalUser, provider!, normalizedEmail, write: false, askForProof: _requireLinkProof);
                    switch (linked.Outcome)
                    {
                        case LinkedIdentityOutcome.Account:
                            return new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.ExistingUser, ExistingUser = linked.User };
                        case LinkedIdentityOutcome.LinkRequired:
                            return new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.LinkRequired, ExistingUser = linked.User };
                        case LinkedIdentityOutcome.Failed:
                            return SsoSignupPreview.From(SsoSignupPreviewOutcome.Failed);
                    }
                }
                else
                {
                    var existingUser = await _userRepository.GetUserByEmailAsync(normalizedEmail);
                    if (existingUser != null)
                    {
                        return new SsoSignupPreview { Outcome = SsoSignupPreviewOutcome.ExistingUser, ExistingUser = existingUser };
                    }
                }

                var tenantConfig = await _resourceRepository.GetTenantConfigurationAsync();
                if (!(tenantConfig?.IsSSoSignUpEnabled ?? false))
                {
                    return SsoSignupPreview.From(SsoSignupPreviewOutcome.SignupDisabled);
                }

                if (!await _signupGates.IsEmailAllowedAsync(normalizedEmail))
                {
                    return SsoSignupPreview.From(SsoSignupPreviewOutcome.EmailNotAllowed);
                }

                var placement = await _signupGates.Organizations.ResolveAsync(tenantConfig, SignupRoute.Sso);
                if (placement.Outcome == SignupOrganizationOutcome.TargetUnavailable)
                {
                    return SsoSignupPreview.From(SsoSignupPreviewOutcome.OrganizationUnavailable);
                }

                var createsOrganization = placement.Outcome == SignupOrganizationOutcome.CreatePersonal;
                return new SsoSignupPreview
                {
                    Outcome = SsoSignupPreviewOutcome.NewUser,
                    CreatesOrganization = createsOrganization,
                    SuggestedOrganizationName = createsOrganization ? TryBuildOrganizationBaseName(externalUser) : null
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error previewing the SSO sign-in outcome");
                return SsoSignupPreview.From(SsoSignupPreviewOutcome.Failed);
            }
        }

        public async Task<bool> IsOrganizationNameAvailableAsync(string? organizationName)
        {
            var name = organizationName?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return true;
            }

            var tenantConfig = await _resourceRepository.GetTenantConfigurationAsync();
            if (!(tenantConfig?.IsOrgNameUniquenessEnabled ?? false))
            {
                return true;
            }

            return await _resourceRepository.GetOrganizationByNameAsync(name) == null;
        }

        /// <summary>
        /// The resolution every public entry shares. <paramref name="askForProof"/>: whether an account's first Microsoft
        /// link must be proven ("Confirm it's you") rather than made by the email; only a caller that can show that page
        /// may ask.
        /// </summary>
        private async Task<SsoProvisioningResult> ResolveOrProvisionCoreAsync(
            IExternalUserData externalUser, string provider, string? organizationName, bool askForProof)
        {
            try
            {
                var normalizedEmail = NormalizeEmail(externalUser.Email);
                if (string.IsNullOrWhiteSpace(normalizedEmail))
                {
                    _logger.LogError("Provider {Provider} returned no email; cannot resolve a user", provider);
                    return SsoProvisioningResult.From(SsoProvisioningOutcome.Failed);
                }

                var usesLink = ExternalIdentityLinkPolicy.UsesLinkedIdentity(provider);
                if (usesLink)
                {
                    // Microsoft: found by its link, never by the (admin-settable) email alone.
                    var linked = await ResolveLinkedIdentityAsync(externalUser, provider, normalizedEmail, write: true, askForProof);
                    switch (linked.Outcome)
                    {
                        case LinkedIdentityOutcome.Account:
                            return SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, linked.User);
                        case LinkedIdentityOutcome.LinkRequired:
                            return SsoProvisioningResult.From(SsoProvisioningOutcome.LinkRequired, linked.User, linked.LinkBlock);
                        case LinkedIdentityOutcome.Failed:
                            return SsoProvisioningResult.From(SsoProvisioningOutcome.Failed);
                    }
                }
                else
                {
                    var existingUser = await _userRepository.GetUserByEmailAsync(normalizedEmail);
                    if (existingUser != null)
                    {
                        // Existing members keep the organizations they already belong to --
                        // this is a login, not a signup.
                        return SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, existingUser);
                    }
                }

                var tenantConfig = await _resourceRepository.GetTenantConfigurationAsync();

                // The tenant's switch, not ours. Off means an unknown email is turned away exactly
                // as it was before auto-provisioning existed.
                if (!(tenantConfig?.IsSSoSignUpEnabled ?? false))
                {
                    _logger.LogInformation(
                        "SSO signup is disabled for this tenant; refusing to provision {EmailFingerprint} from {Provider}",
                        LogText.EmailFingerprint(normalizedEmail),
                        provider);
                    return SsoProvisioningResult.From(SsoProvisioningOutcome.SignupDisabled);
                }

                // The tenant's own email rules (allowed lists, only-these-domains) apply to SSO sign-ups too.
                if (!await _signupGates.IsEmailAllowedAsync(normalizedEmail))
                {
                    _logger.LogInformation("SSO signup from {Provider} refused by the tenant's email rules", provider);
                    return SsoProvisioningResult.From(SsoProvisioningOutcome.EmailNotAllowed);
                }

                // Placement is shared with the email sign-up. It runs only after the existing-user and
                // sign-up-switch checks above, so neither of those changes with auto-join.
                var placement = await _signupGates.Organizations.ResolveAsync(tenantConfig, SignupRoute.Sso);
                if (placement.Outcome == SignupOrganizationOutcome.TargetUnavailable)
                {
                    _logger.LogWarning(
                        "SSO signup from {Provider} refused: the auto-join organization {OrganizationId} is unavailable",
                        provider,
                        tenantConfig?.SignupAutoJoinOrganizationId ?? "(none)");
                    return SsoProvisioningResult.From(SsoProvisioningOutcome.OrganizationUnavailable);
                }

                // A name the person typed is checked before anything is written, so a taken one costs nothing
                // and they can pick another. Only the personal organization takes a name.
                var requestedOrganizationName = placement.Outcome == SignupOrganizationOutcome.CreatePersonal
                    ? organizationName?.Trim()
                    : null;
                if (!string.IsNullOrEmpty(requestedOrganizationName)
                    && tenantConfig!.IsOrgNameUniquenessEnabled
                    && await _resourceRepository.GetOrganizationByNameAsync(requestedOrganizationName) != null)
                {
                    _logger.LogInformation("SSO signup from {Provider} refused: the organization name chosen is taken", provider);
                    return SsoProvisioningResult.From(SsoProvisioningOutcome.OrganizationNameTaken);
                }

                // Id is needed up front so the organization records this user as creator.
                var newUserId = Guid.NewGuid().ToString();
                var organizationId = placement.Outcome == SignupOrganizationOutcome.CreatePersonal
                    ? await CreatePersonalOrganizationAsync(externalUser, tenantConfig!, newUserId, requestedOrganizationName)
                    : placement.OrganizationId;

                var createdUser = await CreateUserAsync(
                    newUserId,
                    normalizedEmail,
                    externalUser,
                    provider,
                    organizationId);

                if (createdUser.user == null)
                {
                    return SsoProvisioningResult.From(SsoProvisioningOutcome.Failed);
                }

                if (!createdUser.wasCreated && usesLink)
                {
                    // An account for this email appeared while this one was being made. For a linked-identity provider
                    // it is signed in only if it is (or may be) linked to this identity; otherwise it must be proven.
                    var identity = ExternalIdentityLinkPolicy.IdentityOf(externalUser, provider)!;
                    var raced = await ResolveExistingAccountAsync(
                        createdUser.user, identity, provider, externalUser.EmailDomainVerified, write: true, askForProof);
                    return raced.Outcome switch
                    {
                        LinkedIdentityOutcome.Account => SsoProvisioningResult.From(SsoProvisioningOutcome.ExistingUser, raced.User),
                        LinkedIdentityOutcome.LinkRequired => SsoProvisioningResult.From(SsoProvisioningOutcome.LinkRequired, raced.User, raced.LinkBlock),
                        _ => SsoProvisioningResult.From(SsoProvisioningOutcome.Failed)
                    };
                }

                if (createdUser.wasCreated)
                {
                    _logger.LogInformation(
                        "Signup in tenant {TenantId} placed user {UserId} by {Outcome} into {OrganizationId}",
                        BlocksContext.GetContext()?.TenantId,
                        createdUser.user.ItemId,
                        placement.Outcome,
                        organizationId ?? "none");
                }

                return SsoProvisioningResult.From(
                    createdUser.wasCreated ? SsoProvisioningOutcome.Provisioned : SsoProvisioningOutcome.ExistingUser,
                    createdUser.user);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error resolving or provisioning SSO user for provider {Provider}", provider);
                return SsoProvisioningResult.From(SsoProvisioningOutcome.Failed);
            }
        }

        private enum LinkedIdentityOutcome
        {
            /// <summary>The sign-in resolves to <see cref="LinkedIdentityResolution.User"/>.</summary>
            Account,

            /// <summary>The email's account exists but is not linked to this identity.</summary>
            LinkRequired,

            /// <summary>Neither the identity nor the email has an account.</summary>
            NoAccount,

            /// <summary>The identity is not verified, or the link could not be written.</summary>
            Failed
        }

        private sealed record LinkedIdentityResolution(
            LinkedIdentityOutcome Outcome, User? User = null, SsoLinkBlock LinkBlock = SsoLinkBlock.ProofRequired);

        /// <summary>
        /// Finds the account of a linked-identity sign-in: the account linked to this identity; else the email's
        /// account, which is linked now under rule (b) (when <paramref name="write"/>) or needs proving.
        /// </summary>
        private async Task<LinkedIdentityResolution> ResolveLinkedIdentityAsync(
            IExternalUserData externalUser, string provider, string normalizedEmail, bool write, bool askForProof)
        {
            var identity = ExternalIdentityLinkPolicy.IdentityOf(externalUser, provider);
            if (identity == null)
            {
                _logger.LogError("A {Provider} sign-in reached provisioning without a verified identity; refusing it", provider);
                return new LinkedIdentityResolution(LinkedIdentityOutcome.Failed);
            }

            var linked = await _externalIdentityLinks.FindUserAsync(identity.Provider, identity.Issuer!, identity.ProviderUserId);
            if (linked != null)
            {
                return new LinkedIdentityResolution(LinkedIdentityOutcome.Account, linked);
            }

            var emailUser = await _userRepository.GetUserByEmailAsync(normalizedEmail);
            if (emailUser == null)
            {
                return new LinkedIdentityResolution(LinkedIdentityOutcome.NoAccount);
            }

            return await ResolveExistingAccountAsync(emailUser, identity, provider, externalUser.EmailDomainVerified, write, askForProof);
        }

        /// <summary>
        /// An existing account met through its email. One identity of a provider per account:
        /// <list type="number">
        /// <item>already linked to this identity: signed in;</item>
        /// <item>linked to a different verified identity: refused, whoever asks (even the identity it was created from);</item>
        /// <item>not linked yet, but created by this provider's sign-up: the identity it was created from is linked (rule b),
        /// any other is refused;</item>
        /// <item>the token's xms_edov is false: refused;</item>
        /// <item>otherwise its first verified link: made here when the caller does not ask for proof, else to be proven.</item>
        /// </list>
        /// A refusal is <see cref="LinkedIdentityOutcome.LinkRequired"/>: the hosted page asks for the email code, whose
        /// proof replaces the provider's links (SsoAccountLinkService); an app's own form refuses with the reason.
        /// </summary>
        private async Task<LinkedIdentityResolution> ResolveExistingAccountAsync(
            User user, ExternalIdentity identity, string provider, bool? emailDomainVerified, bool write, bool askForProof)
        {
            if (user.ExternalIdentities?.Any(e =>
                    string.Equals(e.Provider, identity.Provider, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.Issuer, identity.Issuer, StringComparison.Ordinal)
                    && string.Equals(e.ProviderUserId, identity.ProviderUserId, StringComparison.OrdinalIgnoreCase)) == true)
            {
                return new LinkedIdentityResolution(LinkedIdentityOutcome.Account, user);
            }

            // An account that cannot sign in is refused by the caller exactly as before; there is nothing to prove or link.
            if (!user.Active)
            {
                return new LinkedIdentityResolution(LinkedIdentityOutcome.Account, user);
            }

            // The account's verified link is its pin (oid + directory): made at sign-up, proven with the email code on the
            // hosted pages, or trusted on first use on an app's own form. A *different* identity of the same provider is
            // never admitted by the email alone, so a directory that merely sets the same email on one of its users cannot
            // take over an account another directory already holds. This runs before rule (b) on purpose: when the
            // identity the account was created from finds another one linked, an attacker's directory may have got in
            // first on an app's own form, and refusing is how the owner finds out. The hosted page then asks for the email
            // code, and the proven identity replaces the other link. A pin on another record with the same email
            // (duplicate accounts) counts too, so the lookup's choice of record cannot skip it. (Legacy entries, whose
            // issuer is the provider name, are not verified pins and do not block the first real link.)
            if (HasVerifiedIdentityFor(user, provider)
                || await _externalIdentityLinks.HasVerifiedLinkAsync(user.ItemId, user.Email, provider))
            {
                _logger.LogWarning(
                    "Refusing a {Provider} sign-in by email for user {UserId}: the account is already linked to a different, verified identity of that provider",
                    provider,
                    user.ItemId);
                return new LinkedIdentityResolution(LinkedIdentityOutcome.LinkRequired, user, SsoLinkBlock.OtherIdentityConnected);
            }

            // Not linked yet, but this provider's sign-up created the account and saved the identity it came from. That
            // identity decides, exactly as a link would: the same one is linked without asking (rule b), and any other is
            // refused. The email cannot outweigh it; it is free text the other directory set.
            var signUpIdentity = ExternalIdentityLinkPolicy.SignUpIdentityOf(user, provider);
            if (signUpIdentity != null)
            {
                if (!ExternalIdentityLinkPolicy.WasCreatedFromThisIdentity(user, provider, identity.ProviderUserId))
                {
                    _logger.LogWarning(
                        "Refusing a {Provider} sign-in by email for user {UserId}: sign-up created the account from a different identity of that provider",
                        provider,
                        user.ItemId);
                    return new LinkedIdentityResolution(LinkedIdentityOutcome.LinkRequired, user, SsoLinkBlock.OtherIdentityConnected);
                }

                if (!write)
                {
                    return new LinkedIdentityResolution(LinkedIdentityOutcome.Account, user);
                }

                if (await _externalIdentityLinks.AddAsync(user.ItemId, identity))
                {
                    _logger.LogInformation(
                        "Linked {Provider} identity to user {UserId}, which SSO sign-up created from it",
                        provider,
                        user.ItemId);
                    return new LinkedIdentityResolution(LinkedIdentityOutcome.Account, user);
                }

                _logger.LogError("Could not link the {Provider} identity to user {UserId}", provider, user.ItemId);
                return new LinkedIdentityResolution(LinkedIdentityOutcome.Failed);
            }

            // xms_edov veto: in this token Microsoft says the issuing directory does not own the email's domain, so the
            // email is spoofable and cannot stand in for proof on a first link. Absent or true: no veto, the first-bind
            // decision below still applies. Present and false is the only spoof signal.
            if (emailDomainVerified == false)
            {
                _logger.LogWarning(
                    "Refusing a {Provider} first link for user {UserId}: the id_token's xms_edov is false " +
                    "(the directory does not own the email's domain)",
                    provider,
                    user.ItemId);
                return new LinkedIdentityResolution(LinkedIdentityOutcome.LinkRequired, user, SsoLinkBlock.EmailDomainNotVerified);
            }

            // Not asked to prove: an app's own form (it cannot show "Confirm it's you"), or the hosted pages with the
            // proof switched off (SsoAccountLinkSettings). The email match makes the account's first link and signs in;
            // from then on the link is the pin above. The link is stored, so a later hosted sign-in does not ask again.
            if (!askForProof)
            {
                if (!write)
                {
                    return new LinkedIdentityResolution(LinkedIdentityOutcome.Account, user);
                }

                if (await _externalIdentityLinks.AddAsync(user.ItemId, identity))
                {
                    _logger.LogInformation(
                        "Linked {Provider} identity to user {UserId} by its email (first link, trusted on first use; not asked to prove)",
                        provider,
                        user.ItemId);
                    return new LinkedIdentityResolution(LinkedIdentityOutcome.Account, user);
                }

                _logger.LogError("Could not link the {Provider} identity to user {UserId}", provider, user.ItemId);
                return new LinkedIdentityResolution(LinkedIdentityOutcome.Failed);
            }

            return new LinkedIdentityResolution(LinkedIdentityOutcome.LinkRequired, user);
        }

        /// <summary>
        /// True when the account already holds a verified linked identity for this provider. The incoming identity is
        /// known not to be among them (the exact-match check ran first), so any such entry is a different one. A
        /// verified entry is one whose issuer is a real token issuer, never the legacy provider-name marker older paths
        /// wrote.
        /// </summary>
        private static bool HasVerifiedIdentityFor(User user, string provider) =>
            user.ExternalIdentities?.Any(e =>
                string.Equals(e.Provider, provider, StringComparison.OrdinalIgnoreCase)
                && IsVerifiedIssuer(e.Issuer, provider)) == true;

        /// <summary>A verified issuer is a non-empty one that is not the provider's own name (the legacy marker).</summary>
        private static bool IsVerifiedIssuer(string? issuer, string provider) =>
            !string.IsNullOrWhiteSpace(issuer)
            && !string.Equals(issuer.Trim(), provider.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Creates the personal organization a brand-new SSO user gets when the resolver answers
        /// <see cref="SignupOrganizationOutcome.CreatePersonal"/> (multi-org on, creation from sign-up on, auto-join
        /// off). A creation failure returns <c>null</c>, meaning no organization at all: falling back to the default
        /// organization here would hand the user a membership the tenant deliberately did not grant.
        /// </summary>
        private async Task<string?> CreatePersonalOrganizationAsync(
            IExternalUserData externalUser,
            TenantConfiguration tenantConfig,
            string creatorUserId,
            string? requestedName = null)
        {
            try
            {
                // A name the person chose was checked for availability by the caller; otherwise generate one.
                var organizationName = !string.IsNullOrEmpty(requestedName)
                    ? requestedName
                    : await ResolveAvailableOrganizationNameAsync(
                        externalUser,
                        tenantConfig.IsOrgNameUniquenessEnabled);
                if (string.IsNullOrWhiteSpace(organizationName))
                {
                    _logger.LogWarning("Could not find an available organization name; provisioning with no organization");
                    return null;
                }

                var result = await _resourceMutationService.CreateOrganizationAsync(
                    new CreateOrganizationRequest
                    {
                        Name = organizationName,
                        CreatedFrom = CreatedFrom.ConstructSignup
                    },
                    creatorUserId);

                if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.ItemId))
                {
                    _logger.LogWarning(
                        "Organization creation failed for SSO signup {EmailFingerprint}; provisioning with no organization",
                        LogText.EmailFingerprint(NormalizeEmail(externalUser.Email)));
                    return null;
                }

                return result.ItemId;
            }
            catch (Exception ex)
            {
                // A login must not break because an organization could not be made.
                _logger.LogError(ex, "Error creating organization during SSO signup; provisioning with no organization");
                return null;
            }
        }

        /// <summary>
        /// Writes the new user, re-checking the email immediately beforehand. The lookup that
        /// brought us here happened before the organization was created, so it is stale by the
        /// time we insert; without this a second callback in that window would create a duplicate
        /// account for one email. There is no unique index behind this -- the check is the guard.
        /// </summary>
        private async Task<(User? user, bool wasCreated)> CreateUserAsync(
            string userId,
            string normalizedEmail,
            IExternalUserData externalUser,
            string provider,
            string? organizationId)
        {
            var raced = await _userRepository.GetUserByEmailAsync(normalizedEmail);
            if (raced != null)
            {
                _logger.LogInformation(
                    "User {EmailFingerprint} appeared while provisioning; reusing it instead of creating a duplicate",
                    LogText.EmailFingerprint(normalizedEmail));
                return (raced, false);
            }

            // The identity provider is the authority on what an SSO user may do. The login
            // services have already resolved these from IdentityProvider.InitialRoles /
            // InitialPermissions -- and, for a provider whose token carries roles, from the
            // token as well. An unconfigured provider means no roles and no permissions, not
            // the tenant's email-signup defaults: those describe a different way in.
            // Copied, not aliased: the login services hand back the IdentityProvider's own
            // InitialRoles list by reference when the provider token carried no roles of its
            // own, and this list is about to be persisted on the user.
            var roles = new List<string>(externalUser.Roles ?? []);
            var permissions = new List<string>(externalUser.Permissions ?? []);

            var user = new User
            {
                ItemId = userId,
                Email = normalizedEmail,
                UserName = normalizedEmail,
                FirstName = externalUser.FirstName ?? externalUser.DisplayName,
                LastName = externalUser.LastName,
                ProfileImageUrl = externalUser.ProfileImageUrl,
                PhoneNumber = externalUser.PhoneNumber,
                Platform = provider,
                Active = true,
                IsVerified = true,
                Status = UserLifecycleStatus.Active,
                StatusReason = "social_signup",
                ProvisioningSource = UserProvisioningSource.Social,

                // No organization means no role or permission scope to hang entries on, so all
                // three stay empty together rather than growing a "" key.
                Roles = organizationId == null
                    ? new Dictionary<string, List<string>>()
                    : new Dictionary<string, List<string>> { { organizationId, roles } },
                Permissions = organizationId == null
                    ? new Dictionary<string, List<string>>()
                    : new Dictionary<string, List<string>> { { organizationId, permissions } },
                OrganizationIds = organizationId == null
                    ? new List<string>()
                    : new List<string> { organizationId },

                Attributes = provider == "microsoft"
                    ? new Dictionary<string, object>
                    {
                        { "Department", externalUser.Department },
                        { "EmployeeId", externalUser.EmployeeId },
                        { "ExternalProviderUserId", externalUser.ExternalProviderUserId }
                    }
                    : new Dictionary<string, object>(),

                // A linked-identity provider's account is linked from its first moment, so its next sign-in finds it
                // by the identity rather than the email.
                ExternalIdentities = ExternalIdentityLinkPolicy.UsesLinkedIdentity(provider)
                    && ExternalIdentityLinkPolicy.IdentityOf(externalUser, provider) is { } link
                    ? new List<ExternalIdentity> { link }
                    : new List<ExternalIdentity>(),

                CreatedDate = DateTime.UtcNow,
                LastUpdatedDate = DateTime.UtcNow
            };

            if (!await _userRepository.CreateUserAsync(user))
            {
                _logger.LogError("Failed to write provisioned SSO user {EmailFingerprint}", LogText.EmailFingerprint(normalizedEmail));
                return (null, false);
            }

            return (user, true);
        }

        /// <summary>
        /// "{FirstName} {LastName} Organization", with a random suffix appended when that name is
        /// taken and the tenant enforces name uniqueness — there a plain duplicate would fail the
        /// signup outright. A tenant with the check off takes the base name as it is; suffixing it
        /// would hand the user "Jane Doe Organization A3B9C" to satisfy a rule that is not applied.
        /// </summary>
        private async Task<string> ResolveAvailableOrganizationNameAsync(
            IExternalUserData externalUser,
            bool uniquenessEnforced)
        {
            var baseName = BuildOrganizationBaseName(externalUser);

            if (!uniquenessEnforced)
            {
                return baseName;
            }

            if (await _resourceRepository.GetOrganizationByNameAsync(baseName) == null)
            {
                return baseName;
            }

            for (var attempt = 0; attempt < OrgNameMaxAttempts; attempt++)
            {
                var candidate = $"{baseName} {GenerateOrgSuffix()}";
                if (await _resourceRepository.GetOrganizationByNameAsync(candidate) == null)
                {
                    return candidate;
                }
            }

            return string.Empty;
        }

        /// <summary>
        /// "{FirstName} {LastName} Organization" when the provider sent a name, else null (where
        /// <see cref="BuildOrganizationBaseName"/> would make a random one up).
        /// </summary>
        private static string? TryBuildOrganizationBaseName(IExternalUserData externalUser)
        {
            var hasPersonName = new[] { externalUser.FirstName ?? externalUser.DisplayName, externalUser.LastName }
                .Any(part => !string.IsNullOrWhiteSpace(part));
            return hasPersonName ? BuildOrganizationBaseName(externalUser) : null;
        }

        private static string BuildOrganizationBaseName(IExternalUserData externalUser)
        {
            // FirstName falls back to DisplayName at the call site; when the provider sends
            // neither, a random token stands in so the name is never the bare " Organization".
            var parts = new[] { externalUser.FirstName, externalUser.LastName }
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .Select(part => part!.Trim());

            var personName = string.Join(" ", parts);

            if (string.IsNullOrWhiteSpace(personName))
            {
                personName = GenerateOrgSuffix();
            }

            if (personName.Length > MaxPersonNameLength)
            {
                personName = personName[..MaxPersonNameLength].TrimEnd();
            }

            return $"{personName} Organization";
        }

        private static string GenerateOrgSuffix()
        {
            return RandomNumberGenerator.GetString(OrgSuffixAlphabet, OrgSuffixLength);
        }

        private static string NormalizeEmail(string? email)
        {
            return string.IsNullOrWhiteSpace(email) ? string.Empty : email.Trim().ToLowerInvariant();
        }
    }
}
