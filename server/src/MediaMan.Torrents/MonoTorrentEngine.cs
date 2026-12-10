using System.Net;
using System.Net.Sockets;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Torrents.Network;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.Dht;
using InfoHash = MediaMan.Core.InfoHash;
using MonoMagnetLink = MonoTorrent.MagnetLink;
using TorrentEvent = MediaMan.Core.Modules.TorrentEvent;
using TorrentFile = MediaMan.Core.Modules.TorrentFile;

namespace MediaMan.Torrents;

public sealed record MonoTorrentEngineOptions
{
    /// <summary>Where <c>torrents.json</c> and MonoTorrent's fast-resume and metadata caches live.</summary>
    public required string StateDirectory { get; init; }

    /// <summary>The peer and DHT port on the VPN address (bind mode), or the port reported to trackers (SOCKS5 mode).</summary>
    public int ListenPort { get; init; } = 46_881;

    /// <summary>DHT in bind mode. Tests turn it off, because DHT bootstraps from public routers.</summary>
    public bool EnableDht { get; init; } = true;
}

/// <summary>
/// The BitTorrent engine: MonoTorrent in-process with every network factory on the VPN path (ADR 0012). Calling
/// <see cref="StartAsync"/> again stops the running engine and starts a new one on the given path, because sockets bound
/// to a vanished adapter never recover.
/// </summary>
public sealed class MonoTorrentEngine(MonoTorrentEngineOptions options, IClock clock) : ITorrentEngine, IAsyncDisposable
{
    private static readonly TimeSpan _tick = TimeSpan.FromSeconds(1);
    private const int SaveEveryTicks = 30;

    private readonly TorrentStateStore _store = new(options.StateDirectory);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _snapshotGate = new();
    private readonly Dictionary<InfoHash, Tracked> _torrents = [];
    private SavedState _state = new();
    private ClientEngine? _engine;
    private CancellationTokenSource? _loop;
    private Task _loopTask = Task.CompletedTask;
    private int _ticks;

    public event EventHandler<TorrentEvent>? Changed;

    /// <summary>Every connection made through the path factories since the engine was built.</summary>
    internal ConnectionAudit Audit { get; private set; } = new();

    /// <summary>The running MonoTorrent engine, for tests.</summary>
    internal ClientEngine? Engine => _engine;

