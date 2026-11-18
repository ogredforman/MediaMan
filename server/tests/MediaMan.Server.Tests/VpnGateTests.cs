using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Fakes;
using MediaMan.Server.Events;
using MediaMan.Server.Tests.Conformance;
using MediaMan.Server.Torrents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaMan.Server.Tests;

/// <summary>
/// The VPN gate's kill switch and leak check (SPEC §7.8, §12), driven by <see cref="FakeClock"/> over the fake engine,
/// network interfaces and leak-check probe.
/// </summary>
public sealed class VpnGateTests : IAsyncLifetime
{
    private const string Vpn = "wg0";
    private static readonly IPAddress _vpnAddress = IPAddress.Parse("10.64.0.2");
    private static readonly IPAddress _vpnExit = IPAddress.Parse("185.65.135.1");
    private static readonly IPAddress _ispAddress = IPAddress.Parse("203.0.113.10");
    private static readonly JsonSerializerOptions _wire = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly FakeClock _clock = new();
    private readonly MediaManFactory _factory = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<EventEnvelope> _events = [];
    private VpnGate _gate = null!;
    private Task _listening = Task.CompletedTask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeTorrentEngine Engine => _factory.TorrentEngine;

    private FakeNetworkInterfaces Interfaces => _factory.NetworkInterfaces;

    private FakePublicIpProbe Probe => _factory.IpProbe;

