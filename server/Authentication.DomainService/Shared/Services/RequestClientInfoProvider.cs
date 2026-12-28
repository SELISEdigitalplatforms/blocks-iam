using Authentication.DomainService.Authentication;
using Iam.DomainService.Services;
using Microsoft.AspNetCore.Http;

namespace Authentication.DomainService.Services
{
    /// <summary>
    /// Supplies <see cref="IRequestClientInfoProvider"/> with the helpers the sign-in audit uses
    /// (<see cref="OidcRedirectUrlBuilder.GetClientIpAddress"/> and <see cref="IAuthenticationDomainService.GetDeviceInfo"/>).
    /// </summary>
    public sealed class RequestClientInfoProvider : IRequestClientInfoProvider
    {
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IAuthenticationDomainService _authenticationDomainService;

        public RequestClientInfoProvider(IHttpContextAccessor httpContextAccessor, IAuthenticationDomainService authenticationDomainService)
        {
            _httpContextAccessor = httpContextAccessor;
            _authenticationDomainService = authenticationDomainService;
        }

        public RequestClientInfo GetCurrent() => From(_httpContextAccessor.HttpContext?.Request, _authenticationDomainService);

        public static RequestClientInfo From(HttpRequest? request, IAuthenticationDomainService? authenticationDomainService)
        {
            if (request?.HttpContext == null)
            {
                return RequestClientInfo.Empty;
            }

            var ipAddress = OidcRedirectUrlBuilder.GetClientIpAddress(request);
            if (string.Equals(ipAddress, "unknown", StringComparison.Ordinal))
            {
                ipAddress = string.Empty;
            }

            string device;
            try
            {
                var info = authenticationDomainService?.GetDeviceInfo(request.Headers.UserAgent.ToString());
                device = info == null
                    ? string.Empty
                    : string.Join(", ", new[] { info.Browser, info.OS, info.Device }.Where(v => !string.IsNullOrWhiteSpace(v)));
            }
            catch (Exception)
            {
                // The device text is a courtesy in the mail; an unparsable user agent leaves it empty.
                device = string.Empty;
            }

            return new RequestClientInfo(device, ipAddress);
        }
    }
}
