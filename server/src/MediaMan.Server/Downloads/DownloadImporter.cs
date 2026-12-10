using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Library.Matching;
using MediaMan.Library.Scanning;
using MediaMan.Parsing;
using MediaMan.Server.Events;
using MediaMan.Server.LibraryApi;
using MediaMan.Server.Scanning;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.Downloads;

/// <summary>Links <paramref name="source"/> at <paramref name="destination"/>; false when it can't (another volume).</summary>
public delegate bool FileLinker(string source, string destination);

/// <summary>The data of a <c>download.imported</c> event: <see cref="Files"/> files just placed in the library.</summary>
public sealed record DownloadImportedEvent(Guid Id, Guid LibraryId, int Files);

/// <summary>
/// Imports a download into its Managed library file by file as each finishes (SPEC §7.7 steps 2–4). Each video file gets a place in the
/// managed layout, named after the target title, else after its parsed name. It is hardlinked there right away, or,
/// on another volume, moved there once the engine reports the seeding limits met. Then the library is scanned: the
/// scan probes and parses the files, and links them to the target title through a <see cref="MatchOverride"/>, else
/// matches them as in §7.2.
/// </summary>
public sealed partial class DownloadImporter(
    MediaManDbContext db, ITorrentEngine engine, ScanCoordinator scans, EventBroadcaster events, FileLinker link, IClock clock, DownloadImporter.Gate gate, ILogger<DownloadImporter> logger)
{
    public const string ImportedEventType = "download.imported";

    /// <summary>One per host: imports run one at a time across the scoped importers.</summary>
    public sealed class Gate
    {
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>Each download's state and finished files at its last complete pass, so an unchanged engine tick costs nothing. Used under <see cref="Semaphore"/>.</summary>
        internal Dictionary<Guid, (DownloadState State, HashSet<int>? Finished)> Done { get; } = [];

        /// <summary>Drops a removed download, so its last pass isn't kept for the life of the server.</summary>
        internal async Task ForgetAsync(Guid downloadId, CancellationToken ct)
        {
            await Semaphore.WaitAsync(ct);
            try
            {
                Done.Remove(downloadId);
            }
            finally
            {
                Semaphore.Release();
            }
        }
    }

    private int _placed;

    /// <summary>
    /// Runs on every update of a download and on startup, so it's idempotent: each finished file is imported once,
    /// and its waiting files are moved once <paramref name="state"/> is <see cref="DownloadState.Completed"/>.
    /// </summary>
    public async Task ProcessAsync(Download row, DownloadState state, CancellationToken ct)
    {
        // One import at a time: the adopt request and the event relay can reach the same download together.
        await gate.Semaphore.WaitAsync(ct);
        try
        {
            await ProcessOneAsync(row, state, ct);
        }
        finally
        {
            gate.Semaphore.Release();
        }
    }

    private async Task ProcessOneAsync(Download row, DownloadState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        var finished = Finished(row, state);
        if (finished is { Count: 0 } || (gate.Done.TryGetValue(row.Id, out var done) && done.State == state
            && (done.Finished is null ? finished is null : finished is not null && done.Finished.SetEquals(finished))))
        {
            return;
        }

        var files = await db.DownloadFiles.Where(f => f.DownloadId == row.Id).OrderBy(f => f.Index).ToListAsync(ct);
        var library = files.Count == 0 ? null : await LibraryOfAsync(row, ct);
        if (library is null)
        {
            // No files known yet, or saved to the data folder with no Managed library to import into. That includes a
            // row the event relay loaded just before an adopt set its LibraryId: skipping it is harmless, because the
            // adopt request then imports the same download itself, behind the same gate.
            return;
        }

        _placed = 0;
        var complete = false;
        try
        {
            var unplaced = files.Where(f => f.ImportPath is null && (finished is null || finished.Contains(f.Index)) && IsImportable(row, f)).ToList();
            if (unplaced.Count > 0)
            {
                await PlaceAsync(row, library, unplaced, ct);
            }

            if (state == DownloadState.Completed && files.Any(f => f.AwaitingMove))
            {
                await MoveWaitingAsync(row, files, ct);
            }

            complete = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogImportFailed(logger, row.Name, e); // the next update or restart tries again
        }

        // A file left unplaced without an error waits for the move once Completed, so nothing here needs retrying before then.
        // Never for Completed: moving waiting files may still wait for the engine to start, and the sweep then tries again.
        if (complete && state != DownloadState.Completed)
        {
            gate.Done[row.Id] = (state, finished);
        }

        // Counted as they go, so files placed before a failure part way are still scanned and announced.
        if (_placed > 0)
        {
            scans.Request(library.Id);
            events.Publish(ImportedEventType, new DownloadImportedEvent(row.Id, library.Id, _placed), Permissions.DownloadsCreate);
        }
    }

    /// <summary>
    /// The files ready to import: null for all of them once the download is seeding or completed, else those the engine
    /// reports fully downloaded, so a season pack's first episode is imported while the rest download (SPEC §7.7).
    /// Null means every file; an empty set means none yet (or the torrent isn't in the engine), and nothing is imported.
    /// </summary>
    private HashSet<int>? Finished(Download row, DownloadState state) => state is DownloadState.Seeding or DownloadState.Completed
        ? null
        : engine.GetAll().FirstOrDefault(s => s.InfoHash == row.InfoHash)?.Files.Where(f => f.Progress >= 1).Select(f => f.Index).ToHashSet() ?? [];

    /// <summary>
    /// The Managed library that adopted the download, else the one it was saved for: of those using its download folder, the one fitting the target
    /// title, else the oldest, as <see cref="DownloadService"/> chose the folder.
    /// </summary>
    private async Task<Core.Domain.Library?> LibraryOfAsync(Download row, CancellationToken ct)
    {
        if (row.LibraryId is { } adoptedBy)
        {
            return await db.Libraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == adoptedBy && l.Kind == LibraryKind.Managed, ct);
        }

        var libraries = await db.Libraries.AsNoTracking()
            .Where(l => l.Kind == LibraryKind.Managed && l.DownloadPath == row.SavePath)
            .OrderBy(l => l.Id)
            .ToListAsync(ct);
        var kind = row.TargetTitleId is { } id
            ? await db.Titles.Where(t => t.Id == id).Select(t => (TitleKind?)t.Kind).SingleOrDefaultAsync(ct)
            : null;
        return libraries.FirstOrDefault(l => DownloadService.Fits(l.ContentType, kind)) ?? libraries.FirstOrDefault();
    }

    private async Task PlaceAsync(Download row, Core.Domain.Library library, List<DownloadFile> files, CancellationToken ct)
    {
        var root = library.RootPaths[0];
        var title = row.TargetTitleId is { } id ? await db.Titles.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct) : null;
        var externalRoots = (await db.Libraries.AsNoTracking().Where(l => l.Kind == LibraryKind.External).Select(l => l.RootPaths).ToListAsync(ct))
            .SelectMany(r => r).ToList();
        var taken = (await db.DownloadFiles.Where(f => f.ImportPath != null).Select(f => f.ImportPath!).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var overrides = await db.MatchOverrides.Where(o => o.LibraryId == library.Id).ToDictionaryAsync(o => o.Path, ct);

        foreach (var file in files)
        {
            var segments = file.Path.Split('/');
            var name = segments[^1];
            var parents = segments[..^1];
            var parsed = ReleaseParser.Parse(name, parents);
            var kind = title?.Kind ?? MatchScorer.ExpectedKind(parsed);
            var titleName = title?.Name ?? parsed.Title ?? row.Name;
            var year = title is null ? parsed.Year : title.Year;
            var folder = kind == TitleKind.Movie
                ? ManagedLayout.MovieFolder(root, titleName, year)
                : ManagedLayout.SeasonFolder(root, titleName, year, parsed.Season ?? 1); // shortcut: absolute-numbered or unnumbered episodes go to Season 01, until a match can rename managed folders
            var destination = FreePath(folder, name, taken);
            if (externalRoots.Any(r => LibraryRoots.IsUnder(destination, r)))
            {
                LogUnderExternalRoot(logger, row.Name);
                continue; // can't happen for a Managed root (checked clear of every library), but never write there (SPEC §5)
            }

            file.ImportPath = destination;
            file.AwaitingMove = true;
            if (title?.ExternalIds.Tmdb is { } tmdb && (kind == TitleKind.Movie || parsed.Episodes.Count > 0 || parsed.AbsoluteEpisode is not null))
            {
                if (!overrides.TryGetValue(destination, out var chosen))
                {
                    chosen = new MatchOverride { Id = Ids.New(clock), LibraryId = library.Id, Path = destination };
                    db.MatchOverrides.Add(chosen);
                }

                chosen.TitleRef = new ExternalId(ExternalProviders.Tmdb, tmdb);
                chosen.Kind = kind;
                chosen.Season = kind == TitleKind.Movie ? null : parsed.Season;
                chosen.Episodes = kind == TitleKind.Movie ? [] : [.. parsed.Episodes];
                chosen.AbsoluteEpisode = kind == TitleKind.Movie ? null : parsed.AbsoluteEpisode;
            }

            // Recorded before linking, so a failure part way leaves a file waiting to be moved, never linked twice.
            await db.SaveChangesAsync(ct);
            Directory.CreateDirectory(folder);
            if (link(Path.Combine([row.SavePath, .. segments]), destination))
            {
                file.AwaitingMove = false;
                await db.SaveChangesAsync(ct);
                _placed++;
            }
            else
            {
                LogNotLinked(logger, destination); // another volume, or no hardlinks here: moved once seeding ends
            }
        }

    }

    /// <summary>A wanted video file on disk: not skipped or dangerous, not a sample or an extra (as the scan sees them).</summary>
    private static bool IsImportable(Download row, DownloadFile file)
    {
        var segments = file.Path.Split('/');
        return !file.Skipped && !file.Dangerous
            && ScanRules.ShouldScan(segments[^1], file.SizeBytes)
            && !segments[..^1].Any(ScanRules.IsExtrasFolder)
            && File.Exists(Path.Combine([row.SavePath, .. segments]));
    }

    /// <summary>Seeding is over: the torrent leaves the engine (its files kept), then its waiting files move into place.</summary>
    private async Task MoveWaitingAsync(Download row, List<DownloadFile> files, CancellationToken ct)
    {
        try
        {
            await engine.RemoveAsync(row.InfoHash, deleteData: false, ct);
        }
        catch (KeyNotFoundException)
        {
            // Already out of the engine, e.g. a move that failed half way.
        }
        catch (InvalidOperationException)
        {
            return; // the engine isn't running; moving its files now could make it fetch them again when it starts
        }

        foreach (var file in files.Where(f => f.AwaitingMove))
        {
            var source = Path.Combine([row.SavePath, .. file.Path.Split('/')]);
            if (file.ImportPath is { } destination && !File.Exists(destination) && File.Exists(source))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(source, destination);
                _placed++;
            }

            // Moved, already in place (linked before a crash), or gone from both: either way nothing waits any more.
            file.AwaitingMove = false;
            await db.SaveChangesAsync(ct);
        }

    }

    /// <summary><paramref name="fileName"/> in <paramref name="folder"/>, or <c>name (2).ext</c> and on if that's taken.</summary>
    private static string FreePath(string folder, string fileName, HashSet<string> taken)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var path = Path.Combine(folder, fileName);
        for (var n = 2; File.Exists(path) || !taken.Add(path); n++)
        {
            path = Path.Combine(folder, $"{stem} ({n}){extension}");
        }

        return path;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The download {Name} couldn't be imported yet")]
    private static partial void LogImportFailed(ILogger logger, string name, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Couldn't hardlink {Path}; it moves there once seeding ends")]
    private static partial void LogNotLinked(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "The import of {Name} was refused: its place in the layout is under an External library")]
    private static partial void LogUnderExternalRoot(ILogger logger, string name);
}
