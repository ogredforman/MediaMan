using System.Net;
using System.Net.Sockets;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Server.Events;
using MediaMan.Server.LibraryApi;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.Torrents;

/// <summary>The contract's <c>VpnStatus</c>: the gate's state, and the <c>data</c> of a <c>vpn.status</c> event.</summary>
public sealed record VpnStatus(string State, string? Reason = null, string? Mode = null, DateTimeOffset? CheckedAt = null);

/// <summary>
/// The VPN gate (SPEC §7.8). The torrent engine starts only on a path whose leak check passed, or unbound when the
/// Superadmin opted out. The interface is checked every 5 s and the leak check runs every
/// <see cref="VpnConfig.LeakCheckIntervalSeconds"/>; a missing interface, a leak or a failed torrent-path probe pauses
/// every torrent at once, and a healthy path restarts the engine on it and resumes them. <see cref="TickAsync"/>
/// does whatever is due on <see cref="IClock"/>; <see cref="VpnGateWorker"/> calls it every second.
/// </summary>
public sealed partial class VpnGate(
    ITorrentEngine engine,
    INetworkInterfaces interfaces,
    IPublicIpProbe probe,
    IServiceScopeFactory scopes,
    EventBroadcaster events,
    IClock clock,
    ILogger<VpnGate> logger) : IDisposable
{
    public const string StatusEventType = "vpn.status";

    /// <summary>Addresses seen outside the VPN, oldest first, comma-separated; the torrent path exiting from one is a leak.</summary>
    public const string ExposedIpsKey = "vpn.exposedIps";

    public const int ExposedIpsKept = 8;
    public const int DefaultLeakCheckIntervalSeconds = 300;
    public static readonly TimeSpan PathInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan BlockedRetry = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _tick = new(1, 1);
    private VpnStatus _status = new("unconfigured");
    private TorrentNetworkConfig? _path;      // the path the config resolves to now; null when there is none
    private TorrentNetworkConfig? _running;   // the path the engine was last started on
    private bool _paused = true;              // the engine's pause-all is persisted, so assume it until resumed
    private bool _blocked;
    private IPAddress? _passedExit;           // where the torrent path last exited when a check passed: a VPN address
    private TimeSpan _leakInterval = TimeSpan.FromSeconds(DefaultLeakCheckIntervalSeconds);
    private DateTimeOffset? _nextPathCheck;
    private DateTimeOffset? _nextLeakCheck;
    private bool _checkRequested;
    private readonly SemaphoreSlim _limits = new(1, 1);

    public VpnStatus Current => Volatile.Read(ref _status);

    /// <summary>True while torrents may start (SPEC §7.7 step 1): the path passed its leak check, or the Superadmin opted out.</summary>
    public bool IsOpen => Current.State is "healthy" or "unprotected";

    /// <summary>Runs the path and leak checks on the next tick instead of when they're due ("Run the leak check now").</summary>
    public void RequestCheck() => Volatile.Write(ref _checkRequested, true);

    /// <summary>
    /// Applies the saved global speed limits (<see cref="TorrentSettings"/>) to the running engine; not running, the
    /// next start applies them. Load and apply are serialized, so the last save always wins over a racing start.
    /// </summary>
    public async Task ApplySpeedLimitsAsync(CancellationToken ct)
    {
        await _limits.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _running) is null)
            {
                return;
            }

            await engine.SetSpeedLimitsAsync(null, (await LoadTorrentSettingsAsync(ct)).SpeedLimits, ct);
        }
        catch (InvalidOperationException)
        {
            // Stopped in between: the next start applies them.
        }
        finally
        {
            _limits.Release();
        }
    }

    public void Dispose()
    {
        _tick.Dispose();
        _limits.Dispose();
    }

    public async Task TickAsync(CancellationToken ct)
    {
        await _tick.WaitAsync(ct);
        try
        {
            var now = clock.UtcNow;
            var forced = Interlocked.Exchange(ref _checkRequested, false);
            if (forced || _nextPathCheck is not { } pathDue || now >= pathDue)
            {
                _nextPathCheck = now + PathInterval;
                await CheckPathAsync(ct);
            }

            if (_nextLeakCheck is { } leakDue && (forced || now >= leakDue))
            {
                await LeakCheckAsync(ct);
            }
        }
        finally
        {
            _tick.Release();
        }
    }

    private async Task CheckPathAsync(CancellationToken ct)
    {
        var config = await LoadConfigAsync(ct);
        if (config is null || Resolve(config, out var path) is not { } resolution)
        {
            _path = null;
            _nextLeakCheck = null;
            await PauseAsync(ct);
            _blocked = false;
            Set(new VpnStatus("unconfigured"));
            return;
        }

        var mode = Wire.Name(config.Mode);
        _leakInterval = TimeSpan.FromSeconds(config.LeakCheckIntervalSeconds > 0 ? config.LeakCheckIntervalSeconds : DefaultLeakCheckIntervalSeconds);
        if (resolution == Resolution.OptedOut)
        {
            _path = path;
            if (await RunOnAsync(path!, ct))
            {
                _blocked = false;
                Set(new VpnStatus("unprotected", Mode: mode));
            }

            _nextLeakCheck = null; // no checks after an opt-out, not even after an engine failure

            return;
        }

        if (resolution == Resolution.InterfaceMissing)
        {
            _path = null;
            if (_status is not { State: "blocked", Reason: "interface" })
            {
                await BlockAsync("interface", mode, ct);
                _running = null; // its sockets are bound to the vanished adapter: restart whatever happens next (ADR 0012)
            }

            return;
        }

        if (path != _path)
        {
            // A new path (first start, the interface back or readdressed, an edited config) runs only after its own leak check.
            _path = path;
            if (path!.Mode == VpnMode.Interface && path.DnsServers is not { Count: > 0 })
            {
                LogNoTunnelDns(logger, config.InterfaceName ?? config.InterfaceId ?? "");
            }

            await PauseAsync(ct);
            if (!_blocked)
            {
                Set(new VpnStatus("checking", Mode: mode));
            }

            _nextLeakCheck = clock.UtcNow;
        }
    }

    private async Task LeakCheckAsync(CancellationToken ct)
    {
        if (_path is not { } path)
        {
            // Blocked on a missing interface: whatever the default route shows now is outside the VPN.
            if (await TryProbeAsync(probe.GetViaDefaultRouteAsync, ct) is { } outside)
            {
                await LearnExposedAsync(outside, ct);
            }

            _nextLeakCheck = clock.UtcNow + BlockedRetry;
            return;
        }

        // Together, so a slow leak-check service delays the next interface check by one timeout, not two.
        var torrentProbe = TryProbeAsync(c => probe.GetViaTorrentPathAsync(path, c), ct);
        var defaultIp = await TryProbeAsync(probe.GetViaDefaultRouteAsync, ct);
        var torrentIp = await torrentProbe;
        var mode = Wire.Name(path.Mode);

        if (torrentIp is null && defaultIp is null)
        {
            // Both failing means the leak-check service is down, not the path: keep the state.
            LogLeakCheckServiceDown(logger);
            _nextLeakCheck = clock.UtcNow + (_status.State == "healthy" ? _leakInterval : BlockedRetry);
            return;
        }

        if (torrentIp is null)
        {
            await BlockAsync("probe", mode, ct);
            return;
        }

        var exposed = await LoadExposedAsync(ct);
        if (defaultIp is not null && !defaultIp.Equals(torrentIp))
        {
            // Split tunnel: the default route exits outside the VPN.
            exposed = await LearnExposedAsync(defaultIp, ct);
        }

        if (exposed.Contains(torrentIp))
        {
            await BlockAsync("leak", mode, ct);
            return;
        }

        if (await RunOnAsync(path, ct))
        {
            if (_blocked)
            {
                await AuditAsync("vpn.restored", mode ?? "", ct);
                _blocked = false;
            }

            _passedExit = torrentIp;
            Set(new VpnStatus("healthy", Mode: mode, CheckedAt: clock.UtcNow));
            _nextLeakCheck = clock.UtcNow + _leakInterval;
        }
    }

    /// <summary>Starts (or restarts) the engine on <paramref name="path"/> and resumes; false when it can't start, which blocks.</summary>
    private async Task<bool> RunOnAsync(TorrentNetworkConfig path, CancellationToken ct)
    {
        // Sockets bound to a vanished adapter never recover (ADR 0012), so a path that was blocked restarts too.
        if (_running != path || _blocked)
        {
            try
            {
                await engine.StartAsync(path, ct);
                Volatile.Write(ref _running, path);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogEngineStartFailed(logger, e);
                _running = null;
                await BlockAsync("engine", Wire.Name(path.Mode), ct);
                return false;
            }

            try
            {
                await ApplySpeedLimitsAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Not a VPN problem: run unlimited rather than block torrents over a settings read.
                LogSpeedLimitsFailed(logger, e);
            }
        }

        if (_paused)
        {
            await engine.ResumeAllAsync(ct);
            _paused = false;
        }

        return true;
    }

    private async Task BlockAsync(string reason, string? mode, CancellationToken ct)
    {
        await PauseAsync(ct);
        if (_status.State != "blocked" || _status.Reason != reason)
        {
            LogBlocked(logger, reason);
            await AuditAsync("vpn.blocked", reason, ct);
        }

        _blocked = true;
        Set(new VpnStatus("blocked", reason, mode, _status.CheckedAt));
        _nextLeakCheck = clock.UtcNow + BlockedRetry;
    }

    private async Task PauseAsync(CancellationToken ct)
    {
        if (_running is null || _paused)
        {
            return;
        }

        await engine.PauseAllAsync(ct);
        _paused = true;
    }

    private void Set(VpnStatus status)
    {
        if (status == _status)
        {
            return;
        }

        Volatile.Write(ref _status, status);
        events.Publish(StatusEventType, status);
    }

    private enum Resolution
    {
        Ready,
        OptedOut,
        InterfaceMissing,
    }

    /// <summary>
    /// The VPN adapter's IPv4 DNS servers that no other adapter that's up lists, so a query to them can only go through the
    /// tunnel (SPEC §7.8). A server another adapter shares (Linux reports /etc/resolv.conf for every adapter, a home router
    /// on a misconfigured VPN) or a loopback forwarder (systemd-resolved's 127.0.0.53) may answer from outside it.
    /// </summary>
    internal static IReadOnlyList<IPEndPoint> TunnelDnsServers(NetInterface vpn, IReadOnlyList<NetInterface> all)
    {
        var elsewhere = all.Where(a => a.Id != vpn.Id && a.IsUp).SelectMany(a => a.DnsServers ?? []).ToHashSet();
        return [.. (vpn.DnsServers ?? [])
            .Where(d => d.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(d) && !d.Equals(IPAddress.Any) && !elsewhere.Contains(d))
            .Distinct()
            .Select(d => new IPEndPoint(d, 53))];
    }

    /// <summary>The torrent path <paramref name="config"/> describes now; null when the config is incomplete.</summary>
    private Resolution? Resolve(VpnConfig config, out TorrentNetworkConfig? path)
    {
        path = null;
        switch (config.Mode)
        {
            case VpnMode.NoneAccepted:
                path = new TorrentNetworkConfig(VpnMode.NoneAccepted, null, null);
                return Resolution.OptedOut;
            case VpnMode.Socks5:
                if (string.IsNullOrWhiteSpace(config.SocksHost) || config.SocksPort is not { } port)
                {
                    return null;
                }

                path = new TorrentNetworkConfig(VpnMode.Socks5, null, new Socks5Proxy(config.SocksHost, port, config.SocksUsername, config.SocksPassword));
                return Resolution.Ready;
            case VpnMode.Interface:
                if (string.IsNullOrWhiteSpace(config.InterfaceId))
                {
                    return null;
                }

                // IPv4 only: the leak-check endpoint answers in IPv4, so both routes are compared in one family.
                var adapter = interfaces.Get(config.InterfaceId);
                var address = adapter?.Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (address is null)
                {
                    return Resolution.InterfaceMissing;
                }

                // Its IPv6 address only reaches IPv6-only trackers and peers; ULA counts, since VPNs such as Mullvad NAT66 from one,
                // but a global address wins when the adapter lists both.
                var v6 = adapter!.Addresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal && !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.IPv6Any))
                    .OrderBy(a => a.IsIPv6UniqueLocal)
                    .FirstOrDefault();
                path = new TorrentNetworkConfig(VpnMode.Interface, address, null, TunnelDnsServers(adapter, interfaces.List()), v6);
                return Resolution.Ready;
            default:
                return null;
        }
    }

    private async Task<IPAddress?> TryProbeAsync(Func<CancellationToken, Task<IPAddress>> get, CancellationToken ct)
    {
        try
        {
            return await get(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogProbeFailed(logger, e);
            return null;
        }
    }

    private async Task<VpnConfig?> LoadConfigAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        return await db.VpnConfig.AsNoTracking().SingleOrDefaultAsync(ct);
    }

    private async Task<TorrentSettings> LoadTorrentSettingsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await TorrentSettings.LoadAsync(scope.ServiceProvider.GetRequiredService<MediaManDbContext>(), ct);
    }

    private async Task<IReadOnlyList<IPAddress>> LoadExposedAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        var value = await db.Settings.AsNoTracking().Where(s => s.Key == ExposedIpsKey).Select(s => s.Value).SingleOrDefaultAsync(ct);
        return ParseExposed(value);
    }

    private async Task<IReadOnlyList<IPAddress>> LearnExposedAsync(IPAddress address, CancellationToken ct)
    {
        if (address.Equals(_passedExit))
        {
            // A VPN exit, seen on the default route through a full tunnel while the configured adapter is stale or
            // renamed: learning it would report a leak on the healthy VPN from then on.
            return await LoadExposedAsync(ct);
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == ExposedIpsKey, ct);
        var known = ParseExposed(setting?.Value).Where(a => !a.Equals(address)).Append(address).TakeLast(ExposedIpsKept).ToList();
        var value = string.Join(',', known);
        if (setting is null)
        {
            db.Settings.Add(new Setting { Key = ExposedIpsKey, Value = value });
        }
        else
        {
            setting.Value = value;
        }

        await db.SaveChangesAsync(ct);
        return known;
    }

    private static List<IPAddress> ParseExposed(string? value) =>
        [.. (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => IPAddress.TryParse(s, out var a) ? a : null).OfType<IPAddress>()];

    private async Task AuditAsync(string action, string target, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        db.AuditEvents.Add(new AuditEvent { Id = Ids.New(clock), Action = action, Target = target, At = clock.UtcNow });
        await db.SaveChangesAsync(ct);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The VPN leak check got no answer through either route; keeping the current state")]
    private static partial void LogLeakCheckServiceDown(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "The torrent engine couldn't start on the VPN path")]
    private static partial void LogEngineStartFailed(ILogger logger, Exception e);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Torrents paused: the VPN path failed ({Reason})")]
    private static partial void LogBlocked(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The VPN adapter {Adapter} has no DNS server of its own, so tracker and DHT router names won't be looked up and those trackers stay offline. Turn on the VPN app's DNS option (in a WireGuard config, a DNS = line) and reconnect")]
    private static partial void LogNoTunnelDns(ILogger logger, string adapter);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A VPN leak-check probe failed")]
    private static partial void LogProbeFailed(ILogger logger, Exception e);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The global speed limits couldn't be applied to the torrent engine; it runs without them until they're saved again")]
    private static partial void LogSpeedLimitsFailed(ILogger logger, Exception e);
}

/// <summary>Drives <see cref="VpnGate"/> once a second for the life of the server.</summary>
public sealed partial class VpnGateWorker(VpnGate gate, ILogger<VpnGateWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try
            {
                await gate.TickAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogTickFailed(logger, e);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The VPN gate check failed; retrying in a second")]
    private static partial void LogTickFailed(ILogger logger, Exception e);
}
