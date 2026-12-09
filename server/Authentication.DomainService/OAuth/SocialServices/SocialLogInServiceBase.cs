using Authentication.DomainService.Entities;
using Authentication.DomainService.Services;
using Iam.DomainService.Utilities;
using Authentication.DomainService.Shared;
using Blocks.Genesis;
using Microsoft.Extensions.Logging;
using System.IdentityModel.Tokens.Jwt;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.OAuth
{
    public abstract class SocialLogInServiceBase : ISocialLogInService
    {
        protected readonly ILogger _logger;
        protected readonly IAuthenticationRepository _authenticationRepository;
        protected readonly ICacheClient _cacheClient;
        protected readonly IHttpService _httpService;
        protected readonly IIdentityProviderSecretResolver _secretResolver;
        private const string GoogleProvider = "google";
        private const string MicrosoftProvider = "microsoft";

        // department and employeeId are directory-only attributes. Personal Microsoft accounts
        // cannot expose them, and Graph rejects the whole projection with 403 rather than
        // returning them as null, so the consumer-safe set omits both.
        private const string MicrosoftDirectoryProfileSelect =
            "displayName,mail,department,employeeId,givenName,userPrincipalName,surname,officeLocation,preferredLanguage,mobilePhone,id";
        private const string MicrosoftConsumerProfileSelect =
            "displayName,mail,givenName,userPrincipalName,surname,officeLocation,preferredLanguage,mobilePhone,id";

        /// <summary>
        /// Validates Microsoft's id_token before its identity or roles are used. Only the Microsoft service sets it;
        /// without it a Microsoft sign-in fails closed.
        /// </summary>
        private readonly IMicrosoftIdTokenValidator? _microsoftIdTokenValidator;

        protected SocialLogInServiceBase(
            ILogger logger,
            IAuthenticationRepository authenticationRepository,
            IHttpService httpService,
            IIdentityProviderSecretResolver secretResolver
        ) : this(logger, authenticationRepository, httpService, secretResolver, microsoftIdTokenValidator: null)
        {
        }

        protected SocialLogInServiceBase(
            ILogger logger,
            IAuthenticationRepository authenticationRepository,
            IHttpService httpService,
            IIdentityProviderSecretResolver secretResolver,
            IMicrosoftIdTokenValidator? microsoftIdTokenValidator
        )
        {
            _logger = logger;
            _authenticationRepository = authenticationRepository;
            _httpService = httpService;
            _secretResolver = secretResolver;
            _microsoftIdTokenValidator = microsoftIdTokenValidator;
        }

        public virtual async Task<SocialCallbackResult> HandleSocialLoginCallback(StateInfo stateInfo)
        {
            var identityProvider = await _authenticationRepository.GetIdentityProviderByClientIdAsync(stateInfo.ClientId);

            if (identityProvider == null)
            {
                _logger.LogError("Identity provider not found for provider {Provider}", stateInfo.Provider);
                return new SocialCallbackResult { ExternalUserData = CreateEmptyUserData() };
            }

            // False when a referenced secret cannot be read (the resolver logs it): fail without calling the provider.
            var (resolved, clientSecret) = await _secretResolver.TryGetClientSecretAsync(identityProvider);
            if (!resolved)
            {
                return new SocialCallbackResult { ExternalUserData = CreateEmptyUserData() };
            }

            var postData = new Dictionary<string, string>
            {
                { "code", stateInfo.Code ?? string.Empty },
                { "client_id", identityProvider.ClientId ?? string.Empty },
                { "client_secret", clientSecret ?? string.Empty },
                { "redirect_uri", stateInfo.RedirectUri ?? string.Empty },
                { "grant_type", GrantTypes.AuthCode },
                { "scope", IdpConstants.OpenIdProfileEmailScope }
            };

            var (response, error) = await _httpService.SendFormUrlEncoded<SocialOauthAccessToken>(HttpMethod.Post, postData, identityProvider.TokenUrl);

            if (!string.IsNullOrWhiteSpace(error) || response == null)
            {
                _logger.LogError("Error while getting access token: {Error}", error);
                return new SocialCallbackResult { ExternalUserData = CreateEmptyUserData() };
            }

            IExternalUserData externalUser;
            switch (stateInfo.Provider)
            {
                case GoogleProvider:
                    externalUser = await GetGoogleProfileVerification(identityProvider.UserInfoUrl, response.AccessToken);
                    break;
                case MicrosoftProvider:
                    var microsoft = await GetMicrosoftProfileVerification(identityProvider, response.AccessToken, response.IdToken);
                    if (microsoft.ErrorCode != null)
                    {
                        // An identity that could not be verified is no identity: nothing from it is used.
                        return new SocialCallbackResult
                        {
                            ExternalUserData = CreateEmptyUserData(),
                            ErrorCode = microsoft.ErrorCode,
                            ErrorDescription = microsoft.ErrorDescription
                        };
                    }

                    externalUser = microsoft.User;
                    break;
                default:
                    externalUser = CreateEmptyUserData();
                    break;
            }

            externalUser.Permissions = identityProvider.InitialPermissions;

            _logger.LogDebug("IntraId Roles: {Roles}", string.Join(", ", externalUser.Roles));

            if (externalUser.Roles.Count > 0)
                externalUser.Roles.AddRange(identityProvider.InitialRoles);
            else
                externalUser.Roles = identityProvider.InitialRoles;

            externalUser.Platform = stateInfo.Provider;

            return new SocialCallbackResult
            {
                ExternalUserData = externalUser,
                AccessToken = response.AccessToken,
                IdToken = response.IdToken,
                RefreshToken = response.RefreshToken
            };
        }

        public virtual async Task<IExternalUserData> HandleSocialLogin(StateInfo stateInfo)
        {
            var callbackResult = await HandleSocialLoginCallback(stateInfo);
            return callbackResult.ExternalUserData;
        }

        protected abstract IExternalUserData CreateEmptyUserData();
        private async Task<IExternalUserData> GetGoogleProfileVerification(string profileURL, string accessToken)
        {
            var userAccessEndPoint = string.Format(profileURL, accessToken);

            var (externalUser, error) = await _httpService.Get<GoogleUserData>(userAccessEndPoint);

            if (!string.IsNullOrWhiteSpace(error) || externalUser == null)
            {
                _logger.LogError("Error while getting google user data: {Error}", error);
                return CreateEmptyUserData();
            }

            return externalUser;
        }
        private async Task<(IExternalUserData User, string? ErrorCode, string? ErrorDescription)> GetMicrosoftProfileVerification(
            IdentityProvider identityProvider, string accessToken, string idToken)
        {
            if (_microsoftIdTokenValidator == null)
            {
                _logger.LogError("No Microsoft id_token validator is configured; refusing the Microsoft sign-in");
                return (CreateEmptyUserData(), ExternalIdentityErrors.MicrosoftTokenInvalid, ExternalIdentityErrors.MicrosoftTokenInvalidMessage);
            }

            // The identity (directory + object id) and the roles come only from a validated id_token. Graph is asked
            // for the profile alone.
            var validation = await _microsoftIdTokenValidator.ValidateAsync(idToken, identityProvider);
            if (!validation.IsValid)
            {
                return validation.Failure == MicrosoftIdTokenFailure.DirectoryNotAllowed
                    ? (CreateEmptyUserData(), ExternalIdentityErrors.MicrosoftDirectoryNotAllowed, ExternalIdentityErrors.MicrosoftDirectoryNotAllowedMessage)
                    : (CreateEmptyUserData(), ExternalIdentityErrors.MicrosoftTokenInvalid, ExternalIdentityErrors.MicrosoftTokenInvalidMessage);
            }

            var headers = new Dictionary<string, string> { { "Authorization", $"bearer {accessToken}" } };

            var externalUser = await GetMicrosoftGraphProfile(identityProvider.UserInfoUrl, headers) ?? CreateEmptyUserData();

            // Graph's id is the same object id the token names. A different one means the two answers describe
            // different people, so neither is trusted.
            if (!string.IsNullOrWhiteSpace(externalUser.ExternalProviderUserId)
                && !string.Equals(externalUser.ExternalProviderUserId, validation.ObjectId, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Microsoft Graph returned a different object id than the validated id_token; refusing the sign-in");
                return (CreateEmptyUserData(), ExternalIdentityErrors.MicrosoftTokenInvalid, ExternalIdentityErrors.MicrosoftTokenInvalidMessage);
            }

            externalUser.ExternalProviderUserId = validation.ObjectId!;
            externalUser.ExternalIssuer = validation.Issuer;
            externalUser.EmailDomainVerified = validation.EmailDomainVerified;

            // Graph is best-effort for Microsoft: personal accounts can fail it outright. The validated id_token
            // carries the same person, so the profile gaps are filled from there.
            ApplyMicrosoftIdTokenFallbacks(externalUser, validation.Token!);

            externalUser.Roles = new List<string>(validation.Roles);

            return (externalUser, null, null);
        }

        private async Task<IExternalUserData?> GetMicrosoftGraphProfile(string profileURL, Dictionary<string, string> headers)
        {
            var (externalUser, error) = await _httpService.Get<MicrosoftUserData>(
                $"{profileURL}?$select={MicrosoftDirectoryProfileSelect}", headers);

            if (string.IsNullOrWhiteSpace(error) && externalUser != null)
            {
                return externalUser;
            }

            // Retry without the directory-only attributes before giving up on Graph. Organizational
            // accounts never reach this, so they keep their single round trip and their
            // department/employeeId values.
            _logger.LogWarning("Microsoft profile fetch failed, retrying without directory-only attributes: {Error}", error);

            (externalUser, error) = await _httpService.Get<MicrosoftUserData>(
                $"{profileURL}?$select={MicrosoftConsumerProfileSelect}", headers);

            if (string.IsNullOrWhiteSpace(error) && externalUser != null)
            {
                return externalUser;
            }

            _logger.LogError("Error while getting microsoft user data: {Error}", error);
            return null;
        }

        private static void ApplyMicrosoftIdTokenFallbacks(IExternalUserData externalUser, JwtSecurityToken token)
        {
            if (string.IsNullOrWhiteSpace(externalUser.Email) && string.IsNullOrWhiteSpace(externalUser.UserPrincipalName))
            {
                SetIfEmpty(FirstClaim(token, "preferred_username", "email", "upn"), v => externalUser.Email = v);
            }

            if (string.IsNullOrWhiteSpace(externalUser.DisplayName))
            {
                SetIfEmpty(FirstClaim(token, "name"), v => externalUser.DisplayName = v);
            }

            if (string.IsNullOrWhiteSpace(externalUser.FirstName))
            {
                SetIfEmpty(FirstClaim(token, "given_name"), v => externalUser.FirstName = v);
            }

            if (string.IsNullOrWhiteSpace(externalUser.LastName))
            {
                SetIfEmpty(FirstClaim(token, "family_name"), v => externalUser.LastName = v);
            }
        }

        private static string FirstClaim(JwtSecurityToken token, params string[] claimTypes)
        {
            foreach (var claimType in claimTypes)
            {
                var value = token.Claims.FirstOrDefault(c => c.Type == claimType)?.Value;

                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }

            return string.Empty;
        }

        private static void SetIfEmpty(string value, Action<string> assign)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                assign(value);
            }
        }
    }
}