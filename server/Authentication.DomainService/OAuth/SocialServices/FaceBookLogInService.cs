using Iam.DomainService.Utilities;
using Authentication.DomainService.Services;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;


namespace Authentication.DomainService.OAuth.SocialServices
{
    public sealed class FaceBookLogInService : ISocialLogInService
    {
        private readonly ILogger<FaceBookLogInService> _logger;
        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly IHttpService _httpService;
        private readonly IIdentityProviderSecretResolver _secretResolver;

        public FaceBookLogInService(
            ILogger<FaceBookLogInService> logger,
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
            var identityProvider = await _authenticationRepository.GetIdentityProviderAsync(stateInfo.ClientId);

            if (identityProvider == null)
            {
                _logger.LogError("Identity provider not found for provider {Provider}", stateInfo.Provider);
                return new SocialCallbackResult { ExternalUserData = new FaceBookUserData() };
            }

            // False when a referenced secret cannot be read (the resolver logs it): fail without calling the provider.
            var (resolved, clientSecret) = await _secretResolver.TryGetClientSecretAsync(identityProvider);
            if (!resolved)
            {
                return new SocialCallbackResult { ExternalUserData = new FaceBookUserData() };
            }

            var faceBookGetAccessTokenUri = new Uri(string.Format("{0}?client_id={1}&redirect_uri={2}&client_secret={3}&code={4}", identityProvider.TokenUrl, identityProvider.ClientId, stateInfo.RedirectUri, clientSecret, stateInfo.Code));
            _logger.LogInformation("facebook access token host: {Host}", LogText.Clean(faceBookGetAccessTokenUri.Host));
            var (tokenResponse, error) = await _httpService.Get<SocialOauthAccessToken>(faceBookGetAccessTokenUri.ToString());

            if (!string.IsNullOrWhiteSpace(error) || tokenResponse == null)
            {
                _logger.LogError("Error getting facebook access token: {Error}", error);
                return new SocialCallbackResult { ExternalUserData = new FaceBookUserData() };
            }
            var profileHeaders = new Dictionary<string, string>
            {
                { "Authorization", $"Bearer {tokenResponse.AccessToken}" }
            };

            (var faceBookUserData, var profileError) = await _httpService.Get<FaceBookUserData>(
                identityProvider.UserInfoUrl,
                headers: profileHeaders);

            if (!string.IsNullOrWhiteSpace(profileError))
            {
                _logger.LogError("Error fetching Facebook user profile: {ProfileError}", profileError);
                return new SocialCallbackResult { ExternalUserData = new FaceBookUserData() };
            }

            return new SocialCallbackResult
            {
                ExternalUserData = faceBookUserData,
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
