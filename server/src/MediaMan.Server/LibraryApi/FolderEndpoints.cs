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
        app.MapGet("/folders", List).RequiresPermission(Permissions.LibraryManage).OpenBeforeSetup();
        return app;
    }

    private static Results<Ok<FolderListing>, ProblemHttpResult> List(string? path)
    {
        if (path is null)
        {
            return TypedResults.Ok(new FolderListing(null, null, StartPlaces()));
        }

        if (LibraryRoots.FullPathProblem(path, out var folder) is { } problem)
        {
            return Invalid(problem);
        }

        if (!Directory.Exists(folder))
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

    private static List<FolderEntry> StartPlaces()
    {
        var places = new List<FolderEntry>();
        void Add(string name, string folder)
        {
            if (folder.Length > 0 && Directory.Exists(folder) && !places.Any(p => string.Equals(p.Path, folder, LibraryRoots.Comparison)))
            {
                places.Add(new FolderEntry(name, folder));
            }
        }

        Add("Home", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Add("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        if (OperatingSystem.IsWindows())
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
            {
                Add(drive.Name, drive.RootDirectory.FullName);
            }
        }
        else
        {
            // Other mounts (/media, /mnt, /Volumes) are reached from here; GetDrives lists /proc, /sys and the like too.
            Add("/", "/");
        }

        return places;
    }
}
