using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Torrents.Network;
using MonoTorrent.Client;

namespace MediaMan.Torrents.Tests;

/// <summary>
/// The DHT bootstrap (ADR 0012 fix 4) without the network: the pinned MonoTorrent patch still applies, and node fetching
/// works against a fake router on loopback.
/// </summary>
public sealed class DhtBootstrapTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_router_patch_applies_to_the_installed_MonoTorrent()
    {
        IPEndPoint[] routers = [new(IPAddress.Parse("192.0.2.1"), 6881), new(IPAddress.Parse("192.0.2.2"), 25401)];

        DhtBootstrap.UseAsFallback(routers);

        DhtBootstrap.CurrentFallback().Should().Equal(routers);

        DhtBootstrap.UseAsFallback(null);

        DhtBootstrap.CurrentFallback().Should().BeNull("null puts back MonoTorrent's stock lookup, which opt-out mode keeps");
    }

    [Fact]
    public async Task Without_a_vpn_dns_server_the_routers_are_never_looked_up_and_MonoTorrent_gets_no_fallback_to_look_up_itself()
    {
        DhtBootstrap.UseAsFallback([new(IPAddress.Parse("192.0.2.1"), 6881)]);
        var audit = new ConnectionAudit();
        var cache = Path.Combine(Path.GetTempPath(), "mediaman-dht-" + Guid.NewGuid().ToString("N"));
        var names = new PathResolver(new TorrentNetworkConfig(VpnMode.Interface, IPAddress.Loopback, null), audit);

        await DhtBootstrap.PrepareAsync(IPAddress.Loopback, names, cache, audit, Ct);

        DhtBootstrap.CurrentFallback().Should().BeEmpty("an empty list stops MonoTorrent resolving router.bittorrent.com through the OS");
        audit[ConnectionAudit.Dns].Should().Be(0);
        audit[ConnectionAudit.DhtBootstrap].Should().Be(0);
        Directory.Exists(cache).Should().BeFalse();
    }

    [Fact]
    public void MonoTorrent_still_keeps_its_node_cache_in_the_file_we_seed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mediaman-dht-cache");
        var settings = new EngineSettingsBuilder { CacheDirectory = dir }.ToSettings();
        var method = typeof(EngineSettings).GetMethod("GetDhtNodeCacheFilePath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        method.Should().NotBeNull("the cache seeding writes MonoTorrent's node cache file by name");
        Path.GetFullPath((string)method!.Invoke(settings, null)!).Should().Be(Path.GetFullPath(Path.Combine(dir, DhtBootstrap.CacheFile)));
    }

    [Fact]
    public void Compact_nodes_are_read_from_a_reply_and_malformed_ones_are_ignored()
    {
        var node = Node(1, new IPEndPoint(IPAddress.Loopback, 6881));

        DhtBootstrap.CompactNodes(Reply([node, node[..10]])).Should().Equal(node);
        DhtBootstrap.CompactNodes(Encoding.ASCII.GetBytes("d1:rd2:id20:aaaaaaaaaaaaaaaaaaaae1:y1:re")).Should().BeEmpty();
        DhtBootstrap.CompactNodes(Encoding.ASCII.GetBytes("d1:rd5:nodes999:abce")).Should().BeEmpty();
    }

    [Fact]
    public async Task Fetches_nodes_from_the_routers_and_the_nodes_they_name_over_the_bound_address()
    {
        using var router = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var self = (IPEndPoint)router.Client.LocalEndPoint!;
        var senders = new List<IPEndPoint>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var query = await router.ReceiveAsync(stop.Token);
                    lock (senders)
                    {
                        senders.Add(query.RemoteEndPoint);
                    }

                    await router.SendAsync(Reply([Node(1, self), Node(2, self)]), query.RemoteEndPoint, stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, Ct);
        var audit = new ConnectionAudit();

        var nodes = await DhtBootstrap.FetchNodesAsync(IPAddress.Loopback, [self, new IPEndPoint(IPAddress.Loopback, 9)], audit, TimeSpan.FromSeconds(1), Ct);
        await stop.CancelAsync();
        await serving;

        nodes.Should().Equal([.. Node(1, self), .. Node(2, self)]);
        audit[ConnectionAudit.DhtBootstrap].Should().Be(3); // two routers, then the one endpoint they named
        senders.Should().HaveCount(2).And.OnlyContain(s => s.Address.Equals(IPAddress.Loopback));
    }

    private static byte[] Node(byte id, IPEndPoint at) =>
        [.. Enumerable.Repeat(id, 20), .. at.Address.GetAddressBytes(), (byte)(at.Port >> 8), (byte)at.Port];

    private static byte[] Reply(byte[][] nodes)
    {
        var all = nodes.SelectMany(n => n).ToArray();
        return [.. "d1:rd2:id20:aaaaaaaaaaaaaaaaaaaa5:nodes"u8, .. Encoding.ASCII.GetBytes($"{all.Length}:"), .. all, .. "ee1:t2:mm1:y1:re"u8];
    }
}
