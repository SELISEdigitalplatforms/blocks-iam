using Authentication.DomainService.OAuth;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.Services;
using Iam.DomainService.Dtos;
using Iam.DomainService.Services;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Blocks.Genesis.Entities.Iam;

namespace Blocks.Api.Controllers
{
    /// <summary>
    /// Token Revocation and Introspection Controller
    /// Implements RFC 7009 (Token Revocation) and RFC 7662 (Token Introspection)
    /// </summary>
    [ApiController]
    [Route("oidc")]
    public class TokenManagementController : ControllerBase
    {
        private readonly ITokenRevocationService _revocationService;
        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly IAuthenticationDomainService _authenticationDomainService;
        private readonly IOidcClientSecretResolver _clientSecrets;
        private readonly IUserActivityDispatcher _userActivityDispatcher;
        private readonly ILogger<TokenManagementController> _logger;

        public TokenManagementController(
            ITokenRevocationService revocationService,
            IAuthenticationRepository authenticationRepository,
            IAuthenticationDomainService authenticationDomainService,
            IOidcClientSecretResolver clientSecrets,
            IUserActivityDispatcher userActivityDispatcher,
            ILogger<TokenManagementController> logger)
        {
            _revocationService = revocationService;
            _authenticationRepository = authenticationRepository;
            _authenticationDomainService = authenticationDomainService;
            _clientSecrets = clientSecrets;
            _userActivityDispatcher = userActivityDispatcher;
            _logger = logger;
        }

        /// <summary>
        /// RFC 7009: Token Revocation Endpoint
        /// Allows clients and resource owners to revoke access and refresh tokens.
        /// A public client has no secret and is accepted by its client_id alone (RFC 7009 2.1), for
        /// refresh tokens only: their owner is checked against the store.
        /// </summary>
        [HttpPost("revoke")]
        [AllowAnonymous]
        [Consumes("application/x-www-form-urlencoded")]
        public async Task<IActionResult> RevokeToken(
            [FromForm] string token,
            [FromForm] string? token_type_hint,
            [FromForm] string? client_id,
            [FromForm] string? client_secret)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(token))
                {
                    return BadRequest(new { error = "invalid_request", error_description = "token parameter is required" });
                }

                var (authenticatedClientId, secretUnavailable, byIdOnly) = await AuthenticateClientAsync(client_id, client_secret, acceptPublicClientById: true);
                if (secretUnavailable)
                {
                    return SecretUnavailable();
                }

                if (string.IsNullOrWhiteSpace(authenticatedClientId))
                {
                    return Unauthorized(new { error = "invalid_client", error_description = "Client authentication failed" });
                }

                // Refresh tokens are opaque, so a readable JWT is never one.
                if (byIdOnly && new JwtSecurityTokenHandler().CanReadToken(token))
                {
                    return BadRequest(new { error = "unsupported_token_type", error_description = "Public clients can revoke refresh tokens only" });
                }

                var result = await _revocationService.RevokeTokenAsync(token, token_type_hint ?? string.Empty, authenticatedClientId);

                if (!result.Success)
                {
                    _logger.LogWarning($"Token revocation failed: {result.Error}");

                    if (string.Equals(result.Error, "invalid_client", StringComparison.OrdinalIgnoreCase))
                    {
                        return Unauthorized(new { error = result.Error, error_description = result.ErrorDescription });
                    }

                    return BadRequest(new { error = result.Error, error_description = result.ErrorDescription });
                }

                _logger.LogInformation("Token revoked successfully, hint: {TokenTypeHint}", LogText.Clean(token_type_hint));

                var userId = User.FindFirst("sub")?.Value ?? string.Empty;
                await PublishTimelineAsync(
                    userId,
                    $"oidc_revoke_{(string.IsNullOrWhiteSpace(token_type_hint) ? "token" : token_type_hint)}",
                    "call_api_to_oidc_revoke",
                    "success",
                    null,
                    authenticatedClientId,
                    token_type_hint);

