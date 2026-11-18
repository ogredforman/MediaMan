using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Fakes;
using MonoTorrent;
using MonoTorrent.Connections.TrackerServer;
using MonoTorrent.TrackerServer;
using InfoHash = MediaMan.Core.InfoHash;
using TorrentFile = MediaMan.Core.Modules.TorrentFile;

namespace MediaMan.Torrents.Tests;

/// <summary>
/// A swarm on loopback addresses: a MonoTorrent tracker on 127.0.0.1 and a seeder (our engine) bound to 127.0.0.4.
/// The engine under test binds to 127.0.0.2, or goes through a SOCKS5 relay whose outbound side is 127.0.0.3, so the tracker
/// and the seeder can tell a bypass (127.0.0.1) apart from traffic on the path. Tests skip where those addresses can't be
/// bound (macOS only has 127.0.0.1 by default).
/// </summary>
internal sealed class Swarm : IAsyncDisposable
{
    public static readonly IPAddress Leecher = IPAddress.Parse("127.0.0.2");
    public static readonly IPAddress ProxyOut = IPAddress.Parse("127.0.0.3");
    public static readonly IPAddress Seeder = IPAddress.Parse("127.0.0.4");

    private readonly ConcurrentQueue<IPAddress> _announcers = new();
    private readonly ConcurrentQueue<IPAddress> _seederPeers = new();
    private IDisposable? _tracker;
    private FakeDnsServer? _dns;

    private Swarm(string root) => Root = root;

    public string Root { get; }

    public string AnnounceUrl { get; private set; } = "";

    /// <summary>The DNS server that names the tracker when the swarm started with a tracker host; null otherwise.</summary>
    public FakeDnsServer? Dns => _dns;

    /// <summary>The Interface-mode path bound to <paramref name="bind"/>, with <see cref="Dns"/> as its VPN DNS server.</summary>
    public TorrentNetworkConfig PathFor(IPAddress bind) => new(VpnMode.Interface, bind, null, _dns is null ? null : [_dns.EndPoint]);

    public MonoTorrentEngine SeederEngine { get; private set; } = null!;

    public FakeClock SeederClock { get; } = new();

    public byte[] Torrent { get; private set; } = [];

    public string Name { get; private set; } = "";

    public InfoHash Hash { get; private set; }

    public string Magnet => $"magnet:?xt=urn:btih:{Hash.Hex}&dn={Name}&tr={Uri.EscapeDataString(AnnounceUrl)}";

    /// <summary>The addresses every tracker announce came from.</summary>
    public IReadOnlyCollection<IPAddress> Announcers => [.. _announcers];

    /// <summary>The addresses of every peer that connected to the seeder.</summary>
    public IReadOnlyCollection<IPAddress> SeederPeers => [.. _seederPeers];

    /// <summary>The contents of each file the seeder holds, by path relative to the torrent's folder.</summary>
    public Dictionary<string, byte[]> Files { get; } = [];

