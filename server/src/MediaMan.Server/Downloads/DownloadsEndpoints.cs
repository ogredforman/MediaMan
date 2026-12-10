using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Hosting;
using MediaMan.Server.LibraryApi;
using MediaMan.Server.Releases;
using MediaMan.Server.Torrents;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MediaMan.Server.Downloads;

/// <summary>The contract's <c>CreateDownloadRequest</c>: exactly one of a magnet link, a base64 .torrent file and a Get result id.</summary>
public sealed record CreateDownloadRequest(
    string? Magnet = null, string? TorrentFile = null, Guid? TargetTitleId = null, bool PrioritizeFirstEpisodes = false, string? ReleaseId = null,
    Guid? LibraryId = null)
{
    public const int MaxTorrentFileBytes = 10 * 1024 * 1024;

    /// <summary>Cache ids are 32 hex characters; anything much longer isn't one.</summary>
    public const int MaxReleaseIdLength = 64;

    /// <summary>For a request with <see cref="ReleaseId"/>: the problems keyed by field, none when it can start.</summary>
    public Dictionary<string, string[]> ValidateRelease()
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (Magnet is not null || TorrentFile is not null || TargetTitleId is not null)
        {
            errors["releaseId"] = ["A Get result brings its own torrent and title; send it without a magnet, .torrent file or target title."];
        }
        else if (string.IsNullOrWhiteSpace(ReleaseId) || ReleaseId.Length > MaxReleaseIdLength)
        {
            errors["releaseId"] = ["This isn't a Get result id. Search again and pick the release."];
        }

        return errors;
    }

    /// <summary>The source to add, or the problems keyed by field.</summary>
    public (TorrentSource? Source, Dictionary<string, string[]> Errors) Validate()
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(Magnet) == string.IsNullOrWhiteSpace(TorrentFile))
        {
            errors["magnet"] = ["Give either a magnet link or a .torrent file, not both and not neither."];
            return (null, errors);
        }

        if (Magnet is { } magnet && !string.IsNullOrWhiteSpace(magnet))
        {
            if (!magnet.Trim().StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
            {
                errors["magnet"] = ["A magnet link starts with \"magnet:?\". Copy the whole link and try again."];
                return (null, errors);
            }

            return (new MagnetLink(magnet.Trim()), errors);
        }

        // Base64 is 4 characters per 3 bytes, so this bounds the decoded size before decoding.
        var text = TorrentFile!;
        var buffer = text.Length > (MaxTorrentFileBytes + 2) / 3 * 4 ? null : new byte[text.Length * 3 / 4];
        if (buffer is null || !Convert.TryFromBase64String(text, buffer, out var length) || length > MaxTorrentFileBytes)
        {
            errors["torrentFile"] = ["The .torrent file must be base64-encoded and at most 10 MB. Choose the file again."];
            return (null, errors);
        }

        return (new TorrentFile(buffer.AsMemory(0, length)), errors);
    }
}

/// <summary>The contract's <c>SetFilePriorityRequest</c>.</summary>
public sealed record SetFilePriorityRequest(string? Priority);

