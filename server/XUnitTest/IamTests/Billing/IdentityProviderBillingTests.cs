using Api.Controllers;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.Services;
using Authentication.DomainService.SignupLinks;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.Billing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace XUnitTest.IamTests.Billing
{
    /// <summary>A new sign-in provider the plan does not include is answered with 403 and the billing body.</summary>
    public class IdentityProviderBillingTests : IDisposable
    {
        public IdentityProviderBillingTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: "actor-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test/iam", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private static AuthenticationController AuthenticationController(Mock<IAuthenticationService> auth, Mock<IAccountService> accounts) =>
            new(auth.Object, accounts.Object, new Mock<IAuthenticationFlowService>().Object, new Mock<IAuthenticationConfigurationService>().Object,
                new Mock<IAuthenticationDomainService>().Object, new Mock<ISignupLinkRedemptionOrchestrator>().Object,
                new Mock<IClientCredentialGrantGuard>().Object)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

        [Fact]
        public async Task IdentityProviderCreate_Denied_Is403_AndCreatesNothing()
        {
            var auth = new Mock<IAuthenticationService>();
            var guard = new Mock<IIamBillingGuard>();
            guard.Setup(g => g.CheckAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(GuardOutcome.Deny(new BillingRefusal { Reason = "feature_not_in_plan", Operation = BillingOperations.IdentityProviderCreate }));

            var result = await AuthenticationController(auth, new Mock<IAccountService>())
                .CreateIdentityProvider(new SaveIdentityProviderRequest(), guard.Object);

            var answer = result.Should().BeAssignableTo<ObjectResult>().Subject;
            answer.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            answer.Value.Should().BeOfType<BillingDeniedMutationResponse>();
            guard.Verify(g => g.CheckAsync(null, BillingOperations.IdentityProviderCreate, 1, null, It.IsAny<CancellationToken>()), Times.Once);
            auth.Verify(a => a.CreateIdentityProviderAsync(It.IsAny<SaveIdentityProviderRequest>()), Times.Never);
        }
    }
}
