using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using TorrentTrial;

// MonoTorrent trial harness (PLAN 3.1, ADR 0012). Uses the real network on purpose; never run it from tests.
//   run  --bind <ip> | --socks host:port[:user:pass]   --magnet <uri> | --torrent <file> [--minutes N] [--port P] [--dir D]
//   seed [--count 300] [--size-kb 1024] [--minutes 5]
//   ifaces
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
var opts = Args.Parse(args.Skip(1));
switch (args.FirstOrDefault())
{
    case "run": await RunAsync(opts, cts.Token); break;
    case "seed": await SeedAsync(opts, cts.Token); break;
    case "ifaces": ListInterfaces(); break;
    default: Console.WriteLine("usage: run --bind <ip>|--socks host:port[:user:pass] --magnet <uri>|--torrent <file> [--minutes N] | seed [--count N] | ifaces"); return 2;
}
return 0;

static void ListInterfaces()
{
    foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
    {
        var ips = n.GetIPProperties().UnicastAddresses.Select(a => a.Address.ToString());
        Console.WriteLine($"{n.OperationalStatus,-5} {n.NetworkInterfaceType,-18} {n.Name} ({n.Description}): {string.Join(", ", ips)}");
    }
}

static async Task RunAsync(Args o, CancellationToken ct)
{
    // --unbound: MonoTorrent defaults, no binding at all. Diagnostic only, to tell our wiring apart from MonoTorrent itself.
    var unbound = o.Get("unbound") is not null;
    var path = unbound ? new TrialPath(IPAddress.Any, null, 0, null, null) : o.Path();
    var port = o.Int("port", 46_881);
    var dir = o.Get("dir") ?? Path.Combine(Path.GetTempPath(), "mediaman-torrent-trial");
    Directory.CreateDirectory(dir);

    var settings = new EngineSettingsBuilder
    {
        AllowLocalPeerDiscovery = false, // multicast on every adapter
        // MonoTorrent defaults (8 half-open, RC4 first, 10 s) ramp up far slower than libtorrent; --stock keeps them.
        MaximumHalfOpenConnections = o.Get("stock") is null ? 32 : 8,
        ConnectionTimeout = TimeSpan.FromSeconds(o.Get("stock") is null ? 5 : 10),
        AllowedEncryption = o.Get("stock") is null ? [EncryptionType.PlainText, EncryptionType.RC4Header, EncryptionType.RC4Full] : [EncryptionType.RC4Header, EncryptionType.RC4Full, EncryptionType.PlainText],
        AllowPortForwarding = false, // UPnP/NAT-PMP talks to the LAN router
        AutoSaveLoadFastResume = false,
        AutoSaveLoadDhtCache = !path.IsSocks && o.Get("default-dht") is null, // loads the nodes seeded below
        CacheDirectory = Path.Combine(dir, ".cache"),
        ListenEndPoints = path.IsSocks ? new() : new() { ["ipv4"] = new IPEndPoint(path.Bind!, port) },
        // Trackers reject an announce without a port; over SOCKS5 nothing listens, so report one anyway.
        ReportedListenEndPoints = path.IsSocks ? new() { ["ipv4"] = new IPEndPoint(IPAddress.Any, port) } : new(),
        DhtEndPoint = path.IsSocks ? null : new IPEndPoint(path.Bind!, port), // no DHT over SOCKS5 (needs UDP ASSOCIATE)
    }.ToSettings();
    if (settings.AutoSaveLoadDhtCache)
    {
        var nodes = await DhtBootstrap.FetchNodesAsync(path.Bind!, ct);
        Directory.CreateDirectory(settings.CacheDirectory);
        await File.WriteAllBytesAsync(Path.Combine(settings.CacheDirectory, "dht_nodes.cache"), nodes, ct);
        Console.WriteLine($"dht bootstrap: {nodes.Length / 26} nodes ({Diag.Summary()})");
    }
    using var engine = new ClientEngine(settings, unbound ? Factories.Default : PathFactories.Create(path, port));
    var manager = o.Get("torrent") is { } file
        ? await engine.AddAsync(file, dir)
        : await engine.AddAsync(MagnetLink.Parse(o.Get("magnet") ?? throw new ArgumentException("--magnet or --torrent is required")), dir);
    manager.TrackerManager.AnnounceComplete += (_, e) => Console.WriteLine($"  tracker {e.Tracker.Uri.Host}: {(e.Successful ? "ok" : "failed")}, {e.Peers.Values.Sum(p => p.Count)} peers{(e.Tracker.FailureMessage is { Length: > 0 } m ? " (" + m + ")" : "")}");
    manager.PeersFound += (_, e) => Diag.Count($"peers found via {e.GetType().Name.Replace("PeersAdded", "")}", e.NewPeers);
    manager.ConnectionAttemptFailed += (_, e) => Diag.Count("connect failed: " + e.Reason);
    manager.PeerConnected += (_, _) => Diag.Count("peer connected");
    manager.PeerDisconnected += (_, _) => Diag.Count("peer disconnected");
    var started = Stopwatch.StartNew();
    await manager.StartAsync();
    Console.WriteLine($"engine {path}, listening {(path.IsSocks ? "nowhere" : $"{path.Bind}:{port}")}, saving to {dir}");

    TimeSpan? metadataAt = null, firstByteAt = null;
    long peak = 0, lastBytes = 0;
    var leaks = 0;
    var dhtWasReady = false;
    var lastKick = TimeSpan.Zero;
    var minutes = o.Int("minutes", 10);
    try
    {
        while (!ct.IsCancellationRequested && started.Elapsed < TimeSpan.FromMinutes(minutes))
        {
            await Task.Delay(2000, ct);
            // r = force reannounce (trackers and DHT), like qBittorrent's menu item
            while (!Console.IsInputRedirected && Console.KeyAvailable)
                if (Console.ReadKey(intercept: true).Key == ConsoleKey.R)
                {
                    Console.WriteLine("  reannouncing");
                    _ = manager.TrackerManager.AnnounceAsync(ct);
                    _ = manager.DhtAnnounceAsync();
                }
            // The torrent's first DHT lookup is skipped while DHT is still starting and the next is minutes away.
            // Also repeat it every 15 s while metadata is missing: one lookup on a young table often finds nobody.
            var dhtReady = engine.Dht.State == MonoTorrent.Dht.DhtState.Ready;
            if (dhtReady && (!dhtWasReady || (!manager.HasMetadata && (int)started.Elapsed.TotalSeconds % 15 < 2)))
                _ = manager.DhtAnnounceAsync();
            dhtWasReady |= dhtReady;
            // Watchdog: MonoTorrent can sit on connected peers without ever finishing the metadata exchange.
            if (!manager.HasMetadata && started.Elapsed - lastKick > TimeSpan.FromSeconds(20) && manager.OpenConnections >= 5)
            {
                lastKick = started.Elapsed;
                Diag.Count("metadata watchdog restart");
                await manager.StopAsync();
                await manager.StartAsync();
            }
            if (manager.HasMetadata && metadataAt is null) metadataAt = started.Elapsed;
            var bytes = manager.Monitor.DataBytesReceived;
            if (bytes > 0 && firstByteAt is null) firstByteAt = started.Elapsed;
            peak = Math.Max(peak, (bytes - lastBytes) / 2);
            lastBytes = bytes;

            var peers = (await manager.GetPeersAsync()).Where(p => p.IsConnected).Select(p => p.Uri).ToList();
            var found = unbound ? [] : Audit.Check(path, port, peers);
            leaks += found.Count;
            Console.WriteLine($"{started.Elapsed:mm\\:ss} {manager.State,-12} {manager.Progress,5:F1}%  down {Rate(manager.Monitor.DownloadRate)}  up {Rate(manager.Monitor.UploadRate)}  peers {peers.Count,3}  dht {engine.Dht.State}  {(found.Count == 0 ? "audit ok" : "LEAK")}");
            foreach (var f in found) Console.WriteLine("  LEAK " + f);
            if ((int)started.Elapsed.TotalSeconds % 10 < 2) Console.WriteLine($"  available {manager.Peers.Available}, dht nodes {engine.Dht.NodeCount}, {Diag.Summary()}");
            if (manager.Complete) break;
        }
    }
    catch (OperationCanceledException) { }

    var active = firstByteAt is null ? TimeSpan.Zero : started.Elapsed - firstByteAt.Value;
    Console.WriteLine();
    Console.WriteLine($"metadata after   {metadataAt?.ToString(@"mm\:ss") ?? "never"}");
    Console.WriteLine($"downloaded       {lastBytes / 1_048_576.0:F1} MiB in {active:mm\\:ss} from first byte");
    Console.WriteLine($"average / peak   {Rate(active.TotalSeconds > 0 ? (long)(lastBytes / active.TotalSeconds) : 0)} / {Rate(peak)}");
    Console.WriteLine($"leak findings    {leaks}");
    await manager.StopAsync();
}

