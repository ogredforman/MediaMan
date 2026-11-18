using System.Net;
using System.Net.Sockets;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Torrents.Network;

namespace MediaMan.Torrents.Tests;

/// <summary>Tracker and DHT router names are looked up over the torrent path, never outside it (SPEC §7.8), against <see cref="FakeDnsServer"/>.</summary>
public sealed class PathResolverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PathResolver Over(params IPEndPoint[] servers) =>
        new(new TorrentNetworkConfig(VpnMode.Interface, Swarm.Leecher, null, servers), new ConnectionAudit());

    [Fact]
    public async Task A_name_is_looked_up_from_the_bound_address_at_the_vpn_dns_server()
    {
        Swarm.SkipUnlessLoopbackAddresses();
        using var dns = new FakeDnsServer().Answer("tracker.test", IPAddress.Parse("192.0.2.7"), IPAddress.Parse("192.0.2.8"));

        var addresses = await Over(dns.EndPoint).ResolveAsync("tracker.test", Ct);

        addresses.Should().Equal(IPAddress.Parse("192.0.2.7"), IPAddress.Parse("192.0.2.8"));
        dns.Queries.Should().Equal((Swarm.Leecher, "tracker.test"));
    }

    [Fact]
    public async Task An_aaaa_lookup_returns_only_the_ipv6_addresses_and_is_still_sent_from_the_bound_address()
    {
        Swarm.SkipUnlessLoopbackAddresses();
        using var dns = new FakeDnsServer().Answer("tracker.test", IPAddress.Parse("192.0.2.7"), IPAddress.Parse("2001:db8::7"));

        (await Over(dns.EndPoint).ResolveAsync("tracker.test", Ct, AddressFamily.InterNetworkV6)).Should().Equal(IPAddress.Parse("2001:db8::7"));
        (await Over(dns.EndPoint).ResolveAsync("tracker.test", Ct)).Should().Equal(IPAddress.Parse("192.0.2.7"));
        dns.Queries.Should().OnlyContain(q => q.From.Equals(Swarm.Leecher));
    }

    [Fact]
    public async Task A_cname_chain_behind_a_compression_pointer_resolves_to_the_target_addresses()
    {
        Swarm.SkipUnlessLoopbackAddresses();
        using var dns = new FakeDnsServer().Alias("tracker.test", "cdn.example.test").Answer("cdn.example.test", IPAddress.Parse("192.0.2.9"));

        (await Over(dns.EndPoint).ResolveAsync("tracker.test", Ct)).Should().Equal(IPAddress.Parse("192.0.2.9"));
    }

    [Fact]
    public async Task A_name_that_does_not_exist_resolves_to_nothing()
    {
        Swarm.SkipUnlessLoopbackAddresses();
        using var dns = new FakeDnsServer();

        (await Over(dns.EndPoint).ResolveAsync("missing.test", Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_silent_server_is_tried_twice_then_the_next_one_answers()
    {
        Swarm.SkipUnlessLoopbackAddresses();
        using var silent = new FakeDnsServer { Silent = true };
        using var dns = new FakeDnsServer().Answer("tracker.test", IPAddress.Parse("192.0.2.7"));

        (await Over(silent.EndPoint, dns.EndPoint).ResolveAsync("tracker.test", Ct)).Should().Equal(IPAddress.Parse("192.0.2.7"));
        silent.Queries.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_ip_literal_needs_no_lookup()
    {
        using var dns = new FakeDnsServer();

        (await Over(dns.EndPoint).ResolveAsync("[::1]", Ct, AddressFamily.InterNetworkV6)).Should().Equal(IPAddress.IPv6Loopback);
        (await Over(dns.EndPoint).ResolveAsync("[::1]", Ct)).Should().BeEmpty("an IPv6 literal has no IPv4 address");
        (await Over(dns.EndPoint).ResolveAsync("192.0.2.7", Ct)).Should().Equal(IPAddress.Parse("192.0.2.7"));
        dns.Queries.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_a_vpn_dns_server_nothing_is_looked_up_and_the_error_says_what_to_do()
    {
        var resolver = new PathResolver(new TorrentNetworkConfig(VpnMode.Interface, Swarm.Leecher, null), new ConnectionAudit());

        var lookup = () => resolver.ResolveAsync("tracker.test", Ct);

        (await lookup.Should().ThrowAsync<IOException>()).WithMessage("*no DNS server of its own*Turn on your VPN app's DNS option*");
    }

    [Fact]
    public async Task An_all_digit_name_is_looked_up_not_taken_as_an_address()
    {
        var resolver = new PathResolver(new TorrentNetworkConfig(VpnMode.Interface, Swarm.Leecher, null), new ConnectionAudit());

        var lookup = () => resolver.ResolveAsync("123", Ct);

        await lookup.Should().ThrowAsync<IOException>("IPAddress.TryParse alone reads 123 as 0.0.0.123");
    }

    [Fact]
    public void A_malformed_answer_is_an_error_not_a_crash()
    {
        var query = PathResolver.Query("tracker.test", 7);
        byte[] truncated = [.. query[..12], .. query[12..^4]];
        truncated[2] = 0x81;
        truncated[7] = 1; // claims an answer it doesn't carry

        var parse = () => PathResolver.Parse(truncated, 7);

        parse.Should().Throw<IOException>();
        PathResolver.Parse(query, 8).Should().BeNull("another query's id isn't our answer");
    }
}
