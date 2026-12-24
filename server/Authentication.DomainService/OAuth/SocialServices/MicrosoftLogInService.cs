using Authentication.DomainService.Services;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authentication.DomainService.OAuth
{
    public class MicrosoftLogInService : SocialLogInServiceBase
    {
        public MicrosoftLogInService(
            ILogger<MicrosoftLogInService> logger,
            IAuthenticationRepository authenticationRepository,
            [FromKeyedServices(OutboundHttpClients.IdentityProvider)] IHttpService httpService,
            IIdentityProviderSecretResolver secretResolver,
            IMicrosoftIdTokenValidator idTokenValidator
        ) : base(logger, authenticationRepository, httpService, secretResolver, idTokenValidator)
        {
        }

        protected override IExternalUserData CreateEmptyUserData()
        {
            return new MicrosoftUserData();
        }
    }
}
