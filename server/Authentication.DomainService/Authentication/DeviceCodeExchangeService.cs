using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Oidc.Contracts;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Oidc.Services;
using Authentication.DomainService.Shared.Services;
using Authentication.DomainService.Services;
using Iam.DomainService.Users;
using Idp.DomainService.Oidc.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Blocks.Genesis.Entities.Iam;
using Authentication.DomainService.Utilities;
using Iam.DomainService.Resources;

namespace Authentication.DomainService.Authentication
{
    /// <summary>
    /// Handles the RFC 8628 section 3.4 <c>urn:ietf:params:oauth:grant-type:device_code</c> grant.
    /// Dispatched from <see cref="OidcTokenEndpoint"/> when the token endpoint sees that grant type.
    /// Returns the standard RFC 6749 token JSON on success, or one of:
    /// <c>authorization_pending</c>, <c>slow_down</c>, <c>access_denied</c>, <c>expired_token</c>,
    /// <c>invalid_grant</c>.
    /// </summary>
    public sealed class DeviceCodeExchangeService
    {
        private readonly IDeviceAuthorizationRepository _repository;
        private readonly DeviceCodeGenerator _codeGenerator;
        private readonly IOidcTokenMintService _mintService;
        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly IOidcClientSecretResolver _clientSecrets;
        private readonly IUserRepository _userRepository;
        private readonly IOptions<DeviceFlowOptions> _options;
        private readonly ILogger<DeviceCodeExchangeService> _logger;

        private readonly IResourceRepository _resourceRepository;

        public DeviceCodeExchangeService( // NOSONAR S107 — already 8 dependencies on dev; grouping them needs a DI change outside spec #668's paths
            IDeviceAuthorizationRepository repository,
            DeviceCodeGenerator codeGenerator,
            IOidcTokenMintService mintService,
            IAuthenticationRepository authenticationRepository,
            IOidcClientSecretResolver clientSecrets,
            IUserRepository userRepository,
            IOptions<DeviceFlowOptions> options,
            IResourceRepository resourceRepository,
            ILogger<DeviceCodeExchangeService> logger)
        {
            _resourceRepository = resourceRepository;
            _repository = repository;
            _codeGenerator = codeGenerator;
            _mintService = mintService;
            _authenticationRepository = authenticationRepository;
            _clientSecrets = clientSecrets;
            _userRepository = userRepository;
            _options = options;
            _logger = logger;
        }

        public async Task<IActionResult> ExchangeAsync(HttpRequest request, CancellationToken ct = default)
        {
            var deviceCode = request.Form["device_code"].ToString();
            var clientId = request.Form["client_id"].ToString();
            var clientSecret = request.Form["client_secret"].ToString();

            (clientId, clientSecret) = ResolveClientCredentials(request, clientId, clientSecret);

            if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(clientId))
            {
                return DeviceEndpointErrors.InvalidGrant("device_code and client_id are required");
            }

            // The client is authenticated before the device code is looked at (RFC 6749 3.2.1, 5.2): an
            // unknown, inactive or non-device client, or a confidential client with a wrong secret, is
            // invalid_client whatever device_code it sends. Looking the code up first answered a bogus
            // client_id with invalid_grant, as if the client had been accepted (pentest 691/641).
            var clientError = await AuthenticateClientAsync(clientId, clientSecret);
            if (clientError != null)
            {
                return clientError;
            }

            var hash = _codeGenerator.HashDeviceCode(deviceCode);
            var entity = await _repository.GetByDeviceCodeHashAsync(hash, ct);
            if (entity == null)
            {
                return DeviceEndpointErrors.InvalidGrant("device_code is invalid");
            }

            if (!string.Equals(entity.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Device code client mismatch: presented={Presented} actual={Actual}", clientId, entity.ClientId);
                return DeviceEndpointErrors.InvalidGrant("client_id does not match device_code");
            }

            var tenantError = CheckTenant(entity, request);
            if (tenantError != null)
            {
                return tenantError;
            }

            switch (entity.Status)
            {
                case DeviceAuthorizationStatus.Denied:
                    return DeviceEndpointErrors.AccessDenied("user denied the request");

                case DeviceAuthorizationStatus.Expired:
                    return DeviceEndpointErrors.ExpiredToken("device_code has expired");

                case DeviceAuthorizationStatus.Consumed:
                    return DeviceEndpointErrors.InvalidGrant("device_code already used");

                case DeviceAuthorizationStatus.Pending:
                    return await HandlePendingAsync(entity, ct);

                case DeviceAuthorizationStatus.Approved:
                    return await HandleApprovedAsync(entity, request, ct);

                default:
                    return DeviceEndpointErrors.InvalidGrant("unsupported device_code status");
            }
        }

