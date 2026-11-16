using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;

namespace MediaMan.Torrents.Network;

/// <summary>
/// DHT bootstrap (ADR 0012 fix 4). MonoTorrent 3.0.2 falls back only to router.bittorrent.com, which often doesn't answer
/// from a VPN exit, and calls DHT ready only at 32 healthy nodes. This replaces that fallback with several routers and
/// seeds a thin node cache from them over sockets bound to the torrent path, the way libtorrent uses several routers plus
/// a saved cache.
/// </summary>
internal static class DhtBootstrap
{
    /// <summary>MonoTorrent's node cache file in <c>EngineSettings.CacheDirectory</c>; a test pins the name.</summary>
    public const string CacheFile = "dht_nodes.cache";

    /// <summary>MonoTorrent calls DHT ready at this many nodes; a cache with fewer is reseeded from the routers.</summary>
    public const int ReadyNodes = 32;

    public const int CompactNodeLength = 26; // 20-byte id, IPv4 address, port

    public static readonly (string Host, int Port)[] Routers =
        [("dht.transmissionbt.com", 6881), ("dht.libtorrent.org", 25401), ("router.bittorrent.com", 6881), ("router.utorrent.com", 6881)];

    /// <summary>
    /// Points MonoTorrent's fallback at our routers and seeds <paramref name="cacheDirectory"/> when its cache is thin.
    /// Network failures only cost the seeding: DHT then starts from the cache, plus MonoTorrent's stock fallback in opt-out
    /// mode; in Interface mode it has no fallback. A name that can't be looked up over the path is skipped, never sent to
    /// the OS resolver (SPEC §7.8).
    /// </summary>
    public static async Task PrepareAsync(IPAddress bind, PathResolver names, string cacheDirectory, ConnectionAudit audit, CancellationToken ct)
    {
        // Before any lookup: with no fallback set, MonoTorrent looks up router.bittorrent.com through the OS resolver itself.
        // That's fine in opt-out mode (so restore it, undoing an earlier Interface-mode start); elsewhere clear it. A broken
        // patch throws and stops the engine start rather than let that lookup leave outside the path.
        UseAsFallback(names.UsesOsResolver ? null : []);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20)); // never hold up the engine start for long
        try
        {
            var routers = await ResolveAsync(names, timeout.Token);
            if (routers.Count == 0)
            {
                return;
            }

            UseAsFallback(routers);

            var cache = Path.Combine(cacheDirectory, CacheFile);
            if (File.Exists(cache) && new FileInfo(cache).Length >= ReadyNodes * CompactNodeLength)
            {
                return;
            }

            var nodes = await FetchNodesAsync(bind, routers, audit, TimeSpan.FromSeconds(4), timeout.Token);
            if (nodes.Length > 0)
            {
                Directory.CreateDirectory(cacheDirectory);
                await File.WriteAllBytesAsync(cache, nodes, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        catch (Exception e) when (e is SocketException or IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The routers that resolve, in list order; one that doesn't is skipped.</summary>
    public static async Task<List<IPEndPoint>> ResolveAsync(PathResolver names, CancellationToken ct)
    {
        var routers = new List<IPEndPoint>();
        foreach (var (host, port) in Routers)
        {
            try
            {
                var addresses = await names.ResolveAsync(host, ct);
                if (addresses.Length > 0)
                {
                    routers.Add(new IPEndPoint(addresses[0], port));
                }
            }
            catch (Exception e) when (e is SocketException or IOException)
            {
            }
        }

        return routers;
    }

    /// <summary>
    /// Replaces MonoTorrent's single fallback router with <paramref name="routers"/>; null restores its stock lookup.
    /// shortcut: reflection into MonoTorrent 3.0.2 internals (InitialiseTask.BootstrapNodes), pinned by
    /// DhtBootstrapTests; drop it once MonoTorrent takes a configurable router list upstream.
    /// </summary>
    public static void UseAsFallback(IReadOnlyList<IPEndPoint>? routers)
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var asm = typeof(MonoTorrent.Dht.DhtEngine).Assembly;
        var nodeType = asm.GetType("MonoTorrent.Dht.Node");
        var idType = asm.GetType("MonoTorrent.Dht.NodeId");
        var newId = idType?.GetMethod("Create", Any, []);
        var ctor = idType is null ? null : nodeType?.GetConstructor(Any, [idType, typeof(IPEndPoint)]);
        var property = asm.GetType("MonoTorrent.Dht.Tasks.InitialiseTask")?.GetProperty("BootstrapNodes", Any);
        if (nodeType is null || newId is null || ctor is null || property?.SetMethod is null || !property.SetMethod.IsStatic)
        {
            throw new InvalidOperationException(
                "MonoTorrent's DHT internals changed, so the router patch (built for MonoTorrent 3.0.2) can't apply. Update DhtBootstrap.UseAsFallback for this MonoTorrent version.");
        }

        if (routers is null)
        {
            property.SetValue(null, null);
            return;
        }

        var nodes = Array.CreateInstance(nodeType, routers.Count);
        for (var i = 0; i < routers.Count; i++)
        {
            nodes.SetValue(ctor.Invoke([newId.Invoke(null, null), routers[i]]), i);
        }

        property.SetValue(null, nodes);
    }

    /// <summary>The endpoints MonoTorrent falls back to now, or null for its stock lookup; for tests.</summary>
    public static IReadOnlyList<IPEndPoint>? CurrentFallback()
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var asm = typeof(MonoTorrent.Dht.DhtEngine).Assembly;
        if (asm.GetType("MonoTorrent.Dht.Tasks.InitialiseTask", throwOnError: true)!.GetProperty("BootstrapNodes", Any)!.GetValue(null) is not Array nodes)
        {
            return null;
        }

        var endPoint = asm.GetType("MonoTorrent.Dht.Node", throwOnError: true)!.GetProperty("EndPoint", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
        return [.. nodes.Cast<object>().Select(n => (IPEndPoint)endPoint.GetValue(n)!)];
    }

    /// <summary>
    /// Asks the routers for nodes, then asks the nodes they named, so the engine starts with a table that isn't thin.
    /// Every socket is bound to <paramref name="bind"/> (the torrent path). Returns distinct compact nodes.
    /// </summary>
    public static async Task<byte[]> FetchNodesAsync(IPAddress bind, IReadOnlyList<IPEndPoint> routers, ConnectionAudit audit, TimeSpan wait, CancellationToken ct)
    {
        var first = await QueryAllAsync(bind, routers, audit, wait, ct);
        var named = first.Take(ReadyNodes)
            .Select(n => new IPEndPoint(new IPAddress(n.AsSpan(20, 4)), BinaryPrimitives.ReadUInt16BigEndian(n.AsSpan(24))))
            .Distinct()
            .ToList();
        var second = await QueryAllAsync(bind, named, audit, wait, ct);
        return [.. first.Concat(second).DistinctBy(Convert.ToHexString).SelectMany(n => n)];
    }

    private static async Task<List<byte[]>> QueryAllAsync(IPAddress bind, IReadOnlyList<IPEndPoint> targets, ConnectionAudit audit, TimeSpan wait, CancellationToken ct)
    {
        var target = new byte[20];
        Random.Shared.NextBytes(target);
        byte[] query = [.. "d1:ad2:id20:"u8, .. target, .. "6:target20:"u8, .. target, .. "e1:q9:find_node1:t2:mm1:y1:qe"u8];
        var replies = await Task.WhenAll(targets.Select(async endPoint =>
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(bind, 0));
                audit.Count(ConnectionAudit.DhtBootstrap);
                await udp.SendAsync(query, endPoint, ct);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(wait);
                return CompactNodes((await udp.ReceiveAsync(timeout.Token)).Buffer);
            }
            catch (SocketException)
            {
                return [];
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return [];
            }
        }));
        return [.. replies.SelectMany(r => r.Chunk(CompactNodeLength))];
    }

    /// <summary>The value of the "nodes" key in a KRPC reply, cut to whole 26-byte nodes; empty when it's missing or malformed.</summary>
    public static byte[] CompactNodes(byte[] reply)
    {
        var s = Encoding.Latin1.GetString(reply);
        var at = s.IndexOf("5:nodes", StringComparison.Ordinal);
        if (at < 0)
        {
            return [];
        }

        var colon = s.IndexOf(':', at + 7);
        if (colon < 0 || !int.TryParse(s.AsSpan(at + 7, colon - at - 7), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || length > reply.Length - colon - 1)
        {
            return [];
        }

        return reply.AsSpan(colon + 1, length - length % CompactNodeLength).ToArray();
    }
}
