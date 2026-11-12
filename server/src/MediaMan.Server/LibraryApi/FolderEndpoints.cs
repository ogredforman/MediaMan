using MediaMan.Core;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MediaMan.Server.LibraryApi;

/// <summary>One folder's subfolders, or (without <see cref="Path"/>) the places to start browsing from.</summary>
public sealed record FolderListing(string? Path, string? Parent, IReadOnlyList<FolderEntry> Folders);

public sealed record FolderEntry(string Name, string Path);

/// <summary>
/// <c>GET /folders</c>: the server-side folder browser behind the library folder picker in a browser (SPEC §7.1, §11).
/// Read-only. Open before setup so the setup wizard can use it; <c>library.manage</c> after.
/// </summary>
public static class FolderEndpoints
{
    public static IEndpointRouteBuilder MapFolderEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/folders", ListAsync).RequiresPermission(Permissions.LibraryManage).OpenBeforeSetup();
        return app;
    }

    // A disconnected network drive can block an existence check for many seconds; the picker shouldn't wait on it.
    private static readonly TimeSpan _probeTimeout = TimeSpan.FromSeconds(2);

    // A blocked check keeps its pool thread until the OS gives up, so checks are shared per path and capped.
    private static readonly FolderProbes _probes = new(Directory.Exists, maxInFlight: 64);

    private static async Task<Results<Ok<FolderListing>, ProblemHttpResult>> ListAsync(string? path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(path))
        {
            return TypedResults.Ok(new FolderListing(null, null, await StartPlacesAsync(cancellationToken)));
        }

        if (LibraryRoots.FullPathProblem(path, out var folder) is { } problem)
        {
            return Invalid(problem);
        }

        if (!await ReachableAsync(folder, cancellationToken))
        {
            return Problems.Result(StatusCodes.Status404NotFound, "folders.not_found", "This folder isn't there.",
                $"{folder} doesn't exist or can't be reached.", "Check that the drive is connected, or pick another folder.");
        }

        try
        {
            // The default options skip hidden and system folders (dot-folders count as hidden on Linux and macOS).
            var folders = new DirectoryInfo(folder).EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true })
                .Select(d => new FolderEntry(d.Name, d.FullName))
                .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            return TypedResults.Ok(new FolderListing(folder, Path.GetDirectoryName(folder), folders));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return Invalid("MediaMan can't read this folder. Give the account the server runs as permission to read it, or pick another folder.");
        }
    }

    private static ProblemHttpResult Invalid(string detail) =>
        Problems.Result(StatusCodes.Status400BadRequest, "folders.invalid", "This folder can't be listed.", detail,
            "Pick another folder, or type its full path.");

    private static async Task<List<FolderEntry>> StartPlacesAsync(CancellationToken cancellationToken)
    {
        var candidates = new List<FolderEntry>
        {
            new("Home", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            new("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
        };
        if (OperatingSystem.IsWindows())
        {
            // A drive's name is its root; a drive that isn't ready has no root to find, so the probe covers IsReady.
            candidates.AddRange(DriveInfo.GetDrives().Select(d => new FolderEntry(d.Name, d.Name)));
        }
        else
        {
            // Other mounts (/media, /mnt, /Volumes) are reached from here; GetDrives lists /proc, /sys and the like too.
            candidates.Add(new FolderEntry("/", "/"));
        }

        candidates = candidates.Where(c => c.Path.Length > 0)
            .DistinctBy(c => c.Path, StringComparer.FromComparison(LibraryRoots.Comparison))
            .ToList();
        var reachable = await Task.WhenAll(candidates.Select(c => ReachableAsync(c.Path, cancellationToken)));
        return candidates.Where((_, i) => reachable[i]).ToList();
    }

    /// <summary>
    /// Whether <paramref name="folder"/> exists, giving up (as unreachable) after <see cref="_probeTimeout"/>,
    /// or at once when too many checks are already hung.
    /// </summary>
    private static async Task<bool> ReachableAsync(string folder, CancellationToken cancellationToken)
    {
        try
        {
            return _probes.Start(folder) is { } probe && await probe.WaitAsync(_probeTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
