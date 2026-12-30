﻿using Authentication.DomainService.Entities;
using Authentication.DomainService.Utilities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.ResponseModel;
using Authentication.DomainService.Shared.Services;
using Iam.DomainService.Configurations;
using Iam.DomainService.Services;
using Iam.DomainService.Utilities;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Authentication
{
    /// <summary>
    /// IDP Service
    /// Manages identity provider authentication flow, token exchange, and OIDC operations
    /// </summary>
    public sealed class IdpService : IIdpService
    {
        private const string ErrorInvalidRequest = "invalid_request";
        private const string ErrorServerError = "server_error";

        private readonly IAuthenticationRepository _authenticationRepository;
        private readonly IAuthorizationCodeRepository _authCodeRepo;
        private readonly IAuthenticationFlowService _authenticationFlowService;
        private readonly ICacheClient _cacheClient;
        private readonly IdpTokenExchangeClient _idpTokenExchangeClient;
        private readonly ITenants _tenants;
        private readonly ICaptchaConfigurationRepository _captchaConfigurationRepository;
        private readonly IIdentityAccessManagementRepository _iamRepository;
        private readonly ILogger<IdpService> _logger;
        private readonly IIdentityProviderSecretResolver _secretResolver;
        private readonly IConfiguration _configuration;

        public IdpService(
            IAuthenticationRepository authenticationRepository,
            IAuthorizationCodeRepository authCodeRepo,
            IAuthenticationFlowService authenticationFlowService,
            ICacheClient cacheClient,
            IdpTokenExchangeClient idpTokenExchangeClient,
            ITenants tenants,
            ICaptchaConfigurationRepository captchaConfigurationRepository,
            IIdentityAccessManagementRepository iamRepository,
            ILogger<IdpService> logger,
            IIdentityProviderSecretResolver secretResolver,
            IConfiguration configuration)
        {
            _configuration = configuration;
            _secretResolver = secretResolver;
            _authenticationRepository = authenticationRepository;
            _authCodeRepo = authCodeRepo;
            _authenticationFlowService = authenticationFlowService;
            _cacheClient = cacheClient;
            _idpTokenExchangeClient = idpTokenExchangeClient;
            _tenants = tenants;
            _captchaConfigurationRepository = captchaConfigurationRepository;
            _iamRepository = iamRepository;
            _logger = logger;
        }

        public async Task<IActionResult> GetUiConfigAsync()
        {
            var captchaConfiguration = await _captchaConfigurationRepository.GetCaptchaConfigurationAsync();
            var savedTemplate = await _authenticationRepository.GetOidcUiTemplateAsync();
            var authenticationConfiguration = await _authenticationRepository.GetAuthenticationConfigurationAsync();

            return new OkObjectResult(new OidcUiConfigResponse
            {
                // Only the IAM-hosted OIDC pages honour this. With OIDC off the activation page
                // that owns the account lifecycle lives in the tenant's own application, so the
                // safe default -- collect a password -- applies here regardless of what is stored.
                CollectPasswordOnActivation =
                    authenticationConfiguration is not { IsOidcEnabled: true }
                    || authenticationConfiguration.CollectPasswordOnActivation,

                Captcha = captchaConfiguration == null || !captchaConfiguration.IsEnable ? null : new OidcUiCaptchaResponse
                {
                    Key = captchaConfiguration.CaptchaKey,
                    Provider = captchaConfiguration.Provider,
                    Generator = captchaConfiguration.CaptchaGenerator
                },
                // Derived from the tenant's regex and published as plain data -- no pattern text
                // reaches the response, so the browser builds no RegExp.
                PasswordPolicy = BuildPasswordPolicy(authenticationConfiguration),
                Template = savedTemplate
            });
        }

        // Longer inputs are answered without a read; no registered client id or address comes near them.
        internal const int ReturnTargetMaxClientIdLength = 200;
        internal const int ReturnTargetMaxRedirectUriLength = 2048;

        public async Task<IActionResult> GetReturnTargetAsync(string? clientId, string? redirectUri)
        {
            var none = new OkObjectResult(new ReturnTargetResponse());
            if (string.IsNullOrWhiteSpace(clientId)
                || string.IsNullOrWhiteSpace(redirectUri)
                || clientId.Length > ReturnTargetMaxClientIdLength
                || redirectUri.Length > ReturnTargetMaxRedirectUriLength)
            {
                return none;
            }

            var client = await _authenticationRepository.GetOidcClientRegistrationAsync(clientId);
            if (!RegisteredRedirectUris.IsUsable(client))
            {
                return none;
            }

            // Both values come from the registration, never from the request.
            var registered = client.RedirectUris?.FirstOrDefault(entry => string.Equals(entry, redirectUri, StringComparison.Ordinal));
            return new OkObjectResult(new ReturnTargetResponse
            {
                RedirectUri = registered,
                ApplicationOrigin = RegisteredRedirectUris.TrustedOrigin(client, redirectUri)
            });
        }

        /// <summary>
        /// The pass/fail the client cannot work out for itself, for a rule the config endpoint
        /// published as <c>RequiresServerCheck</c>.
        ///
        /// Deliberately returns nothing but a boolean: no pattern, no reason, no per-requirement
        /// breakdown. The caller learns whether this password passes, never what the rule is, so
        /// the answer leaks nothing the user could not get by pressing submit.
        /// </summary>
        public async Task<IActionResult> CheckPasswordAsync(string? password)
        {
            var configuration = await _iamRepository.GetIamConfigurationAsync();

            // The same call the account validators make, so the tick and the submit can never
            // disagree about the same password.
            var meetsRequirements = PasswordStrengthEvaluator.IsStrongPassword(configuration, password ?? string.Empty);

            return new OkObjectResult(new { meetsRequirements });
        }

        /// <summary>
        /// The tenant's password rule, published as plain data derived from their configured
        /// <c>PasswordStrengthCheckerRegex</c>, which is the rule the account endpoints enforce.
        /// Published for every tenant that has one -- there is no separate switch, because a rule
        /// that is enforced is a rule the screens should describe.
        ///
        /// Null only when no regex is stored at all, which the client answers with its own
        /// baseline rather than showing no requirements.
        ///
        /// No pattern text reaches the response, so the browser still builds no RegExp.
        /// </summary>
        private static OidcUiPasswordPolicyResponse? BuildPasswordPolicy(IdentityConfiguration? configuration) =>
            configuration is null
                ? null
                : PasswordPolicyRegexDeriver.Derive(configuration.PasswordStrengthCheckerRegex);

        public async Task<IActionResult> StartAuthenticationFlowAsync(string clientId, string redirectUri, string? forwardedTo, string? flow = null, HttpRequest? httpRequest = null)
        {
            try
            {
                var effectiveTenantId = BlocksContext.GetContext()?.TenantId;

                // One ClientId maps to one provider entry.
                var identityProvider = await _authenticationRepository.GetIdentityProviderByClientIdAsync(clientId);
                if (identityProvider == null || !identityProvider.IsActive)
                {
                    return new BadRequestObjectResult(new { error = "invalid_client", error_description = "ClientId not found or inactive" });
                }

                if (string.IsNullOrWhiteSpace(redirectUri))
                {
                    return new BadRequestObjectResult(new { error = ErrorInvalidRequest, error_description = "redirectUri is required" });
                }

                var allowedRedirectUris = identityProvider.RedirectUris ?? [];
                if (!allowedRedirectUris.Any(x => string.Equals(x, redirectUri, StringComparison.OrdinalIgnoreCase)))
                {
                    return new BadRequestObjectResult(new { error = "invalid_redirect_uri", error_description = "redirectUri is not registered for this client" });
                }

                // Generate OIDC flow parameters
                var state = GenerateRandomBase64Url(16);
                var nonce = GenerateRandomBase64Url(16);

                // Always: IAM is both ends of this leg, and the authorize endpoint refuses a client that
                // requires PKCE when no challenge is sent, whatever this provider row says.
                var codeVerifier = GenerateRandomBase64Url(32);
                var codeChallenge = GenerateCodeChallenge(codeVerifier);

                // Store flow context in cache (10 minute TTL)
                var flowContext = new
                {
                    state,
                    nonce,
                    codeVerifier,
                    provider = identityProvider.Provider,
                    tenantId = effectiveTenantId,
                    clientId = identityProvider.ClientId,
                    redirectUri,
                    createdAt = DateTime.UtcNow,
                    forwardedTo = forwardedTo
                };
                var cacheKey = $"idp_flow:{state}";
                await _cacheClient.AddStringValueAsync(cacheKey, System.Text.Json.JsonSerializer.Serialize(flowContext), IdpConstants.IdpFlowCacheTtlSeconds);

                // Signup only differs in where the browser is sent: everything above is the
                // same prologue, so the state minted here is redeemable at /api/idp/callback
                // either way. That matters because the signup page offers a "sign in" link
                // back to /oidc/login, which posts this same state and nonce -- with no cached
                // flow context the user would log in successfully and then be rejected at the
                // callback with invalid_state.
                if (IsSignupFlow(flow))
                {
                    return await BuildSignupResultAsync(identityProvider, redirectUri, state, nonce, effectiveTenantId, httpRequest);
                }

                // Build authorization URL
                var authorizeUrl = BuildAuthorizeUrl(identityProvider, redirectUri, state, nonce, codeChallenge);

                _logger.LogInformation("Started authentication flow for provider {Provider} with state {State}", identityProvider.Provider, state);

                // Return authorize URL - Frontend will redirect to IdP
                return new OkObjectResult(new { redirect_uri = authorizeUrl });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error starting authentication flow");
                return new ObjectResult(new { error = ErrorServerError, error_description = "Failed to start authentication flow" })
                {
                    StatusCode = 500
                };
            }
        }

        public async Task<IActionResult> HandleCallbackAsync(string? code, string? state, string? error, string? error_description, HttpRequest httpRequest, HttpResponse httpResponse)
        {
            try
            {
                var (validation, flowContext, identityProvider, cacheKey) = await ValidateCallbackRequestAsync(code, state, error, error_description);
                if (validation != null)
                {
                    return validation;
                }

                var (exchangeError, tokenResponse) = await ExchangeCodeWithIdPAsync(identityProvider!, code!, flowContext!, httpRequest);
                if (exchangeError != null)
                {
                    return exchangeError;
                }

                var authCode = await _authCodeRepo.GetByCodeAsync(code!);

                if (authCode.Impersonated)
                {
                    var impersonatedResult = await _authenticationFlowService.ExecuteImpersonateAsync(
                        new ImpersonateRequest
                        {
                            TargetTenantId = authCode.TargetedTenantId,
                            ImpersontingUserId = authCode.ImpersonatedUserId,
                            RefreshToken = tokenResponse!.RefreshToken,
                            OrganizationId = authCode.OrganizationId,
                        },
                        httpRequest,
                        httpResponse
                    );

                    await _cacheClient.RemoveKeyAsync(cacheKey);

                    // The result is returned, not discarded. This used to answer a flat
                    // { Impersonated = true } whatever came back, so a 403/400/500 from impersonation
                    // reached the caller as success and left it rendering a project it never entered.
                    if (impersonatedResult is ObjectResult { StatusCode: >= 400 } failed)
                    {
                        _logger.LogWarning(
                            "IdP callback impersonation failed. reason=callback_impersonation_failed statusCode={StatusCode} targetTenantId={TargetTenantId} userId={UserId}",
                            failed.StatusCode,
                            authCode.TargetedTenantId,
                            authCode.ImpersonatedUserId);

                        return impersonatedResult;
                    }

                    return new OkObjectResult(new { Impersonated = true });
                }

                // Resolve tenant_id: flowContext > BlocksContext > default
                var blocksContext = BlocksContext.GetContext();
                var resolvedTenantId = flowContext!.TenantId ?? blocksContext?.TenantId ?? string.Empty;
                var authConfiguration = await _authenticationRepository.GetAuthenticationConfigurationAsync();
                var configuredAccessLifetimeSeconds = Math.Max((authConfiguration?.AccessTokenValidForNumberMinutes ?? IdentityConfiguration.DefaultAccessTokenValidForNumberMinutes) * IdpConstants.SecondsPerMinute, IdpConstants.MinAccessTokenLifetimeSeconds);
                // One resolver decides the lifetimes for cookie, Redis TTL and MongoDB alike, so no path
                // can disagree with another.
                var (_, resolvedAbsoluteMinutes) = RefreshTokenLifetimeResolver.Resolve(authConfiguration, _logger);
                var configuredRefreshLifetimeMinutes = Math.Max(resolvedAbsoluteMinutes, IdpConstants.MinTokenLifetimeMinutes);
                var resolvedAccessLifetimeSeconds = tokenResponse!.ExpiresIn.HasValue
                    ? Math.Max(tokenResponse.ExpiresIn.Value, IdpConstants.MinAccessTokenLifetimeSeconds)
                    : configuredAccessLifetimeSeconds;

                var tenant = _tenants.GetTenantByID(resolvedTenantId);
                var (domain, cookieDomain, isResolved) = DomainResolver.ResolveDomain(tenant, httpRequest);
                var tokenResponseObj = new TokenResponse
                {
                    AccessToken = tokenResponse.AccessToken,
                    RefreshToken = tokenResponse.RefreshToken,
                    IdToken = tokenResponse.IdToken,
                    TokenType = tokenResponse.TokenType ?? "Bearer",
                    ExpiresUtc = DateTime.UtcNow.AddSeconds(resolvedAccessLifetimeSeconds),
                    RefreshExpiresUtc = DateTime.UtcNow.AddMinutes(configuredRefreshLifetimeMinutes),
                    Scope = tokenResponse.Scope,
                    CookieDomain = cookieDomain
                };

                await _cacheClient.RemoveKeyAsync(cacheKey);

                if (isResolved && !string.IsNullOrWhiteSpace(domain))
                {
                    AppendCookies(tokenResponseObj, httpResponse, domain);
                    _logger.LogInformation("Successfully completed authentication flow for state: {State}", LogText.Clean(state));

                    return new OkObjectResult(new
                    {
                        id_token = tokenResponseObj.IdToken,
                        token_type = tokenResponseObj.TokenType ?? "Bearer",
                        expires_in = (tokenResponseObj.ExpiresUtc - DateTime.UtcNow).TotalSeconds,
                        scope = tokenResponseObj.Scope
                    });
                }


                _logger.LogInformation("Successfully completed authentication flow for state: {State}", LogText.Clean(state));

                return new OkObjectResult(new
                {
                    access_token = tokenResponseObj.AccessToken,
                    refresh_token = tokenResponseObj.RefreshToken,
                    id_token = tokenResponseObj.IdToken,
                    token_type = tokenResponseObj.TokenType ?? "Bearer",
                    expires_in = (tokenResponseObj.ExpiresUtc - DateTime.UtcNow).TotalSeconds,
                    scope = tokenResponseObj.Scope
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling IdP callback");
                return new ObjectResult(new { error = ErrorServerError, error_description = "Authentication failed" })
                {
                    StatusCode = 500
                };
            }
        }

        private async Task<(IActionResult? Error, FlowContext? FlowContext, IdentityProvider? IdentityProvider, string CacheKey)> ValidateCallbackRequestAsync(
            string? code,
            string? state,
            string? error,
            string? error_description)
        {
            // Check for IdP errors
            if (!string.IsNullOrWhiteSpace(error))
            {
                _logger.LogWarning("IdP returned error: {Error}, description: {ErrorDescription}", LogText.Clean(error), LogText.Clean(error_description));
                return (new BadRequestObjectResult(new
                {
                    error = error,
                    error_description = error_description ?? "Authorization failed at provider"
                }), null, null, string.Empty);
            }

            // Validate authorization code and state
            if (string.IsNullOrWhiteSpace(code))
            {
                _logger.LogWarning("Callback received without authorization code");
                return (new BadRequestObjectResult(new { error = ErrorInvalidRequest, error_description = "code is required" }), null, null, string.Empty);
            }

            if (string.IsNullOrWhiteSpace(state))
            {
                _logger.LogWarning("Callback received without state parameter");
                return (new BadRequestObjectResult(new { error = ErrorInvalidRequest, error_description = "state is required" }), null, null, string.Empty);
            }

            // Retrieve flow context from cache
            var cacheKey = $"idp_flow:{state}";
            var flowContextJson = await _cacheClient.GetStringValueAsync(cacheKey);

            if (string.IsNullOrWhiteSpace(flowContextJson))
            {
                _logger.LogWarning("Flow context not found or expired for state: {State}", LogText.Clean(state));
                return (new BadRequestObjectResult(new { error = "invalid_state", error_description = "State not found or expired (5 minute timeout)" }), null, null, string.Empty);
            }

            // Deserialize flow context
            var flowContext = System.Text.Json.JsonSerializer.Deserialize<FlowContext>(flowContextJson);
            if (flowContext == null)
            {
                _logger.LogWarning("Failed to deserialize flow context for state: {State}", LogText.Clean(state));
                return (new BadRequestObjectResult(new { error = ErrorServerError, error_description = "Invalid flow context" }), null, null, cacheKey);
            }

            if (string.IsNullOrWhiteSpace(flowContext.Provider))
            {
                _logger.LogWarning("Flow context missing provider for state: {State}", LogText.Clean(state));
                return (new BadRequestObjectResult(new { error = "invalid_provider", error_description = "Provider missing in flow context" }), null, null, cacheKey);
            }

            // Get IdP config by the flow's own client id: several entries can share a provider name
            // (Google, Microsoft), and the code must be exchanged with the entry the flow started with.
            var identityProvider = string.IsNullOrWhiteSpace(flowContext.ClientId)
                ? await _authenticationRepository.GetIdentityProviderAsync(flowContext.Provider)
                : await _authenticationRepository.GetIdentityProviderByClientIdAsync(flowContext.ClientId);
            if (identityProvider == null || !identityProvider.IsActive)
            {
                _logger.LogWarning("Identity provider not found or inactive: {Provider}", flowContext.Provider);
                return (new BadRequestObjectResult(new { error = "invalid_provider", error_description = "Provider not configured" }), null, null, cacheKey);
            }

            return (null, flowContext, identityProvider, cacheKey);
        }

        private async Task<(IActionResult? Error, OidcTokenEndpointResponse? TokenResponse)> ExchangeCodeWithIdPAsync(
            IdentityProvider identityProvider,
            string code,
            FlowContext flowContext,
            HttpRequest httpRequest)
        {
            // False when a referenced secret cannot be read (the resolver logs it): fail without calling the provider.
            var (resolved, clientSecret) = await _secretResolver.TryGetClientSecretAsync(identityProvider, httpRequest.HttpContext.RequestAborted);
            if (!resolved)
            {
                return (new BadRequestObjectResult(new { error = "invalid_grant", error_description = "Failed to exchange authorization code" }), null);
            }

            var form = new Dictionary<string, string>
            {
                { "grant_type", GrantTypes.AuthCode },
                { "code", code },
                { "client_id", identityProvider.ClientId ?? string.Empty },
                { "client_secret", clientSecret ?? string.Empty },
                { "redirect_uri", flowContext.RedirectUri ?? string.Empty }
            };

            // Add PKCE code_verifier if present
            if (!string.IsNullOrWhiteSpace(flowContext.CodeVerifier))
            {
                form["code_verifier"] = flowContext.CodeVerifier;
            }

            try
            {
                var timeoutSeconds = (int)GetOutboundRequestTimeout().TotalSeconds;
                var (tokenResponse, tokenError) = await ExchangeCodeForTokenAsync(
                    identityProvider.TokenUrl,
                    form,
                    httpRequest.HttpContext.RequestAborted,
                    timeoutSeconds: timeoutSeconds);

                if (!string.IsNullOrWhiteSpace(tokenError) || tokenResponse == null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
                {
                    var detail = !string.IsNullOrWhiteSpace(tokenError)
                        ? tokenError
                        : (tokenResponse == null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
                            ? "empty or invalid token response from IdP"
                            : "unknown";
                    _logger.LogWarning("Token exchange failed: {TokenError}", detail);
                    return (new BadRequestObjectResult(new { error = "invalid_grant", error_description = $"Failed to exchange authorization code: {detail}" }), null);
                }

                return (null, tokenResponse);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Token exchange request failed");
                return (new BadRequestObjectResult(new { error = "invalid_grant", error_description = "Failed to exchange authorization code" }), null);
            }
        }

        private string GenerateRandomBase64Url(int byteLength)
        {
            var randomBytes = new byte[byteLength];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(randomBytes);
            }
            return Base64UrlEncode(randomBytes);
        }

        private string GenerateCodeChallenge(string codeVerifier)
        {
            var verifierBytes = Encoding.UTF8.GetBytes(codeVerifier);
            using (var sha256 = System.Security.Cryptography.SHA256.Create())
            {
                var digestBytes = sha256.ComputeHash(verifierBytes);
                return Base64UrlEncode(digestBytes);
            }
        }

        private string Base64UrlEncode(byte[] data)
        {
            var base64 = Convert.ToBase64String(data);
            return base64.Replace("+", "-").Replace("/", "_").TrimEnd('=');
        }

        private static bool AppendCookies(TokenResponse response, HttpResponse httpResponse, string domain)
        {
            return CookieHelper.AppendCookies(response, httpResponse, domain);
        }

        private static void DeleteCookie(HttpResponse httpResponse, string domain, CookieOptions accessCookieOptions, CookieOptions refreshCookieOptions)
        {
            CookieHelper.DeleteAccessAndRefreshTokenCookies(httpResponse, domain, accessCookieOptions, refreshCookieOptions);
        }

        private static TimeSpan GetOutboundRequestTimeout()
        {
            return DomainResolver.IsLocalhost()
                ? TimeSpan.FromMinutes(IdpConstants.OutboundRequestLocalhostTimeoutMinutes)
                : TimeSpan.FromSeconds(IdpConstants.BackchannelTimeoutSeconds);
        }

        private async Task<(OidcTokenEndpointResponse? Response, string Error)> ExchangeCodeForTokenAsync(
            string tokenEndpoint,
            Dictionary<string, string> form,
            CancellationToken cancellationToken,
            int? timeoutSeconds = null)
        {
            return await _idpTokenExchangeClient.ExchangeCodeForTokenAsync(tokenEndpoint, form, cancellationToken, timeoutSeconds);
        }

        private static bool IsSignupFlow(string? flow)
        {
            return string.Equals(flow, IdpConstants.InitiateFlowSignup, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Builds the response for <c>flow=signup</c>: a link straight to the IAM signup page,
        /// carrying the clientId and redirect_uri this request already validated.
        ///
        /// <para>
        /// Those two are not decoration. <c>signup-form</c> reads them back off the query and
        /// posts them to register, which is what lets the activation email return the user to
        /// the application they signed up from. Without them the email builder falls back to
        /// the tenant's first active OIDC client -- a confident link to the wrong project.
        /// </para>
        /// </summary>
        private async Task<IActionResult> BuildSignupResultAsync(
            IdentityProvider provider,
            string redirectUri,
            string state,
            string nonce,
            string? tenantId,
            HttpRequest? httpRequest)
        {
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                return new BadRequestObjectResult(new { error = ErrorInvalidRequest, error_description = "Tenant could not be resolved for this request" });
            }

            if (httpRequest == null)
            {
                _logger.LogError("Signup flow requested without an HttpRequest; cannot resolve the public IAM base URL");
                return new ObjectResult(new { error = ErrorServerError, error_description = "Failed to start signup flow" })
                {
                    StatusCode = 500
                };
            }

            if (!await IsSignupOpenAsync())
            {
                return new BadRequestObjectResult(new { error = "signup_disabled", error_description = "Self-service signup is not enabled for this tenant" });
            }

            var signupUrl = OidcRedirectUrlBuilder.BuildSignupUrl(
                OidcRedirectUrlBuilder.ResolvePublicBaseUrl(_configuration, httpRequest),
                tenantId,
                provider.ClientId,
                redirectUri,
                provider.Scope ?? IdpConstants.OpenIdProfileEmailScope,
                state,
                nonce);

            _logger.LogInformation("Started signup flow for client {ClientId} on tenant {TenantId}", provider.ClientId, tenantId);

            return new OkObjectResult(new { redirect_uri = signupUrl, flow = IdpConstants.InitiateFlowSignup });
        }

        /// <summary>
        /// Whether the signup page would actually render a form for this tenant.
        ///
        /// <para>
        /// Mirrors the condition the signup page itself applies: email signup on, or SSO signup
        /// on <em>with at least one active social provider</em>. The tenant flag alone is not
        /// enough -- SSO-only signup with no provider configured passes the flag and renders an
        /// empty card, and the caller has no way to see that from outside.
        /// </para>
        /// </summary>
        private async Task<bool> IsSignupOpenAsync()
        {
            var tenantConfiguration = await _iamRepository.GetTenantConfigurationAsync();
            if (tenantConfiguration == null)
            {
                return false;
            }

            if (tenantConfiguration.IsEmailPasswordSignUpEnabled)
            {
                return true;
            }

            if (!tenantConfiguration.IsSSoSignUpEnabled)
            {
                return false;
            }

            var identityProviders = await _authenticationRepository.GetIdentityProvidersAsync();
            return identityProviders?.Any(p => p.IsActive && p.ProviderType == "social") ?? false;
        }

        private string BuildAuthorizeUrl(IdentityProvider provider, string redirectUri, string state, string nonce, string? codeChallenge)
        {
            var queryParams = new Dictionary<string, string>
            {
                { "client_id", provider.ClientId ?? string.Empty },
                { "response_type", provider.ResponseType ?? "code" },
                { "redirect_uri", redirectUri },
                { "scope", provider.Scope ?? IdpConstants.OpenIdProfileEmailScope },
                { "state", state },
                { "nonce", nonce }
            };

            if (!string.IsNullOrEmpty(codeChallenge))
            {
                queryParams["code_challenge"] = codeChallenge;
                queryParams["code_challenge_method"] = IdpConstants.PkceMethodS256;
            }

            var queryString = string.Join("&", queryParams.Select(kvp => $"{kvp.Key}={Uri.EscapeDataString(kvp.Value)}"));
            var baseUrl = provider.AuthorizationUrl ?? string.Empty;
            var separator = baseUrl.EndsWith("?") || baseUrl.EndsWith("&")
                ? string.Empty
                : (baseUrl.Contains('?') ? "&" : "?");

            return $"{baseUrl}{separator}{queryString}";
        }

        private sealed class FlowContext
        {
            [JsonPropertyName("state")]
            public string? State { get; set; }

            [JsonPropertyName("nonce")]
            public string? Nonce { get; set; }

            [JsonPropertyName("codeVerifier")]
            public string? CodeVerifier { get; set; }

            [JsonPropertyName("provider")]
            public string? Provider { get; set; }

            [JsonPropertyName("tenantId")]
            public string? TenantId { get; set; }

            [JsonPropertyName("clientId")]
            public string? ClientId { get; set; }

            [JsonPropertyName("redirectUri")]
            public string? RedirectUri { get; set; }

            [JsonPropertyName("createdAt")]
            public DateTime CreatedAt { get; set; }

            [JsonPropertyName("forwardedTo")]
            public string? ForwardedTo { get; set; } = null!;
        }
    }
}