    /// <summary>Skips the test unless every loopback address the swarm uses can be bound.</summary>
    public static void SkipUnlessLoopbackAddresses()
    {
        foreach (var address in new[] { Leecher, ProxyOut, Seeder })
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(address, 0));
            }
            catch (SocketException)
            {
                Assert.Skip($"Loopback address {address} can't be bound on this machine.");
            }
        }
    }

    public static int FreeTcpPort(IPAddress address)
    {
        var listener = new TcpListener(address, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// Starts the tracker (HTTP, or UDP with <paramref name="udp"/>) and a seeder holding <paramref name="fileSizes"/>. With
    /// <paramref name="trackerHost"/> the announce URL names the tracker by that host, which <see cref="Dns"/> resolves.
    /// </summary>
    public static async Task<Swarm> StartAsync(string root, CancellationToken ct, bool udp = false, double? seedRatioLimit = null, string? trackerHost = null, params int[] fileSizes)
    {
        SkipUnlessLoopbackAddresses();
        var swarm = new Swarm(root);
        if (trackerHost is not null)
        {
            swarm._dns = new FakeDnsServer().Answer(trackerHost, IPAddress.Loopback);
        }

        var host = trackerHost ?? "127.0.0.1";
        if (udp)
        {
            // MonoTorrent's UDP tracker server swaps BEP 15's started and stopped event codes, so it can't serve a correct client.
            var tracker = new Bep15Tracker(swarm._announcers);
            swarm._tracker = tracker;
            swarm.AnnounceUrl = $"udp://{host}:{tracker.Port}";
        }
        else
        {
            var port = FreeTcpPort(IPAddress.Loopback);
            var listener = TrackerListenerFactory.CreateHttp(IPAddress.Loopback, port);
            var tracker = new TrackerServer { AllowUnregisteredTorrents = true };
            tracker.RegisterListener(listener);
            listener.Start();
            tracker.PeerAnnounced += (_, e) => swarm._announcers.Enqueue(e.Peer.ClientAddress.Address);
            swarm._tracker = new Disposables(listener.Stop, tracker.Dispose);
            swarm.AnnounceUrl = $"http://{host}:{port}/announce";
        }

        await swarm.SeedAsync(fileSizes.Length == 0 ? [256 * 1024, 256 * 1024] : fileSizes, seedRatioLimit, ct);
        return swarm;
    }

    /// <summary>An engine under test with its own state folder and port, not started.</summary>
    public MonoTorrentEngine NewEngine(string name, IClock? clock = null) => new(
        new MonoTorrentEngineOptions
        {
            StateDirectory = Path.Combine(Root, name, "state"),
            ListenPort = FreeTcpPort(Leecher),
            EnableDht = false,
        },
        clock ?? new FakeClock());

    public string SavePath(string name) => Path.Combine(Root, name, "downloads");

    public static async Task<TorrentStatus> WaitForAsync(ITorrentEngine engine, InfoHash hash, Func<TorrentStatus, bool> until, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            var status = engine.GetAll().Single(s => s.InfoHash == hash);
            if (until(status))
            {
                return status;
            }

            try
            {
                await Task.Delay(100, timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Torrent never got there; last status {status.State}, {status.Progress:P0}, {status.Peers} peers, error '{status.Error}'.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (SeederEngine is not null)
        {
            await SeederEngine.DisposeAsync();
        }

        _tracker?.Dispose();
        _dns?.Dispose();
    }

    private sealed class Disposables(params Action[] actions) : IDisposable
    {
        public void Dispose()
        {
            foreach (var action in actions)
            {
                action();
            }
        }
    }

    private async Task SeedAsync(int[] fileSizes, double? seedRatioLimit, CancellationToken ct)
    {
        Name = "Swarm.Test";
        var seedRoot = Path.Combine(Root, "seeder", "downloads");
        var folder = Path.Combine(seedRoot, Name);
        Directory.CreateDirectory(folder);
        for (var i = 0; i < fileSizes.Length; i++)
        {
            var bytes = new byte[fileSizes[i]];
            new Random(i).NextBytes(bytes);
            var name = $"file{i}.bin";
            await File.WriteAllBytesAsync(Path.Combine(folder, name), bytes, ct);
            Files[name] = bytes;
        }

        var creator = new TorrentCreator { Announce = AnnounceUrl, PieceLength = 16 * 1024 };
        Torrent = (await creator.CreateAsync(new TorrentFileSource(folder), ct)).Encode();
        SeederEngine = new MonoTorrentEngine(
            new MonoTorrentEngineOptions
            {
                StateDirectory = Path.Combine(Root, "seeder", "state"),
                ListenPort = FreeTcpPort(Seeder),
                EnableDht = false,
            },
            SeederClock);
        await SeederEngine.StartAsync(PathFor(Seeder), ct);
        var handle = await SeederEngine.AddAsync(
            new TorrentFile(Torrent), new AddOptions { SavePath = seedRoot, SeedRatioLimit = seedRatioLimit }, ct);
        Hash = handle.InfoHash;
        SeederEngine.Engine!.Torrents.Single().PeerConnected += (_, e) =>
            _seederPeers.Enqueue(IPAddress.Parse(e.Peer.Uri.Host.Trim('[', ']')));
        await WaitForAsync(SeederEngine, Hash, s => s.State == DownloadState.Seeding, ct);
    }
}

/// <summary>
/// A minimal SOCKS5 proxy (CONNECT, username and password) on 127.0.0.1 whose outbound connections leave from
/// <see cref="Swarm.ProxyOut"/>. It counts the connections it carried.
/// </summary>
internal sealed class Socks5Relay : IDisposable
{
    public const string User = "mediaman";
    public const string Password = "s3cret";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private int _connections;

    public Socks5Relay()
    {
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Connections => Volatile.Read(ref _connections);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptSocketAsync(_stop.Token);
                _ = RelayAsync(client);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task RelayAsync(Socket client)
    {
        using var _ = client;
        var ct = _stop.Token;
        try
        {
            var hello = await ReadAsync(client, 2, ct);
            var methods = await ReadAsync(client, hello[1], ct);
            if (!methods.Contains((byte)2))
            {
                await client.SendAsync(new byte[] { 5, 0xFF }, ct);
                return;
            }

            await client.SendAsync(new byte[] { 5, 2 }, ct);
            var version = await ReadAsync(client, 2, ct);
            var user = await ReadAsync(client, version[1], ct);
            var password = await ReadAsync(client, (await ReadAsync(client, 1, ct))[0], ct);
            var ok = System.Text.Encoding.UTF8.GetString(user) == User && System.Text.Encoding.UTF8.GetString(password) == Password;
            await client.SendAsync(new byte[] { 1, (byte)(ok ? 0 : 1) }, ct);
            if (!ok)
            {
                return;
            }

            var request = await ReadAsync(client, 4, ct);
            IPAddress address = request[3] switch
            {
                1 => new IPAddress(await ReadAsync(client, 4, ct)),
                4 => new IPAddress(await ReadAsync(client, 16, ct)),
                _ => (await Dns.GetHostAddressesAsync(
                    System.Text.Encoding.ASCII.GetString(await ReadAsync(client, (await ReadAsync(client, 1, ct))[0], ct)),
                    AddressFamily.InterNetwork, ct))[0],
            };
            var port = BinaryPrimitives.ReadUInt16BigEndian(await ReadAsync(client, 2, ct));
            using var upstream = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            upstream.Bind(new IPEndPoint(Swarm.ProxyOut, 0));
            try
            {
                await upstream.ConnectAsync(new IPEndPoint(address, port), ct);
            }
            catch (SocketException)
            {
                await client.SendAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
                return;
            }

            Interlocked.Increment(ref _connections);
            await client.SendAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
            await Task.WhenAny(PumpAsync(client, upstream, ct), PumpAsync(upstream, client, ct));
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
        {
        }
    }

    private static async Task PumpAsync(Socket from, Socket to, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await from.ReceiveAsync(buffer, ct)) > 0)
            {
                await to.SendAsync(buffer.AsMemory(0, read), ct);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private static async Task<byte[]> ReadAsync(Socket socket, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        for (var got = 0; got < count;)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(got), ct);
            if (read == 0)
            {
                throw new IOException("closed");
            }

            got += read;
        }

        return buffer;
    }
}

/// <summary>A minimal BEP 15 UDP tracker on 127.0.0.1 (or <c>bind</c>, such as ::1): answers connect and announce, records each announcer's address.</summary>
internal sealed class Bep15Tracker : IDisposable
{
    private readonly UdpClient _udp;
    private readonly ConcurrentQueue<IPAddress> _announcers;
    private readonly ConcurrentDictionary<IPEndPoint, bool> _peers = new();
    private readonly CancellationTokenSource _stop = new();

    public Bep15Tracker(ConcurrentQueue<IPAddress> announcers, IPAddress? bind = null)
    {
        _udp = new(new IPEndPoint(bind ?? IPAddress.Loopback, 0));
        _announcers = announcers;
        _ = ServeAsync();
    }

    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    public void Dispose()
    {
        _stop.Cancel();
        _udp.Dispose();
        _stop.Dispose();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                var received = await _udp.ReceiveAsync(_stop.Token);
                var request = received.Buffer;
                var action = request.Length >= 16 ? BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(8)) : -1;
                var transaction = request.AsSpan(12, 4).ToArray();
                if (action == 0)
                {
                    byte[] reply = [0, 0, 0, 0, .. transaction, 0, 0, 0, 0, 0, 0, 0, 42];
                    await _udp.SendAsync(reply, received.RemoteEndPoint, _stop.Token);
                }
                else if (action == 1 && request.Length >= 98)
                {
                    _announcers.Enqueue(received.RemoteEndPoint.Address);
                    var peer = new IPEndPoint(received.RemoteEndPoint.Address, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(96)));
                    var stopped = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(80)) == 3;
                    var others = _peers.Keys.Where(p => !p.Equals(peer) && p.AddressFamily == peer.AddressFamily).ToList();
                    var size = peer.Address.GetAddressBytes().Length + 2; // BEP 15: 6-byte IPv4 or 18-byte IPv6 peers
                    if (stopped)
                    {
                        _peers.TryRemove(peer, out _);
                    }
                    else
                    {
                        _peers[peer] = true;
                    }

                    var reply = new byte[20 + (size * others.Count)];
                    BinaryPrimitives.WriteInt32BigEndian(reply, 1);
                    transaction.CopyTo(reply.AsSpan(4));
                    BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(8), 60);
                    for (var i = 0; i < others.Count; i++)
                    {
                        others[i].Address.GetAddressBytes().CopyTo(reply.AsSpan(20 + (size * i)));
                        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(18 + (size * (i + 1))), (ushort)others[i].Port);
                    }

                    await _udp.SendAsync(reply, received.RemoteEndPoint, _stop.Token);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }
}