static async Task SeedAsync(Args o, CancellationToken ct)
{
    var count = o.Int("count", 300);
    var sizeKb = o.Int("size-kb", 1024);
    var dir = Path.Combine(Path.GetTempPath(), "mediaman-seed-trial");
    var data = Path.Combine(dir, "data");
    Directory.CreateDirectory(data);

    var torrents = new List<Torrent>();
    var creator = new TorrentCreator();
    for (var i = 0; i < count; i++)
    {
        var file = Path.Combine(data, $"file{i:D4}.bin");
        if (!File.Exists(file))
        {
            var bytes = new byte[sizeKb * 1024];
            new Random(i).NextBytes(bytes);
            await File.WriteAllBytesAsync(file, bytes, ct);
        }
        torrents.Add(Torrent.Load(await creator.CreateAsync(new TorrentFileSource(file), ct)));
    }

    var settings = new EngineSettingsBuilder
    {
        AllowLocalPeerDiscovery = false,
        AllowPortForwarding = false,
        AutoSaveLoadFastResume = false,
        CacheDirectory = Path.Combine(dir, ".cache"),
        ListenEndPoints = new() { ["ipv4"] = new IPEndPoint(IPAddress.Loopback, 46_999) },
        DhtEndPoint = null,
    }.ToSettings();
    using var engine = new ClientEngine(settings);
    var proc = Process.GetCurrentProcess();
    var sw = Stopwatch.StartNew();
    foreach (var t in torrents)
        await (await engine.AddAsync(t, data)).StartAsync();
    while (!ct.IsCancellationRequested && engine.Torrents.Any(m => m.State != TorrentState.Seeding))
        await Task.Delay(250, ct);
    Console.WriteLine($"{count} torrents of {sizeKb} KiB checked and seeding after {sw.Elapsed:mm\\:ss\\.f}");

    var minutes = o.Int("minutes", 5);
    var until = DateTime.UtcNow.AddMinutes(minutes);
    var lastCpu = proc.TotalProcessorTime;
    var lastWall = Stopwatch.GetTimestamp();
    try
    {
        while (!ct.IsCancellationRequested && DateTime.UtcNow < until)
        {
            await Task.Delay(10_000, ct);
            proc.Refresh();
            var cpu = proc.TotalProcessorTime;
            var wall = Stopwatch.GetElapsedTime(lastWall);
            var pct = (cpu - lastCpu).TotalMilliseconds / wall.TotalMilliseconds * 100;
            (lastCpu, lastWall) = (cpu, Stopwatch.GetTimestamp());
            Console.WriteLine($"cpu {pct,5:F2}% of one core  working set {proc.WorkingSet64 / 1_048_576} MiB  private {proc.PrivateMemorySize64 / 1_048_576} MiB  managed {GC.GetTotalMemory(false) / 1_048_576} MiB  seeding {engine.Torrents.Count(m => m.State == TorrentState.Seeding)}");
        }
    }
    catch (OperationCanceledException) { }
    await engine.StopAllAsync();
}

