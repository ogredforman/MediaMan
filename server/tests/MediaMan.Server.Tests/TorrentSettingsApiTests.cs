using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Server.Tests.Conformance;
using MediaMan.Server.Torrents;
using MediaMan.Torrents.Network;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MediaMan.Server.Tests;

/// <summary>
/// Settings → Torrents and VPN (SPEC §7.8, §8 torrents, §9, §13): <c>/settings/vpn</c> with its write-only SOCKS5
/// password, the Superadmin-only opt-out, <c>/vpn/status</c> and the queued leak check, and <c>/settings/torrents</c>.
/// </summary>
public sealed class TorrentSettingsApiTests : IAsyncLifetime
{
    private const string Vpn = "wg0";
    private const string SocksPassword = "s3cret-socks-pass";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"));
    private MediaManFactory _factory = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private VpnGate Gate => _factory.Services.GetRequiredService<VpnGate>();

    public async ValueTask InitializeAsync()
    {
        _factory = new MediaManFactory { DataDirectory = Path.Combine(_root, "data"), KeepDataDirectory = true };
        _client = await _factory.CreateSignedInClientAsync(Ct);
        _factory.NetworkInterfaces.Set(Vpn, "WireGuard", "10.64.0.2");
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Before_anything_is_saved_the_defaults_are_reported()
    {
        var vpn = await GetAsync("/settings/vpn");
        vpn.GetProperty("socksPasswordSet").GetBoolean().Should().BeFalse();
        vpn.GetProperty("leakCheckIntervalSeconds").GetInt32().Should().Be(300);
        vpn.GetProperty("leakCheckUrl").GetString().Should().Be("https://api.ipify.org");
        vpn.TryGetProperty("mode", out _).Should().BeFalse();

        var status = await GetAsync("/vpn/status");
        status.GetProperty("state").GetString().Should().Be("unconfigured");

        var torrents = await GetAsync("/settings/torrents");
        torrents.GetProperty("seedRatioLimit").GetDouble().Should().Be(2.0, "SPEC §13: ratio 2.0 or 7 days");
        torrents.GetProperty("seedTimeLimitHours").GetInt32().Should().Be(168);
        torrents.TryGetProperty("downloadLimitBytesPerSecond", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Interfaces_mark_a_likely_vpn_by_its_description_too()
    {
        _factory.NetworkInterfaces
            .Set(new NetInterface("{guid-1}", "Ethernet 3", true, [IPAddress.Parse("10.2.0.2")], "WireGuard Tunnel"))
            .Set(new NetInterface("{guid-2}", "Ethernet", true, [IPAddress.Parse("192.168.1.20")], "Intel(R) Ethernet Connection"));

        using var response = await _client.GetAsync(new Uri("/settings/vpn/interfaces", UriKind.Relative), Ct);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        var likely = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.EnumerateArray()
            .ToDictionary(a => a.GetProperty("id").GetString()!, a => a.GetProperty("likelyVpn").GetBoolean());

        likely["{guid-1}"].Should().BeTrue();
        likely["{guid-2}"].Should().BeFalse();
    }

    [Theory]
    [InlineData("wg0", "", true)]
    [InlineData("utun3", "", true)]
    [InlineData("tun0", "", true)]
    [InlineData("NordLynx", "", true)]
    [InlineData("Ethernet 2", "TAP-Windows Adapter V9", true)]
    [InlineData("Mullvad", "Wintun Userspace Tunnel", true)]
    [InlineData("Ethernet", "Intel(R) Ethernet Connection", false)]
    [InlineData("Teredo Tunneling Pseudo-Interface", "", false)]
    [InlineData("Wi-Fi", "Microsoft Wi-Fi Direct Virtual Adapter", false)]
    [InlineData("Laptop", "", false)]
    public void Vpn_adapter_names_are_matched_as_whole_words(string name, string description, bool expected) =>
        VpnAdapterNames.LooksLikeVpn(name, description).Should().Be(expected);

    [Fact]
    public async Task An_interface_path_is_listed_saved_and_checked_on_request()
    {
        var interfaces = await GetAsync("/settings/vpn/interfaces");
        interfaces.EnumerateArray().Should().Contain(a => a.GetProperty("id").GetString() == Vpn
            && a.GetProperty("addresses")[0].GetString() == "10.64.0.2"
            && a.GetProperty("likelyVpn").GetBoolean());

        var saved = await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn });
        saved.GetProperty("mode").GetString().Should().Be("interface");
        saved.GetProperty("interfaceId").GetString().Should().Be(Vpn);
        saved.GetProperty("interfaceName").GetString().Should().Be("WireGuard");

        using var queued = await _client.PostAsync(new Uri("/vpn/leak-check", UriKind.Relative), null, Ct);
        queued.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await ContractDocument.Instance.AssertConformsAsync(queued, Ct);
        await Gate.TickAsync(Ct);

        var status = await GetAsync("/vpn/status");
        status.GetProperty("state").GetString().Should().Be("healthy");
        _factory.TorrentEngine.Started.Should().ContainSingle().Which.BindAddress.Should().Be(IPAddress.Parse("10.64.0.2"));
    }

    [Fact]
    public async Task The_socks_password_is_write_only_encrypted_at_rest_kept_when_left_out_and_cleared_when_empty()
    {
        using (var response = await _client.PutAsJsonAsync("/settings/vpn",
            new { mode = "socks5", socksHost = "10.64.0.1", socksPort = 1080, socksUsername = "me", socksPassword = SocksPassword }, Ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            await ContractDocument.Instance.AssertConformsAsync(response, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            body.Should().NotContain(SocksPassword).And.Contain("\"socksPasswordSet\":true");
        }

        (await GetRawAsync("/settings/vpn")).Should().NotContain(SocksPassword);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            var raw = await db.Database.SqlQueryRaw<string>("SELECT \"SocksPassword\" AS \"Value\" FROM \"VpnConfig\"").SingleAsync(Ct);
            raw.Should().NotContain(SocksPassword).And.NotContain(SocksPassword[..8]);
        }

        // Left out: the saved password stays, and the gate uses it.
        await PutAsync("/settings/vpn", new { mode = "socks5", socksHost = "10.64.0.1", socksPort = 1080, socksUsername = "me" });

        Gate.RequestCheck();
        await Gate.TickAsync(Ct);
        _factory.IpProbe.TorrentPathConfigs.Should().NotBeEmpty();
        _factory.IpProbe.TorrentPathConfigs[^1].Socks!.Password.Should().Be(SocksPassword);

        var cleared = await PutAsync("/settings/vpn", new { mode = "socks5", socksHost = "10.64.0.1", socksPort = 1080, socksPassword = "" });
        cleared.GetProperty("socksPasswordSet").GetBoolean().Should().BeFalse();
        cleared.TryGetProperty("socksUsername", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Invalid_vpn_settings_are_refused_field_by_field_and_the_opt_out_cant_be_set_through_them()
    {
        await AssertInvalidAsync(new { }, "mode");
        await AssertInvalidAsync(new { mode = "noneAccepted" }, "mode");
        await AssertInvalidAsync(new { mode = "interface" }, "interfaceId");
        await AssertInvalidAsync(new { mode = "interface", interfaceId = "eth9" }, "interfaceId");
        await AssertInvalidAsync(new { mode = "socks5", socksPort = 0 }, "socksHost", "socksPort");
        await AssertInvalidAsync(new { mode = "interface", interfaceId = Vpn, leakCheckIntervalSeconds = 10 }, "leakCheckIntervalSeconds");
        await AssertInvalidAsync(new { mode = "interface", interfaceId = Vpn, leakCheckUrl = "ftp://example.org" }, "leakCheckUrl");

        await using var scope = _factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().VpnConfig.AnyAsync(Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task Only_the_superadmin_records_the_opt_out_which_is_audited_and_runs_torrents_unprotected()
    {
        using (var refused = await _client.PutAsync(new Uri("/settings/vpn/opt-out", UriKind.Relative), null, Ct))
        {
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a user with every permission still isn't the Superadmin");
        }

        using var owner = await SuperadminClientAsync();
        using var response = await owner.PutAsync(new Uri("/settings/vpn/opt-out", UriKind.Relative), null, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            var superadmin = await db.Users.Where(u => u.IsSuperadmin).Select(u => u.Id).SingleAsync(Ct);
            (await db.AuditEvents.SingleAsync(e => e.Action == "vpn.opt_out", Ct)).UserId.Should().Be(superadmin);
        }

        await Gate.TickAsync(Ct);
        Gate.Current.State.Should().Be("unprotected");
        _factory.TorrentEngine.Started.Should().ContainSingle().Which.Mode.Should().Be(VpnMode.NoneAccepted);

        // Saving a path ends it.
        var path = await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn });
        path.GetProperty("mode").GetString().Should().Be("interface");
    }

    [Fact]
    public async Task Only_the_superadmin_forgets_a_wrongly_learned_exposed_address_which_is_audited_and_unblocks_the_path()
    {
        await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn });
        // A full tunnel whose exit was once learned as exposed: the provider handed out the same address again.
        _factory.IpProbe.DefaultRouteIp = _factory.IpProbe.TorrentPathIp;
        await SetExposedAsync(_factory.IpProbe.TorrentPathIp.ToString());
        await Gate.TickAsync(Ct);
        Gate.Current.Reason.Should().Be("leak");

        using (var refused = await _client.DeleteAsync(new Uri("/vpn/exposed-addresses", UriKind.Relative), Ct))
        {
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a user with every permission still isn't the Superadmin");
        }

        (await ExposedAsync()).Should().NotBeNull();

        using var owner = await SuperadminClientAsync();
        using var response = await owner.DeleteAsync(new Uri("/vpn/exposed-addresses", UriKind.Relative), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        (await ExposedAsync()).Should().BeNull();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            var superadmin = await db.Users.Where(u => u.IsSuperadmin).Select(u => u.Id).SingleAsync(Ct);
            (await db.AuditEvents.SingleAsync(e => e.Action == "vpn.exposed_forgotten", Ct)).UserId.Should().Be(superadmin);
        }

        await Gate.TickAsync(Ct);
        Gate.Current.State.Should().Be("healthy", "the check runs at once instead of in a minute");
    }

    [Fact]
    public async Task A_saved_adapter_keeps_its_name_after_it_leaves_the_interface_list()
    {
        await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn });
        _factory.NetworkInterfaces.Remove(Vpn);

        var settings = await GetAsync("/settings/vpn");
        settings.GetProperty("interfaceId").GetString().Should().Be(Vpn);
        settings.GetProperty("interfaceName").GetString().Should().Be("WireGuard", "the VPN is off, but people still need to know which adapter it was");
    }

