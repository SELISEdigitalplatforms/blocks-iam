using Authentication.DomainService.Authentication;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.Services;
using Authentication.DomainService.Utilities;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Authentication.DomainService.EmailOtp
{
    public interface IEmailOtpTokenIssuer
    {
        /// <summary>The project's authentication configuration; null answers as <c>POST auth/login</c> does.</summary>
        Task<IdentityConfiguration?> GetConfigurationAsync();

        /// <summary>
        /// Signs a code-proven user in through <c>ManageTokenAsync</c> (organization and MFA checks included) and
        /// answers exactly as <c>POST auth/login</c>: cookies or body tokens, or the MFA challenge.
        /// </summary>
        Task<IActionResult> IssueAsync(User user, IdentityConfiguration configuration, HttpContext httpContext);

        /// <summary>Finishes the second factor through the MFA step <c>POST auth/login</c> uses.</summary>
        Task<IActionResult> CompleteMfaAsync(VerifyEmailOtpRequest request, IdentityConfiguration configuration, HttpContext httpContext);
    }

    public sealed class EmailOtpTokenIssuer : IEmailOtpTokenIssuer
    {
        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly IOAuthJwtAccessTokenManager _tokenManager;
        private readonly IAuthStrategy _authStrategy;
        private readonly IAuthenticationService _authenticationService;

        public EmailOtpTokenIssuer(
            IAuthenticationRepository authenticationRepository,
            IOAuthJwtAccessTokenManager tokenManager,
            IAuthStrategy authStrategy,
            IAuthenticationService authenticationService)
        {
            _authenticationRepository = authenticationRepository;
            _tokenManager = tokenManager;
            _authStrategy = authStrategy;
            _authenticationService = authenticationService;
        }

        public async Task<IdentityConfiguration?> GetConfigurationAsync() =>
            await _authenticationRepository.GetAuthenticationConfigurationAsync();

        public async Task<IActionResult> IssueAsync(User user, IdentityConfiguration configuration, HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(user);
            ArgumentNullException.ThrowIfNull(httpContext);

            var tokenRequest = new TokenRequest
            {
                GrantType = GrantTypes.EmailOtp,
                // As the password leg: no organization in the request, so it is derived from the user alone.
                OrganizationId = OrganizationAccessResolver.ResolveSignInOrganizationId(user, null),
                Request = httpContext.Request
            };

            var tokenResponse = await _tokenManager.ManageTokenAsync(tokenRequest, configuration, user);
            return await _authenticationService.BuildFlowResultAsync(
                new AuthenticationFlowResult { TokenResponse = tokenResponse },
                httpContext);
        }

        public async Task<IActionResult> CompleteMfaAsync(VerifyEmailOtpRequest request, IdentityConfiguration configuration, HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(httpContext);

            if (string.IsNullOrWhiteSpace(request.MfaId)
                || string.IsNullOrWhiteSpace(request.MfaCode)
                || request.MfaType is null or UserMfaType.None)
            {
                return EmailOtpResults.Error(StatusCodes.Status400BadRequest, EmailOtpErrors.InvalidRequest, "mfa_id, mfa_code and mfa_type are required");
            }

            var tokenRequest = new TokenRequest
            {
                GrantType = GrantTypes.MfaCode,
                MfaId = request.MfaId,
                Code = request.MfaCode,
                MfaType = request.MfaType.Value,
                Request = httpContext.Request
            };

            // No user from the request: the verified mfa_id alone decides the account, as on POST auth/login.
            var tokenResponse = await _authStrategy.AuthenticateMfaAsync(tokenRequest, configuration, null!);
            return await _authenticationService.BuildFlowResultAsync(
                new AuthenticationFlowResult { TokenResponse = tokenResponse },
                httpContext);
        }
    }
}
