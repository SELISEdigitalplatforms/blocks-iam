using System.Security.Cryptography;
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
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Utilities;
using Mfa.DomainService.Entities;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.Oidc.Services
{
    /// <summary>
    /// The "This email already has an account" step of a hosted Microsoft sign-in. Microsoft vouched for an identity
    /// whose email belongs to an account that is not linked to it yet. Nothing is linked and nobody is signed in until
    /// the person proves the account: its password (then its second factor when it has one), or a code sent to the
    /// account's email (then its second factor when that is not email). The link is written only after that, and the
    /// paused OIDC request then resumes for the account.
    ///
    /// <para>
    /// Any account in the Active state may be proven (<see cref="UserAccountStates.Resolve"/>), verified or not: an
    /// account that was never verified can only sign in through SSO, so refusing it here would lock it out. Such an
    /// account proves itself with the email code only, never its password: password sign-in refuses it, and its password
    /// may not be the inbox owner's. Proving it links the identity and changes nothing else (it stays unverified, and
    /// its password still cannot sign in).
    /// </para>
    ///
    /// <para>
    /// Bound to the browser that started it exactly like the sign-up pause: the id travels in the page URL, a random
    /// secret only in an HttpOnly cookie, and only the secret's SHA-256 is cached. Single use.
    /// </para>
    /// </summary>
    public interface ISsoAccountLinkService
    {
        /// <summary>Holds a sign-in whose email account must be proven before it is linked. Writes nothing.</summary>
        Task<SsoAccountLinkPause> PauseAsync(IExternalUserData externalUser, string provider, OidcContext context, User account);

        /// <summary>Sets the cookie that binds a link pause to this browser.</summary>
        void WriteBrowserBinding(HttpRequest request, HttpResponse response, string secret);

        Task<SsoAccountLinkOutcome<SsoAccountLinkResponse>> GetAsync(string linkId, HttpRequest request);

        /// <summary>The account's password. Counts toward the account's lockout like a password sign-in.</summary>
        Task<SsoAccountLinkOutcome<SsoAccountLinkStep>> VerifyPasswordAsync(string linkId, string? password, HttpRequest request, HttpResponse response);

        /// <summary>Sends (or re-sends) a code to the account's email.</summary>
        Task<SsoAccountLinkOutcome<bool>> SendCodeAsync(string linkId, HttpRequest request);

        Task<SsoAccountLinkOutcome<SsoAccountLinkStep>> VerifyCodeAsync(string linkId, string? code, HttpRequest request, HttpResponse response);

        /// <summary>The account's second factor, after the password or email code.</summary>
        Task<SsoAccountLinkOutcome<SsoAccountLinkStep>> VerifyMfaAsync(string linkId, string? code, HttpRequest request, HttpResponse response);

        /// <summary>"Use a different Microsoft account": drops the pause and restarts the provider with its account chooser.</summary>
        Task<SsoAccountLinkOutcome<IActionResult>> SwitchAccountAsync(string linkId, HttpRequest request, HttpResponse response);

        /// <summary>"Back to log in": drops the pause. An already expired pause counts as dropped.</summary>
        Task<SsoAccountLinkOutcome<bool>> CancelAsync(string linkId, HttpRequest request, HttpResponse response);
    }

    public sealed class SsoAccountLinkPause
    {
        public required string LinkId { get; init; }
        public required string Secret { get; init; }
        public string? TenantId { get; init; }
    }

    /// <summary>
    /// Where a proof left the pause: the account's second factor is next (<see cref="MfaType"/>), or the link is made
    /// and the OIDC request resumes for <see cref="UserId"/>.
    /// </summary>
    public sealed class SsoAccountLinkStep
    {
        public string? MfaType { get; init; }
        public bool RequiresMfa => MfaType != null;

        public string? UserId { get; init; }
        public OidcContext? Context { get; init; }

        /// <summary>The account's second factor was checked on the way.</summary>
        public bool MfaCompleted { get; init; }
    }

    /// <summary>Why an account-link call stopped. <see cref="None"/> means it went through.</summary>
    public enum SsoAccountLinkError
    {
        None = 0,

        /// <summary>Unknown, expired, or already used.</summary>
        Expired,

        /// <summary>Not this browser's (no or wrong cookie), or another tenant's.</summary>
        NotThisBrowser,

        LoginNotAllowed,
        UserInactive,
        AccountLocked,
        InvalidPassword,

        /// <summary>The account has no password: only the email code can prove it.</summary>
        PasswordNotSet,

        InvalidCode,

        /// <summary>The email code timed out: a new one must be sent.</summary>
        CodeExpired,

        /// <summary>Too many wrong codes for this code: a new one must be sent.</summary>
        TooManyAttempts,

        ResendTooSoon,
        ResendLimitReached,

        /// <summary>The call does not fit where the pause is (a code before one was sent, a second factor before a proof).</summary>
        WrongStep,

        /// <summary>The Microsoft identity is already linked to a different account.</summary>
        LinkedElsewhere,

        Failed
    }

    public sealed class SsoAccountLinkOutcome<T>
    {
        public SsoAccountLinkError Error { get; init; }
        public string? Message { get; init; }
        public T? Value { get; init; }

        /// <summary>For <see cref="SsoAccountLinkError.ResendTooSoon"/>: seconds until a resend is accepted.</summary>
        public int? RetryAfterSeconds { get; init; }

        public bool IsSuccess => Error == SsoAccountLinkError.None;

        public static SsoAccountLinkOutcome<T> Success(T value) => new() { Value = value };

        public static SsoAccountLinkOutcome<T> Failure(SsoAccountLinkError error, string? message = null, int? retryAfterSeconds = null) =>
            new() { Error = error, Message = message, RetryAfterSeconds = retryAfterSeconds };
    }

    public sealed class SsoAccountLinkService : ISsoAccountLinkService
    {
        private const string CacheKeyPrefix = "oidc_sso_link:";

        private readonly ICacheClient _cacheClient;
        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly IPasswordCredentialVerifier _passwordVerifier;
        private readonly IMfaChallengeIssuer _mfaChallengeIssuer;
        private readonly IMfaAttemptGate _mfaAttemptGate;
        private readonly IOtpServiceFactory _otpServiceFactory;
        private readonly IAccountVerificationCodeSender _codeSender;
        private readonly IExternalIdentityLinkRepository _externalIdentityLinks;
        private readonly IAuthenticationService _authenticationService;
        private readonly ILoginPolicyService _loginPolicy;
        private readonly ITenants _tenants;
        private readonly ILogger<SsoAccountLinkService> _logger;

        public SsoAccountLinkService(
            ICacheClient cacheClient,
            IAuthenticationRepository authenticationRepository,
            IPasswordCredentialVerifier passwordVerifier,
            IMfaChallengeIssuer mfaChallengeIssuer,
            IMfaAttemptGate mfaAttemptGate,
            IOtpServiceFactory otpServiceFactory,
            IAccountVerificationCodeSender codeSender,
            IExternalIdentityLinkRepository externalIdentityLinks,
            IAuthenticationService authenticationService,
            ILoginPolicyService loginPolicy,
            ITenants tenants,
            ILogger<SsoAccountLinkService> logger)
        {
            _cacheClient = cacheClient;
            _authenticationRepository = authenticationRepository;
            _passwordVerifier = passwordVerifier;
            _mfaChallengeIssuer = mfaChallengeIssuer;
            _mfaAttemptGate = mfaAttemptGate;
            _otpServiceFactory = otpServiceFactory;
            _codeSender = codeSender;
            _externalIdentityLinks = externalIdentityLinks;
            _authenticationService = authenticationService;
            _loginPolicy = loginPolicy;
            _tenants = tenants;
            _logger = logger;
        }

        public static string CacheKey(string linkId) => CacheKeyPrefix + linkId;

        public async Task<SsoAccountLinkPause> PauseAsync(IExternalUserData externalUser, string provider, OidcContext context, User account)
        {
            var linkId = Guid.NewGuid().ToString("n");
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var tenantId = CurrentTenantId() ?? context.TenantId;

            var pending = new PendingSsoAccountLink
            {
                SecretHash = SsoSignupConfirmationService.Hash(secret),
                TenantId = tenantId,
                Provider = provider,
                ExternalUser = PendingExternalUser.From(externalUser),
                Context = context,
                UserId = account.ItemId,
                Step = SsoAccountLinkSteps.Proof,
                CreatedAt = DateTime.UtcNow
            };

            await _cacheClient.AddStringValueAsync(CacheKey(linkId), JsonSerializer.Serialize(pending), IdpConstants.OidcSsoAccountLinkCacheTtlSeconds);

            _logger.LogInformation(
                "{Provider} sign-in matched account {UserId} by email only; asking the person to prove it before linking (link {LinkId})",
                provider,
                account.ItemId,
                linkId);

            return new SsoAccountLinkPause { LinkId = linkId, Secret = secret, TenantId = tenantId };
        }

        public void WriteBrowserBinding(HttpRequest request, HttpResponse response, string secret)
        {
            var tenantId = CurrentTenantId();
            SsoSignupCookie.AppendKey(
                request,
                response,
                _tenants.GetTenantByID(tenantId ?? string.Empty),
                IdpConstants.BuildSsoAccountLinkCookieKey(tenantId),
                secret,
                DateTime.UtcNow.AddSeconds(IdpConstants.OidcSsoAccountLinkCacheTtlSeconds));
        }

        public async Task<SsoAccountLinkOutcome<SsoAccountLinkResponse>> GetAsync(string linkId, HttpRequest request)
        {
            var lookup = await LookUpAsync(linkId, request);
            if (!lookup.IsSuccess)
            {
                return SsoAccountLinkOutcome<SsoAccountLinkResponse>.Failure(lookup.Error);
            }

            var pending = lookup.Value!;
            var user = await _authenticationRepository.GetUserByIdAsync(pending.UserId);
            if (user == null)
            {
                return SsoAccountLinkOutcome<SsoAccountLinkResponse>.Failure(SsoAccountLinkError.Expired);
            }

            return SsoAccountLinkOutcome<SsoAccountLinkResponse>.Success(new SsoAccountLinkResponse
            {
                Provider = pending.Provider,
                Email = pending.ExternalUser.Email,
                HasPassword = CanProveWithPassword(user),
                Step = pending.Step,
                MfaType = pending.Step == SsoAccountLinkSteps.Mfa ? user.UserMfaType.ToString() : null,
                CodeSent = !string.IsNullOrEmpty(pending.CodeMfaId),
                LoginUrl = SsoSignupConfirmationService.BuildLoginUrl(pending.Context)
            });
        }

        public async Task<SsoAccountLinkOutcome<SsoAccountLinkStep>> VerifyPasswordAsync(
            string linkId, string? password, HttpRequest request, HttpResponse response)
        {
            var lookup = await LookUpAsync(linkId, request);
            if (!lookup.IsSuccess)
            {
                return Fail<SsoAccountLinkStep>(lookup);
            }

            var pending = lookup.Value!;
            var account = await LoadUsableAccountAsync(pending);
            if (!account.IsSuccess)
            {
                return Fail<SsoAccountLinkStep>(account);
            }

            var user = account.Value!;
            if (!CanProveWithPassword(user))
            {
                // No password, or one that cannot sign in (an unverified account): the email code proves it instead.
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.PasswordNotSet);
            }

            // The same counted check a password sign-in makes: lockout first, the attempt reserved before BCrypt, and the
            // attempt that takes the last slot locks the account.
            var configuration = await _authenticationRepository.GetAuthenticationConfigurationAsync() ?? new IdentityConfiguration();
            var verification = await _passwordVerifier.VerifyPasswordAsync(user, password, configuration, request, pending.TenantId);
            if (!verification.Succeeded)
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(
                    verification.StatusCode == StatusCodes.Status423Locked || verification.AccountLockedNow
                        ? SsoAccountLinkError.AccountLocked
                        : SsoAccountLinkError.InvalidPassword);
            }

            return await AfterProofAsync(linkId, pending, user, provedByEmailCode: false, request, response);
        }

        public async Task<SsoAccountLinkOutcome<bool>> SendCodeAsync(string linkId, HttpRequest request)
        {
            var lookup = await LookUpAsync(linkId, request);
            if (!lookup.IsSuccess)
            {
                return Fail<bool>(lookup);
            }

            var pending = lookup.Value!;
            var account = await LoadUsableAccountAsync(pending);
            if (!account.IsSuccess)
            {
                return Fail<bool>(account);
            }

            var user = account.Value!;
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                return SsoAccountLinkOutcome<bool>.Failure(SsoAccountLinkError.Failed);
            }

            if (pending.CodeSends >= IdpConstants.SsoAccountLinkMaxCodeSends)
            {
                return SsoAccountLinkOutcome<bool>.Failure(SsoAccountLinkError.ResendLimitReached);
            }

            // The code goes to the ACCOUNT's email, in the AccountVerification template, through the email one-time-code
            // service the second factor uses (so it is verified and re-sent the same way).
            var emailCodes = _otpServiceFactory.GetOTPService(UserMfaType.Email);
            var recipient = UserInfoOf(user);

            if (!string.IsNullOrEmpty(pending.CodeMfaId) && await _cacheClient.KeyExistsAsync(pending.CodeMfaId))
            {
                // A live code: re-sent under the same id (the old code stops working), with its cool-down.
                var resent = await emailCodes.ResendAsync(pending.CodeMfaId, recipient);
                if (resent.IsSuccess)
                {
                    pending.CodeSends++;
                    pending.CodeAttempts = 0;
                    await SaveAsync(linkId, pending);
                    return SsoAccountLinkOutcome<bool>.Success(true);
                }

                if (resent.Errors != null && resent.Errors.TryGetValue("message", out var reason) && reason == "resend_too_soon")
                {
                    var retryAfter = resent.Errors.TryGetValue("retry_after_seconds", out var seconds) && int.TryParse(seconds, out var parsed)
                        ? parsed
                        : (int?)null;
                    return SsoAccountLinkOutcome<bool>.Failure(SsoAccountLinkError.ResendTooSoon, retryAfterSeconds: retryAfter);
                }
            }

            var generated = await _codeSender.SendAsync(recipient);
            if (!generated.IsSuccess || string.IsNullOrWhiteSpace(generated.MfaId))
            {
                _logger.LogError("Could not send the account-link email code for link {LinkId}", linkId);
                return SsoAccountLinkOutcome<bool>.Failure(SsoAccountLinkError.Failed);
            }

            pending.CodeMfaId = generated.MfaId;
            pending.CodeSends++;
            pending.CodeAttempts = 0;
            await SaveAsync(linkId, pending);
            return SsoAccountLinkOutcome<bool>.Success(true);
        }

        public async Task<SsoAccountLinkOutcome<SsoAccountLinkStep>> VerifyCodeAsync(
            string linkId, string? code, HttpRequest request, HttpResponse response)
        {
            var lookup = await LookUpAsync(linkId, request);
            if (!lookup.IsSuccess)
            {
                return Fail<SsoAccountLinkStep>(lookup);
            }

            var pending = lookup.Value!;
            if (string.IsNullOrEmpty(pending.CodeMfaId))
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.WrongStep);
            }

            if (pending.CodeAttempts >= IdpConstants.SsoAccountLinkMaxCodeAttempts)
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.TooManyAttempts);
            }

            if (string.IsNullOrWhiteSpace(code))
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.InvalidCode);
            }

            if (!await _cacheClient.KeyExistsAsync(pending.CodeMfaId))
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.CodeExpired);
            }

            var account = await LoadUsableAccountAsync(pending);
            if (!account.IsSuccess)
            {
                return Fail<SsoAccountLinkStep>(account);
            }

            var user = account.Value!;

            // Counted on the pause before it is checked, and on the account's second-factor counter by the gate, so
            // guesses are capped per code and per account.
            pending.CodeAttempts++;
            await SaveAsync(linkId, pending);

            var emailCodes = _otpServiceFactory.GetOTPService(UserMfaType.Email);
            var configuration = await _authenticationRepository.GetAuthenticationConfigurationAsync() ?? new IdentityConfiguration();
            var codeMfaId = pending.CodeMfaId;
            var attempt = await _mfaAttemptGate.CheckAsync(user.ItemId, configuration, async () =>
                (await emailCodes.VerifyAsync(new VerifyOtpRequest
                {
                    AuthType = UserMfaType.Email,
                    MfaId = codeMfaId,
                    VerificationCode = code
                })).IsValid);

            if (!attempt.IsValid)
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(
                    attempt.IsLocked ? SsoAccountLinkError.AccountLocked : SsoAccountLinkError.InvalidCode);
            }

            pending.CodeMfaId = null;
            return await AfterProofAsync(linkId, pending, user, provedByEmailCode: true, request, response);
        }

        public async Task<SsoAccountLinkOutcome<SsoAccountLinkStep>> VerifyMfaAsync(
            string linkId, string? code, HttpRequest request, HttpResponse response)
        {
            var lookup = await LookUpAsync(linkId, request);
            if (!lookup.IsSuccess)
            {
                return Fail<SsoAccountLinkStep>(lookup);
            }

            var pending = lookup.Value!;
            if (pending.Step != SsoAccountLinkSteps.Mfa || string.IsNullOrEmpty(pending.MfaId))
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.WrongStep);
            }

            if (string.IsNullOrWhiteSpace(code))
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.InvalidCode);
            }

            var account = await LoadUsableAccountAsync(pending);
            if (!account.IsSuccess)
            {
                return Fail<SsoAccountLinkStep>(account);
            }

            var user = account.Value!;
            var otpService = await _mfaChallengeIssuer.GetOtpServiceAsync(user);
            var configuration = await _authenticationRepository.GetAuthenticationConfigurationAsync() ?? new IdentityConfiguration();
            var mfaId = pending.MfaId;
            var attempt = await _mfaAttemptGate.CheckAsync(user.ItemId, configuration, async () =>
                (await otpService.VerifyAsync(new VerifyOtpRequest
                {
                    AuthType = user.UserMfaType,
                    MfaId = mfaId,
                    VerificationCode = code
                })).IsValid);

            if (!attempt.IsValid)
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(
                    attempt.IsLocked ? SsoAccountLinkError.AccountLocked : SsoAccountLinkError.InvalidCode);
            }

            return await CompleteLinkAsync(linkId, pending, user, mfaCompleted: true, request, response);
        }

        public async Task<SsoAccountLinkOutcome<IActionResult>> SwitchAccountAsync(string linkId, HttpRequest request, HttpResponse response)
        {
            var lookup = await LookUpAsync(linkId, request);
            if (!lookup.IsSuccess)
            {
                return Fail<IActionResult>(lookup);
            }

            if (!await _cacheClient.RemoveKeyAsync(CacheKey(linkId)))
            {
                return SsoAccountLinkOutcome<IActionResult>.Failure(SsoAccountLinkError.Expired);
            }

            ClearBrowserBinding(request, response);

            // A fresh OIDC context for the same request, the provider asked for its account chooser this time.
            var original = lookup.Value!.Context;
            var oidcState = Guid.NewGuid().ToString("n");
            var restarted = JsonSerializer.Deserialize<OidcContext>(JsonSerializer.Serialize(original))!;
            restarted.ProviderPrompt = SsoSignInIntent.SelectAccountPrompt;
            restarted.CreatedAt = DateTime.UtcNow;

            await _cacheClient.AddStringValueAsync(
                $"oidc_context:{oidcState}",
                JsonSerializer.Serialize(restarted),
                IdpConstants.OidcAuthorizationCodeCacheTtlSeconds);

            var started = await _authenticationService.GetOidcSocialAuthorizationUrlAsync(
                restarted.ProviderClientId, oidcState, restarted.ProviderRedirectUri);
            return SsoAccountLinkOutcome<IActionResult>.Success(started);
        }

        public async Task<SsoAccountLinkOutcome<bool>> CancelAsync(string linkId, HttpRequest request, HttpResponse response)
        {
            var lookup = await LookUpAsync(linkId, request);
            if (lookup.Error == SsoAccountLinkError.NotThisBrowser)
            {
                return SsoAccountLinkOutcome<bool>.Failure(lookup.Error);
            }

            if (lookup.IsSuccess)
            {
                await _cacheClient.RemoveKeyAsync(CacheKey(linkId));
            }

            ClearBrowserBinding(request, response);
            return SsoAccountLinkOutcome<bool>.Success(true);
        }

        /// <summary>
        /// After the password or the email code: the account's second factor when it has one (skipped when the proof was
        /// an email code and the second factor is that same inbox), otherwise the link.
        /// </summary>
        private async Task<SsoAccountLinkOutcome<SsoAccountLinkStep>> AfterProofAsync(
            string linkId, PendingSsoAccountLink pending, User user, bool provedByEmailCode, HttpRequest request, HttpResponse response)
        {
            var needsSecondFactor = await _mfaChallengeIssuer.IsRequiredAsync(user)
                                    && !(provedByEmailCode && user.UserMfaType == UserMfaType.Email);
            if (!needsSecondFactor)
            {
                return await CompleteLinkAsync(linkId, pending, user, mfaCompleted: false, request, response);
            }

            var otpService = await _mfaChallengeIssuer.GetOtpServiceAsync(user);
            var challenge = otpService == null ? null : await otpService.GenerateAsync(UserInfoOf(user));
            if (challenge == null || !challenge.IsSuccess || string.IsNullOrWhiteSpace(challenge.MfaId))
            {
                _logger.LogError("Could not start the second factor for account link {LinkId}", linkId);
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.Failed);
            }

            pending.Step = SsoAccountLinkSteps.Mfa;
            pending.MfaId = challenge.MfaId;
            await SaveAsync(linkId, pending);

            return SsoAccountLinkOutcome<SsoAccountLinkStep>.Success(new SsoAccountLinkStep { MfaType = user.UserMfaType.ToString() });
        }

        /// <summary>Links the identity to the proven account and hands back the OIDC request to resume for it.</summary>
        private async Task<SsoAccountLinkOutcome<SsoAccountLinkStep>> CompleteLinkAsync(
            string linkId, PendingSsoAccountLink pending, User user, bool mfaCompleted, HttpRequest request, HttpResponse response)
        {
            var context = pending.Context;

            // The policy may have changed while the person was proving the account.
            var oidcClient = string.IsNullOrWhiteSpace(context.ClientId)
                ? null
                : await _authenticationRepository.GetOidcClientRegistrationAsync(context.ClientId);
            var identityProvider = string.IsNullOrWhiteSpace(context.ProviderClientId)
                ? null
                : await _authenticationRepository.GetIdentityProviderByClientIdAsync(context.ProviderClientId);
            var policy = await _loginPolicy.CheckAsync(LoginChannel.Oidc, LoginMethods.Social, oidcClient, identityProvider);
            if (!policy.IsAllowed)
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.LoginNotAllowed, policy.Message);
            }

            var identity = ExternalIdentityLinkPolicy.IdentityOf(pending.ExternalUser.ToExternalUserData(), pending.Provider);
            if (identity == null)
            {
                _logger.LogError("Account link {LinkId} holds no verified identity", linkId);
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.Failed);
            }

            // One identity, one account: a link made elsewhere meanwhile wins, and this one is refused.
            var holder = await _externalIdentityLinks.FindUserAsync(identity.Provider, identity.Issuer!, identity.ProviderUserId);
            if (holder != null && !string.Equals(holder.ItemId, user.ItemId, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Account link {LinkId} refused: the {Provider} identity is already linked to user {HolderId}",
                    linkId,
                    pending.Provider,
                    holder.ItemId);
                await _cacheClient.RemoveKeyAsync(CacheKey(linkId));
                ClearBrowserBinding(request, response);
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.LinkedElsewhere);
            }

            // Single use: of two submits only the one whose delete removed the key links.
            if (!await _cacheClient.RemoveKeyAsync(CacheKey(linkId)))
            {
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.Expired);
            }

            if (holder == null && !await _externalIdentityLinks.AddAsync(user.ItemId, identity))
            {
                _logger.LogError("Account link {LinkId}: writing the link to user {UserId} failed", linkId, user.ItemId);
                ClearBrowserBinding(request, response);
                return SsoAccountLinkOutcome<SsoAccountLinkStep>.Failure(SsoAccountLinkError.Failed);
            }

            // A proven account is a successful sign-in: the failure counters reset as after a password login.
            await _authenticationRepository.ResetFailureCountersAfterSuccessAsync(user, DateTime.UtcNow);
            ClearBrowserBinding(request, response);

            _logger.LogInformation(
                "Linked the {Provider} identity to user {UserId} after the person proved the account (link {LinkId})",
                pending.Provider,
                user.ItemId,
                linkId);

            return SsoAccountLinkOutcome<SsoAccountLinkStep>.Success(new SsoAccountLinkStep
            {
                UserId = user.ItemId,
                Context = context,
                MfaCompleted = mfaCompleted
            });
        }

        /// <summary>
        /// The account behind the pause, when it is in the Active state (verified or not; see the class summary).
        /// Deactivated, suspended and pending accounts are refused, as is a locked one.
        /// </summary>
        private async Task<SsoAccountLinkOutcome<User>> LoadUsableAccountAsync(PendingSsoAccountLink pending)
        {
            var user = await _authenticationRepository.GetUserByIdAsync(pending.UserId);
            if (user == null || UserAccountStates.Resolve(user.Active, user.Status, user.IsVerified) != UserAccountState.Active)
            {
                return SsoAccountLinkOutcome<User>.Failure(SsoAccountLinkError.UserInactive);
            }

            if (user.LockoutUntilUtc.HasValue && user.LockoutUntilUtc.Value > DateTime.UtcNow)
            {
                return SsoAccountLinkOutcome<User>.Failure(SsoAccountLinkError.AccountLocked);
            }

            return SsoAccountLinkOutcome<User>.Success(user);
        }

        /// <summary>The pause behind an id, checked against this browser's cookie and this request's tenant.</summary>
        private async Task<SsoAccountLinkOutcome<PendingSsoAccountLink>> LookUpAsync(string linkId, HttpRequest request)
        {
            if (!SsoSignupConfirmationService.IsWellFormedId(linkId))
            {
                return SsoAccountLinkOutcome<PendingSsoAccountLink>.Failure(SsoAccountLinkError.Expired);
            }

            var json = await _cacheClient.GetStringValueAsync(CacheKey(linkId));
            if (string.IsNullOrWhiteSpace(json))
            {
                return SsoAccountLinkOutcome<PendingSsoAccountLink>.Failure(SsoAccountLinkError.Expired);
            }

            PendingSsoAccountLink? pending;
            try
            {
                pending = JsonSerializer.Deserialize<PendingSsoAccountLink>(json);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Unreadable pending account link {LinkId}", linkId);
                pending = null;
            }

            if (pending?.Context == null || pending.ExternalUser == null || string.IsNullOrEmpty(pending.SecretHash)
                || string.IsNullOrEmpty(pending.UserId))
            {
                return SsoAccountLinkOutcome<PendingSsoAccountLink>.Failure(SsoAccountLinkError.Expired);
            }

            var tenantId = CurrentTenantId();
            if (!string.Equals(Blank(pending.TenantId), Blank(tenantId), StringComparison.Ordinal))
            {
                _logger.LogWarning("Pending account link {LinkId} was asked for from another tenant", linkId);
                return SsoAccountLinkOutcome<PendingSsoAccountLink>.Failure(SsoAccountLinkError.NotThisBrowser);
            }

            var secret = SsoSignupCookie.ReadKey(request, IdpConstants.BuildSsoAccountLinkCookieKey(tenantId));
            if (string.IsNullOrEmpty(secret) || !SsoSignupConfirmationService.HashMatches(secret, pending.SecretHash))
            {
                _logger.LogWarning("Pending account link {LinkId} was asked for without its browser cookie", linkId);
                return SsoAccountLinkOutcome<PendingSsoAccountLink>.Failure(SsoAccountLinkError.NotThisBrowser);
            }

            return SsoAccountLinkOutcome<PendingSsoAccountLink>.Success(pending);
        }

        /// <summary>Writes the pause back with what is left of its life, never extending it.</summary>
        private async Task SaveAsync(string linkId, PendingSsoAccountLink pending)
        {
            var remaining = IdpConstants.OidcSsoAccountLinkCacheTtlSeconds - (long)(DateTime.UtcNow - pending.CreatedAt).TotalSeconds;
            if (remaining > 0)
            {
                await _cacheClient.AddStringValueAsync(CacheKey(linkId), JsonSerializer.Serialize(pending), remaining);
            }
        }

        private void ClearBrowserBinding(HttpRequest request, HttpResponse response)
        {
            var tenantId = CurrentTenantId();
            SsoSignupCookie.ClearKey(
                request,
                response,
                _tenants.GetTenantByID(tenantId ?? string.Empty),
                IdpConstants.BuildSsoAccountLinkCookieKey(tenantId));
        }

        /// <summary>
        /// Whether the account's password can prove it: it has one, and the account is verified (password sign-in
        /// refuses an unverified account, so its password proves nothing here either).
        /// </summary>
        private static bool CanProveWithPassword(User user) =>
            user.IsVerified && !string.IsNullOrWhiteSpace(user.Password);

        private static UserInfo UserInfoOf(User user) => new()
        {
            ItemId = user.ItemId,
            Email = user.Email,
            Language = user.Language ?? "en-US",
            PhoneNumber = user.PhoneNumber
        };

        private static SsoAccountLinkOutcome<T> Fail<T>(SsoAccountLinkOutcome<PendingSsoAccountLink> outcome) =>
            SsoAccountLinkOutcome<T>.Failure(outcome.Error, outcome.Message, outcome.RetryAfterSeconds);

        private static SsoAccountLinkOutcome<T> Fail<T>(SsoAccountLinkOutcome<User> outcome) =>
            SsoAccountLinkOutcome<T>.Failure(outcome.Error, outcome.Message, outcome.RetryAfterSeconds);

        private static string? CurrentTenantId() => BlocksContext.GetContext()?.TenantId;

        private static string Blank(string? value) => string.IsNullOrWhiteSpace(value) ? string.Empty : value;
    }

    /// <summary>Cache payload for <c>oidc_sso_link:{linkId}</c>.</summary>
    public sealed class PendingSsoAccountLink
    {
        [JsonPropertyName("secretHash")]
        public string SecretHash { get; set; } = string.Empty;

        [JsonPropertyName("tenantId")]
        public string? TenantId { get; set; }

        [JsonPropertyName("provider")]
        public string Provider { get; set; } = string.Empty;

        /// <summary>The verified identity to link (its issuer and object id included).</summary>
        [JsonPropertyName("externalUser")]
        public PendingExternalUser ExternalUser { get; set; } = new();

        /// <summary>The OIDC request to resume once the account is proven.</summary>
        [JsonPropertyName("context")]
        public OidcContext Context { get; set; } = new();

        /// <summary>The account the email belongs to: the one to prove and link.</summary>
        [JsonPropertyName("userId")]
        public string UserId { get; set; } = string.Empty;

        [JsonPropertyName("step")]
        public string Step { get; set; } = SsoAccountLinkSteps.Proof;

        /// <summary>The second-factor challenge, at the <c>mfa</c> step.</summary>
        [JsonPropertyName("mfaId")]
        public string? MfaId { get; set; }

        /// <summary>The live email code's challenge id.</summary>
        [JsonPropertyName("codeMfaId")]
        public string? CodeMfaId { get; set; }

        [JsonPropertyName("codeSends")]
        public int CodeSends { get; set; }

        [JsonPropertyName("codeAttempts")]
        public int CodeAttempts { get; set; }

        [JsonPropertyName("createdAt")]
        public DateTime CreatedAt { get; set; }
    }
}