    [Fact]
    public async Task A_new_path_forgets_the_exposed_addresses_but_a_new_interval_keeps_them()
    {
        await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn });

        await SetExposedAsync("203.0.113.10");
        await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn, leakCheckIntervalSeconds = 120 });

        (await ExposedAsync()).Should().Be("203.0.113.10");

        _factory.NetworkInterfaces.Set("wg1", "Other VPN", "10.65.0.2");
        await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = "wg1" });

        (await ExposedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task The_leak_check_url_reaches_the_probe_survives_a_restart_and_an_empty_one_restores_the_default()
    {
        var saved = await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn, leakCheckUrl = "https://ip.example.org/plain" });
        saved.GetProperty("leakCheckUrl").GetString().Should().Be("https://ip.example.org/plain");

        _factory.Services.GetRequiredService<LeakCheckEndpoint>().Url.Should().Be(new Uri("https://ip.example.org/plain"));

        _client.Dispose();
        await _factory.DisposeAsync();
        _factory = new MediaManFactory { DataDirectory = Path.Combine(_root, "data"), KeepDataDirectory = true, CompleteSetup = false };
        using (var health = await _factory.CreateClient().GetAsync(new Uri("/health", UriKind.Relative), Ct))
        {
            health.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        _factory.Services.GetRequiredService<LeakCheckEndpoint>().Url.Should().Be(new Uri("https://ip.example.org/plain"));

        _client = await _factory.CreateSignedInClientAsync(Ct);
        _factory.NetworkInterfaces.Set(Vpn, "WireGuard", "10.64.0.2");
        await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn, leakCheckUrl = "" });

        _factory.Services.GetRequiredService<LeakCheckEndpoint>().Url.Should().Be(HttpPublicIpProbe.DefaultEndpoint);
    }

    [Fact]
    public async Task Speed_limits_reach_the_running_engine_at_once_and_a_starting_one_on_start()
    {
        var saved = await PutAsync("/settings/torrents", new { downloadLimitBytesPerSecond = 500_000, seedRatioLimit = 1.5 });
        saved.GetProperty("downloadLimitBytesPerSecond").GetInt64().Should().Be(500_000);
        saved.TryGetProperty("seedTimeLimitHours", out _).Should().BeFalse("left out is no limit");

        await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn });

        Gate.RequestCheck();
        await Gate.TickAsync(Ct);
        _factory.TorrentEngine.GlobalLimits.Should().Be(new SpeedLimits(500_000, null), "the engine gets them as it starts");

        await PutAsync("/settings/torrents", new { uploadLimitBytesPerSecond = 100_000 });

        _factory.TorrentEngine.GlobalLimits.Should().Be(new SpeedLimits(null, 100_000), "a running engine gets them at once");
        var reloaded = await GetAsync("/settings/torrents");
        reloaded.TryGetProperty("seedRatioLimit", out _).Should().BeFalse();
        reloaded.GetProperty("uploadLimitBytesPerSecond").GetInt64().Should().Be(100_000);
    }

    [Fact]
    public async Task Out_of_range_torrent_limits_are_refused()
    {
        using var response = await _client.PutAsJsonAsync("/settings/torrents",
            new { downloadLimitBytesPerSecond = 0, seedRatioLimit = -1, seedTimeLimitHours = 0 }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        problem.RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo("downloadLimitBytesPerSecond", "seedRatioLimit", "seedTimeLimitHours");
    }

    [Fact]
    public async Task Unreadable_speed_limits_dont_block_a_healthy_vpn_path()
    {
        await SetSettingAsync(TorrentSettings.DownloadLimitKey, "abc");
        await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn });

        await Gate.TickAsync(Ct);

        Gate.Current.State.Should().Be("healthy", "a bad settings value isn't a VPN problem");
        _factory.TorrentEngine.Started.Should().ContainSingle();
    }

    [Fact]
    public async Task Saving_the_vpn_settings_checks_the_path_on_the_next_tick()
    {
        await PutAsync("/settings/vpn", new { mode = "interface", interfaceId = Vpn });

        await Gate.TickAsync(Ct);

        Gate.Current.State.Should().Be("healthy", "the save asked for a check, so the leak check ran at once");
    }

    private async Task AssertInvalidAsync(object request, params string[] fields)
    {
        using var response = await _client.PutAsJsonAsync("/settings/vpn", request, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        problem.RootElement.GetProperty("code").GetString().Should().Be("bad_request");
        problem.RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(fields);
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await _client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        return await BodyAsync(response);
    }

    private async Task<string> GetRawAsync(string path)
    {
        using var response = await _client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private async Task<JsonElement> PutAsync(string path, object body)
    {
        using var response = await _client.PutAsJsonAsync(path, body, Ct);
        return await BodyAsync(response);
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.Clone();
    }

    private async Task<HttpClient> SuperadminClientAsync()
    {
        using var anonymous = _factory.CreateClient();
        using var login = await anonymous.PostAsJsonAsync("/auth/login",
            new { username = MediaManFactory.SuperadminUsername, password = MediaManFactory.SuperadminPassword }, Ct);
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        using var tokens = JsonDocument.Parse(await login.Content.ReadAsStringAsync(Ct));
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.RootElement.GetProperty("accessToken").GetString());
        return client;
    }

    private Task SetExposedAsync(string value) => SetSettingAsync(VpnGate.ExposedIpsKey, value);

    private async Task SetSettingAsync(string key, string value)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        db.Settings.Add(new Setting { Key = key, Value = value });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<string?> ExposedAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Settings
            .Where(s => s.Key == VpnGate.ExposedIpsKey).Select(s => s.Value).SingleOrDefaultAsync(Ct);
    }
}
