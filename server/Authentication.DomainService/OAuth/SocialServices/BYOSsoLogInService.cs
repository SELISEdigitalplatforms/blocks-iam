using Authentication.DomainService.Services;
using Authentication.DomainService.OAuth.SocialServices;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Authentication.DomainService.OAuth
{
    public class BYOSsoLogInService : SocialLogInServiceBase
    {
        private readonly IExternalUserMapperRegistry _mapperRegistry;

        public BYOSsoLogInService(
            ILogger<BYOSsoLogInService> logger,
            IAuthenticationRepository authenticationRepository,
            [FromKeyedServices(OutboundHttpClients.IdentityProvider)] IHttpService httpService,
            IExternalUserMapperRegistry mapperRegistry,
            IIdentityProviderSecretResolver secretResolver
        ) : base(logger, authenticationRepository, httpService, secretResolver)
        {
            _mapperRegistry = mapperRegistry;
        }

        public override async Task<SocialCallbackResult> HandleSocialLoginCallback(StateInfo stateInfo)
        {
            var identityProvider = await _authenticationRepository.GetIdentityProviderByClientIdAsync(stateInfo.ClientId);

            if (identityProvider == null)
            {
                _logger.LogError("Identity provider not found for provider {Provider}", stateInfo.ClientId);
                return new SocialCallbackResult { ExternalUserData = new BYOSsoUserData() };
            }

            // False when a referenced secret cannot be read (the resolver logs it): fail without calling the provider.
            var (resolved, clientSecret) = await _secretResolver.TryGetClientSecretAsync(identityProvider);
            if (!resolved)
            {
                return new SocialCallbackResult { ExternalUserData = new BYOSsoUserData() };
            }

            var postData = new Dictionary<string, string>
                {
                    { "code", stateInfo.Code },
                    { "client_id", identityProvider.ClientId },
                    { "client_secret", clientSecret ?? string.Empty },
                    { "redirect_uri", stateInfo.RedirectUri },
                    { "grant_type", GrantTypes.AuthCode }
                };

            var (response, error) = await _httpService.SendFormUrlEncoded<SocialOauthAccessToken>(HttpMethod.Post, postData, identityProvider.TokenUrl);
            if (!string.IsNullOrWhiteSpace(error) || response == null)
            {
                _logger.LogError("Error while getting access token: {Error}", error);
                return new SocialCallbackResult { ExternalUserData = new BYOSsoUserData() };
            }

            var result = await _httpService.Get<JsonDocument>(identityProvider.UserInfoUrl, new Dictionary<string, string> {
                { "Authorization", $"bearer {response.AccessToken}"  } });

            if (!string.IsNullOrWhiteSpace(result.Item2) || result.Item1 is null ||
                result.Item1.RootElement.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                _logger.LogError("Error while getting user data: {Error}", result.Item2);
                return new SocialCallbackResult { ExternalUserData = new BYOSsoUserData() };
            }

            var payload = result.Item1.RootElement;
            var externalUser = new BYOSsoUserData();
            _mapperRegistry.Map(stateInfo.Provider, payload, externalUser);
            externalUser.Permissions = identityProvider?.InitialPermissions ?? [];
            externalUser.Roles = identityProvider?.InitialRoles ?? [];
            externalUser.Platform = stateInfo.Provider;

            return new SocialCallbackResult
            {
                ExternalUserData = externalUser,
                AccessToken = response.AccessToken,
                IdToken = response.IdToken,
                RefreshToken = response.RefreshToken
            };
        }

        public override async Task<IExternalUserData> HandleSocialLogin(StateInfo stateInfo)
        {
            var callbackResult = await HandleSocialLoginCallback(stateInfo);
            return callbackResult.ExternalUserData;
        }

        protected override IExternalUserData CreateEmptyUserData()
        {
            return new BYOSsoUserData();
        }
    }

}
