using Blocks.Genesis;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.Utilities;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.Services;
using Iam.DomainService.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Authentication.DomainService.Authentication;
using Blocks.Genesis.Entities.Iam;
using BCryptNet = BCrypt.Net.BCrypt;

namespace Authentication.DomainService.OAuth
{
    public sealed class PasswordAuthenticationService : ITokenService
    {
        private readonly ILogger<PasswordAuthenticationService> _logger;
        private readonly IOAuthJwtAccessTokenManager _oAuthJwtAccessTokenManager;
        private readonly IAuthenticationRepository _oAuthRepository;
        private readonly ICryptoService _cryptoService;
        private readonly IPasswordCredentialVerifier _passwordVerifier;

        public PasswordAuthenticationService(
            ILogger<PasswordAuthenticationService> logger,
            IOAuthJwtAccessTokenManager oAuthJwtAccessTokenManager,
            ICryptoService cryptoService,
            IAuthenticationRepository oAuthRepository,
            IPasswordCredentialVerifier passwordVerifier
        )
        {
            _logger = logger;
            _oAuthJwtAccessTokenManager = oAuthJwtAccessTokenManager;
            _cryptoService = cryptoService;
            _oAuthRepository = oAuthRepository;
            _passwordVerifier = passwordVerifier;
        }

        public async Task<TokenResponse> AuthenticateAsync(TokenRequest request, IdentityConfiguration authenticationConfiguration, User? user = null)
        {
            _logger.LogInformation("Password Authentication start");

            // INVARIANT: All login failure modes (user not found, inactive, not verified)
            // MUST return the generic `OAuthError.InValidResponse(request)` shape. The client
            // only ever sees `invalid_username_password` / 401. Do not leak discriminators
            // such as "user is not active" or "user not verified" — see
            // PasswordAuthenticationServiceInvariantTests for regression coverage.
            user ??= await _oAuthRepository.GetUserByUsernameAsync(request.Username, request.OrganizationId);
            if (!IsValidUser(user) || !IsUserActiveAndVerified(user!))
            {
                // Same work and the same answer as a wrong password on a real account: one BCrypt
                // check against the dummy hash, and no state kept for the name.
                UnknownUserLoginGuard.VerifyAgainstDummy(request.Password, null);
                return OAuthError.InValidResponse(request);
            }

            // Lock check, password and failed-attempt accounting live in the shared verifier, so the
            // signup-link password step runs the same code. Every sign-in failure, a locked account
            // included, answers with the one generic 401.
            var tenantId = BlocksContext.GetContext()?.TenantId;
            var verification = await _passwordVerifier.VerifyPasswordAsync(
                user, request.Password, authenticationConfiguration, request.Request, tenantId);
            if (!verification.Succeeded && verification.StatusCode == StatusCodes.Status401Unauthorized)
            {
                return OAuthError.InValidResponse(request);
            }

            if (!verification.Succeeded)
            {
                return new TokenResponse
                {
                    Error = verification.Error,
                    ErrorDescription = verification.ErrorDescription,
                    StatusCode = verification.StatusCode
                };
            }

            // The mint writes the organization it actually issued for back to request.OrganizationId (it is the
            // refresh token's hint); last-used keeps following the sign-in pre-fill, as before (spec #668 Q1).
            var signInOrganizationId = OrganizationAccessResolver.ResolveSignInOrganizationId(user, request.OrganizationId);
            request.OrganizationId = signInOrganizationId;
            var tokenResponse = await _oAuthJwtAccessTokenManager.ManageTokenAsync(request, authenticationConfiguration, user);

            if (tokenResponse != null && string.IsNullOrWhiteSpace(tokenResponse.Error))
            {
                await _passwordVerifier.ResetFailureCountersAsync(user);
            }

            if (tokenResponse != null
                && string.IsNullOrWhiteSpace(tokenResponse.Error)
                && !string.IsNullOrWhiteSpace(signInOrganizationId)
                && !string.Equals(user.LastUsedOrganizationId, signInOrganizationId, StringComparison.OrdinalIgnoreCase))
            {
                await _oAuthRepository.UpdatePartialAsync<User>(
                    user.ItemId,
                    new Dictionary<string, object>
                    {
                        { nameof(User.LastUsedOrganizationId), signInOrganizationId },
                        { nameof(User.LastUpdatedDate), DateTime.UtcNow },
                        { nameof(User.LastUpdatedBy), user.ItemId }
                    });
            }

            return tokenResponse;

        }

        // INVARIANT: Both `IsValidUser` and `IsUserActiveAndVerified` are combined in
        // `AuthenticateAsync` to collapse "user not found", "inactive", and "not verified"
        // into the same generic `OAuthError.InValidResponse`. Returning a different error
        // for any of these branches leaks an account-state discriminator. A locked account
        // gets the same generic answer too (hidden lock), so no name keeps any visible state.
        private static bool IsValidUser(User? user) =>
            user != null;

        private static bool IsUserActiveAndVerified(User user) =>
            user.Active && user.IsVerified;

        public string HashPassword(string password, string? optionalSalt = null)
        {
            return BCryptNet.HashPassword(BuildPasswordMaterial(password, optionalSalt));
        }

        public bool VerifyPassword(string? password, string? passwordHash, string? optionalSalt = null) =>
            _passwordVerifier.VerifyPassword(password, passwordHash, optionalSalt);

        private static string BuildPasswordMaterial(string password, string? optionalSalt) =>
            PasswordCredentialVerifier.BuildPasswordMaterial(password, optionalSalt);
    }
}