    public async Task StartAsync(TorrentNetworkConfig net, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(net);
        var bind = PathFactories.BindAddressOf(net); // validates the config before anything stops
        await _gate.WaitAsync(ct);
        try
        {
            await StopEngineAsync(ct);
            _state = await _store.LoadAsync(ct);
            Audit = new ConnectionAudit();
            var settings = Settings(net, bind);
            if (settings.DhtEndPoint is not null)
            {
                await DhtBootstrap.PrepareAsync(bind, new PathResolver(net, Audit), settings.CacheDirectory, Audit, ct);
            }

            _engine = new ClientEngine(settings, PathFactories.Create(net, options.ListenPort, Audit));
            foreach (var saved in _state.Torrents)
            {
                try
                {
                    var tracked = new Tracked(saved, await AddToEngineAsync(saved));
                    Track(tracked);
                    await ApplyAsync(tracked);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    await StopEngineAsync(ct); // all or nothing: a half-started engine would hide the torrents after this one
                    throw new InvalidDataException(
                        $"The saved torrent {saved.InfoHash} couldn't be loaded, so the torrent engine didn't start. Remove that entry from torrents.json to start without it.", e);
                }
            }

            _loop ??= StartLoop();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TorrentHandle> AddAsync(TorrentSource src, AddOptions opts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(src);
        ArgumentNullException.ThrowIfNull(opts);
        await _gate.WaitAsync(ct);
        try
        {
            EnsureStarted();
            var (hash, magnet, file) = Parse(src);
            if (_torrents.ContainsKey(hash))
            {
                throw new InvalidOperationException($"Torrent {hash} has already been added.");
            }

            var saved = new SavedTorrent
            {
                InfoHash = hash.Hex,
                Magnet = magnet,
                TorrentFile = file,
                SavePath = opts.SavePath,
                Paused = opts.StartPaused,
                SeedRatioLimit = opts.SeedRatioLimit,
                SeedTimeLimit = opts.SeedTimeLimit,
            };
            var tracked = new Tracked(saved, await AddToEngineAsync(saved));
            _state.Torrents.Add(saved);
            Track(tracked);
            await ApplyAsync(tracked);
            await _store.SaveAsync(_state, ct);
            return new TorrentHandle(hash, tracked.Name);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task PauseAsync(InfoHash h, CancellationToken ct) => SetPausedAsync(h, paused: true, ct);

    public Task ResumeAsync(InfoHash h, CancellationToken ct) => SetPausedAsync(h, paused: false, ct);

    public Task PauseAllAsync(CancellationToken ct) => SetPausedAsync(null, paused: true, ct);

    public Task ResumeAllAsync(CancellationToken ct) => SetPausedAsync(null, paused: false, ct);

    public async Task RemoveAsync(InfoHash h, bool deleteData, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            EnsureStarted();
            var tracked = Find(h);
            await StopManagerAsync(tracked.Manager);
            await _engine!.RemoveAsync(tracked.Manager, deleteData ? RemoveMode.CacheDataAndDownloadedData : RemoveMode.CacheDataOnly);
            _state.Torrents.Remove(tracked.Saved);
            lock (_snapshotGate)
            {
                _torrents.Remove(h);
            }

            await _store.SaveAsync(_state, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetFilePriorityAsync(InfoHash h, int fileIndex, FilePriority p, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            EnsureStarted();
            var tracked = Find(h);
            ArgumentOutOfRangeException.ThrowIfNegative(fileIndex);
            if (tracked.Manager.HasMetadata)
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(fileIndex, tracked.Manager.Files.Count);
            }

            tracked.Saved.Priorities[fileIndex] = p;
            tracked.PrioritiesApplied = false;
            await ApplyAsync(tracked);
            await _store.SaveAsync(_state, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetSeedingLimitsAsync(InfoHash h, double? ratioLimit, TimeSpan? timeLimit, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            EnsureStarted();
            var tracked = Find(h);
            tracked.Saved.SeedRatioLimit = ratioLimit;
            tracked.Saved.SeedTimeLimit = timeLimit;
            if (tracked.Saved.Finished && !SeedingLimitMet(tracked))
            {
                tracked.Saved.Finished = false;
                await ApplyAsync(tracked);
            }

            await _store.SaveAsync(_state, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetSpeedLimitsAsync(InfoHash? h, SpeedLimits limits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(limits);
        await _gate.WaitAsync(ct);
        try
        {
            EnsureStarted();
            if (h is { } one)
            {
                var tracked = Find(one);
                tracked.Saved.Limits = limits;
                await ApplyAsync(tracked);
            }
            else
            {
                _state.GlobalLimits = limits;
                await _engine!.UpdateSettingsAsync(new EngineSettingsBuilder(_engine.Settings)
                {
                    MaximumDownloadRate = Rate(limits.DownloadBytesPerSecond),
                    MaximumUploadRate = Rate(limits.UploadBytesPerSecond),
                }.ToSettings());
            }

            await _store.SaveAsync(_state, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<TorrentStatus> GetAll()
    {
        lock (_snapshotGate)
        {
            return [.. _torrents.Values.Select(Status)];
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_loop is { } loop)
        {
            await loop.CancelAsync();
            await _loopTask;
            loop.Dispose();
            _loop = null;
        }

        await _gate.WaitAsync();
        try
        {
            await StopEngineAsync(CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }

    /// <summary>
    /// One pass of the background loop: applies priorities once metadata arrives, records completion and uploads, stops
    /// torrents that met a seeding limit, and raises events. Runs every second; tests call it directly.
    /// </summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        var events = new List<TorrentEvent>();
        await _gate.WaitAsync(ct);
        try
        {
            if (_engine is null)
            {
                return;
            }

            var dirty = ++_ticks % SaveEveryTicks == 0;
            foreach (var tracked in _torrents.Values.ToList())
            {
                dirty |= await TickAsync(tracked, events);
            }

            if (dirty)
            {
                await _store.SaveAsync(_state, ct);
            }
        }
        finally
        {
            _gate.Release();
        }

        foreach (var e in events)
        {
            try
            {
                Changed?.Invoke(this, e);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A throwing subscriber must not cost the others this tick's events (a lost Completed would never come back).
            }
        }
    }

    private async Task<bool> TickAsync(Tracked tracked, List<TorrentEvent> events)
    {
        var dirty = false;
        var manager = tracked.Manager;
        if (!tracked.PrioritiesApplied && manager.HasMetadata)
        {
            await ApplyAsync(tracked);
        }

        switch (tracked.Watch.Next(
            clock.UtcNow,
            running: manager.State is TorrentState.Metadata or TorrentState.Downloading or TorrentState.Seeding,
            dhtReady: _engine!.Dht.State == DhtState.Ready,
            manager.HasMetadata,
            manager.OpenConnections))
        {
            case MetadataAction.DhtLookup:
                await manager.DhtAnnounceAsync();
                break;
            case MetadataAction.Restart:
                await manager.StopAsync();
                await manager.StartAsync();
                break;
        }

        var sent = manager.Monitor.DataBytesSent;
        tracked.Saved.UploadedBytes += sent >= tracked.LastSent ? sent - tracked.LastSent : sent; // the counter restarts with the manager
        tracked.LastSent = sent;

        if (manager.State == TorrentState.Seeding && tracked.Saved.CompletedAt is null)
        {
            tracked.Saved.CompletedAt = clock.UtcNow;
            events.Add(new TorrentEvent(TorrentEventKind.Completed, Status(tracked)));
            dirty = true;
        }

        if (manager.State == TorrentState.Seeding && SeedingLimitMet(tracked))
        {
            await StopManagerAsync(manager);
            tracked.Saved.Finished = true; // after the stop, so Completed is never reported while it still runs
            dirty = true;
        }

        var status = Status(tracked);
        if (status.State == DownloadState.Error)
        {
            if (tracked.LastState != DownloadState.Error)
            {
                events.Add(new TorrentEvent(TorrentEventKind.Error, status));
            }
        }
        else if (status.State != tracked.LastState || status.State is DownloadState.Downloading or DownloadState.FetchingMetadata or DownloadState.Queued)
        {
            events.Add(new TorrentEvent(TorrentEventKind.Progress, status));
        }

        tracked.LastState = status.State;
        return dirty;
    }

    private bool SeedingLimitMet(Tracked tracked)
    {
        var saved = tracked.Saved;
        return (saved.SeedRatioLimit is { } ratio && Ratio(tracked) >= ratio)
            || (saved.SeedTimeLimit is { } time && saved.CompletedAt is { } at && clock.UtcNow - at >= time);
    }

    private CancellationTokenSource StartLoop()
    {
        var cts = new CancellationTokenSource();
        _loopTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_tick);
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token))
                {
                    try
                    {
                        await TickAsync(cts.Token);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // A failed save, a torrent mid-change or a throwing subscriber must not end the loop; the next tick tries again.
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
        return cts;
    }

    private EngineSettings Settings(TorrentNetworkConfig net, IPAddress bind)
    {
        var socks = net.Mode == VpnMode.Socks5;
        var family = bind.AddressFamily == AddressFamily.InterNetworkV6 ? "ipv6" : "ipv4";
        var dht = options.EnableDht && !socks; // DHT over SOCKS5 needs UDP ASSOCIATE
        return new EngineSettingsBuilder
        {
            AllowLocalPeerDiscovery = false, // multicast on every adapter
            AllowPortForwarding = false, // UPnP and NAT-PMP talk to the LAN router
            // ADR 0012 tuning: MonoTorrent's defaults (8 half-open, 10 s, RC4 first) ramp up far slower than libtorrent.
            MaximumHalfOpenConnections = 32,
            ConnectionTimeout = TimeSpan.FromSeconds(5),
            AllowedEncryption = [EncryptionType.PlainText, EncryptionType.RC4Header, EncryptionType.RC4Full],
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            AutoSaveLoadDhtCache = dht, // saved whenever every torrent stops, so each engine stop or restart keeps it warm
            CacheDirectory = Path.Combine(options.StateDirectory, "cache"),
            ListenEndPoints = socks ? [] : new() { [family] = new IPEndPoint(bind, options.ListenPort) },
            // Over SOCKS5 nothing listens, but trackers reject an announce without a port.
            ReportedListenEndPoints = socks ? new() { ["ipv4"] = new IPEndPoint(IPAddress.Any, options.ListenPort) } : [],
            DhtEndPoint = dht ? new IPEndPoint(bind, options.ListenPort) : null,
            MaximumDownloadRate = Rate(_state.GlobalLimits.DownloadBytesPerSecond),
            MaximumUploadRate = Rate(_state.GlobalLimits.UploadBytesPerSecond),
        }.ToSettings();
    }

    private async Task<TorrentManager> AddToEngineAsync(SavedTorrent saved)
    {
        var settings = new TorrentSettingsBuilder { AllowDht = _engine!.Settings.DhtEndPoint is not null }.ToSettings();
        return saved.TorrentFile is { } bytes
            ? await _engine.AddAsync(Torrent.Load(bytes), saved.SavePath, settings)
            : await _engine.AddAsync(MonoMagnetLink.Parse(saved.Magnet!), saved.SavePath, settings);
    }

    /// <summary>Brings the manager in line with the saved torrent: limits, priorities (once there's metadata), running or stopped.</summary>
    private async Task ApplyAsync(Tracked tracked)
    {
        var (saved, manager) = (tracked.Saved, tracked.Manager);
        await manager.UpdateSettingsAsync(new TorrentSettingsBuilder(manager.Settings)
        {
            MaximumDownloadRate = Rate(saved.Limits.DownloadBytesPerSecond),
            MaximumUploadRate = Rate(saved.Limits.UploadBytesPerSecond),
        }.ToSettings());
        if (!tracked.PrioritiesApplied && manager.HasMetadata)
        {
            foreach (var (index, priority) in saved.Priorities.Where(p => p.Key < manager.Files.Count))
            {
                await manager.SetFilePriorityAsync(manager.Files[index], ToMono(priority));
            }

            tracked.PrioritiesApplied = true;
        }

        var shouldRun = !saved.Paused && !saved.Finished && !_state.AllPaused;
        if (shouldRun && manager.State is TorrentState.Stopped or TorrentState.Error)
        {
            await StopManagerAsync(manager); // an errored manager must stop before it can start again
            await manager.StartAsync();
        }
        else if (!shouldRun)
        {
            await StopManagerAsync(manager);
        }
    }

    /// <summary>
    /// Pauses or resumes one torrent, or with a null <paramref name="h"/> sets the pause-all flag, which leaves each torrent's own
    /// pause alone. A torrent that met its seeding limit stays stopped.
    /// </summary>
    private async Task SetPausedAsync(InfoHash? h, bool paused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            EnsureStarted();
            if (h is { } one)
            {
                var tracked = Find(one);
                tracked.Saved.Paused = paused;
                await ApplyAsync(tracked);
            }
            else
            {
                _state.AllPaused = paused;
                foreach (var tracked in _torrents.Values)
                {
                    await ApplyAsync(tracked);
                }
            }

            await _store.SaveAsync(_state, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops it (closing its connections, unlike MonoTorrent's pause), so a paused torrent sends nothing.</summary>
    private static async Task StopManagerAsync(TorrentManager manager)
    {
        if (manager.State is not (TorrentState.Stopped or TorrentState.Stopping))
        {
            await manager.StopAsync();
        }
    }

    private async Task StopEngineAsync(CancellationToken ct)
    {
        if (_engine is null)
        {
            return;
        }

        foreach (var tracked in _torrents.Values)
        {
            var sent = tracked.Manager.Monitor.DataBytesSent;
            tracked.Saved.UploadedBytes += sent >= tracked.LastSent ? sent - tracked.LastSent : sent;
        }

        await _store.SaveAsync(_state, ct);
        await _engine.StopAllAsync(TimeSpan.FromSeconds(10)); // writes fast-resume data
        _engine.Dispose();
        _engine = null;
        lock (_snapshotGate)
        {
            _torrents.Clear();
        }
    }

    private void Track(Tracked tracked)
    {
        lock (_snapshotGate)
        {
            _torrents[InfoHash.Parse(tracked.Saved.InfoHash)] = tracked;
        }
    }

    /// <summary>The source's info hash; a link or file that isn't a torrent throws <see cref="InvalidDataException"/>.</summary>
    private static (InfoHash Hash, string? Magnet, byte[]? File) Parse(TorrentSource src)
    {
        try
        {
            return src switch
            {
                Core.Modules.MagnetLink m => (HashOf(MonoMagnetLink.Parse(m.Uri).InfoHashes), m.Uri, null),
                TorrentFile f => (HashOf(Torrent.Load(f.Content.Span).InfoHashes), null, f.Content.ToArray()),
                _ => throw new ArgumentException($"Unknown torrent source {src.GetType().Name}.", nameof(src)),
            };
        }
        catch (Exception e) when (e is not ArgumentException { ParamName: nameof(src) })
        {
            // Parsing is in memory only, so any failure here means the input isn't a torrent.
            throw new InvalidDataException("This isn't a valid magnet link or .torrent file.", e);
        }
    }

    private void EnsureStarted()
    {
        if (_engine is null)
        {
            throw new InvalidOperationException("The torrent engine has not been started.");
        }
    }

    private Tracked Find(InfoHash h) =>
        _torrents.TryGetValue(h, out var tracked) ? tracked : throw new KeyNotFoundException($"No torrent {h} has been added.");

    private TorrentStatus Status(Tracked tracked)
    {
        var (saved, manager) = (tracked.Saved, tracked.Manager);
        var files = manager.HasMetadata ? manager.Files : [];
        var total = files.Where(f => f.Priority != Priority.DoNotDownload).Sum(f => f.Length);
        var progress = manager.HasMetadata ? manager.PartialProgress / 100 : 0;
        var downloaded = (long)(total * progress);
        var rate = manager.Monitor.DownloadRate;
        var state = manager.State == TorrentState.Error ? DownloadState.Error
            : saved.Finished ? DownloadState.Completed
            : saved.Paused || _state.AllPaused ? DownloadState.Paused
            : manager.State switch
            {
                TorrentState.Metadata => DownloadState.FetchingMetadata,
                TorrentState.Downloading => DownloadState.Downloading,
                TorrentState.Seeding => DownloadState.Seeding,
                TorrentState.Stopped or TorrentState.Stopping or TorrentState.Paused => DownloadState.Paused,
                _ => DownloadState.Queued,
            };
        return new TorrentStatus
        {
            InfoHash = InfoHash.Parse(saved.InfoHash),
            Name = tracked.Name,
            State = state,
            Progress = progress,
            TotalBytes = total,
            DownloadedBytes = downloaded,
            DownloadRateBytesPerSecond = rate,
            UploadRateBytesPerSecond = manager.Monitor.UploadRate,
            Peers = manager.OpenConnections,
            Seeds = manager.Peers.Seeds,
            Ratio = Ratio(tracked),
            Eta = state == DownloadState.Downloading && rate > 0 ? TimeSpan.FromSeconds((total - downloaded) / (double)rate) : null,
            Error = state == DownloadState.Error ? manager.Error?.Exception?.Message ?? manager.Error?.Reason.ToString() : null,
            Limits = saved.Limits,
            Files = [.. files.Select((f, i) => new TorrentFileStatus(
                // f.Path omits a multi-file torrent's own folder, where the files really are; callers join this to the save path.
                i, Path.GetRelativePath(manager.SavePath, f.DownloadCompleteFullPath).Replace('\\', '/'), f.Length, f.BitField.PercentComplete / 100, FromMono(f.Priority)))],
        };
    }

    private static double Ratio(Tracked tracked) =>
        tracked.Manager.HasMetadata && tracked.Manager.Torrent!.Size > 0
            ? tracked.Saved.UploadedBytes / (double)tracked.Manager.Torrent.Size
            : 0;

    /// <summary>Our 20-byte info hash: the v1 hash, or a v2 hash truncated to 20 bytes as trackers and DHT use it (BEP 52).</summary>
    private static InfoHash HashOf(InfoHashes hashes) => InfoHash.Parse(Convert.ToHexStringLower(hashes.V1OrV2.Span[..20]));

    /// <summary>MonoTorrent takes bytes per second as an int, 0 meaning unlimited.</summary>
    private static int Rate(long? bytesPerSecond) => bytesPerSecond is { } b and > 0 ? (int)Math.Min(b, int.MaxValue) : 0;

    private static Priority ToMono(FilePriority p) => p switch
    {
        FilePriority.Skip => Priority.DoNotDownload,
        FilePriority.Low => Priority.Low,
        FilePriority.High => Priority.High,
        _ => Priority.Normal,
    };

    private static FilePriority FromMono(Priority p) => p switch
    {
        Priority.DoNotDownload => FilePriority.Skip,
        < Priority.Normal => FilePriority.Low,
        > Priority.Normal => FilePriority.High,
        _ => FilePriority.Normal,
    };

    private sealed class Tracked(SavedTorrent saved, TorrentManager manager)
    {
        public SavedTorrent Saved { get; } = saved;

        public TorrentManager Manager { get; } = manager;

        public string Name => Manager.Torrent?.Name ?? Manager.MagnetLink?.Name ?? Saved.InfoHash;

        public bool PrioritiesApplied { get; set; }

        public long LastSent { get; set; }

        public DownloadState? LastState { get; set; }

        public MetadataWatch Watch { get; } = new();
    }
}
