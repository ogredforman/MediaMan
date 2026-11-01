using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MonoTorrent;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.Trackers;
using ReusableTasks;

namespace TorrentTrial;

/// <summary>The one network path every socket must use: a local address to bind to, or a SOCKS5 proxy.</summary>
public sealed record TrialPath(IPAddress? Bind, string? SocksHost, int SocksPort, string? SocksUser, string? SocksPassword)
{
    public bool IsSocks => SocksHost is not null;

    public override string ToString() => IsSocks ? $"SOCKS5 {SocksHost}:{SocksPort}" : $"bound to {Bind}";
}

/// <summary>Builds MonoTorrent factories whose every outbound socket goes through the trial path.</summary>
public static class PathFactories
{
    public static Factories Create(TrialPath path, int listenPort)
    {
        ISocketConnector Connector() => path.IsSocks ? new Socks5Connector(path) : new BoundConnector(path.Bind!);
        // Factories.Default's peer and HTTP tracker creators capture their own defaults, so registering the
        // socket connector and HTTP client creators alone is not enough: every creator is replaced here.
        var f = Factories.Default
            .WithSocketConnectorCreator(Connector)
            .WithPeerConnectionCreator("ipv4", uri => new MonoTorrent.Connections.Peer.SocketPeerConnection(uri, Connector()))
            .WithPeerConnectionCreator("ipv6", uri => new MonoTorrent.Connections.Peer.SocketPeerConnection(uri, Connector()))
            .WithHttpClientCreator(_ => CreateHttpClient(path))
            .WithTrackerCreator("http", uri => new Tracker(new HttpTrackerConnection(uri, _ => CreateHttpClient(path), AddressFamily.InterNetwork)))
            .WithTrackerCreator("https", uri => new Tracker(new HttpTrackerConnection(uri, _ => CreateHttpClient(path), AddressFamily.InterNetwork)))
            .WithDhtListenerCreator(ep => new WindowsSafeDhtListener(ep))
            // MonoTorrent's own UdpTrackerConnection opens an unbound UdpClient, so it would leak; ours binds.
            .WithTrackerCreator("udp", uri => new Tracker(path.IsSocks
                ? new DisabledTracker(uri)
                : new BoundUdpTrackerConnection(uri, path.Bind!, listenPort)));
        return f;
    }

    public static HttpClient CreateHttpClient(TrialPath path)
    {
        var handler = new SocketsHttpHandler();
        if (path.IsSocks)
        {
            // .NET sends host names to the proxy, so tracker DNS is resolved at the far end too.
            handler.Proxy = new WebProxy(new Uri($"socks5://{path.SocksHost}:{path.SocksPort}"))
            {
                Credentials = path.SocksUser is null ? null : new NetworkCredential(path.SocksUser, path.SocksPassword),
            };
            handler.UseProxy = true;
        }
        else
        {
            handler.UseProxy = false; // a system proxy would route around the bound interface
            var bind = path.Bind!;
            handler.ConnectCallback = async (ctx, ct) =>
            {
                var s = new Socket(bind.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    s.Bind(new IPEndPoint(bind, 0));
                    await s.ConnectAsync(ctx.DnsEndPoint, ct);
                    Diag.Count("via path: http");
                    return new NetworkStream(s, ownsSocket: true);
                }
                catch
                {
                    s.Dispose();
                    throw;
                }
            };
        }
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    internal static IPEndPoint ParsePeer(Uri uri) => new(IPAddress.Parse(uri.Host.Trim('[', ']')), uri.Port);
}

/// <summary>Running counts of what happened, printed every 10 s by the run loop.</summary>
public static class Diag
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Counts = new();

    public static void Count(string what, int n = 1) => Counts.AddOrUpdate(what, n, (_, v) => v + n);