        private static (string ClientId, string ClientSecret) ResolveClientCredentials(HttpRequest request, string clientId, string clientSecret)
        {
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                OidcRedirectUrlBuilder.TryReadBasicClientAuthentication(request, out var basicClientId, out var basicSecret);
                if (string.IsNullOrWhiteSpace(clientId))
                {
                    clientId = basicClientId;
                }

                if (string.IsNullOrWhiteSpace(clientSecret))
                {
                    clientSecret = basicSecret;
                }
            }

            return (clientId, clientSecret);
        }

        private async Task<IActionResult?> AuthenticateClientAsync(string clientId, string clientSecret)
        {
            var client = await _authenticationRepository.GetOidcClientRegistrationAsync(clientId);
            if (!OidcClientValidator.IsGrantAllowed(client, GrantTypes.DeviceCode))
            {
                return DeviceEndpointErrors.InvalidClient("client is not authorized for the device_code grant");
            }

            if (OidcClientValidator.RequiresClientAuthentication(client))
            {
                switch (await _clientSecrets.CheckSecretAsync(client!, clientSecret))
                {
                    case OidcClientSecretCheck.Unavailable:
                        return DeviceEndpointErrors.TemporarilyUnavailable(OidcClientSecretResolverExtensions.UnavailableDescription);
                    case OidcClientSecretCheck.DoesNotMatch:
                        return DeviceEndpointErrors.InvalidClient("invalid client authentication");
                }
            }

            return null;
        }