static string Rate(long bytesPerSecond) => $"{bytesPerSecond / 1_048_576.0,6:F2} MiB/s";

/// <summary>Finds sockets that left the trial path, from the OS connection and listener tables.</summary>
static class Audit
{
    public static List<string> Check(TrialPath path, int port, IReadOnlyList<Uri> peers)
    {
        var found = new List<string>();
        var peerEps = peers.Select(p => p.Host.Trim('[', ']') + ":" + p.Port).ToHashSet();
        var props = IPGlobalProperties.GetIPGlobalProperties();
        foreach (var c in props.GetActiveTcpConnections())
        {
            var remote = c.RemoteEndPoint.Address.ToString() + ":" + c.RemoteEndPoint.Port;
            if (!peerEps.Contains(remote)) continue;
            if (path.IsSocks || !c.LocalEndPoint.Address.Equals(path.Bind))
                found.Add($"tcp {c.LocalEndPoint} -> {c.RemoteEndPoint} ({c.State}) is a peer connection off the path");
        }
        if (path.IsSocks) return found;
        foreach (var l in props.GetActiveTcpListeners().Concat(props.GetActiveUdpListeners()))
            if (l.Port == port && !l.Address.Equals(path.Bind))
                found.Add($"listener {l} is on port {port} but not on {path.Bind}");
        return found;
    }
}

sealed class Args(Dictionary<string, string> values)
{
    public static Args Parse(IEnumerable<string> args)
    {
        var d = new Dictionary<string, string>();
        string? key = null;
        foreach (var a in args)
            if (a.StartsWith("--", StringComparison.Ordinal)) d[key = a[2..]] = "";
            else if (key is not null) d[key] = a;
        return new Args(d);
    }

    public string? Get(string k) => values.TryGetValue(k, out var v) ? v : null;

    public int Int(string k, int fallback) => Get(k) is { } v ? int.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : fallback;

    public TrialPath Path()
    {
        if (Get("socks") is { } s)
        {
            var p = s.Split(':', 4);
            return new TrialPath(null, p[0], int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture), p.ElementAtOrDefault(2), p.ElementAtOrDefault(3));
        }
        return new TrialPath(IPAddress.Parse(Get("bind") ?? throw new ArgumentException("--bind <ip> or --socks host:port is required")), null, 0, null, null);
    }
}
