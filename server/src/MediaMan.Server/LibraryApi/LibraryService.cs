using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Data;
using MediaMan.Server.Hosting;
using MediaMan.Server.Scanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MediaMan.Server.LibraryApi;

public sealed record LibraryCreateRequest(
    string? Name, string? ContentType, IReadOnlyList<string?>? RootPaths, int? ScanIntervalMinutes, string? Kind = null, string? DownloadPath = null);

public sealed record LibraryUpdateRequest(
    string? Name, string? ContentType, IReadOnlyList<string?>? RootPaths, int? ScanIntervalMinutes, string? DownloadPath = null);

public enum LibraryFailure
{
    /// <summary>Some fields are invalid; <see cref="LibraryOutcome.Errors"/> says which.</summary>
    Invalid,
    NotFound,

    /// <summary>The library's scan is running, so its roots can't change.</summary>
    ScanRunning,
}

public sealed record LibraryOutcome(LibraryDto? Library, LibraryFailure? Failure = null, IDictionary<string, string[]>? Errors = null)
{
    public static LibraryOutcome Failed(LibraryFailure failure) => new(null, failure);
}

/// <summary>
/// Adds, changes and removes External libraries (SPEC §8 libraries). Roots are only read, never written; removing a
/// root or a library deletes database rows only (SPEC §5).
/// </summary>
public sealed class LibraryService(
    MediaManDbContext db,
    LibraryQueries queries,
    ScanCoordinator scans,
    IOptions<MediaManOptions> options,
    IClock clock)
{
    /// <summary>Default full-scan interval, 6 hours (PLAN 2.8).</summary>
    public const int DefaultScanIntervalMinutes = 360;

    public const int MaximumNameLength = 100;
    public const int MaximumRoots = 20;
    public const int MinimumScanIntervalMinutes = 15;
    public const int MaximumScanIntervalMinutes = 7 * 24 * 60;

    // Overlap checks read every library's roots, so changes to roots run one at a time.
    private static readonly SemaphoreSlim _writes = new(1, 1);

    public async Task<LibraryOutcome> CreateAsync(LibraryCreateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!Wire.TryParse<ContentType>(request.ContentType, out var contentType))
        {
            errors["contentType"] = [ContentTypeMessage];
        }

        var kind = LibraryKind.External;
        if (request.Kind is not null && !Wire.TryParse(request.Kind, out kind))
        {
            errors["kind"] = ["Choose External (MediaMan only reads it) or Managed (downloads are organized into it)."];
        }

        var name = ReadName(request.Name, errors);
        var interval = ReadInterval(request.ScanIntervalMinutes, errors);

        await _writes.WaitAsync(ct);
        try
        {
            var others = await OthersAsync(libraryId: null, ct);
            var roots = ReadRoots(request.RootPaths, kind, others, errors);
            var downloadPath = ReadDownloadPath(kind, request.DownloadPath, required: true, roots, others, errors);
            if (errors.Count == 0 && kind == LibraryKind.Managed)
            {
                PrepareManagedFolders(roots[0], downloadPath!, errors);
            }

            if (errors.Count > 0)
            {
                return new LibraryOutcome(null, LibraryFailure.Invalid, errors);
            }

            var library = new Core.Domain.Library
            {
                Id = Ids.New(clock),
                Name = name ?? LibraryRoots.NameOf(roots[0]),
                Kind = kind,
                ContentType = contentType,
                RootPaths = roots,
                ScanIntervalMinutes = interval ?? DefaultScanIntervalMinutes,
                DownloadPath = downloadPath,
            };
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
            QueueScan(library.Id);
            return new LibraryOutcome(await queries.GetLibraryAsync(library.Id, ct));
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task<LibraryOutcome> UpdateAsync(Guid libraryId, LibraryUpdateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _writes.WaitAsync(ct);
        try
        {
            var library = await db.Libraries.FirstOrDefaultAsync(l => l.Id == libraryId, ct);
            if (library is null)
            {
                return LibraryOutcome.Failed(LibraryFailure.NotFound);
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var contentType = library.ContentType;
            if (request.ContentType is not null && !Wire.TryParse(request.ContentType, out contentType))
            {
                errors["contentType"] = [ContentTypeMessage];
            }

            var name = request.Name is null ? null : ReadName(request.Name, errors) ?? Invalid(errors, "name", "Enter a name for the library.");
            var interval = ReadInterval(request.ScanIntervalMinutes, errors);
            var others = await OthersAsync(libraryId, ct);
            var roots = request.RootPaths is null ? null : ReadRoots(request.RootPaths, library.Kind, others, errors);

            // New roots are checked against the download folder too, so it's read again when either changes.
            var downloadInput = request.DownloadPath ?? (roots is null ? null : library.DownloadPath);
            var downloadPath = ReadDownloadPath(library.Kind, downloadInput, required: false, roots ?? library.RootPaths, others, errors);
            if (errors.Count > 0)
            {
                return new LibraryOutcome(null, LibraryFailure.Invalid, errors);
            }

            var removed = roots is null ? [] : library.RootPaths.Where(r => !roots.Any(k => k.Equals(r, LibraryRoots.Comparison))).ToList();
            var added = roots is not null && roots.Any(r => !library.RootPaths.Any(k => k.Equals(r, LibraryRoots.Comparison)));
            if ((removed.Count > 0 || added) && scans.Get(libraryId).State == Wire.Name(ScanStatus.Running))
            {
                return LibraryOutcome.Failed(LibraryFailure.ScanRunning);
            }

            if (library.Kind == LibraryKind.Managed && downloadInput is not null)
            {
                PrepareManagedFolders((roots ?? library.RootPaths)[0], downloadPath!, errors);
                if (errors.Count > 0)
                {
                    return new LibraryOutcome(null, LibraryFailure.Invalid, errors);
                }
            }

            library.Name = name ?? library.Name;
            library.ContentType = contentType;
            library.ScanIntervalMinutes = interval ?? library.ScanIntervalMinutes;
            library.DownloadPath = downloadPath ?? library.DownloadPath;
            if (roots is not null)
            {
                library.RootPaths = roots;
            }

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);
            await RemoveFilesUnderAsync(libraryId, removed, ct);
            await transaction.CommitAsync(ct);

            if (added)
            {
                QueueScan(libraryId);
            }

            return new LibraryOutcome(await queries.GetLibraryAsync(libraryId, ct));
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Removes the library with its files, links and reviews. Titles stay, hidden until a file matches them again.</summary>
    public async Task<LibraryFailure?> DeleteAsync(Guid libraryId, CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try
        {
            if (!await db.Libraries.AnyAsync(l => l.Id == libraryId, ct))
            {
                return LibraryFailure.NotFound;
            }

            if (!scans.TryForget(libraryId))
            {
                return LibraryFailure.ScanRunning;
            }

            // MediaFiles, and through them FileLinks and MatchReviews, go by the database's cascades.
            await db.Libraries.Where(l => l.Id == libraryId).ExecuteDeleteAsync(ct);
            return null;
        }
        finally
        {
            _writes.Release();
        }
    }

    private const string ContentTypeMessage = "Choose what the library contains: movies, shows, anime or mixed.";

    private void QueueScan(Guid libraryId)
    {
        if (scans.IsAvailable)
        {
            scans.Request(libraryId);
        }
    }

    /// <summary>Deletes the rows of files under removed roots; the files themselves are untouched (SPEC §5).</summary>
    private async Task RemoveFilesUnderAsync(Guid libraryId, List<string> removedRoots, CancellationToken ct)
    {
        if (removedRoots.Count == 0)
        {
            return;
        }

        var files = await db.MediaFiles.AsNoTracking()
            .Where(f => f.LibraryId == libraryId)
            .Select(f => new { f.Id, f.Path })
            .ToListAsync(ct);
        var gone = files.Where(f => removedRoots.Any(r => LibraryRoots.IsUnder(f.Path, r))).Select(f => f.Id).ToList();
        foreach (var chunk in gone.Chunk(500))
        {
            await db.MediaFiles.Where(f => chunk.Contains(f.Id)).ExecuteDeleteAsync(ct);
        }
    }

    private static string? ReadName(string? name, Dictionary<string, string[]> errors)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        if (name.Length > MaximumNameLength)
        {
            errors["name"] = [$"Use a name of at most {MaximumNameLength} characters."];
            return null;
        }

        return name;
    }

    private static int? ReadInterval(int? minutes, Dictionary<string, string[]> errors)
    {
        if (minutes is null or 0 or (>= MinimumScanIntervalMinutes and <= MaximumScanIntervalMinutes))
        {
            return minutes;
        }

        errors["scanIntervalMinutes"] =
            [$"Scan every {MinimumScanIntervalMinutes} to {MaximumScanIntervalMinutes} minutes (a week), or enter 0 for no scheduled scans."];
        return null;
    }

    /// <summary>The normalized roots, with an error per bad root keyed <c>rootPaths[N]</c>, or for the list as <c>rootPaths</c>.</summary>
    private List<string> ReadRoots(
        IReadOnlyList<string?>? paths, LibraryKind kind, List<OtherLibrary> others, Dictionary<string, string[]> errors)
    {
        if (paths is null || paths.Count == 0)
        {
            errors["rootPaths"] = ["Add at least one folder that holds your media."];
            return [];
        }

        if (paths.Count > MaximumRoots)
        {
            errors["rootPaths"] = [$"A library can have at most {MaximumRoots} folders. Split them over more libraries."];
            return [];
        }

        if (kind == LibraryKind.Managed && paths.Count > 1)
        {
            errors["rootPaths"] = ["A Managed library has one folder, where downloads are organized. Add another Managed library for another folder."];
            return [];
        }

        var dataDirectory = options.Value.DataDirectory;
        var roots = new List<string>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            var key = $"rootPaths[{i}]";

            // A Managed root is created if it's missing, once it's known to be clear of every other library.
            var problem = kind == LibraryKind.Managed
                ? LibraryRoots.FullPathProblem(paths[i], out var root)
                : LibraryRoots.PathProblem(paths[i], out root);
            if (problem is not null)
            {
                errors[key] = [problem];
                continue;
            }

            if (LibraryRoots.DataDirectoryProblem(root, dataDirectory) is { } dataProblem)
            {
                errors[key] = [dataProblem];
            }
            else if (roots.FirstOrDefault(r => LibraryRoots.Overlap(r, root)) is { } sibling)
            {
                errors[key] = [sibling.Equals(root, LibraryRoots.Comparison)
                    ? "This folder is listed twice. Remove one of them."
                    : $"This folder overlaps '{sibling}' in this library. Keep only the outer folder."];
            }
            else if (others.FirstOrDefault(o => o.RootPaths.Any(r => LibraryRoots.Overlap(r, root))) is { } other)
            {
                errors[key] = [$"This folder overlaps the library '{other.Name}'. Each folder can belong to one library only; change that library first."];
            }
            else if (others.FirstOrDefault(o => o.DownloadPath is { } d && LibraryRoots.Overlap(d, root)) is { } downloader)
            {
                errors[key] = [$"This folder overlaps the download folder of the library '{downloader.Name}'. Pick a folder outside it."];
            }

            roots.Add(root);
        }

        return roots;
    }

    /// <summary>A Managed library's normalized download folder, with an error keyed <c>downloadPath</c>; always null for an External library.</summary>
    private string? ReadDownloadPath(
        LibraryKind kind, string? path, bool required, IReadOnlyList<string> roots, List<OtherLibrary> others, Dictionary<string, string[]> errors)
    {
        var dataDirectory = options.Value.DataDirectory;
        if (kind != LibraryKind.Managed)
        {
            return path is null ? null : Invalid(errors, "downloadPath", "Only a Managed library has a download folder. Remove it, or make the library Managed.");
        }

        if (path is null)
        {
            return required ? Invalid(errors, "downloadPath", "Choose the folder torrents download to and seed from.") : null;
        }

        if (LibraryRoots.FullPathProblem(path, out var folder) is { } problem)
        {
            return Invalid(errors, "downloadPath", problem);
        }

        // Unfinished downloads must never be scanned, and nothing may be written into another library's folders.
        if (roots.Any(r => LibraryRoots.Overlap(r, folder)))
        {
            return Invalid(errors, "downloadPath", "The download folder can't be inside the library's folder, or contain it. Pick a folder outside it.");
        }

        if (others.FirstOrDefault(o => o.RootPaths.Any(r => LibraryRoots.Overlap(r, folder))) is { } other)
        {
            return Invalid(errors, "downloadPath", $"This folder overlaps the library '{other.Name}'. Pick a download folder outside every library.");
        }

        // A torrent's own folder name could otherwise land on the database or key.
        if (LibraryRoots.IsUnder(Path.GetFullPath(dataDirectory), folder))
        {
            return Invalid(errors, "downloadPath", "This folder contains MediaMan's own data folder. Pick a download folder outside it.");
        }

        return folder;
    }

    /// <summary>Creates a Managed library's folders if missing and checks they're writable; call only once both are validated.</summary>
    private static void PrepareManagedFolders(string root, string downloadPath, Dictionary<string, string[]> errors)
    {
        if (LibraryRoots.WriteProblem(root) is { } rootProblem)
        {
            errors["rootPaths[0]"] = [rootProblem];
        }

        if (LibraryRoots.WriteProblem(downloadPath) is { } downloadProblem)
        {
            errors["downloadPath"] = [downloadProblem];
        }
    }

    private sealed record OtherLibrary(string Name, List<string> RootPaths, string? DownloadPath);

    private Task<List<OtherLibrary>> OthersAsync(Guid? libraryId, CancellationToken ct) =>
        db.Libraries.AsNoTracking()
            .Where(l => l.Id != libraryId)
            .Select(l => new OtherLibrary(l.Name, l.RootPaths, l.DownloadPath))
            .ToListAsync(ct);

    private static string? Invalid(Dictionary<string, string[]> errors, string key, string message)
    {
        errors.TryAdd(key, [message]);
        return null;
    }
}
