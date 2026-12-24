using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.Services;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using FluentAssertions;
using FluentValidation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace XUnitTest.Auth.Shared
{
    /// <summary>
    /// The clients that call configured URLs connect to public addresses only.
    /// </summary>
    public class OutboundAddressGuardTests
    {
        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("0.0.0.0")]
        [InlineData("10.1.2.3")]
        [InlineData("100.100.100.200")]
        [InlineData("168.63.129.16")]
        [InlineData("169.254.169.254")]
        [InlineData("172.16.0.1")]
        [InlineData("192.168.1.1")]
        [InlineData("224.0.0.1")]
        [InlineData("::")]
        [InlineData("::1")]
        [InlineData("::ffff:127.0.0.1")]
        [InlineData("::ffff:10.0.0.1")]
        [InlineData("64:ff9b::a9fe:a9fe")]
        [InlineData("2002:7f00:1::")]
        [InlineData("fd00::1")]
        [InlineData("fe80::1")]
        [InlineData("fe80::1%3")]
        public void IsPublic_InternalAddress_IsFalse(string address) =>
            OutboundAddressGuard.IsPublic(IPAddress.Parse(address)).Should().BeFalse();

        [Theory]
        [InlineData("8.8.8.8")]
        [InlineData("172.32.0.1")]
        [InlineData("100.128.0.1")]
        [InlineData("::ffff:8.8.8.8")]
        [InlineData("64:ff9b::808:808")]
        [InlineData("2606:4700:4700::1111")]
        public void IsPublic_PublicAddress_IsTrue(string address) =>
            OutboundAddressGuard.IsPublic(IPAddress.Parse(address)).Should().BeTrue();

        [Theory]
        [InlineData("10.0.0.5")]
        [InlineData("8.8.8.8", "10.0.0.5")]
        public async Task ResolveAllowed_NameWithAnInternalAddress_IsRefused(params string[] addresses)
        {
            var guard = new OutboundAddressGuard(resolve: Resolver(addresses));

            var act = () => guard.ResolveAllowedAsync("idp.example.com", 443, CancellationToken.None);

            await act.Should().ThrowAsync<OutboundAddressBlockedException>();
        }

        [Fact]
        public async Task ResolveAllowed_PublicName_ReturnsItsAddresses()
        {
            var guard = new OutboundAddressGuard(resolve: Resolver("8.8.8.8"));

            var result = await guard.ResolveAllowedAsync("idp.example.com", 443, CancellationToken.None);

            result.Should().Equal(IPAddress.Parse("8.8.8.8"));
        }

        [Fact]
        public async Task ResolveAllowed_Exemption_CoversOnlyThatHostAndPort()
        {
            var guard = new OutboundAddressGuard(["localhost:5000"], resolve: Resolver("127.0.0.1"));

            (await guard.ResolveAllowedAsync("LOCALHOST", 5000, CancellationToken.None)).Should().ContainSingle();
            await FluentActions.Awaiting(() => guard.ResolveAllowedAsync("localhost", 6379, CancellationToken.None))
                .Should().ThrowAsync<OutboundAddressBlockedException>();
            await FluentActions.Awaiting(() => guard.ResolveAllowedAsync("127.0.0.1", 5000, CancellationToken.None))
                .Should().ThrowAsync<OutboundAddressBlockedException>();
        }

        [Theory]
        [InlineData(OutboundHttpClients.BackchannelLogout)]
        [InlineData(OidcDiscoveryClient.HttpClientName)]
        [InlineData(OutboundHttpClients.IdentityProvider)]
        public async Task RegisteredClients_DoNotReachLoopback(string clientName)
        {
            using var server = new LoopbackServer("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            using var client = Factory().CreateClient(clientName);

            var act = () => client.GetAsync($"http://127.0.0.1:{server.Port}/");

            (await act.Should().ThrowAsync<HttpRequestException>())
                .Which.InnerException.Should().BeOfType<OutboundAddressBlockedException>();
            server.Connections.Should().Be(0);
        }

        [Fact]
        public async Task DiscoveryExemption_DoesNotApplyToBackchannelLogout()
        {
            using var server = new LoopbackServer("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            using var client = Factory($"127.0.0.1:{server.Port}").CreateClient(OutboundHttpClients.BackchannelLogout);

            await FluentActions.Awaiting(() => client.GetAsync($"http://127.0.0.1:{server.Port}/"))
                .Should().ThrowAsync<HttpRequestException>();
            server.Connections.Should().Be(0);
        }

        [Fact]
        public async Task DiscoveryClient_DoesNotFollowRedirects()
        {
            using var target = new LoopbackServer("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            using var server = new LoopbackServer($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{target.Port}/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            using var client = Factory($"127.0.0.1:{server.Port}", $"127.0.0.1:{target.Port}").CreateClient(OidcDiscoveryClient.HttpClientName);

            using var response = await client.GetAsync($"http://127.0.0.1:{server.Port}/");

            response.StatusCode.Should().Be(HttpStatusCode.Found);
            target.Connections.Should().Be(0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Validator_AcceptsInternalDiscovery_OnlyWhenExempt(bool exempt)
        {
            const string json = "{\"authorization_endpoint\":\"https://idp/a\",\"token_endpoint\":\"https://idp/t\"}";
            using var server = new LoopbackServer(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}");
            var factory = exempt ? Factory($"127.0.0.1:{server.Port}") : Factory();
            var request = new SaveIdentityProviderRequest { WellKnownUrl = $"http://127.0.0.1:{server.Port}/.well-known/openid-configuration" };

            var result = await new SaveIdentityProviderRequestValidator(factory)
                .ValidateAsync(request, o => o.IncludeProperties(x => x.WellKnownUrl));

            result.IsValid.Should().Be(exempt);
            server.Connections.Should().Be(exempt ? 1 : 0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ProviderHttpService_CallsInternalTokenAndUserInfoUrls_OnlyWhenExempt(bool exempt)
        {
            const string json = "{\"access_token\":\"t\"}";
            using var server = new LoopbackServer(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}");
            using var provider = exempt ? Provider($"127.0.0.1:{server.Port}") : Provider();
            var http = provider.GetRequiredKeyedService<IHttpService>(OutboundHttpClients.IdentityProvider);

            // The two ways HttpService sends: its own time limit, and one given by the caller.
            var (token, tokenError) = await http.SendFormUrlEncoded<SocialOauthAccessToken>(
                HttpMethod.Post, new Dictionary<string, string> { ["code"] = "c" }, $"http://127.0.0.1:{server.Port}/token", timeoutSeconds: 10);
            var (user, userError) = await http.Get<SocialOauthAccessToken>($"http://127.0.0.1:{server.Port}/userinfo");

            (token != null).Should().Be(exempt);
            (user != null).Should().Be(exempt);
            string.IsNullOrEmpty(tokenError).Should().Be(exempt);
            string.IsNullOrEmpty(userError).Should().Be(exempt);
            server.Connections.Should().Be(exempt ? 2 : 0);
        }

        [Fact]
        public async Task ProviderHttpService_DoesNotFollowRedirects()
        {
            using var target = new LoopbackServer("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
            using var server = new LoopbackServer($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{target.Port}/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            using var provider = Provider($"127.0.0.1:{server.Port}", $"127.0.0.1:{target.Port}");
            var http = provider.GetRequiredKeyedService<IHttpService>(OutboundHttpClients.IdentityProvider);

            var (user, _) = await http.Get<SocialOauthAccessToken>($"http://127.0.0.1:{server.Port}/userinfo");

            user.Should().BeNull();
            server.Connections.Should().Be(1);
            target.Connections.Should().Be(0);
        }

        [Fact]
        public void EveryClassThatTakesIHttpService_TakesTheGuardedOne()
        {
            // Calls only the fixed Microsoft login host, never a configured URL.
            Type[] fixedHost = [typeof(MicrosoftOpenIdMetadataProvider)];

            var parameters = typeof(OutboundHttpClients).Assembly.GetTypes()
                .Where(type => type is { IsClass: true, IsAbstract: false } && !fixedHost.Contains(type))
                .SelectMany(type => type.GetConstructors())
                .SelectMany(constructor => constructor.GetParameters())
                .Where(parameter => parameter.ParameterType == typeof(IHttpService))
                .ToList();

            parameters.Should().NotBeEmpty();
            parameters
                .Where(p => p.GetCustomAttribute<FromKeyedServicesAttribute>()?.Key as string != OutboundHttpClients.IdentityProvider)
                .Select(p => p.Member.DeclaringType!.Name)
                .Should().BeEmpty();
        }

        private static Func<string, CancellationToken, Task<IPAddress[]>> Resolver(params string[] addresses) =>
            (_, _) => Task.FromResult(addresses.Select(IPAddress.Parse).ToArray());

        private static IHttpClientFactory Factory(params string[] allowedInternalHosts) =>
            Provider(allowedInternalHosts).GetRequiredService<IHttpClientFactory>();

        private static ServiceProvider Provider(params string[] allowedInternalHosts)
        {
            var settings = allowedInternalHosts
                .Select((host, i) => new KeyValuePair<string, string?>($"{OutboundHttpClients.AllowedInternalHostsKey}:{i}", host));
            return new ServiceCollection()
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build())
                .AddLogging()
                .AddSingleton(new ActivitySource("test"))
                .Configure<HttpServiceOptions>(o => o.RetryDelaySeconds = 0)
                .AddGuardedOutboundHttpClients()
                .BuildServiceProvider();
        }

        private sealed class LoopbackServer : IDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly byte[] _response;
            private int _connections;

            public LoopbackServer(string response)
            {
                _response = Encoding.ASCII.GetBytes(response);
                _listener.Start();
                _ = ServeAsync();
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
            public int Connections => Volatile.Read(ref _connections);

            public void Dispose() => _listener.Dispose();

            private async Task ServeAsync()
            {
                try
                {
                    while (true)
                    {
                        using var client = await _listener.AcceptTcpClientAsync();
                        Interlocked.Increment(ref _connections);
                        var stream = client.GetStream();
                        _ = await stream.ReadAsync(new byte[4096]);
                        await stream.WriteAsync(_response);
                    }
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
                {
                    // The test ended.
                }
            }
        }
    }
}