    public static string Summary() => string.Join("; ", Counts.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"));
}

/// <summary>Outbound peer TCP from the bound address only.</summary>
sealed class BoundConnector(IPAddress bind) : ISocketConnector
{
    public async ReusableTask<Socket> ConnectAsync(Uri uri, CancellationToken token)
    {
        var s = new Socket(bind.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            s.Bind(new IPEndPoint(bind, 0));
            await s.ConnectAsync(PathFactories.ParsePeer(uri), token);
            Diag.Count("via path: peer");
            return s;
        }
        catch (Exception e)
        {
            Diag.Count($"{GetType().Name}: {e.GetType().Name} {(e as SocketException)?.SocketErrorCode}");
            s.Dispose();
            throw;
        }
    }
}

/// <summary>Outbound peer TCP through a SOCKS5 proxy (RFC 1928 CONNECT, RFC 1929 username/password).</summary>
sealed class Socks5Connector(TrialPath path) : ISocketConnector
{
    public async ReusableTask<Socket> ConnectAsync(Uri uri, CancellationToken token)
    {
        var target = PathFactories.ParsePeer(uri);
        var s = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await s.ConnectAsync(path.SocksHost!, path.SocksPort, token);
            var auth = path.SocksUser is not null;
            await SendAsync(s, auth ? [5, 2, 0, 2] : [5, 1, 0], token);
            var hello = await ReceiveAsync(s, 2, token);
            if (hello[0] != 5 || hello[1] == 0xFF) throw new IOException("SOCKS5 proxy refused every auth method");
            if (hello[1] == 2)
            {
                var u = Encoding.UTF8.GetBytes(path.SocksUser ?? "");
                var p = Encoding.UTF8.GetBytes(path.SocksPassword ?? "");
                await SendAsync(s, [1, (byte)u.Length, .. u, (byte)p.Length, .. p], token);
                if ((await ReceiveAsync(s, 2, token))[1] != 0) throw new IOException("SOCKS5 proxy rejected the credentials");
            }
            var addr = target.Address.GetAddressBytes();
            var port = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(port, (ushort)target.Port);
            await SendAsync(s, [5, 1, 0, (byte)(addr.Length == 4 ? 1 : 4), .. addr, .. port], token);
            var reply = await ReceiveAsync(s, 4, token);
            if (reply[1] != 0) throw new IOException($"SOCKS5 CONNECT failed with code {reply[1]}");
            var rest = reply[3] switch { 1 => 4, 4 => 16, 3 => (await ReceiveAsync(s, 1, token))[0], _ => throw new IOException("bad SOCKS5 reply") };
            await ReceiveAsync(s, rest + 2, token);
            Diag.Count("via path: peer");
            return s;
        }
        catch (Exception e)
        {
            Diag.Count($"{GetType().Name}: {e.GetType().Name} {(e as SocketException)?.SocketErrorCode}");
            s.Dispose();
            throw;
        }
    }

    static async Task SendAsync(Socket s, byte[] data, CancellationToken ct) => await s.SendAsync(data, SocketFlags.None, ct);

    static async Task<byte[]> ReceiveAsync(Socket s, int n, CancellationToken ct)
    {
        var buf = new byte[n];
        for (var got = 0; got < n;)
        {
            var r = await s.ReceiveAsync(buf.AsMemory(got), SocketFlags.None, ct);
            if (r == 0) throw new IOException("SOCKS5 proxy closed the connection");
            got += r;
        }
        return buf;
    }
}

/// <summary>Stands in for UDP trackers in SOCKS5 mode (UDP ASSOCIATE is out of the trial's scope).</summary>
sealed class DisabledTracker(Uri uri) : ITrackerConnection
{
    public bool CanScrape => false;
    public Uri Uri => uri;

    public ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest r, CancellationToken token) =>
        ReusableTask.FromResult(new AnnounceResponse(TrackerState.Offline, new(), null, null, new(), "", "UDP trackers are off in SOCKS5 mode"));

    public ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest r, CancellationToken token) =>
        ReusableTask.FromResult(new ScrapeResponse(TrackerState.Offline, new(), "", "not supported"));
}

/// <summary>A BEP 15 UDP tracker client whose socket is bound to the trial address.</summary>
sealed class BoundUdpTrackerConnection(Uri uri, IPAddress bind, int listenPort) : ITrackerConnection
{
    const long ProtocolId = 0x41727101980;
    long connectionId;
    DateTime connectedAt;

    public bool CanScrape => false;
    public Uri Uri => uri;

