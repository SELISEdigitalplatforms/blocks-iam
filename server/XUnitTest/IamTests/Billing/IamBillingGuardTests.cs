using System.Net;
using BillingDriver;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace XUnitTest.IamTests.Billing
{
    /// <summary>IAM's driver-backed billing client: allowed, denied, and every way billing fails open.</summary>
    public class BillingGuardClientTests
    {
        private readonly Mock<IBillingGuard> _guard = new();
        private readonly Mock<IBillingDriverService> _driver = new();
        private GuardCheck? _sent;

        public BillingGuardClientTests() => _driver.SetupGet(d => d.Guard).Returns(_guard.Object);

        private BillingGuardClient Client(bool registerDriver = true, TimeSpan? timeout = null)
        {
            var services = new ServiceCollection();
            if (registerDriver)
            {
                services.AddScoped(_ => _driver.Object);
            }

            return new BillingGuardClient(
                services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                new ConfigurationBuilder().Build(),
                NullLogger<BillingGuardClient>.Instance)
            {
                Timeout = timeout ?? BillingGuardClient.DefaultTimeout
            };
        }

        private void Answer(BillingDriverResponse<GuardDecision> response) =>
            _guard.Setup(g => g.CheckAsync(It.IsAny<BillingCallContext>(), It.IsAny<GuardCheck>(), It.IsAny<CancellationToken>()))
                .Callback<BillingCallContext, GuardCheck, CancellationToken>((_, r, _) => _sent = r)
                .ReturnsAsync(response);

        private static BillingDriverResponse<GuardDecision> Decision(GuardDecision decision) =>
            new() { IsSuccess = true, StatusCode = HttpStatusCode.OK, Data = decision };

        [Fact]
        public async Task Allowed_Proceeds_AndSendsSubjectQuantityCurrentAndScope()
        {
            Answer(Decision(new GuardDecision(true, GuardDecisionReasons.Allowed, BillingOperations.IdentityProviderCreate, "ok")));

            var outcome = await Client().CheckAsync("GROUP-1", BillingOperations.IdentityProviderCreate, 3, 7, "PTENANT");

            outcome.Allowed.Should().BeTrue();
            _sent.Should().Be(new GuardCheck("ext:group-1", BillingOperations.IdentityProviderCreate, 3, 7, "ptenant"));
        }

        [Fact]
        public async Task Denied_ReturnsTheRefusal_AndThe403BodyCarriesIt()
        {
            Answer(Decision(new GuardDecision(false, GuardDecisionReasons.PlanLimit, BillingOperations.IdentityProviderCreate, "Your plan allows 5 members.",
                Feature: "members", Limit: 5, Used: 5, Requested: 1, Plan: "free", UpgradeHint: "starter")));

            var outcome = await Client().CheckAsync("group-1", BillingOperations.IdentityProviderCreate, 1, 5);

            outcome.IsDenied.Should().BeTrue();
            var body = BillingRefusals.Response(outcome.Refusal!);
            body.IsSuccess.Should().BeFalse();
            body.Errors.Should().ContainKey("billing").WhoseValue.Should().Be("Your plan allows 5 members.");
            body.Billing.Should().BeEquivalentTo(new
            {
                Code = "billing_denied", Reason = "plan_limit", Operation = BillingOperations.IdentityProviderCreate, Feature = "members",
                Limit = 5m, Used = 5m, Requested = 1m, Plan = "free", UpgradeHint = "starter"
            });

            // The wire shape: the message is in errors.billing, not repeated inside the billing object.
            var json = System.Text.Json.JsonSerializer.Serialize<object>(body, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            json.Should().Contain("\"billing\":{\"code\":\"billing_denied\",\"reason\":\"plan_limit\"");
            json.Should().NotContain("\"message\"");
        }

        [Fact]
        public async Task AnErrorAnswer_Proceeds()
        {
            Answer(new BillingDriverResponse<GuardDecision> { IsSuccess = false, StatusCode = HttpStatusCode.InternalServerError, Error = "internal" });

            (await Client().CheckAsync("group-1", BillingOperations.IdentityProviderCreate)).Allowed.Should().BeTrue();
        }

        [Fact]
        public async Task AnException_Proceeds()
        {
            _guard.Setup(g => g.CheckAsync(It.IsAny<BillingCallContext>(), It.IsAny<GuardCheck>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("mongo down"));

            (await Client().CheckAsync("group-1", BillingOperations.IdentityProviderCreate)).Allowed.Should().BeTrue();
        }

        [Fact]
        public async Task BillingNotRegistered_Proceeds()
        {
            (await Client(registerDriver: false).CheckAsync("group-1", BillingOperations.IdentityProviderCreate)).Allowed.Should().BeTrue();
        }

        [Fact]
        public async Task NoAnswerInTime_Proceeds()
        {
            _guard.Setup(g => g.CheckAsync(It.IsAny<BillingCallContext>(), It.IsAny<GuardCheck>(), It.IsAny<CancellationToken>()))
                .Returns(new TaskCompletionSource<BillingDriverResponse<GuardDecision>>().Task);

            var outcome = await Client(timeout: TimeSpan.FromMilliseconds(100)).CheckAsync("group-1", BillingOperations.IdentityProviderCreate)
                .WaitAsync(TimeSpan.FromSeconds(5));

            outcome.Allowed.Should().BeTrue();
        }

        [Fact]
        public async Task NotConfigured_NoOpClientAlwaysProceeds()
        {
            var client = new NoOpBillingGuardClient();

            client.IsConfigured.Should().BeFalse();
            (await client.CheckAsync("group-1", BillingOperations.IdentityProviderCreate, 100)).Allowed.Should().BeTrue();
        }

        [Fact]
        public void Registration_WithoutBillingTenant_KeepsTheNoOpClient()
        {
            var services = new ServiceCollection();
            services.AddIamBilling(new ConfigurationBuilder().Build());

            services.Should().ContainSingle(d => d.ServiceType == typeof(IBillingGuardClient))
                .Which.ImplementationType.Should().Be(typeof(NoOpBillingGuardClient));
            services.Should().ContainSingle(d => d.ServiceType == typeof(IIamBillingGuard));
            services.Should().NotContain(d => d.ServiceType == typeof(IBillingDriverService));
        }
    }

    /// <summary>The tenant to project mapping and the fail-open rules of IAM's billing guard.</summary>
    public class IamBillingGuardTests : IDisposable
    {
        private readonly Mock<IBillingGuardClient> _client = new();
        private readonly Mock<ITenants> _tenants = new();

        public IamBillingGuardTests()
        {
            _client.SetupGet(c => c.IsConfigured).Returns(true);
            _client.Setup(c => c.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(GuardOutcome.Proceed);
            _tenants.Setup(t => t.GetTenantByID("PT1")).Returns(Tenant("PT1", "GROUP-1"));
        }

        public void Dispose() => BlocksContext.SetContext(null);

        private IamBillingGuard Guard() => new(_client.Object, _tenants.Object, NullLogger<IamBillingGuard>.Instance);

        private static Tenant Tenant(string id, string? group, bool root = false) =>
            new() { DbConnectionString = null!, JwtTokenParameters = null!, TenantId = id, TenantGroupId = group!, IsRootTenant = root };

        private void VerifyNotAsked() =>
            _client.Verify(c => c.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        [Fact]
        public async Task SendsTheProjectTheQuantityAndTheCount()
        {
            (await Guard().CheckAsync("PT1", BillingOperations.IdentityProviderCreate, 2, 4)).Allowed.Should().BeTrue();

            _client.Verify(c => c.CheckAsync("GROUP-1", BillingOperations.IdentityProviderCreate, 2, 4, "PT1", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task WithoutTenant_UsesTheRequestsTenant()
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "PT1", roles: null, userId: "u", impersonated: false, isAuthenticated: true, requestUri: "https://t",
                organizationId: "default", permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "u", phoneNumber: null, displayName: "U", oauthToken: null, originalTenantId: "PT1",
                impersonationSessionId: null, applicationDomain: "t"));

            await Guard().CheckAsync(null, BillingOperations.IdentityProviderCreate);

            _client.Verify(c => c.CheckAsync("GROUP-1", BillingOperations.IdentityProviderCreate, 1, null, "PT1", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task ADenial_IsPassedOn()
        {
            var refusal = new BillingRefusal { Reason = "plan_limit" };
            _client.Setup(c => c.CheckAsync("GROUP-1", BillingOperations.IdentityProviderCreate, 1, null, "PT1", It.IsAny<CancellationToken>()))
                .ReturnsAsync(GuardOutcome.Deny(refusal));

            (await Guard().CheckAsync("PT1", BillingOperations.IdentityProviderCreate)).Refusal.Should().BeSameAs(refusal);
        }

        [Fact]
        public async Task NotConfigured_ProceedsWithoutAsking()
        {
            _client.SetupGet(c => c.IsConfigured).Returns(false);

            (await Guard().CheckAsync("PT1", BillingOperations.IdentityProviderCreate)).Allowed.Should().BeTrue();

            VerifyNotAsked();
        }

        [Theory]
        [InlineData("root")]
        [InlineData("unknown")]
        [InlineData("no-group")]
        [InlineData("")]
        public async Task WhatItCannotBill_Proceeds(string tenantId)
        {
            _tenants.Setup(t => t.GetTenantByID("root")).Returns(Tenant("root", "root-group", root: true));
            _tenants.Setup(t => t.GetTenantByID("unknown")).Returns((Tenant?)null);
            _tenants.Setup(t => t.GetTenantByID("no-group")).Returns(Tenant("no-group", null));

            (await Guard().CheckAsync(tenantId, BillingOperations.IdentityProviderCreate)).Allowed.Should().BeTrue();

            VerifyNotAsked();
        }

        [Theory]
        [InlineData("true", true)]
        [InlineData("True", true)]
        [InlineData("false", false)]
        [InlineData("", false)]
        [InlineData("a-tenant-id", false)]
        [InlineData(null, false)]
        public void Billing_is_on_only_when_the_switch_is_true(string? value, bool on) =>
            IamBillingRegistration.IsConfigured(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Billing:Enabled"] = value }).Build()).Should().Be(on);
    }
}
