using Blocks.CaptchaDriver;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using FluentValidation;
using Iam.DomainService.Accounts;
using Iam.DomainService.Dtos;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Iam.DomainService.Resources;
using Microsoft.Extensions.Logging;
using Moq;
using XUnitTest.IamTests.Accounts.TestHelpers;

namespace XUnitTest.IamTests.Accounts.Services
{
    /// <summary>
    /// blocks-iam#782 (H8, H9, C12), through the real callers: recovery and re-activation links on an
    /// OIDC tenant carry the request's pair only when the server confirms it, else the default client.
    /// </summary>
    public sealed class AccountServiceOidcReturnPairTests : IDisposable
    {
        private const string Registered = "https://app.example.com/callback";
        private const string Unregistered = "https://elsewhere.example.net/cb";

        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<IIdentityAccessManagementRepository> _repo = new();
        private readonly Mock<IIdentityAccessManagementService> _iam = new();
        private readonly Mock<IDefaultOidcClientResolver> _resolver = new();
        private readonly List<string> _links = new();

        public AccountServiceOidcReturnPairTests()
        {
            TestDataBuilder.InstallBlocksContext();
            var config = TestDataBuilder.CreateIamConfiguration();
            config.IsOidcEnabled = true;
            config.AccountActionBaseUrl = "https://iam.example.com";
            _repo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(config);
            _repo.Setup(r => r.InsertUserKeyMapAsync(It.IsAny<UserKeyMap>())).ReturnsAsync(true);
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);
            _iam.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>()))
                .ReturnsAsync((SendMail m) => { _links.Add(m.BodyDataContext["EmailVerification.PageUrl"]); return true; });
            _iam.Setup(s => s.SendActivationToEmailAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((User _, string url, string _) => { _links.Add(url); return true; });

            _resolver.Setup(r => r.ResolveReturnContextAsync("portal-web", Registered))
                .ReturnsAsync(new DefaultOidcClient("portal-web", Registered));
            _resolver.Setup(r => r.ResolveReturnContextAsync("portal-web", Unregistered))
                .ReturnsAsync(new DefaultOidcClient("os-web", "https://os.example.com/callback"));
            _resolver.Setup(r => r.GetDefaultClientAsync())
                .ReturnsAsync(new DefaultOidcClient("os-web", "https://os.example.com/callback"));
        }

        public void Dispose() => TestDataBuilder.ResetBlocksContext();

        private AccountService Create(IDefaultOidcClientResolver? resolver) => new(
            new Mock<ILogger<AccountService>>().Object,
            _repo.Object,
            _iam.Object,
            _cache.Object,
            new Mock<ITenants>().Object,
            new Mock<IValidator<BaseAccountRequest>>().Object,
            new Mock<IValidator<ChangePasswordRequest>>().Object,
            new Mock<IValidator<RecoveryUserRequest>>().Object,
            new Mock<IUserManagementMutationService>().Object,
            new Mock<IResourceMutationService>().Object,
            new Mock<ICaptchaService>().Object,
            new Mock<ICaptchaConfigurationService>().Object,
            new Mock<IUserActivityDispatcher>().Object,
            new Mock<ISignupOrganizationResolver>().Object,
            null,
            resolver);

        private static User Account() => TestDataBuilder.CreateUser("user-1", "user-1@example.com", true, true);

        private static string Pair(string link)
        {
            var query = new Uri(link).Query;
            var clientId = System.Web.HttpUtility.ParseQueryString(query)["clientId"];
            var redirectUri = System.Web.HttpUtility.ParseQueryString(query)["redirect_uri"];
            return $"{clientId}|{redirectUri}";
        }

        [Fact]
        public async Task Recovery_RegisteredPair_IsKept()
        {
            (await Create(_resolver.Object).ProcessRecoverAccountAsync(Account(), "RecoverAccount", "portal-web", Registered)).Should().BeTrue();

            Pair(_links.Single()).Should().Be($"portal-web|{Registered}");
        }

        [Fact]
        public async Task Recovery_UnregisteredPair_GetsTheDefaultClient_AndTheEmailStillGoesOut()
        {
            (await Create(_resolver.Object).ProcessRecoverAccountAsync(Account(), "RecoverAccount", "portal-web", Unregistered)).Should().BeTrue();

            Pair(_links.Single()).Should().Be("os-web|https://os.example.com/callback");
            _links.Single().Should().NotContain("elsewhere");
        }

        [Fact]
        public async Task Recovery_WithoutAPair_GetsTheDefaultClient()
        {
            (await Create(_resolver.Object).ProcessRecoverAccountAsync(Account(), "RecoverAccount")).Should().BeTrue();

            Pair(_links.Single()).Should().Be("os-web|https://os.example.com/callback");
        }

        [Fact]
        public async Task ReActivation_RegisteredPair_IsKept_AndAnUnregisteredOneIsReplaced()
        {
            var service = Create(_resolver.Object);

            (await service.SendReActivationAsync(Account(), "portal-web", Registered)).Should().BeTrue();
            (await service.SendReActivationAsync(Account(), "portal-web", Unregistered)).Should().BeTrue();

            Pair(_links[0]).Should().Be($"portal-web|{Registered}");
            Pair(_links[1]).Should().Be("os-web|https://os.example.com/callback");
        }

        [Fact]
        public async Task WithoutAResolver_TheLinkCarriesNoPair()
        {
            (await Create(null).ProcessRecoverAccountAsync(Account(), "RecoverAccount", "portal-web", Unregistered)).Should().BeTrue();

            _links.Single().Should().NotContain("clientId=").And.NotContain("redirect_uri=");
        }
    }
}
