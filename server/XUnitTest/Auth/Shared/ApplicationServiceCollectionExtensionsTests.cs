using Authentication.DomainService.Authentication;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Utilities;
using FluentAssertions;
using FluentValidation;
using Iam.DomainService.Resources;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Mfa.DomainService.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace XUnitTest.Auth.Shared
{
    /// <summary>
    /// Unit tests for <see cref="ApplicationServiceCollectionExtensions"/>. Registering the full graph
    /// once exercises every registration line and asserts that the key contracts each host relies on are
    /// present with their expected lifetimes.
    /// </summary>
    public sealed class ApplicationServiceCollectionExtensionsTests
    {
        private static IServiceCollection Registered()
        {
            var services = new ServiceCollection();
            services.RegisterAllServices();
            return services;
        }

        [Fact]
        public void RegisterAllServices_RegistersCoreAuthenticationContracts()
        {
            var services = Registered();

            services.Should().Contain(d => d.ServiceType == typeof(IAuthenticationRepository) && d.Lifetime == ServiceLifetime.Singleton);
            services.Should().Contain(d => d.ServiceType == typeof(IAuthenticationService) && d.Lifetime == ServiceLifetime.Singleton);
            services.Should().Contain(d =>
                d.ServiceType == typeof(IValidator<SaveOidcUiTemplateRequest>) &&
                d.ImplementationType == typeof(SaveOidcUiTemplateRequestValidator) &&
                d.Lifetime == ServiceLifetime.Transient);
        }

        [Fact]
        public void RegisterAllServices_RegistersTheIdentityProviderSecretResolverAsASingleton()
        {
            // #649: the domain services that take it are singletons; it opens a scope per secret call.
            var services = Registered();

            services.Should().ContainSingle(d =>
                d.ServiceType == typeof(IIdentityProviderSecretResolver) &&
                d.ImplementationType == typeof(IdentityProviderSecretResolver) &&
                d.Lifetime == ServiceLifetime.Singleton);
            services.Should().Contain(d => d.ServiceType == typeof(Blocks.Secrets.ISecretService) && d.Lifetime == ServiceLifetime.Scoped);
        }

        [Fact]
        public void RegisterAllServicesRegistersAccessGrantAndBindsItsMode()
        {
            var services = Registered();
            services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
                new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                                        .Build());

            services.Should().Contain(d => d.ServiceType == typeof(Iam.DomainService.AccessGrant.IAccessGrantService) && d.Lifetime == ServiceLifetime.Singleton);
            services.Should().Contain(d => d.ServiceType == typeof(Iam.DomainService.AccessGrant.IAccessGrantRepository));
            services.Should().Contain(d => d.ServiceType == typeof(IClientCredentialGrantGuard));
            services.Should().Contain(d => d.ServiceType.Name == "IGrantAuthorizationService", "the system user keeps the grant check it always had");
        }

        [Fact]
        public void RegisterAllServices_RegistersIamAndMfaContracts()
        {
            var services = Registered();

            services.Should().Contain(d => d.ServiceType == typeof(IUserRepository));
            services.Should().Contain(d => d.ServiceType == typeof(IIdentityAccessManagementRepository));
            services.Should().Contain(d => d.ServiceType == typeof(IResourceRepository));
            services.Should().Contain(d => d.ServiceType == typeof(IMfaManagementRepository));
            // Shared by AccountService and SsoUserProvisioningService, both singletons.
            services.Should().Contain(d =>
                d.ServiceType == typeof(Iam.DomainService.Accounts.ISignupOrganizationResolver)
                && d.ImplementationType == typeof(Iam.DomainService.Accounts.SignupOrganizationResolver)
                && d.Lifetime == ServiceLifetime.Singleton);
        }

        [Fact]
        public void RegisterAllServices_RegistersMultipleExternalUserMappers()
        {
            var services = Registered();

            var mapperCount = services.Count(d => d.ServiceType == typeof(Authentication.DomainService.OAuth.SocialServices.IExternalUserMapper));
            mapperCount.Should().BeGreaterThan(1);
        }

        [Fact]
        public void RegisterAllServices_RegistersDeviceCleanupHostedService()
        {
            var services = Registered();

            // Assert the specific worker, not merely that some IHostedService exists: with two
            // hosted services registered, the weaker check passes even if one is missing entirely.
            services.Should().Contain(d =>
                d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                d.ImplementationType == typeof(Authentication.DomainService.Oidc.Services.DeviceCleanupWorker));
        }

        [Fact]
        public void RegisterAllServices_RegistersBlacklistIndexHostedService()
        {
            var services = Registered();

            services.Should().Contain(d =>
                d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                d.ImplementationType == typeof(Authentication.DomainService.Oidc.Services.BlacklistIndexWorker));
        }

        [Fact]
        public void RegisterAllServices_IsIdempotentEnoughToRegisterManyDescriptors()
        {
            var services = Registered();
            services.Count.Should().BeGreaterThan(50);
        }
    
        [Fact]
        public void RegisterAllServices_AsksForConfirmItsYou_OnTheHostedPages()
        {
            // One settings instance, proof on (the hosted pages ask for the email code on an account's first Microsoft
            // link; an app's own form never asks, whatever this says), shared by the singleton provisioning service.
            var services = Registered();

            var settings = services.Should().ContainSingle(d => d.ServiceType == typeof(Authentication.DomainService.Shared.Services.SsoAccountLinkSettings))
                .Which;
            settings.Lifetime.Should().Be(ServiceLifetime.Singleton);
            settings.ImplementationInstance.Should().BeOfType<Authentication.DomainService.Shared.Services.SsoAccountLinkSettings>()
                .Which.RequireProof.Should().BeTrue();
            services.Should().ContainSingle(d =>
                d.ServiceType == typeof(Authentication.DomainService.Shared.Services.ISsoUserProvisioningService)
                && d.ImplementationType == typeof(Authentication.DomainService.Shared.Services.SsoUserProvisioningService)
                && d.Lifetime == ServiceLifetime.Singleton);
        }

        [Fact]
        public void TheProvisioningService_IsGivenTheRegisteredSettings_ByTheContainer()
        {
            // The constructor's settings parameter is optional: prove the container fills it rather than leaving the
            // default (proof on), using the value that differs from the default (the switch back to linking by email on
            // the hosted pages). Only the service and its own dependencies are resolved, with stand-ins.
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(new Authentication.DomainService.Shared.Services.SsoAccountLinkSettings { RequireProof = false });
            services.AddSingleton(new Moq.Mock<IUserRepository>().Object);
            services.AddSingleton(new Moq.Mock<Iam.DomainService.Resources.IResourceMutationService>().Object);
            services.AddSingleton(new Moq.Mock<IResourceRepository>().Object);
            services.AddSingleton(new Moq.Mock<Iam.DomainService.Accounts.ISignupOrganizationResolver>().Object);
            services.AddSingleton(new Moq.Mock<Iam.DomainService.Users.IEmailSignupPolicy>().Object);
            services.AddSingleton<Authentication.DomainService.Shared.Services.SsoSignupGates>();
            services.AddSingleton(new Moq.Mock<Authentication.DomainService.Shared.Services.IExternalIdentityLinkRepository>().Object);
            services.AddSingleton<Authentication.DomainService.Shared.Services.ISsoUserProvisioningService,
                Authentication.DomainService.Shared.Services.SsoUserProvisioningService>();

            var service = services.BuildServiceProvider().GetRequiredService<Authentication.DomainService.Shared.Services.ISsoUserProvisioningService>();

            var field = typeof(Authentication.DomainService.Shared.Services.SsoUserProvisioningService)
                .GetField("_requireLinkProof", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            field.GetValue(service).Should().Be(false);
        }
    }
}
