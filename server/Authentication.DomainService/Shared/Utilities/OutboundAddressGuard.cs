using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;

namespace Authentication.DomainService.Utilities
{
    /// <summary>The destination of an outbound call is not a public address.</summary>
    public sealed class OutboundAddressBlockedException : IOException
    {
        public OutboundAddressBlockedException()
            : base("The destination is not an allowed address.")
        {
        }
    }

    /// <summary>
    /// SSRF guard for calls to a URL a tenant user configured (OIDC discovery, back-channel logout).
    /// It runs as the <see cref="SocketsHttpHandler.ConnectCallback"/>: the host is resolved once, every
    /// address must be public, and the socket connects to exactly those addresses. A host name that
    /// points inside the network, or a DNS answer that changes after a check, is refused the same way
    /// as a literal private address.
    /// </summary>
    public sealed class OutboundAddressGuard
    {
        private static readonly IPNetwork[] BlockedNetworks =
        [
            IPNetwork.Parse("0.0.0.0/8"),          // unspecified, "this network"
            IPNetwork.Parse("10.0.0.0/8"),         // private
            IPNetwork.Parse("100.64.0.0/10"),      // carrier-grade NAT
            IPNetwork.Parse("127.0.0.0/8"),        // loopback
            IPNetwork.Parse("168.63.129.16/32"),   // Azure WireServer: looks public, answers only inside Azure
            IPNetwork.Parse("169.254.0.0/16"),     // link-local, cloud metadata
            IPNetwork.Parse("172.16.0.0/12"),      // private
            IPNetwork.Parse("192.0.0.0/24"),       // IETF protocol assignments
            IPNetwork.Parse("192.168.0.0/16"),     // private
            IPNetwork.Parse("198.18.0.0/15"),      // benchmarking
            IPNetwork.Parse("224.0.0.0/3"),        // multicast, reserved, broadcast
            IPNetwork.Parse("::/96"),              // unspecified, loopback, IPv4-compatible
            IPNetwork.Parse("64:ff9b:1::/48"),     // local-use NAT64
            IPNetwork.Parse("2001::/23"),          // IETF protocol assignments, Teredo
            IPNetwork.Parse("2002::/16"),          // 6to4
            IPNetwork.Parse("fc00::/7"),           // unique local
            IPNetwork.Parse("fe80::/10"),          // link-local
            IPNetwork.Parse("fec0::/10"),          // site-local
            IPNetwork.Parse("ff00::/8"),           // multicast
        ];

        // NAT64: the last four bytes are the IPv4 address that is really called.
        private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");

        private readonly HashSet<string> _allowedInternalHosts;
        private readonly ILogger? _logger;
        private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

        /// <param name="allowedInternalHosts">Exact <c>host:port</c> entries that may resolve to a non-public address.</param>
        /// <param name="logger">Receives a warning for each refused call.</param>
        /// <param name="resolve">Host resolver; the system DNS when null.</param>
        public OutboundAddressGuard(
            IEnumerable<string>? allowedInternalHosts = null,
            ILogger? logger = null,
            Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
        {
            _allowedInternalHosts = new HashSet<string>(
                (allowedInternalHosts ?? []).Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()),
                StringComparer.OrdinalIgnoreCase);
            _logger = logger;
            _resolve = resolve ?? Dns.GetHostAddressesAsync;
        }

        /// <summary>
        /// The handler for a guarded client: no redirects, no proxy (the guard would check the proxy
        /// instead of the target), no shared cookies.
        /// </summary>
        public SocketsHttpHandler CreateHandler() => new()
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var addresses = await ResolveAllowedAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    // Addresses, never the name: the socket would resolve a name again.
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };

        /// <summary>
        /// The addresses of <paramref name="host"/>. All of them must be public: a name with one public
        /// and one private record is refused.
        /// </summary>
        /// <exception cref="OutboundAddressBlockedException">The host has a non-public address and is not exempt.</exception>
        public async Task<IPAddress[]> ResolveAllowedAsync(string host, int port, CancellationToken cancellationToken)
        {
            var addresses = IPAddress.TryParse(host, out var literal)
                ? [literal]
                : await _resolve(host, cancellationToken);

            if (addresses.Length == 0)
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }

            if (!_allowedInternalHosts.Contains($"{host}:{port}") && !Array.TrueForAll(addresses, IsPublic))
            {
                _logger?.LogWarning("Outbound call refused: {Host}:{Port} is not a public address", host, port);
                throw new OutboundAddressBlockedException();
            }

            return addresses;
        }

        public static bool IsPublic(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }
            else if (Nat64.Contains(address))
            {
                address = new IPAddress(address.GetAddressBytes().AsSpan(12, 4));
            }

            return !Array.Exists(BlockedNetworks, network => network.Contains(address));
        }
    }
}