    public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest r, CancellationToken token)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(bind, 0));
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, bind.AddressFamily, token);
            if (addresses.Length == 0) throw new IOException("no address for tracker");
            var server = new IPEndPoint(addresses[0], uri.Port);
            if (DateTime.UtcNow - connectedAt > TimeSpan.FromMinutes(1))
            {
                var req = new byte[16];
                BinaryPrimitives.WriteInt64BigEndian(req, ProtocolId);
                var res = await RoundTripAsync(udp, server, req, 0, token);
                connectionId = BinaryPrimitives.ReadInt64BigEndian(res.AsSpan(8));
                connectedAt = DateTime.UtcNow;
            }

            var infoHash = r.InfoHashes.V1OrV2;
            var a = new byte[98];
            BinaryPrimitives.WriteInt64BigEndian(a, connectionId);
            BinaryPrimitives.WriteInt32BigEndian(a.AsSpan(8), 1);
            infoHash.Span[..20].CopyTo(a.AsSpan(16));
            r.PeerId.Span[..20].CopyTo(a.AsSpan(36));
            BinaryPrimitives.WriteInt64BigEndian(a.AsSpan(56), r.BytesDownloaded);
            BinaryPrimitives.WriteInt64BigEndian(a.AsSpan(64), r.BytesLeft);
            BinaryPrimitives.WriteInt64BigEndian(a.AsSpan(72), r.BytesUploaded);
            BinaryPrimitives.WriteInt32BigEndian(a.AsSpan(80), r.ClientEvent switch
            {
                TorrentEvent.Completed => 1,
                TorrentEvent.Started => 2,
                TorrentEvent.Stopped => 3,
                _ => 0,
            });
            BinaryPrimitives.WriteInt32BigEndian(a.AsSpan(88), r.Key);
            BinaryPrimitives.WriteInt32BigEndian(a.AsSpan(92), -1);
            BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(96), (ushort)listenPort);
            var resp = await RoundTripAsync(udp, server, a, 1, token);
            Diag.Count("via path: udp tracker");

            var interval = TimeSpan.FromSeconds(BinaryPrimitives.ReadInt32BigEndian(resp.AsSpan(8)));
            var peers = new List<PeerInfo>();
            for (var i = 20; i + 6 <= resp.Length; i += 6)
            {
                var ip = new IPAddress(resp.AsSpan(i, 4));
                peers.Add(new PeerInfo(new Uri($"ipv4://{ip}:{BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(i + 4))}")));
            }
            return new AnnounceResponse(TrackerState.Ok, new() { [infoHash] = peers }, null, interval, new(), "", "");
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Diag.Count($"udp tracker {uri.Host}: {e.GetType().Name} {e.Message}");
            return new AnnounceResponse(TrackerState.Offline, new(), null, null, new(), "", e.Message);
        }
    }

    public ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest r, CancellationToken token) =>
        ReusableTask.FromResult(new ScrapeResponse(TrackerState.Offline, new(), "", "not supported"));

    static async Task<byte[]> RoundTripAsync(UdpClient udp, IPEndPoint server, byte[] req, int action, CancellationToken ct)
    {
        var tid = Random.Shared.Next();
        // connect and announce both carry action at 8 and transaction id at 12
        BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(8), action);
        BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(12), tid);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await udp.SendAsync(req, server, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    var res = (await udp.ReceiveAsync(timeout.Token)).Buffer;
                    if (res.Length < 8 || BinaryPrimitives.ReadInt32BigEndian(res.AsSpan(4)) != tid) continue;
                    var gotAction = BinaryPrimitives.ReadInt32BigEndian(res);
                    if (gotAction == 3) throw new IOException(Encoding.UTF8.GetString(res, 8, res.Length - 8));
                    if (gotAction == action) return res;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        throw new TimeoutException("UDP tracker did not answer");
    }
}

/// <summary>
/// MonoTorrent 3.0.2 bootstraps DHT only from router.bittorrent.com, which often doesn't answer (it didn't from
/// a Mullvad exit). This asks several well-known routers for nodes over the bound socket and seeds the
/// engine's node cache with them, the way libtorrent uses several routers plus a saved cache.
/// </summary>
public static class DhtBootstrap
{
    static readonly (string Host, int Port)[] Routers =
        [("dht.transmissionbt.com", 6881), ("dht.libtorrent.org", 25401), ("router.bittorrent.com", 6881), ("router.utorrent.com", 6881)];