    public ValueTask InitializeAsync()
    {
        var services = _factory.Services;
        var events = services.GetRequiredService<EventBroadcaster>();
        _gate = new VpnGate(Engine, Interfaces, Probe, services.GetRequiredService<IServiceScopeFactory>(), events, _clock, NullLogger<VpnGate>.Instance);
        var stream = events.Subscribe(_stop.Token);
        _listening = Task.Run(async () =>
        {
            await foreach (var e in stream)
            {
                lock (_events)
                {
                    _events.Add(e);
                }
            }
        });
        Interfaces.Set(Vpn, "WireGuard", _vpnAddress.ToString());
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _gate.Dispose();
        await _stop.CancelAsync();
        await _listening.ContinueWith(_ => { }, TaskScheduler.Default);
        _stop.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Without_a_vpn_path_or_an_opt_out_the_engine_never_starts()
    {
        await RunAsync(TimeSpan.FromMinutes(10));

        Engine.Started.Should().BeEmpty();
        Probe.TorrentPathConfigs.Should().BeEmpty();
        _gate.Current.State.Should().Be("unconfigured");
    }

    [Fact]
    public async Task The_opt_out_starts_the_engine_unbound_and_runs_no_checks()
    {
        await SetConfigAsync(new VpnConfig { Mode = VpnMode.NoneAccepted, LeakCheckIntervalSeconds = 60 });

        await RunAsync(TimeSpan.FromMinutes(10));

        Engine.Started.Should().Equal(new TorrentNetworkConfig(VpnMode.NoneAccepted, null, null));
        Engine.Calls.Should().Equal("ResumeAll");
        Probe.TorrentPathConfigs.Should().BeEmpty();
        _gate.Current.Should().Be(new VpnStatus("unprotected", Mode: "noneAccepted"));
    }

    [Fact]
    public async Task The_engine_starts_only_after_a_leak_check_passes_and_the_check_retries_every_minute()
    {
        Probe.TorrentPathFailure = new HttpRequestException("timed out");
        await SetInterfaceConfigAsync();

        await _gate.TickAsync(Ct);
        Engine.Started.Should().BeEmpty("the torrent path has not passed a leak check");
        _gate.Current.Should().Be(new VpnStatus("blocked", "probe", "interface"));

        Probe.TorrentPathFailure = null;
        await RunAsync(VpnGate.BlockedRetry - TimeSpan.FromSeconds(1));
        Engine.Started.Should().BeEmpty("a blocked path is checked again only after a minute");

        await RunAsync(TimeSpan.FromSeconds(1));
        Engine.Started.Should().Equal(new TorrentNetworkConfig(VpnMode.Interface, _vpnAddress, null));
        Engine.Calls.Should().Equal("ResumeAll");
        _gate.Current.Should().Be(new VpnStatus("healthy", Mode: "interface", CheckedAt: _clock.UtcNow));
    }

    [Fact]
    public async Task The_engine_gets_only_the_dns_servers_the_vpn_adapter_lists_alone()
    {
        IPAddress[] Ips(params string[] ips) => [.. ips.Select(IPAddress.Parse)];
        Interfaces.Set(new NetInterface(Vpn, "WireGuard", true, [_vpnAddress], DnsServers: Ips("10.64.0.1", "192.168.1.1", "127.0.0.53", "fe80::1", "10.64.0.1")));
        Interfaces.Set(new NetInterface("eth0", "Ethernet", true, [IPAddress.Parse("192.168.1.20")], DnsServers: Ips("192.168.1.1")));
        Interfaces.Set(new NetInterface("old", "Old adapter", false, [], DnsServers: Ips("10.64.0.1")));
        await SetInterfaceConfigAsync();

        await _gate.TickAsync(Ct);

        Engine.Started.Should().Equal(new TorrentNetworkConfig(VpnMode.Interface, _vpnAddress, null, [new IPEndPoint(IPAddress.Parse("10.64.0.1"), 53)]));
    }

    [Fact]
    public async Task The_engine_gets_the_vpn_adapters_routable_ipv6_address_but_never_its_link_local_one()
    {
        var ula = IPAddress.Parse("fc00:bbbb:bbbb:bb01::1");
        Interfaces.Set(new NetInterface(Vpn, "WireGuard", true, [IPAddress.Parse("fe80::5"), _vpnAddress, ula]));
        await SetInterfaceConfigAsync();

        await _gate.TickAsync(Ct);

        Engine.Started.Should().Equal(new TorrentNetworkConfig(VpnMode.Interface, _vpnAddress, null, BindAddressV6: ula));
    }

    [Fact]
    public async Task A_global_ipv6_address_on_the_vpn_adapter_wins_over_its_ula()
    {
        var global = IPAddress.Parse("2001:db8::5");
        Interfaces.Set(new NetInterface(Vpn, "WireGuard", true, [_vpnAddress, IPAddress.Parse("fc00:bbbb:bbbb:bb01::1"), global]));
        await SetInterfaceConfigAsync();

        await _gate.TickAsync(Ct);

        Engine.Started.Should().Equal(new TorrentNetworkConfig(VpnMode.Interface, _vpnAddress, null, BindAddressV6: global));
    }

    [Fact]
    public async Task A_vpn_adapter_with_only_a_link_local_ipv6_address_gives_the_engine_no_ipv6_address()
    {
        Interfaces.Set(new NetInterface(Vpn, "WireGuard", true, [_vpnAddress, IPAddress.Parse("fe80::5")]));
        await SetInterfaceConfigAsync();

        await _gate.TickAsync(Ct);

        Engine.Started.Should().Equal(new TorrentNetworkConfig(VpnMode.Interface, _vpnAddress, null));
    }

    [Fact]
    public void A_dns_server_another_adapter_also_lists_is_not_trusted_to_stay_in_the_tunnel()
    {
        // Linux reports /etc/resolv.conf for every adapter, so nothing there is the VPN's alone.
        var shared = new[] { IPAddress.Parse("10.64.0.1") };
        var vpn = new NetInterface("wg0", "wg0", true, [_vpnAddress], DnsServers: shared);
        var lo = new NetInterface("lo", "lo", true, [IPAddress.Loopback], DnsServers: shared);

        VpnGate.TunnelDnsServers(vpn, [vpn, lo]).Should().BeEmpty();
        VpnGate.TunnelDnsServers(vpn, [vpn]).Should().Equal(new IPEndPoint(shared[0], 53));
        VpnGate.TunnelDnsServers(vpn with { DnsServers = null }, [vpn]).Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_interface_pauses_every_torrent_within_five_seconds_and_its_return_restarts_on_the_new_address()
    {
        await SetInterfaceConfigAsync();
        await _gate.TickAsync(Ct);
        _gate.Current.State.Should().Be("healthy");

        Interfaces.Remove(Vpn);
        await RunAsync(VpnGate.PathInterval);
        Engine.Calls.Should().Equal("ResumeAll", "PauseAll");
        _gate.Current.Should().Be(new VpnStatus("blocked", "interface", "interface", _clock.UtcNow - VpnGate.PathInterval));
        (await AuditsAsync()).Should().Equal(("vpn.blocked", "interface"));
        (await StatusesAsync(3))[^1].Should().Be(_gate.Current);

        var readdressed = IPAddress.Parse("10.64.0.9");
        Interfaces.Set(Vpn, "WireGuard", readdressed.ToString());
        await RunAsync(VpnGate.PathInterval);

        Engine.Started.Should().Equal(
            new TorrentNetworkConfig(VpnMode.Interface, _vpnAddress, null),
            new TorrentNetworkConfig(VpnMode.Interface, readdressed, null));
        Engine.Calls.Should().Equal("ResumeAll", "PauseAll", "ResumeAll");
        (await AuditsAsync()).Should().Equal(("vpn.blocked", "interface"), ("vpn.restored", "interface"));
        _gate.Current.State.Should().Be("healthy");
    }

    [Fact]
    public async Task The_same_interface_coming_back_still_restarts_the_engine()
    {
        await SetInterfaceConfigAsync();
        await _gate.TickAsync(Ct);
        Interfaces.Remove(Vpn);
        await RunAsync(VpnGate.PathInterval);

        Interfaces.Set(Vpn, "WireGuard", _vpnAddress.ToString());
        await RunAsync(VpnGate.PathInterval);

        Engine.Started.Should().HaveCount(2, "sockets bound to a vanished adapter never recover");
        _gate.Current.State.Should().Be("healthy");
    }

    [Fact]
    public async Task A_full_tunnel_vpn_where_both_routes_exit_at_the_vpn_is_healthy()
    {
        Probe.DefaultRouteIp = _vpnExit;
        Probe.TorrentPathIp = _vpnExit;
        await SetInterfaceConfigAsync();

        await _gate.TickAsync(Ct);

        _gate.Current.State.Should().Be("healthy");
        (await ExposedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task The_torrent_path_exiting_from_an_address_seen_while_the_vpn_was_off_is_a_leak()
    {
        Probe.DefaultRouteIp = _vpnExit;
        Probe.TorrentPathIp = _vpnExit;
        await SetInterfaceConfigAsync();
        await _gate.TickAsync(Ct);

        // The VPN goes off: the default route now shows the ISP address, which the blocked gate learns.
        Interfaces.Remove(Vpn);
        Probe.DefaultRouteIp = _ispAddress;
        await RunAsync(VpnGate.PathInterval + VpnGate.BlockedRetry);
        (await ExposedAsync()).Should().Be(_ispAddress.ToString());

        // The adapter is back but the torrent path exits from the ISP address.
        Interfaces.Set(Vpn, "WireGuard", _vpnAddress.ToString());
        Probe.TorrentPathIp = _ispAddress;
        await RunAsync(VpnGate.PathInterval);

        _gate.Current.State.Should().Be("blocked");
        _gate.Current.Reason.Should().Be("leak");
        Engine.Started.Should().HaveCount(1, "a leaking path never gets the engine");
        (await AuditsAsync()).Should().Equal(("vpn.blocked", "interface"), ("vpn.blocked", "leak"));
    }

    [Fact]
    public async Task On_a_split_tunnel_the_default_route_address_is_learned_and_the_torrent_path_exiting_from_it_is_a_leak()
    {
        await SetInterfaceConfigAsync(leakCheckSeconds: 120);
        await _gate.TickAsync(Ct);
        _gate.Current.State.Should().Be("healthy");
        (await ExposedAsync()).Should().Be(_ispAddress.ToString());

        Probe.TorrentPathIp = _ispAddress;
        await RunAsync(TimeSpan.FromSeconds(119));
        _gate.Current.State.Should().Be("healthy", "the next leak check is not due yet");

        await RunAsync(TimeSpan.FromSeconds(1));
        _gate.Current.Should().Be(new VpnStatus("blocked", "leak", "interface", _clock.UtcNow - TimeSpan.FromSeconds(120)));
        Engine.Calls.Should().Equal("ResumeAll", "PauseAll");
    }

    [Fact]
    public async Task A_failed_torrent_path_probe_pauses_but_both_probes_failing_keeps_the_state()
    {
        await SetInterfaceConfigAsync(leakCheckSeconds: 60);
        await _gate.TickAsync(Ct);

        Probe.TorrentPathFailure = new HttpRequestException("unreachable");
        Probe.DefaultRouteFailure = new HttpRequestException("unreachable");
        await RunAsync(TimeSpan.FromSeconds(60));
        _gate.Current.State.Should().Be("healthy", "both routes failing means the leak-check service is down");
        Engine.Calls.Should().Equal("ResumeAll");

        Probe.DefaultRouteFailure = null;
        await RunAsync(TimeSpan.FromSeconds(60));
        _gate.Current.Should().Be(new VpnStatus("blocked", "probe", "interface", _clock.UtcNow - TimeSpan.FromSeconds(120)));
        Engine.Calls.Should().Equal("ResumeAll", "PauseAll");
        (await AuditsAsync()).Should().Equal(("vpn.blocked", "probe"));
    }

    [Fact]
    public async Task A_config_changed_while_blocked_reports_the_new_mode_once_healthy()
    {
        Probe.TorrentPathFailure = new HttpRequestException("timed out");
        await SetInterfaceConfigAsync();
        await _gate.TickAsync(Ct);
        _gate.Current.Should().Be(new VpnStatus("blocked", "probe", "interface"));

        Probe.TorrentPathFailure = null;
        await SetConfigAsync(new VpnConfig { Mode = VpnMode.Socks5, SocksHost = "10.64.0.1", SocksPort = 1080 });
        await RunAsync(VpnGate.PathInterval);

        _gate.Current.Should().Be(new VpnStatus("healthy", Mode: "socks5", CheckedAt: _clock.UtcNow));
        (await AuditsAsync()).Should().Equal(("vpn.blocked", "probe"), ("vpn.restored", "socks5"));
    }

    [Fact]
    public async Task An_engine_whose_adapter_vanished_restarts_even_if_the_config_was_removed_in_between()
    {
        await SetInterfaceConfigAsync();
        await _gate.TickAsync(Ct);
        Interfaces.Remove(Vpn);
        await RunAsync(VpnGate.PathInterval);
        await DeleteConfigAsync();
        await RunAsync(VpnGate.PathInterval);
        _gate.Current.State.Should().Be("unconfigured");

        Interfaces.Set(Vpn, "WireGuard", _vpnAddress.ToString());
        await SetInterfaceConfigAsync();
        await RunAsync(VpnGate.PathInterval);

        Engine.Started.Should().HaveCount(2, "the first engine's sockets were bound to the vanished adapter");
        _gate.Current.State.Should().Be("healthy");
    }

    [Fact]
    public async Task A_stale_adapter_on_a_full_tunnel_does_not_learn_the_vpn_exit_as_exposed()
    {
        Probe.DefaultRouteIp = _vpnExit;
        Probe.TorrentPathIp = _vpnExit;
        await SetInterfaceConfigAsync();
        await _gate.TickAsync(Ct);

        // The configured adapter disappears (say the VPN switched protocol) but the machine stays on the VPN.
        Interfaces.Remove(Vpn);
        await RunAsync(VpnGate.PathInterval + VpnGate.BlockedRetry);
        (await ExposedAsync()).Should().BeNull();

        Interfaces.Set(Vpn, "WireGuard", _vpnAddress.ToString());
        await RunAsync(VpnGate.PathInterval);
        _gate.Current.State.Should().Be("healthy");
    }

    [Fact]
    public async Task A_changed_config_pauses_and_runs_on_the_new_path_only_after_its_leak_check()
    {
        await SetInterfaceConfigAsync();
        await _gate.TickAsync(Ct);

        Probe.TorrentPathFailure = new HttpRequestException("proxy refused");
        var socks = new VpnConfig { Mode = VpnMode.Socks5, SocksHost = "10.64.0.1", SocksPort = 1080, LeakCheckIntervalSeconds = 300 };
        await SetConfigAsync(socks);
        await RunAsync(VpnGate.PathInterval);

        Engine.Calls.Should().Equal("ResumeAll", "PauseAll");
        Engine.Started.Should().HaveCount(1);
        Probe.TorrentPathConfigs[^1].Mode.Should().Be(VpnMode.Socks5);
        _gate.Current.State.Should().Be("blocked");

        Probe.TorrentPathFailure = null;
        await RunAsync(VpnGate.BlockedRetry);
        Engine.Started[^1].Should().Be(new TorrentNetworkConfig(VpnMode.Socks5, null, new Socks5Proxy("10.64.0.1", 1080, null, null)));
        _gate.Current.Should().Be(new VpnStatus("healthy", Mode: "socks5", CheckedAt: _clock.UtcNow));
    }

    [Fact]
    public async Task An_engine_that_cannot_start_on_the_path_blocks()
    {
        Engine.StartFailure = new IOException("address not available");
        await SetInterfaceConfigAsync();

        await _gate.TickAsync(Ct);

        _gate.Current.State.Should().Be("blocked");
        _gate.Current.Reason.Should().Be("engine");
        (await AuditsAsync()).Should().Equal(("vpn.blocked", "engine"));

        Engine.StartFailure = null;
        await RunAsync(VpnGate.BlockedRetry);
        _gate.Current.State.Should().Be("healthy");
        Engine.Calls.Should().Equal("ResumeAll");
    }

    [Fact]
    public async Task Every_vpn_status_event_conforms_to_the_contract()
    {
        await SetInterfaceConfigAsync();
        await _gate.TickAsync(Ct);
        Interfaces.Remove(Vpn);
        await RunAsync(VpnGate.PathInterval);
        await SetConfigAsync(new VpnConfig { Mode = VpnMode.NoneAccepted });
        await RunAsync(VpnGate.PathInterval);

        var statuses = await StatusesAsync(4);
        statuses.Select(s => s.State).Should().Equal("checking", "healthy", "blocked", "unprotected");
        foreach (var status in statuses)
        {
            var json = JsonSerializer.SerializeToElement(status, _wire);
            ContractDocument.Instance.Validate(ContractDocument.ComponentSchema("VpnStatus"), json).Should().BeEmpty();
        }
    }

    /// <summary>Ticks once a second for <paramref name="duration"/>, like the worker.</summary>
    private async Task RunAsync(TimeSpan duration)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += TimeSpan.FromSeconds(1))
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            await _gate.TickAsync(Ct);
        }
    }

    /// <summary>The vpn.status payloads so far, once at least <paramref name="count"/> have reached the subscriber.</summary>
    private async Task<List<VpnStatus>> StatusesAsync(int count)
    {
        for (var waited = 0; waited < 500; waited++)
        {
            lock (_events)
            {
                var statuses = _events.Where(e => e.Type == VpnGate.StatusEventType).Select(e => (VpnStatus)e.Data).ToList();
                if (statuses.Count >= count)
                {
                    return statuses;
                }
            }

            await Task.Delay(10, Ct); // the subscriber reads on another task
        }

        throw new TimeoutException($"Fewer than {count} vpn.status events arrived.");
    }

    private Task SetInterfaceConfigAsync(int leakCheckSeconds = 300) =>
        SetConfigAsync(new VpnConfig { Mode = VpnMode.Interface, InterfaceId = Vpn, LeakCheckIntervalSeconds = leakCheckSeconds });

    private async Task SetConfigAsync(VpnConfig config)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        db.VpnConfig.RemoveRange(await db.VpnConfig.ToListAsync(Ct));
        await db.SaveChangesAsync(Ct);
        db.VpnConfig.Add(config);
        await db.SaveChangesAsync(Ct);
    }

    private async Task DeleteConfigAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        db.VpnConfig.RemoveRange(await db.VpnConfig.ToListAsync(Ct));
        await db.SaveChangesAsync(Ct);
    }

    private async Task<List<(string Action, string Target)>> AuditsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        var audits = await db.AuditEvents.Where(a => a.Action.StartsWith("vpn.")).ToListAsync(Ct);
        return [.. audits.OrderBy(a => a.At).Select(a => (a.Action, a.Target))];
    }

    private async Task<string?> ExposedAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        return await db.Settings.Where(s => s.Key == VpnGate.ExposedIpsKey).Select(s => s.Value).SingleOrDefaultAsync(Ct);
    }
}
