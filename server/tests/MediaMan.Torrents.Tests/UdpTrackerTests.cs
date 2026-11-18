using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Torrents.Network;
using MonoTorrent;
using MonoTorrent.Trackers;

namespace MediaMan.Torrents.Tests;

/// <summary>An IPv6-only UDP tracker is reached from the VPN adapter's IPv6 address, never without one (SPEC §7.8, BEP 15).</summary>
public sealed class UdpTrackerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<AnnounceResponse> AnnounceAsync(TorrentNetworkConfig net, ConnectionAudit audit, int trackerPort, int listenPort)
    {
        var tracker = new BoundUdpTrackerConnection(new Uri($"udp://tracker6.test:{trackerPort}"), net, listenPort, new PathResolver(net, audit), audit);
        var request = new AnnounceRequest(0, 0, 100, MonoTorrent.TorrentEvent.Started, InfoHashes.FromV1(new InfoHash(new byte[20])), false, new byte[20], _ => (null, listenPort), false);
        return await tracker.AnnounceAsync(request, Ct);
    }

    private static void SkipUnlessIpv6Loopback()
    {
        Swarm.SkipUnlessLoopbackAddresses();
        try
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        }
        catch (SocketException)
        {
            Assert.Skip("IPv6 loopback can't be bound on this machine.");
        }
    }

    [Fact]
    public async Task An_ipv6_only_tracker_is_announced_to_from_the_vpn_ipv6_address_and_answers_with_18_byte_peers()
    {
        SkipUnlessIpv6Loopback();
        var announcers = new ConcurrentQueue<IPAddress>();
        using var tracker = new Bep15Tracker(announcers, IPAddress.IPv6Loopback);
        using var dns = new FakeDnsServer().Answer("tracker6.test", IPAddress.IPv6Loopback);
        var net = new TorrentNetworkConfig(VpnMode.Interface, Swarm.Leecher, null, [dns.EndPoint], IPAddress.IPv6Loopback);
        var audit = new ConnectionAudit();

        (await AnnounceAsync(net, audit, tracker.Port, 6881)).State.Should().Be(TrackerState.Ok);
        var second = await AnnounceAsync(net, audit, tracker.Port, 6882);

        second.State.Should().Be(TrackerState.Ok);
        second.Peers.Values.Single().Select(p => p.ConnectionUri).Should().Equal(new Uri("ipv6://[::1]:6881"));
        announcers.Should().HaveCount(2).And.OnlyContain(a => a.Equals(IPAddress.IPv6Loopback));
        dns.Queries.Should().HaveCount(4, "an A then an AAAA lookup per announce").And.OnlyContain(q => q.From.Equals(Swarm.Leecher));
    }

    [Fact]
    public async Task When_the_a_lookup_times_out_the_aaaa_lookup_still_reaches_an_ipv6_only_tracker()
    {
        SkipUnlessIpv6Loopback();
        var announcers = new ConcurrentQueue<IPAddress>();
        using var tracker = new Bep15Tracker(announcers, IPAddress.IPv6Loopback);
        using var dns = new FakeDnsServer { SilentFor = AddressFamily.InterNetwork }.Answer("tracker6.test", IPAddress.IPv6Loopback);
        var net = new TorrentNetworkConfig(VpnMode.Interface, Swarm.Leecher, null, [dns.EndPoint], IPAddress.IPv6Loopback);

        var response = await AnnounceAsync(net, new ConnectionAudit(), tracker.Port, 6881);

        response.State.Should().Be(TrackerState.Ok);
        announcers.Should().ContainSingle().Which.Should().Be(IPAddress.IPv6Loopback);
    }

    [Fact]
    public async Task Without_an_ipv6_address_on_the_vpn_adapter_an_ipv6_only_tracker_is_never_contacted()
    {
        SkipUnlessIpv6Loopback();
        var announcers = new ConcurrentQueue<IPAddress>();
        using var tracker = new Bep15Tracker(announcers, IPAddress.IPv6Loopback);
        using var dns = new FakeDnsServer().Answer("tracker6.test", IPAddress.IPv6Loopback);
        var net = new TorrentNetworkConfig(VpnMode.Interface, Swarm.Leecher, null, [dns.EndPoint]);
        var audit = new ConnectionAudit();

        var response = await AnnounceAsync(net, audit, tracker.Port, 6881);

        response.State.Should().Be(TrackerState.Offline);
        response.FailureMessage.Should().Contain("IPv6 address on the VPN adapter");
        announcers.Should().BeEmpty();
        dns.Queries.Should().ContainSingle("only the A lookup is made");
        audit[ConnectionAudit.UdpTracker].Should().Be(0);
    }
}
