using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Server.Events;
using MediaMan.Server.Hosting;
using MediaMan.Server.LibraryApi;
using MediaMan.Server.Torrents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MediaMan.Server.Downloads;

public enum DownloadFailure
{
    None,
    NotFound,
    FileNotFound,
    TitleNotFound,
    VpnNotReady,
    InvalidSource,
    Duplicate,
    DangerousFile,

    /// <summary>The download folder can't be created or written, e.g. its drive is disconnected.</summary>
    SaveFolderUnavailable,

    LibraryNotFound,

    /// <summary>Downloads can be adopted only by a Managed library.</summary>
    LibraryNotManaged,

    /// <summary>The chosen Managed library predates download folders (its <c>DownloadPath</c> is null), so nothing can download into it.</summary>
    LibraryHasNoDownloadFolder,

    /// <summary>The Get result's id is unknown or expired.</summary>
    ReleaseNotFound,

    /// <summary>The indexer couldn't give the release's torrent; the outcome carries the reason.</summary>
    SourceUnavailable,

    /// <summary>The title couldn't be added to the library because the metadata provider is down.</summary>
    MetadataUnavailable,
}

/// <summary>The contract's <c>Download</c>; also the data of a <c>download.updated</c> event.</summary>
public sealed record DownloadDto(
    Guid Id,
    string InfoHash,
    string Name,
    string State,
    double Progress,
    long TotalBytes,
    long DownloadedBytes,
    long DownloadRateBytesPerSecond,
    long UploadRateBytesPerSecond,
    int Peers,
    int Seeds,
    double Ratio,
    long? EtaSeconds,
    string? Error,
    Guid? TargetTitleId,
    Guid? LibraryId,
    Guid RequestedBy,
    bool AwaitingLibrary,
    double? SeedRatioLimit,
    int? SeedTimeLimitHours,
    long? DownloadLimitBytesPerSecond,
    long? UploadLimitBytesPerSecond,
    IReadOnlyList<DownloadFileDto> Files)
{
    /// <summary>
    /// The row with the engine's live status; without one (the engine isn't running) the live fields are zero.
    /// <paramref name="dataFolder"/> is where downloads go while no Managed library exists.
    /// <paramref name="playables"/> maps a file index to the Playable its import was linked to.
    /// </summary>
    public static DownloadDto From(Download row, TorrentStatus? live, string dataFolder, IReadOnlyDictionary<int, Guid> playables) => new(
        row.Id,
        row.InfoHash.Hex,
        row.Name,
        Wire.Name(live?.State ?? row.State),
        Math.Clamp(live?.Progress ?? row.Progress, 0, 1),
        live?.TotalBytes ?? 0,
        live?.DownloadedBytes ?? 0,
        live?.DownloadRateBytesPerSecond ?? 0,
        live?.UploadRateBytesPerSecond ?? 0,
        live?.Peers ?? 0,
        live?.Seeds ?? 0,
        Math.Max(live?.Ratio ?? 0, 0),
        live?.Eta is { } eta ? (long)Math.Max(eta.TotalSeconds, 0) : null,
        live?.Error,
        row.TargetTitleId,
        row.LibraryId,
        row.RequestedBy,
        row.SavePath == dataFolder && row.LibraryId is null,
        row.SeedRatioLimit,
        row.SeedTimeLimit is { } time ? (int)time.TotalHours : null,
        live?.Limits.DownloadBytesPerSecond,
        live?.Limits.UploadBytesPerSecond,
        live is null ? [] : [.. live.Files.Select(f => new DownloadFileDto(f.Index, f.Path, f.SizeBytes, Math.Clamp(f.Progress, 0, 1), Wire.Name(f.Priority), DangerousFiles.Is(f.Path), playables.TryGetValue(f.Index, out var p) ? p : null))]);
}

public sealed record DownloadFileDto(int Index, string Path, long SizeBytes, double Progress, string Priority, bool Dangerous, Guid? PlayableId);

