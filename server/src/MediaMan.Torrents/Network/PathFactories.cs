using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MonoTorrent;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.Trackers;
using ReusableTasks;

namespace MediaMan.Torrents.Network;

/// <summary>Counts the connections made through our factories, so tests can prove nothing bypasses them (ADR 0012).</summary>
internal sealed class ConnectionAudit
{
    public const string Peer = "peer";
    public const string Http = "http";
    public const string UdpTracker = "udp-tracker";
    public const string DhtListener = "dht-listener";
    public const string DhtBootstrap = "dht-bootstrap";
    public const string Dns = "dns";

    private readonly ConcurrentDictionary<string, int> _counts = new();

    public int this[string what] => _counts.GetValueOrDefault(what);

    public void Count(string what) => _counts.AddOrUpdate(what, 1, (_, n) => n + 1);
}

/// <summary>
/// MonoTorrent factories whose every outbound socket uses the torrent path: bound to the VPN address, or through SOCKS5
/// (SPEC §5, §7.8, ADR 0012). <c>Factories.Default</c>'s peer and HTTP tracker creators capture their own defaults, so every
/// creator that opens a socket is replaced, not just the socket connector. Local peer discovery and port forwarding also
/// open sockets; the engine settings keep both off. Recheck this list on every MonoTorrent upgrade.
/// </summary>
internal static class PathFactories
{
    public static Factories Create(TorrentNetworkConfig net, int listenPort, ConnectionAudit audit)
    {
        var socks = net.Mode == VpnMode.Socks5;
        var bind = BindAddressOf(net);
        ISocketConnector Connector() => socks ? new Socks5Connector(net.Socks!, audit) : new BoundConnector(net, audit);
        var names = new PathResolver(net, audit);
        HttpClient Http(AddressFamily family) => CreateHttpClient(net, audit, names);
        Tracker HttpTracker(Uri uri) => new(new HttpTrackerConnection(uri, Http, AddressFamily.InterNetwork));
        return Factories.Default
            .WithSocketConnectorCreator(Connector)
            .WithPeerConnectionCreator("ipv4", uri => new SocketPeerConnection(uri, Connector()))
            .WithPeerConnectionCreator("ipv6", uri => new SocketPeerConnection(uri, Connector()))
            .WithHttpClientCreator(Http)
            .WithTrackerCreator("http", HttpTracker)
            .WithTrackerCreator("https", HttpTracker)
            // MonoTorrent's UdpTrackerConnection opens an unbound UdpClient; ours binds. UDP over SOCKS5 needs UDP ASSOCIATE, so it's off.
            .WithTrackerCreator("udp", uri => new Tracker(socks
                ? new DisabledTrackerConnection(uri)
                : new BoundUdpTrackerConnection(uri, net, listenPort, names, audit)))
            .WithDhtListenerCreator(endpoint =>
            {
                audit.Count(ConnectionAudit.DhtListener);
                return new WindowsSafeDhtListener(endpoint);
            });
    }

    /// <summary>The address sockets bind to: the VPN address, or any address when the Superadmin opted out of the VPN.</summary>
    public static IPAddress BindAddressOf(TorrentNetworkConfig net) => net.Mode switch
    {
        VpnMode.Interface => net.BindAddress ?? throw new ArgumentException("Interface mode needs the VPN interface's address.", nameof(net)),
        VpnMode.Socks5 => net.Socks is null ? throw new ArgumentException("SOCKS5 mode needs the proxy settings.", nameof(net)) : IPAddress.Any,
        _ => net.BindAddress ?? IPAddress.Any,
    };

    /// <summary>
    /// The address a socket reaching <paramref name="family"/> binds to: <see cref="BindAddressOf"/> for IPv4; for IPv6 the VPN
    /// adapter's IPv6 address, the IPv6 any address when opted out, and null when the VPN path has no IPv6.
    /// </summary>
    public static IPAddress? BindAddressFor(TorrentNetworkConfig net, AddressFamily family)
    {
        var bind = BindAddressOf(net);
        if (family != AddressFamily.InterNetworkV6)
        {
            return bind;
        }

        return net.BindAddressV6 ?? (bind.Equals(IPAddress.Any) ? IPAddress.IPv6Any : null);
    }

    /// <summary>
    /// An HTTP client on the torrent path. Tracker clients pass <paramref name="names"/> so host names are looked up over the
    /// path too; the leak-check probe doesn't, because its endpoint's name isn't torrent traffic and the default-route probe
    /// looks it up through the OS anyway.
    /// </summary>
    public static HttpClient CreateHttpClient(TorrentNetworkConfig net, ConnectionAudit audit, PathResolver? names = null)
    {
        var handler = new SocketsHttpHandler { UseProxy = false }; // a system proxy would route around the path
        if (net.Mode == VpnMode.Socks5)
        {
            var socks = net.Socks!;
            // .NET sends host names to the proxy, so tracker names are resolved at the far end too.
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(new Uri($"socks5://{socks.Host}:{socks.Port}"))
            {
                Credentials = socks.Username is null ? null : new NetworkCredential(socks.Username, socks.Password),
            };
        }
        else
        {
            var bind = BindAddressOf(net);
            handler.ConnectCallback = async (ctx, ct) =>
            {
                var socket = new Socket(bind.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(bind, 0));
                    if (names is null)
                    {
                        await socket.ConnectAsync(ctx.DnsEndPoint, ct);
                    }
                    else
                    {
                        var addresses = await names.ResolveAsync(ctx.DnsEndPoint.Host, ct);
                        await socket.ConnectAsync(addresses.Length > 0 ? addresses[0] : throw new IOException($"No IPv4 address for tracker {ctx.DnsEndPoint.Host}."), ctx.DnsEndPoint.Port, ct);
                    }
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        return new HttpClient(new CountingHandler(handler, audit)) { Timeout = TimeSpan.FromSeconds(30) };
    }

    internal static IPEndPoint ParsePeer(Uri uri) => new(IPAddress.Parse(uri.Host.Trim('[', ']')), uri.Port);

    private sealed class CountingHandler(HttpMessageHandler inner, ConnectionAudit audit) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            audit.Count(ConnectionAudit.Http);
            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>Stands in for UDP trackers in SOCKS5 mode.</summary>
internal sealed class DisabledTrackerConnection(Uri uri) : ITrackerConnection
{
    public bool CanScrape => false;

    public Uri Uri => uri;

    public ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest parameters, CancellationToken token) =>
        ReusableTask.FromResult(new AnnounceResponse(TrackerState.Offline, new(), null, null, new(), "", "UDP trackers are off in SOCKS5 mode."));

    public ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest parameters, CancellationToken token) =>
        ReusableTask.FromResult(new ScrapeResponse(TrackerState.Offline, new(), "", "Scrape is not supported."));
}
