using System.Security.Cryptography;
using System.Text;
using System.Web;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;

namespace MediaMan.Fakes;

/// <summary>A file a declared torrent contains. <see cref="Path"/> is relative to the save path, with '/' separators.</summary>
public sealed record FakeTorrentFile(string Path, long SizeBytes);

/// <summary>
/// An in-memory <see cref="ITorrentEngine"/> (SPEC §10.4). Tests <see cref="Declare"/> what a source contains,
/// then step it with <see cref="Advance"/> and <see cref="Complete"/>; completion writes the wanted files
/// (zero-filled, at their declared size) under the save path. Pause and resume calls and every network config are recorded.
/// </summary>
public sealed class FakeTorrentEngine : ITorrentEngine
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Declared> _declared = [];
    private readonly Dictionary<InfoHash, Entry> _torrents = [];
    private readonly List<TorrentNetworkConfig> _started = [];
    private readonly List<string> _calls = [];
    private SpeedLimits _globalLimits = SpeedLimits.Unlimited;
    private bool _allPaused;

    public event EventHandler<TorrentEvent>? Changed;

    /// <summary>Every config passed to <see cref="StartAsync"/>, in order.</summary>
    public IReadOnlyList<TorrentNetworkConfig> Started
    {
        get
        {
            lock (_gate)
            {
                return [.. _started];
            }
        }
    }

    /// <summary>The pause and resume calls, in order: <c>Pause {hex}</c>, <c>Resume {hex}</c>, <c>PauseAll</c>, <c>ResumeAll</c>.</summary>
    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>The global speed limits last set.</summary>
    public SpeedLimits GlobalLimits
    {
        get
        {
            lock (_gate)
            {
                return _globalLimits;
            }
        }
    }

    /// <summary>The speed limits last set on <paramref name="h"/>, unlimited if none were.</summary>
    public SpeedLimits LimitsOf(InfoHash h)
    {
        lock (_gate)
        {
            return _torrents.TryGetValue(h, out var entry) ? entry.Limits : SpeedLimits.Unlimited;
        }
    }

    /// <summary>The seeding limits <paramref name=h/> has, from the add or <see cref="SetSeedingLimitsAsync"/>.</summary>
    public (double? RatioLimit, TimeSpan? TimeLimit) SeedingLimitsOf(InfoHash h)
    {
        lock (_gate)
        {
            var entry = Find(h);
            return (entry.SeedRatioLimit, entry.SeedTimeLimit);
        }
    }

    /// <summary>
    /// Declares what <paramref name="source"/> contains. The info hash is the magnet's <c>xt=urn:btih:</c> if it has one,
    /// otherwise derived from a hash of the source, so it is stable across runs. With <paramref name="metadataLater"/> the
    /// torrent reports no files and stays fetching metadata until <see cref="ArriveMetadata"/>, like a real magnet.
    /// </summary>
    public InfoHash Declare(TorrentSource source, string name, IReadOnlyList<FakeTorrentFile> files, bool metadataLater = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(files);
        var key = KeyOf(source);
        var hash = source is MagnetLink magnet && HashFromMagnet(magnet.Uri) is { } fromMagnet
            ? fromMagnet
            : InfoHash.Parse(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 20)));
        lock (_gate)
        {
            _declared[key] = new Declared(hash, name, [.. files], metadataLater);
        }

        return hash;
    }

    /// <summary>When set, <see cref="StartAsync"/> throws it and records nothing.</summary>
    public Exception? StartFailure { get; set; }

    public Task StartAsync(TorrentNetworkConfig net, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(net);
        if (StartFailure is { } failure)
        {
            return Task.FromException(failure);
        }

        lock (_gate)
        {
            _started.Add(net);
        }

        return Task.CompletedTask;
    }

    public Task<TorrentHandle> AddAsync(TorrentSource src, AddOptions opts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(src);
        ArgumentNullException.ThrowIfNull(opts);
        lock (_gate)
        {
            EnsureStarted();
            if (!_declared.TryGetValue(KeyOf(src), out var declared))
            {
                throw new InvalidDataException("The fake torrent engine has no declared torrent for this source; call Declare first.");
            }

            if (_torrents.ContainsKey(declared.Hash))
            {
                throw new InvalidOperationException($"Torrent {declared.Hash} has already been added.");
            }

            _torrents[declared.Hash] = new Entry(declared, opts.SavePath)
            {
                HasMetadata = !declared.MetadataLater,
                Paused = opts.StartPaused,
                SeedRatioLimit = opts.SeedRatioLimit,
                SeedTimeLimit = opts.SeedTimeLimit,
            };
            return Task.FromResult(new TorrentHandle(declared.Hash, declared.Name));
        }
    }

    public Task PauseAsync(InfoHash h, CancellationToken ct) => SetPaused(h, paused: true, $"Pause {h}");

    public Task ResumeAsync(InfoHash h, CancellationToken ct) => SetPaused(h, paused: false, $"Resume {h}");

    public Task PauseAllAsync(CancellationToken ct) => SetPaused(null, paused: true, "PauseAll");

    public Task ResumeAllAsync(CancellationToken ct) => SetPaused(null, paused: false, "ResumeAll");

    public Task RemoveAsync(InfoHash h, bool deleteData, CancellationToken ct)
    {
        Entry entry;
        lock (_gate)
        {
            EnsureStarted();
            entry = Find(h);
            _torrents.Remove(h);
        }

        if (deleteData)
        {
            // Only completed files exist; File.Delete throws on Windows when the folder is missing.
            foreach (var path in entry.Declared.Files.Select(entry.FullPath).Where(File.Exists))
            {
                File.Delete(path);
            }
        }

        return Task.CompletedTask;
    }

    public Task SetFilePriorityAsync(InfoHash h, int fileIndex, FilePriority p, CancellationToken ct)
    {
        lock (_gate)
        {
            EnsureStarted();
            var entry = Find(h);
            ArgumentOutOfRangeException.ThrowIfNegative(fileIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(fileIndex, entry.Priorities.Length);
            entry.Priorities[fileIndex] = p;
        }

        return Task.CompletedTask;
    }

    public Task SetSpeedLimitsAsync(InfoHash? h, SpeedLimits limits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(limits);
        lock (_gate)
        {
            EnsureStarted();
            if (h is { } one)
            {
                Find(one).Limits = limits;
            }
            else
            {
                _globalLimits = limits;
            }
        }

        return Task.CompletedTask;
    }

    public Task SetSeedingLimitsAsync(InfoHash h, double? ratioLimit, TimeSpan? timeLimit, CancellationToken ct)
    {
        lock (_gate)
        {
            EnsureStarted();
            var entry = Find(h);
            entry.SeedRatioLimit = ratioLimit;
            entry.SeedTimeLimit = timeLimit;
        }

        return Task.CompletedTask;
    }

    /// <summary>When set, <see cref="GetAll"/> throws it.</summary>
    public Exception? GetAllFailure { get; set; }

    public IReadOnlyList<TorrentStatus> GetAll()
    {
        if (GetAllFailure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            return [.. _torrents.Values.Select(e => e.Status(_allPaused))];
        }
    }

    /// <summary>Adds <paramref name="percent"/> points of progress (0–100); reaching 100 completes the torrent.</summary>
    public void Advance(InfoHash h, double percent)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(percent);
        TorrentStatus? status = null;
        lock (_gate)
        {
            var entry = Downloading(h);
            var next = entry.Progress + (percent / 100);
            if (next < 1 - 1e-9) // so fractional steps like 3 x 33.333 still complete
            {
                entry.Progress = next;
                status = entry.Status(_allPaused);
            }
        }

        if (status is null)
        {
            Complete(h);
        }
        else
        {
            Changed?.Invoke(this, new TorrentEvent(TorrentEventKind.Progress, status));
        }
    }

    /// <summary>Finishes the torrent: writes its wanted files under the save path and moves it to seeding.</summary>
    public void Complete(InfoHash h)
    {
        TorrentStatus status;
        lock (_gate)
        {
            var entry = Downloading(h);
            for (var i = 0; i < entry.Declared.Files.Length; i++)
            {
                if (entry.Priorities[i] != FilePriority.Skip && !entry.FileDone[i])
                {
                    entry.WriteFile(i);
                }
            }

            entry.Progress = 1;
            status = entry.Status(_allPaused);
        }

        Changed?.Invoke(this, new TorrentEvent(TorrentEventKind.Completed, status));
    }

    /// <summary>Finishes one file while the rest still download, as a real engine reports a file with all its pieces.</summary>
    public void CompleteFile(InfoHash h, int index)
    {
        TorrentStatus status;
        lock (_gate)
        {
            var entry = Downloading(h);
            entry.WriteFile(index);
            status = entry.Status(_allPaused);
        }

        Changed?.Invoke(this, new TorrentEvent(TorrentEventKind.Progress, status));
    }

    /// <summary>Ends seeding, as the real engine does once the seeding limits are met: the torrent is then completed.</summary>
    public void FinishSeeding(InfoHash h)
    {
        TorrentStatus status;
        lock (_gate)
        {
            var entry = Find(h);
            entry.Finished = true;
            status = entry.Status(_allPaused);
        }

        Changed?.Invoke(this, new TorrentEvent(TorrentEventKind.Progress, status));
    }

    /// <summary>The metadata of a torrent declared with <c>metadataLater</c> arrives: its files appear in a progress event.</summary>
    public void ArriveMetadata(InfoHash h)
    {
        TorrentStatus status;
        lock (_gate)
        {
            var entry = Find(h);
            entry.HasMetadata = true;
            status = entry.Status(_allPaused);
        }

        Changed?.Invoke(this, new TorrentEvent(TorrentEventKind.Progress, status));
    }

    /// <summary>Puts the torrent in the error state with <paramref name="error"/> and raises an error event.</summary>
    public void Fail(InfoHash h, string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        TorrentStatus status;
        lock (_gate)
        {
            var entry = Find(h);
            entry.Error = error;
            status = entry.Status(_allPaused);
        }

        Changed?.Invoke(this, new TorrentEvent(TorrentEventKind.Error, status));
    }

    /// <summary>Pauses or resumes one torrent, or with a null <paramref name="h"/> sets the pause-all flag, which leaves each torrent's own pause alone.</summary>
    private Task SetPaused(InfoHash? h, bool paused, string call)
    {
        lock (_gate)
        {
            EnsureStarted();
            if (h is { } one)
            {
                Find(one).Paused = paused;
            }
            else
            {
                _allPaused = paused;
            }

            _calls.Add(call);
        }

        return Task.CompletedTask;
    }

    private void EnsureStarted()
    {
        if (_started.Count == 0)
        {
            throw new InvalidOperationException("The torrent engine has not been started.");
        }
    }

    private Entry Find(InfoHash h) =>
        _torrents.TryGetValue(h, out var entry) ? entry : throw new KeyNotFoundException($"No torrent {h} has been added.");

    private Entry Downloading(InfoHash h)
    {
        var entry = Find(h);
        if (entry.Paused || _allPaused || entry.Progress >= 1 || entry.Error is not null)
        {
            throw new InvalidOperationException($"Torrent {h} is {entry.Status(_allPaused).State}, so it can't make progress.");
        }

        return entry;
    }

    private static string KeyOf(TorrentSource source) => source switch
    {
        MagnetLink m => "magnet:" + m.Uri,
        TorrentFile f => "torrent:" + Convert.ToHexString(f.Content.Span),
        _ => throw new ArgumentException($"Unknown torrent source {source.GetType().Name}.", nameof(source)),
    };

    private static InfoHash? HashFromMagnet(string uri)
    {
        const string prefix = "urn:btih:";
        var q = uri.IndexOf('?', StringComparison.Ordinal);
        var xt = HttpUtility.ParseQueryString(q >= 0 ? uri[(q + 1)..] : string.Empty).GetValues("xt")
            ?.FirstOrDefault(v => v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return InfoHash.TryParse(xt?[prefix.Length..], out var hash) ? hash : null;
    }

    private sealed record Declared(InfoHash Hash, string Name, FakeTorrentFile[] Files, bool MetadataLater);

    private sealed class Entry(Declared declared, string savePath)
    {
        public Declared Declared { get; } = declared;

        public FilePriority[] Priorities { get; } = [.. declared.Files.Select(_ => FilePriority.Normal)];

        public bool HasMetadata { get; set; }

        public bool Paused { get; set; }

        public double Progress { get; set; }

        public string? Error { get; set; }

        public bool Finished { get; set; }

        public SpeedLimits Limits { get; set; } = SpeedLimits.Unlimited;

        public double? SeedRatioLimit { get; set; }

        public TimeSpan? SeedTimeLimit { get; set; }

        public bool[] FileDone { get; } = new bool[declared.Files.Length];

        public string FullPath(FakeTorrentFile file) => Path.Combine([savePath, .. file.Path.Split('/')]);

        public void WriteFile(int index)
        {
            var path = FullPath(Declared.Files[index]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = File.Create(path))
            {
                stream.SetLength(Declared.Files[index].SizeBytes);
            }

            FileDone[index] = true;
        }

        public TorrentStatus Status(bool allPaused)
        {
            var total = Declared.Files.Where((_, i) => Priorities[i] != FilePriority.Skip).Sum(f => f.SizeBytes);
            return new TorrentStatus
            {
                InfoHash = Declared.Hash,
                Name = Declared.Name,
                State = Error is not null ? DownloadState.Error
                    : Finished ? DownloadState.Completed
                    : Paused || allPaused ? DownloadState.Paused
                    : !HasMetadata ? DownloadState.FetchingMetadata
                    : Progress >= 1 ? DownloadState.Seeding
                    : DownloadState.Downloading,
                Progress = Progress,
                TotalBytes = total,
                DownloadedBytes = (long)(total * Progress),
                Error = Error,
                Limits = Limits,
                Files = !HasMetadata ? [] : [.. Declared.Files.Select((f, i) => new TorrentFileStatus(
                    i, f.Path, f.SizeBytes, Priorities[i] == FilePriority.Skip ? 0 : FileDone[i] ? 1 : Progress, Priorities[i]))],
            };
        }
    }
}