                // RFC 7009: Always return 200 OK on revocation request
                // Even if token doesn't exist or is invalid
                return Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in token revocation endpoint");
                return StatusCode(500, new { error = "server_error" });
            }
        }

        /// <summary>
        /// RFC 7662: Token Introspection Endpoint
        /// Allows authorized clients to introspect tokens and get claims/metadata
        /// </summary>
        [HttpPost("introspect")]
        [AllowAnonymous]
        [Consumes("application/x-www-form-urlencoded")]
        public async Task<IActionResult> IntrospectToken(
            [FromForm] string token,
            [FromForm] string? token_type_hint,
            [FromForm] string? client_id,
            [FromForm] string? client_secret)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(token))
                {
                    return BadRequest(new { error = "invalid_request", error_description = "token parameter is required" });
                }

                var (authenticatedClientId, secretUnavailable, _) = await AuthenticateClientAsync(client_id, client_secret);
                if (secretUnavailable)
                {
                    return SecretUnavailable();
                }

                if (string.IsNullOrWhiteSpace(authenticatedClientId))
                {
                    return Unauthorized(new { error = "invalid_client", error_description = "Client authentication failed" });
                }

                var result = await _revocationService.IntrospectTokenAsync(token, token_type_hint ?? string.Empty, authenticatedClientId);

                _logger.LogInformation("Token introspection: active={Active}, client={ClientId}", result.Active, LogText.Clean(authenticatedClientId));

                var actorId = User.FindFirst("sub")?.Value ?? authenticatedClientId;
                await PublishTimelineAsync(
                    actorId,
                    result.Active ? "oidc_introspect_active_token" : "oidc_introspect_inactive_token",
                    "call_api_to_oidc_introspect",
                    result.Active ? "success" : "failed",
                    result.Active ? null : "inactive_or_unauthorized",
                    authenticatedClientId,
                    token_type_hint);

                // RFC 7662: Return token metadata
                return Ok(new
                {
                    active = result.Active,
                    scope = result.Scope,
                    client_id = result.ClientId,
                    username = result.Username,
                    token_type = result.TokenType,
                    exp = result.Exp,
                    iat = result.Iat,
                    nbf = result.Nbf,
                    sub = result.Sub,
                    iss = result.Iss,
                    aud = result.Aud,
                    jti = result.Jti
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in token introspection endpoint");
                return StatusCode(500, new { error = "server_error" });
            }
        }

        private ObjectResult SecretUnavailable() =>
            StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = OidcClientSecretResolverExtensions.UnavailableError,
                error_description = OidcClientSecretResolverExtensions.UnavailableDescription
            });

        /// <param name="ClientId">Null when the client is unknown, inactive or presented the wrong secret.</param>
        /// <param name="SecretUnavailable">
        /// The client's secret cannot be read from the secret store: the caller answers 503, never "wrong secret".
        /// </param>
        /// <param name="ByIdOnly">A public client that presented no secret, so nothing proves who is calling.</param>
        private readonly record struct ClientAuthentication(string? ClientId, bool SecretUnavailable = false, bool ByIdOnly = false);

        /// <summary>
        /// Authenticates the calling client by its secret. With <paramref name="acceptPublicClientById"/>
        /// a public client may leave the secret out; one it does present is still checked.
        /// </summary>
        private async Task<ClientAuthentication> AuthenticateClientAsync(string? clientIdFromForm, string? clientSecretFromForm, bool acceptPublicClientById = false)
        {
            var refused = new ClientAuthentication(null);
            string? basicClientId = null;
            string? basicClientSecret = null;

            var authHeader = Request.Headers.Authorization.ToString();
            if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                var encoded = authHeader.Substring("Basic ".Length).Trim();
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                    var separatorIndex = decoded.IndexOf(':');
                    if (separatorIndex > 0)
                    {
                        basicClientId = decoded.Substring(0, separatorIndex);
                        basicClientSecret = decoded[(separatorIndex + 1)..];
                    }
                }
                catch
                {
                    return refused;
                }
            }

            var resolvedClientId = basicClientId ?? clientIdFromForm;
            var resolvedClientSecret = basicClientSecret ?? clientSecretFromForm;

            var secretMissing = string.IsNullOrWhiteSpace(resolvedClientSecret);

            if (string.IsNullOrWhiteSpace(resolvedClientId) || (secretMissing && !acceptPublicClientById))
            {
                return refused;
            }

            if (!string.IsNullOrWhiteSpace(basicClientId)
                && !string.IsNullOrWhiteSpace(clientIdFromForm)
                && !string.Equals(basicClientId, clientIdFromForm, StringComparison.Ordinal))
            {
                return refused;
            }

            var registration = await _authenticationRepository.GetOidcClientRegistrationAsync(resolvedClientId);
            if (registration == null || !registration.IsActive)
            {
                return refused;
            }

            if (secretMissing)
            {
                return OidcClientValidator.IsPublicClient(registration)
                    ? new ClientAuthentication(resolvedClientId, ByIdOnly: true)
                    : refused;
            }

            // A blank stored secret never matches, so a client without one cannot authenticate with a secret.
            return await _clientSecrets.CheckSecretAsync(registration, resolvedClientSecret) switch
            {
                OidcClientSecretCheck.Matches => new ClientAuthentication(resolvedClientId),
                OidcClientSecretCheck.Unavailable => new ClientAuthentication(null, SecretUnavailable: true),
                _ => refused,
            };
        }

        private async Task PublishTimelineAsync(string userId, string eventName, string actionBy, string outcome, string? reasonCode, string? clientId, string? tokenTypeHint)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return;
            }

            await _userActivityDispatcher.SendUserActivityAsync(new UserActivityEvent
            {
                UserId = userId,
                Category = UserActivityCategory.Auth,
                Event = eventName,
                Source = "auth-token-management",
                SessionId = Request.Cookies[IdpConstants.BuildIdpSessionCookieKey(User.FindFirst("tenant_id")?.Value)],
                ClientId = clientId,
                CorrelationId = HttpContext.TraceIdentifier,
                Outcome = outcome,
                ReasonCode = reasonCode,
                TenantId = User.FindFirst("tenant_id")?.Value,
                Context = new ActivityContext
                {
                    IpAddress = string.Join(",", _authenticationDomainService.GetVisitorsIpAddresses(Request.HttpContext)),
                    DeviceInformation = _authenticationDomainService.GetDeviceInfo(Request?.Headers?.UserAgent.ToString() ?? string.Empty)
                },
                Metadata = new Dictionary<string, string>
                {
                    { "actionBy", actionBy },
                    { "tokenTypeHint", tokenTypeHint ?? string.Empty }
                }
            });
        }
    }
}