/// <summary>The Downloads API (SPEC §7.7, §8 torrents): add, list, pause, resume, remove, file priorities and limits.</summary>
public static class DownloadsEndpoints
{
    public static IEndpointRouteBuilder MapDownloadsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/downloads", async (DownloadService downloads, CancellationToken ct) =>
                TypedResults.Ok(new { items = await downloads.ListAsync(ct) }))
            .RequiresPermission(Permissions.DownloadsCreate);
        app.MapPost("/downloads", CreateAsync).RequiresPermission(Permissions.DownloadsCreate);
        app.MapGet("/downloads/{downloadId}", async Task<IResult> (Guid downloadId, DownloadService downloads, CancellationToken ct) =>
                await downloads.GetAsync(downloadId, ct) is { } download ? TypedResults.Ok(download) : Problem(DownloadFailure.NotFound))
            .RequiresPermission(Permissions.DownloadsCreate);
        app.MapDelete("/downloads/{downloadId}", async Task<IResult> (Guid downloadId, bool? deleteData, DownloadService downloads, CancellationToken ct) =>
            {
                var failure = await downloads.RemoveAsync(downloadId, deleteData ?? false, ct);
                return failure == DownloadFailure.None ? TypedResults.NoContent() : Problem(failure);
            })
            .RequiresPermission(Permissions.DownloadsManage);
        app.MapPost("/downloads/{downloadId}/pause", async Task<IResult> (Guid downloadId, DownloadService downloads, CancellationToken ct) =>
                Result(await downloads.PauseAsync(downloadId, ct)))
            .RequiresPermission(Permissions.DownloadsManage);
        app.MapPost("/downloads/{downloadId}/resume", async Task<IResult> (Guid downloadId, DownloadService downloads, CancellationToken ct) =>
                Result(await downloads.ResumeAsync(downloadId, ct)))
            .RequiresPermission(Permissions.DownloadsManage);
        app.MapPut("/downloads/{downloadId}/files/{index}", SetFilePriorityAsync).RequiresPermission(Permissions.DownloadsManage);
        app.MapPut("/downloads/{downloadId}/limits", SetLimitsAsync).RequiresPermission(Permissions.DownloadsManage);
        app.MapPost("/libraries/{libraryId}/adopt-downloads", async Task<IResult> (
                Guid libraryId, DownloadService downloads, DownloadImporter importer, CancellationToken ct) =>
            {
                var (adopted, failure) = await downloads.AdoptAsync(libraryId, importer, ct);
                return failure == DownloadFailure.None ? TypedResults.Ok(new { adopted }) : Problem(failure);
            })
            .RequiresPermission(Permissions.LibraryManage);
        return app;
    }

    private static async Task<IResult> CreateAsync(
        HttpContext http, CreateDownloadRequest request, DownloadService downloads, ReleaseDownloads releases, CancellationToken ct)
    {
        var user = http.Features.Get<CurrentUser>() ?? throw new InvalidOperationException("Adding a download needs the signed-in user.");
        if (request.ReleaseId is not null)
        {
            var releaseErrors = request.ValidateRelease();
            if (releaseErrors.Count > 0)
            {
                return Invalid(releaseErrors, "The download can't be added.", "Check the download.", "Search again and pick the release.");
            }

            var outcome = await releases.StartAsync(request.ReleaseId, request.LibraryId, user.UserId, request.PrioritizeFirstEpisodes, ct);
            return outcome switch
            {
                { Download: { } started } => TypedResults.Created($"/downloads/{started.Id}", started),
                { Failure: DownloadFailure.SourceUnavailable } => Problems.Result(StatusCodes.Status502BadGateway, "releases.source_unavailable",
                    "The indexer didn't send the torrent.", outcome.Reason!, "Try again, or pick another release."),
                _ => Problem(outcome.Failure),
            };
        }

        var (source, errors) = request.Validate();
        if (source is null)
        {
            return Invalid(errors, "The download can't be added.", "Check the download.", "Fix the marked field, then add the download again.");
        }

        var (download, failure) = await downloads.AddAsync(source, request.TargetTitleId, request.LibraryId, user.UserId, request.PrioritizeFirstEpisodes, ct);
        return download is null ? Problem(failure) : TypedResults.Created($"/downloads/{download.Id}", download);
    }

    private static async Task<IResult> SetFilePriorityAsync(
        Guid downloadId, int index, SetFilePriorityRequest request, DownloadService downloads, CancellationToken ct)
    {
        if (!Wire.TryParse<FilePriority>(request.Priority, out var priority))
        {
            return Invalid(
                new Dictionary<string, string[]> { ["priority"] = ["Choose skip, low, normal or high."] },
                "The file priority can't be set.", "Check the priority.", "Choose one of the priorities, then try again.");
        }

        return index < 0 ? Problem(DownloadFailure.FileNotFound) : Result(await downloads.SetFilePriorityAsync(downloadId, index, priority, ct));
    }

    private static async Task<IResult> SetLimitsAsync(Guid downloadId, TorrentSettings request, DownloadService downloads, CancellationToken ct)
    {
        var errors = request.Problems();
        return errors.Count > 0
            ? Invalid(errors, "The download's limits can't be saved.", "Check the limits.", "Fix the marked fields, then save.")
            : Result(await downloads.SetLimitsAsync(downloadId, request, ct));
    }

    private static ValidationProblem Invalid(Dictionary<string, string[]> errors, string detail, string title, string action) =>
        TypedResults.ValidationProblem(errors, detail, title: title, extensions: new Dictionary<string, object?>
        {
            [Problems.CodeKey] = "bad_request",
            [Problems.ActionKey] = action,
        });

    private static IResult Result((DownloadDto? Download, DownloadFailure Failure) outcome) =>
        outcome.Download is { } download ? TypedResults.Ok(download) : Problem(outcome.Failure);

    private static ProblemHttpResult Problem(DownloadFailure failure) => failure switch
    {
        DownloadFailure.NotFound => Problems.Result(StatusCodes.Status404NotFound, "downloads.not_found", "Download not found.",
            "There's no such download; it may have been removed.", "Refresh the Downloads page."),
        DownloadFailure.FileNotFound => Problems.Result(StatusCodes.Status404NotFound, "downloads.file_not_found", "File not found.",
            "The download has no such file, or its file list hasn't arrived yet.", "Refresh the download, then choose the file again."),
        DownloadFailure.TitleNotFound => Problems.Result(StatusCodes.Status404NotFound, "title.not_found", "Title not found.",
            "The title this download is for isn't in the library.", "Pick the title again, or add the download without one."),
        DownloadFailure.VpnNotReady => Problems.Result(StatusCodes.Status409Conflict, "downloads.vpn_not_ready", "Torrents are waiting for the VPN.",
            "Torrents run only on a working VPN path, and it isn't ready.", "Check the VPN in Settings → Torrents and VPN, then try again."),
        DownloadFailure.InvalidSource => Problems.Result(StatusCodes.Status400BadRequest, "downloads.invalid_source", "Not a torrent.",
            "This isn't a valid magnet link or .torrent file.", "Copy the magnet link again, or choose another .torrent file."),
        DownloadFailure.Duplicate => Problems.Result(StatusCodes.Status409Conflict, "downloads.duplicate", "Already downloading.",
            "This torrent is already in your downloads.", "Find it on the Downloads page."),
        DownloadFailure.DangerousFile => Problems.Result(StatusCodes.Status409Conflict, "downloads.file_dangerous", "This file stays skipped.",
            "The file could run a program if opened, so MediaMan never downloads it.", "Leave it skipped; choose another file or release if you need it."),
        DownloadFailure.SaveFolderUnavailable => Problems.Result(StatusCodes.Status409Conflict, "downloads.folder_unavailable", "The download folder can't be used.",
            "MediaMan can't create or write to the Managed library's download folder.", "Reconnect its drive, or pick another download folder in Settings → Libraries."),
        DownloadFailure.LibraryNotFound => Problems.Result(StatusCodes.Status404NotFound, "library.not_found", "Library not found.",
            "This library doesn't exist. It may have been removed.", "Go back to the library list and pick it again."),
        DownloadFailure.LibraryNotManaged => Problems.Result(StatusCodes.Status409Conflict, "library.not_managed", "Not a Managed library.",
            "Downloads can go only into a Managed library; MediaMan never writes into an External one.", "Pick a Managed library, or add one in Settings → Libraries."),
        DownloadFailure.LibraryHasNoDownloadFolder => Problems.Result(StatusCodes.Status409Conflict, "library.no_download_folder",
            "This library has no download folder.", "It was made before Managed libraries got a download folder, so nothing can download into it.",
            "Pick another Managed library, or add a new one in Settings → Libraries."),
        DownloadFailure.ReleaseNotFound => Problems.Result(StatusCodes.Status404NotFound, "releases.not_found", "This result has expired.",
            "Search results are kept for 30 minutes, or until the server restarts.", "Search again, then pick the release."),
        DownloadFailure.MetadataUnavailable => MatchEndpoints.MetadataUnavailable("The catalog couldn't be reached, so the title couldn't be added and nothing started."),
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Not a failure."),
    };
}