public sealed record DownloadRemovedEvent(Guid Id);

/// <summary>
/// Downloads (SPEC §7.7, §8 torrents): a <see cref="Download"/> row is the record, the engine has the live status.
/// Torrents start only while the VPN gate is open (§7.8).
/// </summary>
public sealed class DownloadService(
    MediaManDbContext db, ITorrentEngine engine, VpnGate gate, EventBroadcaster events, IOptions<MediaManOptions> options, IClock clock, DownloadPlayables cache, DownloadImporter.Gate importGate)
{
    public const string UpdatedEventType = "download.updated";
    public const string RemovedEventType = "download.removed";

    public async Task<IReadOnlyList<DownloadDto>> ListAsync(CancellationToken ct)
    {
        var rows = await db.Downloads.AsNoTracking().ToListAsync(ct);
        var live = engine.GetAll().ToDictionary(s => s.InfoHash);
        var playables = await PlayablesAsync(db, rows, ct);
        return [.. rows.OrderByDescending(r => r.Id).Select(r => DownloadDto.From(r, live.GetValueOrDefault(r.InfoHash), options.Value.DownloadDirectory, playables.GetValueOrDefault(r.Id, _noPlayables)))];
    }

    public async Task<DownloadDto?> GetAsync(Guid id, CancellationToken ct) =>
        await db.Downloads.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct) is { } row ? await DtoAsync(row, ct) : null;

    public async Task<(DownloadDto? Download, DownloadFailure Failure)> AddAsync(
        TorrentSource source, Guid? targetTitleId, Guid? libraryId, Guid requestedBy, bool prioritizeFirstEpisodes, CancellationToken ct)
    {
        if (targetTitleId is { } titleId && !await db.Titles.AnyAsync(t => t.Id == titleId, ct))
        {
            return (null, DownloadFailure.TitleNotFound);
        }

        var (saveLibraryId, savePath, libraryFailure) = await SavePathAsync(targetTitleId, libraryId, ct);
        if (libraryFailure != DownloadFailure.None)
        {
            return (null, libraryFailure);
        }

        if (!gate.IsOpen)
        {
            return (null, DownloadFailure.VpnNotReady);
        }

        var settings = await TorrentSettings.LoadAsync(db, ct);
        try
        {
            Directory.CreateDirectory(savePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, DownloadFailure.SaveFolderUnavailable);
        }
        var seedTime = settings.SeedTimeLimitHours is { } hours ? TimeSpan.FromHours(hours) : (TimeSpan?)null;
        TorrentHandle handle;
        try
        {
            handle = await engine.AddAsync(
                source,
                new AddOptions
                {
                    SavePath = savePath,
                    SeedRatioLimit = settings.SeedRatioLimit,
                    SeedTimeLimit = seedTime,
                    StartPaused = source is TorrentFile, // its files are known now, so it starts only after the dangerous ones are skipped
                },
                ct);
        }
        catch (InvalidDataException)
        {
            return (null, DownloadFailure.InvalidSource);
        }
        catch (InvalidOperationException)
        {
            // A running engine refuses only a torrent it already has; a stopped one means the gate closed meanwhile.
            return (null, gate.IsOpen ? DownloadFailure.Duplicate : DownloadFailure.VpnNotReady);
        }

        var row = new Download
        {
            Id = Ids.New(clock),
            InfoHash = handle.InfoHash,
            Name = handle.Name,
            State = DownloadState.Queued,
            SavePath = savePath,
            TargetTitleId = targetTitleId,
            LibraryId = saveLibraryId,
            RequestedBy = requestedBy,
            SeedRatioLimit = settings.SeedRatioLimit,
            SeedTimeLimit = seedTime,
            PrioritizeFirstEpisodes = prioritizeFirstEpisodes,
        };
        if (await db.Downloads.AnyAsync(d => d.InfoHash == handle.InfoHash, ct))
        {
            // The engine had lost a torrent its row still lists; the add gave it back to that row.
            return (null, DownloadFailure.Duplicate);
        }

        db.Downloads.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            // Without its row the torrent would download invisibly; the files it has are kept.
            try
            {
                await engine.RemoveAsync(handle.InfoHash, deleteData: false, CancellationToken.None);
            }
            catch (Exception cleanup) when (cleanup is not OperationCanceledException)
            {
                // Keep the save's error, which is the one that matters.
            }

            throw;
        }

        await SkipDangerousAsync(db, engine, row, Live(row), ct);
        if (source is TorrentFile)
        {
            try
            {
                await engine.ResumeAsync(row.InfoHash, ct);
            }
            catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException)
            {
                // The gate closed or the torrent went meanwhile; it shows as paused, and the user can resume it.
            }
        }

        var dto = await DtoAsync(row, ct);
        events.Publish(UpdatedEventType, dto, Permissions.DownloadsCreate);
        return (dto, DownloadFailure.None);
    }

    public Task<(DownloadDto? Download, DownloadFailure Failure)> PauseAsync(Guid id, CancellationToken ct) =>
        ChangeAsync(id, engine.PauseAsync, ct);

    public Task<(DownloadDto? Download, DownloadFailure Failure)> ResumeAsync(Guid id, CancellationToken ct) =>
        ChangeAsync(id, engine.ResumeAsync, ct);

    /// <summary>
    /// Sets one file's priority; the index must be one of the files the engine reports, so none before a magnet's metadata.
    /// A dangerous file stays skipped (SPEC §5).
    /// </summary>
    public async Task<(DownloadDto? Download, DownloadFailure Failure)> SetFilePriorityAsync(Guid id, int index, FilePriority priority, CancellationToken ct)
    {
        var hashes = await db.Downloads.Where(d => d.Id == id).Select(d => d.InfoHash).ToListAsync(ct);
        if (priority != FilePriority.Skip && hashes.Count == 1 &&
            engine.GetAll().FirstOrDefault(s => s.InfoHash == hashes[0])?.Files.FirstOrDefault(f => f.Index == index) is { } file &&
            DangerousFiles.Is(file.Path))
        {
            return (null, DownloadFailure.DangerousFile);
        }

        return await ChangeAsync(id, async (hash, token) =>
        {
            if (engine.GetAll().FirstOrDefault(s => s.InfoHash == hash) is { } live && !live.Files.Any(f => f.Index == index))
            {
                throw new ArgumentOutOfRangeException(nameof(index), index, "No such file in the download.");
            }

            await engine.SetFilePriorityAsync(hash, index, priority, token);
            await db.DownloadFiles.Where(f => f.DownloadId == id && f.Index == index).ExecuteUpdateAsync(
                u => u.SetProperty(f => f.Priority, priority).SetProperty(f => f.Skipped, priority == FilePriority.Skip), CancellationToken.None); // the engine already has it
        }, ct);
    }

    /// <summary>
    /// Skips the dangerous files of <paramref name="row"/> the engine reports (SPEC §5), and records its files once they're
    /// known, first putting its first episodes at high priority when the row asks for it (only then, so a later choice of
    /// the user's stands). Runs on add and on every engine update, so a magnet's files are caught when its metadata arrives. Returns
    /// whether a priority changed; a stopped engine or a removed torrent changes nothing, and the next update tries again.
    /// </summary>
    public static async Task<bool> SkipDangerousAsync(MediaManDbContext db, ITorrentEngine engine, Download row, TorrentStatus? live, CancellationToken ct)
    {
        if (live is null || live.Files.Count == 0)
        {
            return false;
        }

        var stored = await db.DownloadFiles.Where(f => f.DownloadId == row.Id).ToListAsync(ct);
        var firstSight = stored.Count == 0;
        await HealPathsAsync(db, stored, live, ct);
        var first = firstSight && row.PrioritizeFirstEpisodes ? FirstEpisodes.Pick(live.Files).ToHashSet() : [];
        var changed = false;
        try
        {
            foreach (var file in live.Files.Where(f => f.Priority != FilePriority.Skip && DangerousFiles.Is(f.Path)))
            {
                await engine.SetFilePriorityAsync(row.InfoHash, file.Index, FilePriority.Skip, ct);
                changed = true;
            }

            foreach (var index in first)
            {
                await engine.SetFilePriorityAsync(row.InfoHash, index, FilePriority.High, ct);
                changed = true;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException)
        {
            return changed;
        }

        if (firstSight)
        {
            db.DownloadFiles.AddRange(live.Files.Select(f =>
            {
                var dangerous = DangerousFiles.Is(f.Path);
                var priority = dangerous ? FilePriority.Skip : first.Contains(f.Index) ? FilePriority.High : f.Priority;
                return new DownloadFile
                {
                    DownloadId = row.Id,
                    Index = f.Index,
                    Path = f.Path,
                    SizeBytes = f.SizeBytes,
                    Priority = priority,
                    Skipped = priority == FilePriority.Skip,
                    Dangerous = dangerous,
                };
            }));
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // The add and the event relay raced to record them; the other one did, so forget ours.
                foreach (var entry in db.ChangeTracker.Entries<DownloadFile>().Where(e => e.State == EntityState.Added).ToList())
                {
                    entry.State = EntityState.Detached;
                }
            }
        }

        return changed;
    }

    /// <summary>
    /// Corrects file paths recorded before 0.3.2, when the real engine left out a multi-file torrent's own folder, so the
    /// importer finds the files.
    /// </summary>
    private static async Task HealPathsAsync(MediaManDbContext db, List<DownloadFile> stored, TorrentStatus live, CancellationToken ct)
    {
        var paths = live.Files.ToDictionary(f => f.Index, f => f.Path);
        var stale = stored.Where(f => paths.TryGetValue(f.Index, out var path) && path != f.Path && f.ImportPath is null).ToList();
        foreach (var file in stale)
        {
            file.Path = paths[file.Index];
        }

        if (stale.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Replaces the download's own speed and seeding limits; the row keeps the seeding limits as its record.</summary>
    public async Task<(DownloadDto? Download, DownloadFailure Failure)> SetLimitsAsync(Guid id, TorrentSettings limits, CancellationToken ct)
    {
        var seedTime = limits.SeedTimeLimitHours is { } hours ? TimeSpan.FromHours(hours) : (TimeSpan?)null;
        return await ChangeAsync(id, async (hash, token) =>
        {
            await engine.SetSpeedLimitsAsync(hash, limits.SpeedLimits, token);
            await engine.SetSeedingLimitsAsync(hash, limits.SeedRatioLimit, seedTime, token);
            await db.Downloads.Where(d => d.Id == id).ExecuteUpdateAsync(
                u => u.SetProperty(d => d.SeedRatioLimit, limits.SeedRatioLimit).SetProperty(d => d.SeedTimeLimit, seedTime), CancellationToken.None); // the engine already has them
        }, ct);
    }

    public async Task<DownloadFailure> RemoveAsync(Guid id, bool deleteData, CancellationToken ct)
    {
        var row = await db.Downloads.SingleOrDefaultAsync(d => d.Id == id, ct);
        if (row is null)
        {
            return DownloadFailure.NotFound;
        }

        try
        {
            await engine.RemoveAsync(row.InfoHash, deleteData, ct);
        }
        catch (InvalidOperationException)
        {
            return DownloadFailure.VpnNotReady;
        }
        catch (KeyNotFoundException)
        {
            // The engine no longer has it; dropping the row is all that's left.
        }

        db.Downloads.Remove(row);
        await db.SaveChangesAsync(ct);
        cache.Forget(id);
        importGate.Forget(id);
        events.Publish(RemovedEventType, new DownloadRemovedEvent(id), Permissions.DownloadsCreate);
        return DownloadFailure.None;
    }

    /// <summary>
    /// Ties the downloads saved to the data folder, while no Managed library existed, to <paramref name="libraryId"/>
    /// and imports the finished ones now (SPEC §7.7). The torrents keep seeding from the data folder.
    /// </summary>
    public async Task<(int Adopted, DownloadFailure Failure)> AdoptAsync(Guid libraryId, DownloadImporter importer, CancellationToken ct)
    {
        var kind = await db.Libraries.Where(l => l.Id == libraryId).Select(l => (LibraryKind?)l.Kind).SingleOrDefaultAsync(ct);
        if (kind is null)
        {
            return (0, DownloadFailure.LibraryNotFound);
        }

        if (kind != LibraryKind.Managed)
        {
            return (0, DownloadFailure.LibraryNotManaged);
        }

        var folder = options.Value.DownloadDirectory;
        var rows = await db.Downloads.Where(d => d.SavePath == folder && d.LibraryId == null).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.LibraryId = libraryId;
        }

        await db.SaveChangesAsync(ct);
        foreach (var row in rows)
        {
            await importer.ProcessAsync(row, Live(row)?.State ?? row.State, ct);
        }

        return (rows.Count, DownloadFailure.None);
    }

    private async Task<(DownloadDto? Download, DownloadFailure Failure)> ChangeAsync(
        Guid id, Func<InfoHash, CancellationToken, Task> change, CancellationToken ct)
    {
        var row = await db.Downloads.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        if (row is null)
        {
            return (null, DownloadFailure.NotFound);
        }

        try
        {
            await change(row.InfoHash, ct);
        }
        catch (InvalidOperationException)
        {
            return (null, DownloadFailure.VpnNotReady);
        }
        catch (KeyNotFoundException)
        {
            return (null, DownloadFailure.NotFound);
        }
        catch (ArgumentOutOfRangeException)
        {
            return (null, DownloadFailure.FileNotFound);
        }

        row = await db.Downloads.AsNoTracking().SingleAsync(d => d.Id == id, ct); // a change may have updated the row
        var dto = await DtoAsync(row, ct);
        events.Publish(UpdatedEventType, dto, Permissions.DownloadsCreate);
        return (dto, DownloadFailure.None);
    }

    /// <summary>
    /// The chosen Managed library and its download folder; without a choice, the oldest Managed library that fits the target
    /// title (movies to a Movies or Mixed library, shows to any other), else any Managed library, else the data directory's
    /// with no library (SPEC §7.7 step 1).
    /// </summary>
    private async Task<(Guid? LibraryId, string Path, DownloadFailure Failure)> SavePathAsync(
        Guid? targetTitleId, Guid? libraryId, CancellationToken ct)
    {
        if (libraryId is { } chosenId)
        {
            var chosen = await db.Libraries.AsNoTracking().Where(l => l.Id == chosenId)
                .Select(l => new { l.Kind, l.DownloadPath }).SingleOrDefaultAsync(ct);
            return chosen switch
            {
                null => (null, "", DownloadFailure.LibraryNotFound),
                { Kind: LibraryKind.Managed, DownloadPath: { } path } => (chosenId, path, DownloadFailure.None),
                { Kind: LibraryKind.Managed } => (null, "", DownloadFailure.LibraryHasNoDownloadFolder),
                _ => (null, "", DownloadFailure.LibraryNotManaged),
            };
        }

        var managed = await db.Libraries.AsNoTracking()
            .Where(l => l.Kind == LibraryKind.Managed && l.DownloadPath != null)
            .OrderBy(l => l.Id)
            .Select(l => new { l.Id, l.ContentType, l.DownloadPath })
            .ToListAsync(ct);
        var kind = targetTitleId is { } id
            ? await db.Titles.Where(t => t.Id == id).Select(t => (TitleKind?)t.Kind).SingleOrDefaultAsync(ct)
            : null;
        var pick = managed.FirstOrDefault(l => Fits(l.ContentType, kind)) ?? managed.FirstOrDefault();
        return pick is null ? (null, options.Value.DownloadDirectory, DownloadFailure.None) : (pick.Id, pick.DownloadPath!, DownloadFailure.None);
    }

    /// <summary>Why a download can't go into the chosen library, <see cref="DownloadFailure.None"/> when it can or none was chosen.</summary>
    public async Task<DownloadFailure> CheckLibraryAsync(Guid? libraryId, CancellationToken ct) =>
        libraryId is null ? DownloadFailure.None : (await SavePathAsync(null, libraryId, ct)).Failure;

    /// <summary>Movies go to a Movies or Mixed library, shows to any other; with no title nothing fits.</summary>
    internal static bool Fits(ContentType library, TitleKind? title) => title switch
    {
        TitleKind.Movie => library is ContentType.Movies or ContentType.Mixed,
        TitleKind.Show => library is not ContentType.Movies,
        _ => false,
    };

    private async Task<DownloadDto> DtoAsync(Download row, CancellationToken ct) =>
        DownloadDto.From(row, Live(row), options.Value.DownloadDirectory, (await PlayablesAsync(db, [row], ct)).GetValueOrDefault(row.Id, _noPlayables));

    private static readonly Dictionary<int, Guid> _noPlayables = [];

    /// <summary>
    /// Per download, the Playable each placed file is linked to (its first part), found through the file now in the library,
    /// so a match fixed later shows. Files not placed, not scanned yet, or gone from the library have none.
    /// </summary>
    internal static async Task<Dictionary<Guid, Dictionary<int, Guid>>> PlayablesAsync(MediaManDbContext db, IReadOnlyCollection<Download> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var links = await (
            from f in db.DownloadFiles
            where ids.Contains(f.DownloadId) && f.ImportPath != null
            join m in db.MediaFiles on f.ImportPath equals m.Path
            where m.MissingSince == null
            join l in db.FileLinks on m.Id equals l.MediaFileId
            select new { f.DownloadId, f.Index, l.PlayableId, l.Part }).ToListAsync(ct);
        return links.GroupBy(l => l.DownloadId).ToDictionary(
            g => g.Key,
            g => g.GroupBy(l => l.Index).ToDictionary(i => i.Key, i => i.MinBy(l => l.Part)!.PlayableId));
    }

    /// <summary>
    /// After a scan linked files: a <c>download.updated</c> for each download still in the engine with a file in the library,
    /// so a file that just became playable shows without waiting for the engine's next update.
    /// </summary>
    public async Task AnnouncePlayableAsync(CancellationToken ct)
    {
        var live = engine.GetAll().ToDictionary(s => s.InfoHash);
        if (live.Count == 0)
        {
            return;
        }

        var rows = (await db.Downloads.AsNoTracking().ToListAsync(ct)).Where(r => live.ContainsKey(r.InfoHash)).ToList();
        var playables = await PlayablesAsync(db, rows, ct);
        foreach (var row in rows)
        {
            cache.Set(row.Id, playables.GetValueOrDefault(row.Id, _noPlayables));
        }

        foreach (var row in rows.Where(r => playables.ContainsKey(r.Id)))
        {
            events.Publish(UpdatedEventType, DownloadDto.From(row, live[row.InfoHash], options.Value.DownloadDirectory, playables[row.Id]), Permissions.DownloadsCreate);
        }
    }

    /// <summary>After a Fix match: announces only when the relinked file is one a download placed in the library.</summary>
    public async Task AnnounceRelinkedAsync(Guid mediaFileId, CancellationToken ct)
    {
        if (await db.MediaFiles.AnyAsync(m => m.Id == mediaFileId && db.DownloadFiles.Any(f => f.ImportPath == m.Path), ct))
        {
            await AnnouncePlayableAsync(ct);
        }
    }

    private TorrentStatus? Live(Download row) => engine.GetAll().FirstOrDefault(s => s.InfoHash == row.InfoHash);
}