    public static async Task<byte[]> FetchNodesAsync(IPAddress bind, CancellationToken ct)
    {
        var routers = new List<IPEndPoint>();
        foreach (var (host, port) in Routers)
        {
            try { routers.Add(new IPEndPoint((await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct)).First(), port)); }
            catch (Exception e) when (e is SocketException or InvalidOperationException) { Diag.Count($"dht bootstrap {host}: no address"); }
        }
        PointFallbackAt(routers);
        var first = await QueryAllAsync(bind, routers, ct);
        // Second round: ask the nodes the routers named, so the engine starts with a table that's not thin.
        var second = await QueryAllAsync(bind, first.Take(32).Select(n => new IPEndPoint(new IPAddress(n.AsSpan(20, 4)), BinaryPrimitives.ReadUInt16BigEndian(n.AsSpan(24)))).ToList(), ct);
        var all = first.Concat(second).DistinctBy(Convert.ToHexString).ToList();
        Diag.Count($"dht bootstrap nodes: {first.Count} from routers, {all.Count} after second round");
        return [.. all.SelectMany(n => n)];
    }

    /// <summary>
    /// shortcut: reflection into MonoTorrent internals (InitialiseTask.BootstrapNodes) to replace its single fallback
    /// router; trial only. 3.3 needs a persisted node cache plus an upstream fix or pinned patch for the router list.
    /// </summary>
    static void PointFallbackAt(List<IPEndPoint> routers)
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
        var asm = typeof(MonoTorrent.Dht.DhtEngine).Assembly;
        var nodeType = asm.GetType("MonoTorrent.Dht.Node", throwOnError: true)!;
        var idType = asm.GetType("MonoTorrent.Dht.NodeId", throwOnError: true)!;
        var newId = idType.GetMethod("Create", Any)!;
        var ctor = nodeType.GetConstructor(Any, [idType, typeof(IPEndPoint)])!;
        var nodes = Array.CreateInstance(nodeType, routers.Count);
        for (var i = 0; i < routers.Count; i++) nodes.SetValue(ctor.Invoke([newId.Invoke(null, null), routers[i]]), i);
        asm.GetType("MonoTorrent.Dht.Tasks.InitialiseTask", throwOnError: true)!.GetProperty("BootstrapNodes", Any)!.SetValue(null, nodes);
    }

    static async Task<List<byte[]>> QueryAllAsync(IPAddress bind, List<IPEndPoint> targets, CancellationToken ct)
    {
        var target = new byte[20];
        Random.Shared.NextBytes(target);
        var query = Encoding.ASCII.GetBytes("d1:ad2:id20:").Concat(target).Concat(Encoding.ASCII.GetBytes("6:target20:")).Concat(target)
            .Concat(Encoding.ASCII.GetBytes("e1:q9:find_node1:t2:mm1:y1:qe")).ToArray();
        var replies = await Task.WhenAll(targets.Select(async ep =>
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(bind, 0));
                await udp.SendAsync(query, ep, ct);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                return CompactNodes((await udp.ReceiveAsync(timeout.Token)).Buffer);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException) { return []; }
        }));
        return [.. replies.SelectMany(r => r.Chunk(26))];
    }

    /// <summary>The value of the "nodes" key in a KRPC reply: 26 bytes per node (id, IPv4, port).</summary>
    static byte[] CompactNodes(byte[] reply)
    {
        var s = Encoding.Latin1.GetString(reply);
        var at = s.IndexOf("5:nodes", StringComparison.Ordinal);
        if (at < 0) return [];
        var colon = s.IndexOf(':', at + 7);
        var len = int.Parse(s.AsSpan(at + 7, colon - at - 7), System.Globalization.CultureInfo.InvariantCulture);
        return reply.AsSpan(colon + 1, len - len % 26).ToArray();
    }
}

/// <summary>
/// Windows reports an ICMP port-unreachable from a dead node as WSAECONNRESET on the next UDP receive, which can stop
/// MonoTorrent's receive loop. Turning off SIO_UDP_CONNRESET is the standard fix (libtorrent does the same).
/// </summary>
sealed class WindowsSafeDhtListener(IPEndPoint endpoint) : MonoTorrent.Connections.Dht.DhtListener(endpoint)
{
    protected override void Start(CancellationToken token)
    {
        base.Start(token);
        if (!OperatingSystem.IsWindows()) return;
        // shortcut: reflection into the private UdpListener.Client; trial only, 3.3 owns its listener.
        var client = (UdpClient?)typeof(MonoTorrent.Connections.UdpListener)
            .GetProperty("Client", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(this);
        client?.Client.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        Diag.Count(client is null ? "dht listener: no client to patch" : "dht listener: connreset off");
    }
}