        private IActionResult? CheckTenant(DeviceAuthorizationRequestModel entity, HttpRequest request)
        {
            var cookieTenantId = ResolveTenantIdFromRequest(request);
            if (!string.IsNullOrWhiteSpace(cookieTenantId)
                && !string.Equals(cookieTenantId, entity.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Device code tenant mismatch: presented={Presented} actual={Actual}", cookieTenantId, entity.TenantId);
                return DeviceEndpointErrors.InvalidGrant("tenant mismatch");
            }

            return null;
        }

        private async Task<IActionResult> HandlePendingAsync(DeviceAuthorizationRequestModel entity, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            if (entity.ExpiresAt <= now)
            {
                return DeviceEndpointErrors.ExpiredToken("device_code has expired");
            }

            var elapsedSinceLastPoll = now - entity.LastPollAt;
            if (elapsedSinceLastPoll.TotalSeconds < Math.Max(entity.PollIntervalSeconds - 1, 0))
            {
                var newInterval = await _repository.BumpPollIntervalAsync(
                    entity.Id,
                    entity.PollIntervalSeconds,
                    _options.Value.NormalizedSlowDownIncrementSeconds,
                    ct);
                return DeviceEndpointErrors.SlowDown($"polling too frequently; interval is now {newInterval}s", newInterval);
            }

            var recorded = await _repository.TryRecordPollAsync(entity.Id, entity.LastPollAt, now, entity.PollsObserved + 1, ct);
            if (!recorded)
            {
                var newInterval = await _repository.BumpPollIntervalAsync(
                    entity.Id,
                    entity.PollIntervalSeconds,
                    _options.Value.NormalizedSlowDownIncrementSeconds,
                    ct);
                return DeviceEndpointErrors.SlowDown($"polling too frequently; interval is now {newInterval}s", newInterval);
            }

            return DeviceEndpointErrors.AuthorizationPending("user has not yet approved the request");
        }

        private async Task<IActionResult> HandleApprovedAsync(DeviceAuthorizationRequestModel entity, HttpRequest httpRequest, CancellationToken ct)
        {
            if (entity.ExpiresAt <= DateTime.UtcNow)
            {
                return DeviceEndpointErrors.ExpiredToken("device_code has expired");
            }

            if (string.IsNullOrWhiteSpace(entity.UserId))
            {
                _logger.LogWarning("Device authorization request {Id} is Approved without a UserId", entity.Id);
                return DeviceEndpointErrors.AccessDenied("approved without user binding");
            }

            var user = await _userRepository.GetUserByIdAsync(entity.UserId);
            // A user deactivated or suspended between approval and polling gets no tokens. Same
            // answer as an unknown user, so the device learns nothing about the account state.
            if (user == null || BlockedUserRefreshGuard.IsBlocked(user))
            {
                return DeviceEndpointErrors.AccessDenied("user not found");
            }

            if (user.LockoutUntilUtc.HasValue && user.LockoutUntilUtc.Value > DateTime.UtcNow)
            {
                return new ObjectResult(new { error = "account_locked", error_description = "Account is temporarily locked" })
                {
                    StatusCode = StatusCodes.Status423Locked
                };
            }

            var consumed = await _repository.MarkConsumedAsync(entity.Id, DateTime.UtcNow, ct);
            if (!consumed)
            {
                _logger.LogWarning("Device authorization request {Id} CAS Approved->Consumed failed", entity.Id);
                return DeviceEndpointErrors.AccessDenied("device_code already used");
            }

            // Re-checked at exchange (spec #668 C6, Q2): an organization disabled since approval is refused, and a
            // stored "no-org" is decided again from current memberships and the setting, so the newer status
            // applies. The device code stays consumed, like any other failed exchange.
            var organizationDecision = await OrganizationAccessResolver.RecheckStoredOrganizationAsync(
                _resourceRepository,
                _logger,
                user,
                entity.OrganizationId,
                await OrganizationAccessResolver.ReadIssuanceSettingsAsync(_resourceRepository, _logger, user.ItemId));
            if (!organizationDecision.IsIssued)
            {
                var refusal = JwtAccessTokenProvider.OrganizationRefusal(organizationDecision.Outcome);
                return new ObjectResult(new { error = refusal.Error, error_description = refusal.ErrorDescription })
                {
                    StatusCode = refusal.StatusCode
                };
            }

            var mintResult = await _mintService.MintAsync(new OidcTokenMintRequest
            {
                User = user,
                TenantId = entity.TenantId,
                OrganizationId = OrganizationAccessResolver.MintedOrganizationId(entity.OrganizationId, organizationDecision),
                OrganizationStatus = organizationDecision.OrganizationStatus,
                Scope = entity.RequestedScopes,
                ClientId = entity.ClientId,
                Amr = new List<string> { "device_code" },
                Request = httpRequest
            }, ct);

            var includeRefreshToken = ContainsOfflineAccess(entity.RequestedScopes);

            // Same field set/names as every other token-issuing endpoint (TokenResponsePayload) —
            // device flow never uses cookies, so cookie_set is always false and access_token is
            // always present; refresh_token stays explicitly scope-gated rather than just
            // "non-empty", since the underlying mint always produces one regardless of scope.
            var response = new Dictionary<string, object?>
            {
                ["access_token"] = mintResult.AccessToken,
                ["id_token"] = mintResult.IdToken,
                ["token_type"] = "Bearer",
                ["expires_in"] = mintResult.ExpiresIn,
                ["expires_utc"] = mintResult.AccessExpiry,
                ["refresh_expires_utc"] = mintResult.RefreshExpiry,
                ["scope"] = mintResult.Scope,
                ["cookie_set"] = false
            };
            if (!string.IsNullOrWhiteSpace(organizationDecision.OrganizationStatus))
            {
                response["org_status"] = organizationDecision.OrganizationStatus;
            }
            if (includeRefreshToken && !string.IsNullOrWhiteSpace(mintResult.RefreshToken))
            {
                response["refresh_token"] = mintResult.RefreshToken;
            }

            return new OkObjectResult(response);
        }

        private static bool ContainsOfflineAccess(string? scope)
        {
            if (string.IsNullOrWhiteSpace(scope))
            {
                return false;
            }
            return scope
                .Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(s => string.Equals(s, "offline_access", StringComparison.OrdinalIgnoreCase));
        }

        private static string? ResolveTenantIdFromRequest(HttpRequest request)
        {
            var formTenant = request.Form["tenant_id"].ToString();
            if (!string.IsNullOrWhiteSpace(formTenant))
            {
                return formTenant;
            }
            var queryTenant = request.Query["tenant_id"].ToString();
            if (!string.IsNullOrWhiteSpace(queryTenant))
            {
                return queryTenant;
            }
            if (request.Headers.TryGetValue("X-Blocks-Key", out var hv))
            {
                return hv.ToString();
            }
            return null;
        }
    }
}
