using Blocks.Genesis.Notifications;
using Blocks.Genesis.DataAccess;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.EmailOtp;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.Services;
using Authentication.DomainService.OAuth.SocialServices;
using Authentication.DomainService.Oidc.Contracts;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Oidc.Services;
using Authentication.DomainService.RequestModel;
using Authentication.DomainService.Security.Utilities;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.Services;
using Blocks.Extension.DependencyInjection;
using Blocks.Secrets;
using DomainService.Storage;
using FluentValidation;
using Iam.DomainService.Accounts;
using Iam.DomainService.Activity.Services;
using Iam.DomainService.Configurations;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Batch;
using Iam.DomainService.GrantExistence;
using Iam.DomainService.Resources;
using Iam.DomainService.Resources.TenantPropagation;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Iam.DomainService.SignupLinks;
using Authentication.DomainService.SignupLinks;
using Idp.DomainService.Oidc.Services;
using Mfa.DomainService.Configuration;
using Mfa.DomainService.OTP.Services;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Mfa.DomainService.TOTP;
using Mfa.DomainService.Validators;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Storage.DomainService.Services;
using Storage.DomainService.Storage;
using Storage.DomainService.Storage.Validators;


namespace Authentication.DomainService.Utilities
{
    public static class ApplicationServiceCollectionExtensions
    {
        public static void RegisterAllServices(this IServiceCollection serviceCollection)
        {
            
            // Genesis data access resolver (row filter gate). One registration for Api and Worker; pre-login
            // flows have no authenticated user, so IamDataAccess.ShouldSkipResolver passes them through.
            serviceCollection.AddBlocksDataAccess();
            serviceCollection.AddSingleton<IAccessPrincipalAccessor, BlocksContextPrincipalAccessor>();
            serviceCollection.AddSingleton<IIamDataAccess, IamDataAccess>();
            // Billing checks (iam.identity-provider.create): proceed by default; the hosts register the real guard with
            // AddIamBilling when Billing:Enabled is true.
            Iam.DomainService.Billing.IamBillingRegistration.AddIamBillingGuardDefaults(serviceCollection);

            #region Authentication
            serviceCollection.AddGuardedOutboundHttpClients();
            serviceCollection.AddSingleton<OidcDiscoveryClient>();
            serviceCollection.AddSingleton<AuthenticationRequestValidators>();
            serviceCollection.AddSingleton<IAuthenticationDomainService, AuthenticationDomainService>();
            serviceCollection.AddSingleton<IAuthenticationRepository, AuthenticationRepository>();
            // Satisfies Iam.DomainService's account-action email builders, which need the
            // tenant's default OIDC client but cannot reference this assembly.
            serviceCollection.AddSingleton<IDefaultOidcClientResolver, DefaultOidcClientResolver>();
            serviceCollection.AddSingleton<IUserSessionTerminator, UserSessionTerminator>();
            serviceCollection.AddSingleton<IAccessStampWriter, AccessStampWriter>();
            serviceCollection.AddSingleton<IFailedLoginTracker, FailedLoginTracker>();
            serviceCollection.AddSingleton<IRequestClientInfoProvider, RequestClientInfoProvider>();
            serviceCollection.AddSingleton<IOidcClientRegistrationLookup, OidcClientRegistrationLookup>();

            serviceCollection.AddSingleton<IOAuthJwtAccessTokenManager, OAuthJwtAccessTokenManager>();
            serviceCollection.AddSingleton<IJwtAccessTokenProvider, JwtAccessTokenProvider>();

            serviceCollection.AddSingleton<IAuthenticationService, AuthenticationService>();
            serviceCollection.AddSingleton<IAuthenticationConfigurationService, AuthenticationConfigurationService>();
            serviceCollection.AddSingleton<IAuthenticationFlowService, AuthenticationFlowService>();
            serviceCollection.AddSingleton<IAuthorizationFlowService, AuthorizationFlowService>();
            serviceCollection.AddSingleton<IIdpService, IdpService>();

            serviceCollection.AddSingleton<OidcSigningKeyMaterial>();
            serviceCollection.AddSingleton<ITokenGenerationService, TokenGenerationService>();
            serviceCollection.AddSingleton<IPkceService, PkceService>();
            serviceCollection.AddSingleton<IDiscoveryService, DiscoveryService>();
            serviceCollection.AddSingleton<IJwksService, JwksService>();
            serviceCollection.AddSingleton<IOidcCallbackHandler, OidcCallbackHandler>();
            // "Confirm it's you" (Microsoft account link) is ON for IAM's hosted pages: an existing account's first
            // Microsoft link needs the email code. An app's own form never asks (it cannot show the page): it links the
            // first identity by email and pins it. Set RequireProof = false to link by email on the hosted pages too.
            serviceCollection.AddSingleton(new SsoAccountLinkSettings { RequireProof = true });
            serviceCollection.AddSingleton<SsoSignupGates>();
            serviceCollection.AddSingleton<ISsoUserProvisioningService, SsoUserProvisioningService>();
            serviceCollection.AddSingleton<ISsoSignupConfirmationService, SsoSignupConfirmationService>();
            serviceCollection.AddSingleton<ISsoAccountLinkService, SsoAccountLinkService>();
            serviceCollection.AddSingleton<IAccountVerificationCodeSender, AccountVerificationCodeSender>();
            // Email code (OTP) sign-up and sign-in: POST auth/otp/start, resend and verify.
            serviceCollection.AddSingleton<IEmailOtpAccountService, EmailOtpAccountService>();
            serviceCollection.AddSingleton<IEmailOtpChallengeStore, EmailOtpChallengeStore>();
            serviceCollection.AddSingleton<IEmailOtpLimiter, EmailOtpLimiter>();
            serviceCollection.AddSingleton<IEmailOtpMailer, EmailOtpMailer>();
            serviceCollection.AddSingleton<IEmailOtpPolicy, EmailOtpPolicy>();
            serviceCollection.AddSingleton<IEmailOtpAudit, EmailOtpAudit>();
            serviceCollection.AddSingleton<IEmailOtpTokenIssuer, EmailOtpTokenIssuer>();
            serviceCollection.AddSingleton<IEmailOtpSignIn, EmailOtpSignIn>();
            serviceCollection.AddSingleton<EmailOtpInfrastructure>();
            serviceCollection.AddSingleton<IEmailOtpFlowService, EmailOtpFlowService>();
            serviceCollection.AddSingleton<IExternalIdentityLinkRepository, ExternalIdentityLinkRepository>();
            serviceCollection.AddSingleton<IMicrosoftOpenIdMetadataProvider, MicrosoftOpenIdMetadataProvider>();
            serviceCollection.AddSingleton<IMicrosoftIdTokenValidator, MicrosoftIdTokenValidator>();

            serviceCollection.AddSingleton<AuthorizationCodeRepository>();
            serviceCollection.AddSingleton<IAuthorizationCodeRepository, RedisAuthorizationCodeStore>();
            serviceCollection.AddSingleton<IRefreshTokenRepository, RefreshTokenRepository>();
            serviceCollection.AddSingleton<IIdpSessionRepository, IdpSessionRepository>();
            serviceCollection.AddSingleton<ITokenRevocationRepository, TokenRevocationRepository>();
            serviceCollection.AddSingleton<ITokenRevocationService, TokenRevocationService>();
            serviceCollection.AddSingleton<IIdpSessionService, IdpSessionService>();

            serviceCollection.AddSingleton<IPasswordCredentialVerifier, PasswordCredentialVerifier>();
            serviceCollection.AddSingleton<PasswordAuthenticationService>();
            serviceCollection.AddSingleton<MfaAuthorizationService>();
            serviceCollection.AddSingleton<IMfaPolicyService, MfaPolicyService>();
            serviceCollection.AddSingleton<Authentication.LoginPolicies.ILoginPolicyService, Authentication.LoginPolicies.LoginPolicyService>();
            serviceCollection.AddSingleton<IMfaDisableService, MfaDisableService>();
            serviceCollection.AddSingleton<IMfaAttemptGate, MfaAttemptGate>();
            serviceCollection.AddSingleton<IMfaAuditService, MfaAuditService>();
            serviceCollection.AddSingleton<RefreshTokenAuthenticationService>();
            serviceCollection.AddSingleton<SocialAuthorizationService>();
            serviceCollection.AddSingleton<BYOSsoAuthorizationService>();
            serviceCollection.AddSingleton<BiometricAuthorizationService>();
            serviceCollection.AddSingleton<ClientCredentialAuthorizationService>();
            serviceCollection.AddSingleton<IClientAccessTokenIssuer>(sp => sp.GetRequiredService<ClientCredentialAuthorizationService>());
            serviceCollection.AddSingleton<SSOConsentAuthenticationService>();
            serviceCollection.AddSingleton<IAuthorizationClaimsResolver, AuthorizationClaimsResolver>();
            serviceCollection.AddSingleton<ClientCredentialsTokenIssuer>();

            // RFC 8693 token exchange for delegated access.
            serviceCollection.AddSingleton<TokenExchangeAuthorizationService>();
            serviceCollection.AddSingleton<DelegationTokenExchangeIssuer>();

            // Authorization flow split: lean orchestrator delegates to focused services.
            serviceCollection.AddSingleton<PasswordHasher>();
            serviceCollection.AddSingleton<OidcLoginAuditWriter>();
            serviceCollection.AddSingleton<OidcCaptchaEvaluator>();
            serviceCollection.AddSingleton<OidcLoginOrchestrator>();
            serviceCollection.AddSingleton<OidcAuthorizationSessionStores>();
            serviceCollection.AddSingleton<OidcAuthorizationIdentityStores>();
            serviceCollection.AddSingleton<OidcAuthorizationEndpoint>();
            serviceCollection.AddSingleton<AuthorizationCodeExchangeService>();
            serviceCollection.AddSingleton<OidcRefreshTokenService>();
            serviceCollection.AddSingleton<OidcTokenEndpoint>();

            serviceCollection.AddSingleton<ICertificateProviderFactory, CertificateProviderFactory>();
            serviceCollection.AddSingleton<ISocialLogInServiceProvider, SocialLogInServiceProvider>();

            // RFC 8628 Device Authorization Grant
            serviceCollection.AddOptions<DeviceFlowOptions>()
                .Configure<IConfiguration>((options, configuration) =>
                    configuration.GetSection(DeviceFlowOptions.SectionName).Bind(options))
                .ValidateOnStart();
            serviceCollection.AddSingleton<DeviceCodeGenerator>();
            serviceCollection.AddSingleton<IDeviceAuthorizationRepository, DeviceAuthorizationRepository>();
            serviceCollection.AddSingleton<IDeviceAuthorizationService, DeviceAuthorizationService>();
            serviceCollection.AddSingleton<IOidcTokenMintService, OidcTokenMintService>();
            serviceCollection.AddSingleton<DeviceAuthorizationEndpoint>();
            serviceCollection.AddSingleton<DeviceVerificationService>();
            serviceCollection.AddSingleton<DeviceCodeExchangeService>();
            serviceCollection.AddHostedService<DeviceCleanupWorker>();
            serviceCollection.AddHostedService<BlacklistIndexWorker>();
            serviceCollection.AddSingleton<IdpTokenExchangeClient>();
            serviceCollection.AddSingleton<IAuthSessionFacade, AuthSessionFacade>();
            serviceCollection.AddSingleton<IAuthStrategy, AuthStrategy>();
            serviceCollection.AddSingleton<ICaptchaEvaluator, CaptchaEvaluator>();
            serviceCollection.AddSingleton<ITokenRefresher, TokenRefresher>();
            serviceCollection.AddSingleton<IMfaChallengeIssuer, MfaChallengeIssuer>();

            serviceCollection.AddSingleton<GoogleLogInService>();
            serviceCollection.AddSingleton<MicrosoftLogInService>();
            serviceCollection.AddSingleton<BYOSsoLogInService>();
            serviceCollection.AddSingleton<GithubLogInService>();
            serviceCollection.AddSingleton<LinkedinLogInService>();
            serviceCollection.AddSingleton<TwitterLogInService>();
            serviceCollection.AddSingleton<AppleLogInService>();
            serviceCollection.AddSingleton<FaceBookLogInService>();

            // BYOSso external-user mappers (strategy pattern)
            serviceCollection.AddSingleton<IExternalUserMapper, MicrosoftExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapper, OktaExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapper, GoogleExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapper, GithubExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapper, FacebookExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapper, LinkedInExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapper, KeycloakExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapper, PingExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapper, AdfsExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapper, GenericOidcExternalUserMapper>();
            serviceCollection.AddSingleton<IExternalUserMapperRegistry, ExternalUserMapperRegistry>();

            serviceCollection.AddSingleton<IIamConfigurationRepository, IamConfigurationRepository>();
            serviceCollection.AddTransient<IValidator<SaveSsoCredentialRequest>, SaveSsoCredentialRequestValidator>();
            serviceCollection.AddTransient<IValidator<SaveOIDCClientRequest>, SaveOIDCClientRequestValidator>();
            serviceCollection.AddTransient<IValidator<SaveOidcUiTemplateRequest>, SaveOidcUiTemplateRequestValidator>();
            serviceCollection.AddTransient<IValidator<SaveIdentityProviderRequest>, SaveIdentityProviderRequestValidator>();
            serviceCollection.AddTransient<IValidator<UpdateIdentityProviderRequest>, UpdateIdentityProviderRequestValidator>();

            #endregion

            #region IAM
            // Built-in notifications go through the Genesis publisher. Best effort; both hosts use it.
            serviceCollection.AddHttpClient();
            serviceCollection.AddBlocksNotifications();
            serviceCollection.AddSingleton<Iam.DomainService.Notifications.IBuiltInNotificationSender, Iam.DomainService.Notifications.BuiltInNotificationSender>();

            serviceCollection.AddSingleton<IUserManagementMutationService, UserManagementMutationService>();
            serviceCollection.AddSingleton<IUserRepository, UserRepository>();

            serviceCollection.AddSingleton<IIdentityAccessManagementService, IdentityAccessManagementService>();
            serviceCollection.AddSingleton<IIdentityAccessManagementRepository, IdentityAccessManagementRepository>();

            serviceCollection.AddSingleton<IResourceMutationService, ResourceMutationService>();
            serviceCollection.AddSingleton<IResourceRepository, ResourceRepository>();
            serviceCollection.AddSingleton<IOrganizationNameResolver, OrganizationNameResolver>();

            serviceCollection.AddSingleton<ITenantPermissionPropagator, TenantPermissionPropagator>();
            // ITenantEnumeration / IMongoDatabase (root) must be registered by every host that
            // calls RegisterAllServices — TenantPermissionPropagator depends on both. See
            // Api/Program.cs and Worker/Program.cs for the per-host registrations.

            serviceCollection.AddSingleton<IUserManagementQueryService, UserManagementQueryService>();
            serviceCollection.AddSingleton<IResourceQueryService, ResourceQueryService>();

            serviceCollection.AddSingleton<ISignupOrganizationResolver, SignupOrganizationResolver>();
            serviceCollection.AddSingleton<IAccountLockNoticeLimiter, AccountLockNoticeLimiter>();
            serviceCollection.AddSingleton<IAccountService, AccountService>();
            serviceCollection.AddSingleton<ILoginPolicySettingsService, LoginPolicySettingsService>();
            serviceCollection.AddSingleton<IAdminPasswordResetService, AdminPasswordResetService>();
            serviceCollection.AddSingleton<ISignupLinkConfigurationRepository, SignupLinkConfigurationRepository>();
            serviceCollection.AddSingleton<ISignupLinkConfigurationService, SignupLinkConfigurationService>();
            serviceCollection.AddSingleton<ISignupLinkRepository, SignupLinkRepository>();
            serviceCollection.AddSingleton<ISignupLinkContextService, SignupLinkContextService>();
            serviceCollection.AddSingleton<LinkSessionRepository>();
            serviceCollection.AddSingleton<ILinkSessionRepository, RedisLinkSessionStore>();
            serviceCollection.AddSingleton<SignupLinkRedemptionStores>();
            serviceCollection.AddSingleton<SignupLinkRedemptionServices>();
            serviceCollection.AddSingleton<SignupLinkRedemptionCollaborators>();
            serviceCollection.AddSingleton<ISignupLinkEmbeddedTokenIssuer, SignupLinkEmbeddedTokenIssuer>();
            serviceCollection.AddSingleton<ISignupLinkRedemptionOrchestrator, SignupLinkRedemptionOrchestrator>();
            serviceCollection.AddSingleton<SignupLinkGenerationRepositories>();
            serviceCollection.AddSingleton<SignupLinkGenerationValidators>();
            serviceCollection.AddSingleton<ISignupLinkGenerationService, SignupLinkGenerationService>();
            serviceCollection.AddSingleton<ISignupLinkSummaryService, SignupLinkSummaryService>();
            serviceCollection.AddSingleton<IGrantAuthorizationService, GrantAuthorizationService>();
            serviceCollection.AddSingleton<IBatchJobRepository, BatchJobRepository>();
            serviceCollection.AddSingleton<BatchUserStores>();
            serviceCollection.AddSingleton<IBatchUserService, BatchUserService>();
            serviceCollection.AddSingleton<IBatchMailTemplateRepository, BatchMailTemplateRepository>();
            serviceCollection.AddSingleton<IBatchMailService, BatchMailService>();
            serviceCollection.AddAccessGrant();
            serviceCollection.AddGrantExistenceCheck();
            serviceCollection.AddEmailSignupPolicy();
            serviceCollection.AddSingleton<IClientCredentialGrantGuard, ClientCredentialGrantGuard>();
            serviceCollection.AddSingleton<IIamConfigurationRepository, IamConfigurationRepository>();

            serviceCollection.AddSingleton<IUserActivityRepository, UserActivityRepository>();
            serviceCollection.AddSingleton<IUserActivityDispatcher, UserActivityDispatcher>();
            serviceCollection.AddSingleton<IUserActivityQueryService, UserActivityQueryService>();

            serviceCollection.RegisterSecurityServices();

            //Validators
            serviceCollection.AddSingleton<IValidator<BaseAccountRequest>, BaseAccountValidator>();
            serviceCollection.AddSingleton<IValidator<ChangePasswordRequest>, ChangePasswordValidator>();
            serviceCollection.AddSingleton<IValidator<CreateUserRequest>, CreateUserValidator>();
            serviceCollection.AddSingleton<IValidator<UpdateUserRequest>, UpdateUserValidator>();
            serviceCollection.AddSingleton<IValidator<UpdateMyAccountRequest>, UpdateMyAccountValidator>();
            serviceCollection.AddSingleton<IValidator<CreateSignupLinkConfigurationRequest>, CreateSignupLinkConfigurationValidator>();
            serviceCollection.AddSingleton<IValidator<UpdateSignupLinkConfigurationRequest>, UpdateSignupLinkConfigurationValidator>();
            serviceCollection.AddSingleton<IValidator<QuerySignupLinkConfigurationsRequest>, QuerySignupLinkConfigurationsValidator>();
            serviceCollection.AddSingleton<IValidator<GenerateSignupLinkRequest>, GenerateSignupLinkValidator>();
            serviceCollection.AddSingleton<IValidator<QuerySignupLinksRequest>, QuerySignupLinksValidator>();
            serviceCollection.AddSingleton<IValidator<RevokeSignupLinksByConfigurationRequest>, RevokeSignupLinksByConfigurationValidator>();
            serviceCollection.AddSingleton<IValidator<SignupLinkSummaryRequest>, SignupLinkSummaryValidator>();
            serviceCollection.AddSingleton<IValidator<CreatePermissionRequest>, CreatePermissionValidator>();
            serviceCollection.AddSingleton<IValidator<CreateRoleRequest>, RoleValidator>();
            serviceCollection.AddSingleton<IValidator<UpdatePermissionRequest>, UpdatePermissionValidator>();
            serviceCollection.AddSingleton<IValidator<RecoveryUserRequest>, RecoveryUserRequestValidator>();
            serviceCollection.AddSingleton<IValidator<SignupOrganizationInfo>, SignupOrganizationValidator>();

            #endregion

            #region MFA
            serviceCollection.AddSingleton<IMfaManagementService, MfaManagementService>();
            serviceCollection.AddSingleton<IOtpServiceFactory, OtpServiceFactory>();
            serviceCollection.AddSingleton<IMfaManagementRepository, MfaManagementRepository>();
            serviceCollection.AddSingleton<IMfaConfigurationService, MfaConfigurationService>();
            serviceCollection.AddSingleton<TotpService>();
            serviceCollection.AddSingleton<ITotpSecretResolver, TotpSecretResolver>();
            serviceCollection.AddSingleton<EmailOtpService>();
            serviceCollection.AddSingleton<IEmailCodeSender>(sp => sp.GetRequiredService<EmailOtpService>());
            serviceCollection.AddHttpContextAccessor();

            serviceCollection.AddTransient<IValidator<VerifyOtpRequest>, VerifyOtpRequestValidator>();

            serviceCollection.AddSingleton<MfaAuditService>();
            serviceCollection.AddSingleton<IMfaAuditService>(sp => sp.GetRequiredService<MfaAuditService>());


            #endregion

            // Kept beside RegisterBlocksCaptchaService deliberately: the captcha driver's secret
            // resolver depends on ISecretService, and RegisterAllServices runs for both the Api and
            // the Worker. Registering the secrets package only in Api/Program.cs would leave the
            // Worker with a resolver whose dependency cannot be resolved. AddBlocksSecrets uses
            // TryAdd throughout, so calling it here is idempotent.
            serviceCollection.AddBlocksSecrets();
            serviceCollection.RegisterBlocksCaptchaService();
            // Singleton over IServiceScopeFactory: ISecretService is scoped, so it is resolved per call.
            serviceCollection.AddSingleton<IIdentityProviderSecretResolver, IdentityProviderSecretResolver>();
            serviceCollection.AddSingleton<IClientCredentialSecretResolver, ClientCredentialSecretResolver>();
            serviceCollection.AddSingleton<IOidcClientSecretResolver, OidcClientSecretResolver>();

            serviceCollection.AddSingleton<UnifiedTokenSessionService, UnifiedTokenSessionService>();
            serviceCollection.AddSingleton<IRefreshSessionResolver, RefreshSessionResolver>();
            serviceCollection.AddSingleton<IOidcClientTokenLifetimeService, OidcClientTokenLifetimeService>();
            serviceCollection.AddSingleton<IImpersonationFlowHelper, ImpersonationFlowHelper>();

            // Drivers
            serviceCollection.AddTransient<IValidator<UpdateFileRequest>, UpdateFileRequestValidator>();
            serviceCollection.AddTransient<AwsS3CompatibleStorageService>();

            serviceCollection.RegisterBlocksStorageServices();
        }
    }
}
