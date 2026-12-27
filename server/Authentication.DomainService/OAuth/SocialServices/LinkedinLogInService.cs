using Authentication.DomainService.Services;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.OAuth.SocialServices
{
    public sealed class LinkedinLogInService : ISocialLogInService
    {
        private readonly ILogger<LinkedinLogInService> _logger;
        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly ICacheClient _cacheClient;
        private readonly IHttpService _httpService;
        private readonly IIdentityProviderSecretResolver _secretResolver;

        public LinkedinLogInService(
            ILogger<LinkedinLogInService> logger,
            IAuthenticationRepository authenticationRepository,
            [FromKeyedServices(OutboundHttpClients.IdentityProvider)] IHttpService httpService,
            IIdentityProviderSecretResolver secretResolver)
        {
            _logger = logger;
            _authenticationRepository = authenticationRepository;
            _httpService = httpService;
            _secretResolver = secretResolver;
        }

        public async Task<SocialCallbackResult> HandleSocialLoginCallback(StateInfo stateInfo)
        {
            var identityProvider = await _authenticationRepository
                .GetIdentityProviderByClientIdAsync(stateInfo.ClientId);

            if (identityProvider == null)
            {
                _logger.LogError("Identity provider not found for provider {Provider}", stateInfo.Provider);
                return new SocialCallbackResult { ExternalUserData = new LinkedinUserData() };
            }

            // False when a referenced secret cannot be read (the resolver logs it): fail without calling the provider.
            var (resolved, clientSecret) = await _secretResolver.TryGetClientSecretAsync(identityProvider);
            if (!resolved)
            {
                return new SocialCallbackResult { ExternalUserData = new LinkedinUserData() };
            }

            var postData = new Dictionary<string, string>
            {
                { "code", stateInfo.Code },
                { "client_id", identityProvider.ClientId },
                { "client_secret", clientSecret ?? string.Empty },
                { "redirect_uri", stateInfo.RedirectUri },
                { "grant_type", GrantTypes.AuthCode }
            };

            var (tokenResponse, error) = await _httpService.SendFormUrlEncoded<SocialOauthAccessToken>(
                HttpMethod.Post,
                postData,
                identityProvider.TokenUrl);

            if (!string.IsNullOrWhiteSpace(error) || tokenResponse == null)
            {
                _logger.LogError("Error while getting LinkedIn access token: {Error}", error);
                return new SocialCallbackResult { ExternalUserData = new LinkedinUserData() };
            }

            var profileUrl = identityProvider.UserInfoUrl + $"?oauth2_access_token={tokenResponse.AccessToken}";

            (var userInfo, var profileError) = await _httpService.Get<LinkedinUserInfo>(
                profileUrl);

            if (!string.IsNullOrWhiteSpace(profileError) || userInfo == null)
            {
                _logger.LogError("Error while getting LinkedIn user profile: {ProfileError}", profileError);
                return new SocialCallbackResult { ExternalUserData = new LinkedinUserData() };
            }

            var profile = new LinkedinUserData
            {
                ExternalProviderUserId = userInfo.Sub,
                FirstName = userInfo.Given_Name,
                LastName = userInfo.Family_Name,
                Email = userInfo.Email,
                DisplayName = userInfo.Name,
                ProfileImageUrl = userInfo.Picture
            };

            profile.Permissions = identityProvider?.InitialPermissions ?? [];
            profile.Roles = identityProvider?.InitialRoles ?? [];
            profile.Platform = stateInfo.Provider;

            return new SocialCallbackResult
            {
                ExternalUserData = profile,
                AccessToken = tokenResponse.AccessToken,
                IdToken = tokenResponse.IdToken,
                RefreshToken = tokenResponse.RefreshToken
            };
        }

        public async Task<IExternalUserData> HandleSocialLogin(StateInfo stateInfo)
        {
            var callbackResult = await HandleSocialLoginCallback(stateInfo);
            return callbackResult.ExternalUserData;
        }
    }
}
