using Authentication.DomainService.Services;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace XUnitTest.Auth.Shared
{
    /// <summary>
    /// The default client feeds emailed links, which open in a browser: only web redirect URIs
    /// count, and a mobile app-scheme URI is never handed out.
    /// </summary>
    public class DefaultOidcClientResolverTests
    {
        private readonly Mock<IAuthenticationRepository> _repo = new();

        private DefaultOidcClientResolver Create() =>
            new(_repo.Object, NullLogger<DefaultOidcClientResolver>.Instance);

        private static OidcClientRegistration Client(string clientId, bool isActive, params string[] redirectUris) => new()
        {
            ClientId = clientId,
            IsActive = isActive,
            RedirectUris = redirectUris.ToList()
        };

        private void Clients(params OidcClientRegistration[] clients) =>
            _repo.Setup(r => r.GetOIDCCredentialsByTenantAsync()).ReturnsAsync(clients.ToList());

        [Fact]
        public async Task GetDefaultClient_SkipsClientWithOnlyAppSchemeUris()
        {
            Clients(
                Client("A", true, "com.a.app://cb"),
                Client("B", true, "https://b.example.com/cb"));

            var result = await Create().GetDefaultClientAsync();

            result.Should().Be(new Iam.DomainService.Services.DefaultOidcClient("B", "https://b.example.com/cb"));
        }

        [Fact]
        public async Task GetDefaultClient_UsesFirstWebUri_WhenAppSchemeUriComesFirst()
        {
            Clients(Client("C", true, "com.c.app://cb", "https://c.example.com/cb"));

            var result = await Create().GetDefaultClientAsync();

            result.Should().Be(new Iam.DomainService.Services.DefaultOidcClient("C", "https://c.example.com/cb"));
        }

        [Fact]
        public async Task GetDefaultClient_ReturnsNull_WhenOnlyAppSchemeUrisExist()
        {
            Clients(
                Client("A", true, "com.a.app://cb"),
                Client("B", true, "com.b.app:/oauth2redirect"));

            var result = await Create().GetDefaultClientAsync();

            result.Should().BeNull();
        }

        [Fact]
        public async Task GetDefaultClient_ReturnsNull_WhenNoActiveClientHasAWebUri()
        {
            Clients(
                Client("inactive", false, "https://inactive.example.com/cb"),
                Client("", true, "https://no-id.example.com/cb"),
                Client("blank", true, " ", "not a uri"),
                Client("app", true, "com.app.example://cb"));

            var result = await Create().GetDefaultClientAsync();

            result.Should().BeNull();
        }

        [Fact]
        public async Task GetDefaultClient_KeepsRepositoryOrder_AmongWebClients()
        {
            Clients(
                Client("first", true, "http://first.example.com/cb"),
                Client("second", true, "https://second.example.com/cb"));

            var result = await Create().GetDefaultClientAsync();

            result!.ClientId.Should().Be("first");
            result.RedirectUri.Should().Be("http://first.example.com/cb");
        }

        [Fact]
        public async Task GetDefaultClient_ReturnsNull_WhenRepositoryThrows()
        {
            _repo.Setup(r => r.GetOIDCCredentialsByTenantAsync()).ThrowsAsync(new InvalidOperationException("db down"));

            var result = await Create().GetDefaultClientAsync();

            result.Should().BeNull();
        }
    
        // ================= #782: the caller's pair only when it is registered (H8, C12, C17) =================

        private const string Registered = "https://app.example.com/callback";

        private void PortalWeb(OidcClientRegistration? client) =>
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("portal-web")).ReturnsAsync(client!);

        private void DefaultIsOsWeb() => Clients(Client("os-web", true, "https://os.example.com/callback"));

        [Fact]
        public async Task ResolveReturnContext_KeepsARegisteredPairOfAUsableClient()
        {
            PortalWeb(Client("portal-web", true, Registered, "com.example.app://callback"));
            DefaultIsOsWeb();

            var result = await Create().ResolveReturnContextAsync("portal-web", Registered);

            result.Should().Be(new Iam.DomainService.Services.DefaultOidcClient("portal-web", Registered));
            _repo.Verify(r => r.GetOIDCCredentialsByTenantAsync(), Times.Never);
        }

        [Theory]
        [InlineData("https://elsewhere.example.net/cb")]
        [InlineData("https://app.example.com/callback/")]
        [InlineData("HTTPS://APP.EXAMPLE.COM/callback")]
        public async Task ResolveReturnContext_UnregisteredAddress_UsesTheDefaultClient(string requested)
        {
            PortalWeb(Client("portal-web", true, Registered));
            DefaultIsOsWeb();

            var result = await Create().ResolveReturnContextAsync("portal-web", requested);

            result.Should().Be(new Iam.DomainService.Services.DefaultOidcClient("os-web", "https://os.example.com/callback"));
        }

        [Fact]
        public async Task ResolveReturnContext_UnknownOrInactiveClient_UsesTheDefaultClient()
        {
            DefaultIsOsWeb();
            PortalWeb(null);
            (await Create().ResolveReturnContextAsync("portal-web", Registered))!.ClientId.Should().Be("os-web");

            PortalWeb(Client("portal-web", false, Registered));
            (await Create().ResolveReturnContextAsync("portal-web", Registered))!.ClientId.Should().Be("os-web");
        }

        [Fact]
        public async Task ResolveReturnContext_NoDefaultClient_AnswersNull()
        {
            PortalWeb(null);
            Clients();

            (await Create().ResolveReturnContextAsync("portal-web", Registered)).Should().BeNull();
        }

        [Fact]
        public async Task ResolveReturnContext_LookupFailure_CountsAsNotRegistered_AndLogsNoAddress()
        {
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("db down"));
            DefaultIsOsWeb();
            var logger = new XUnitTest.TestDoubles.CapturingLogger<DefaultOidcClientResolver>();

            var result = await new DefaultOidcClientResolver(_repo.Object, logger)
                .ResolveReturnContextAsync("portal-web", "https://elsewhere.example.net/cb");

            result!.ClientId.Should().Be("os-web");
            logger.Entries.Should().Contain(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.Contains("portal-web"));
            logger.Entries.Select(e => e.AllText).Should().AllSatisfy(t => t.Should().NotContain("elsewhere.example.net"));
        }

        [Fact]
        public async Task ResolveReturnContext_UnregisteredPair_LogsTheClientOnly()
        {
            PortalWeb(Client("portal-web", true, Registered));
            DefaultIsOsWeb();
            var logger = new XUnitTest.TestDoubles.CapturingLogger<DefaultOidcClientResolver>();

            await new DefaultOidcClientResolver(_repo.Object, logger).ResolveReturnContextAsync("portal-web", "https://elsewhere.example.net/cb");

            logger.Entries.Should().Contain(e => e.Message.Contains("portal-web"));
            logger.Entries.Select(e => e.AllText).Should().AllSatisfy(t => t.Should().NotContain("elsewhere.example.net"));
        }
    }
}
