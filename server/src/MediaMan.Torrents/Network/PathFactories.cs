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
        ISocketConnector Connector() => socks ? new Socks5Connector(net.Socks!, audit) : new BoundConnector(bind, audit);
        HttpClient Http(AddressFamily family) => CreateHttpClient(net, audit);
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
                : new BoundUdpTrackerConnection(uri, bind, listenPort, audit)))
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

    public static HttpClient CreateHttpClient(TorrentNetworkConfig net, ConnectionAudit audit)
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
            // shortcut: tracker host names go to the OS resolver, not over the bound address; fine on a full-tunnel VPN (ADR 0012), upgrade with a resolver bound to the path if split-tunnel VPNs need it.
            handler.ConnectCallback = async (ctx, ct) =>
            {
                var socket = new Socket(bind.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(bind, 0));
                    await socket.ConnectAsync(ctx.DnsEndPoint, ct);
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
