using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Library.Matching;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Hosting;
using MediaMan.Server.Scanning;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MediaMan.Server.LibraryApi;

public sealed record MediaFileMatchRequest(string? TitleRef, int? Season, IReadOnlyList<int>? Episodes);

public sealed record MediaFileMatch(Guid MediaFileId, Guid TitleId, string Status);

/// <summary>"Fix match": relinking a file (its catalog search is in <see cref="CatalogEndpoints"/>) (SPEC §7.3); the attention list is in <see cref="LibraryEndpoints"/>.</summary>
public static class MatchEndpoints
{
    public static IEndpointRouteBuilder MapMatchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPut("/media-files/{mediaFileId}/match", RelinkAsync).RequiresPermission(Permissions.LibraryManage);
        return app;
    }

    private static async Task<Results<Ok<MediaFileMatch>, ValidationProblem, ProblemHttpResult>> RelinkAsync(
        Guid mediaFileId, MediaFileMatchRequest request, MatchFixer fixer, ScanCoordinator scans, CancellationToken ct)
    {
        var outcome = await fixer.RelinkAsync(
            mediaFileId,
            new MatchChoice(request.TitleRef, request.Season, request.Episodes),
            libraryId => scans.Get(libraryId).State == Wire.Name(ScanStatus.Running),
            ct);
        return outcome switch
        {
            { TitleId: { } titleId } => TypedResults.Ok(new MediaFileMatch(mediaFileId, titleId, Wire.Name(MediaFileStatus.Matched))),
            { Failure: RelinkFailure.Invalid } => TypedResults.ValidationProblem(outcome.Errors!,
                "One or more fields are invalid; each one says why.", title: "This match needs fixing.",
                extensions: new Dictionary<string, object?>
                {
                    [Problems.CodeKey] = "match.invalid",
                    [Problems.ActionKey] = "Fix the highlighted fields, then save.",
                }),
            { Failure: RelinkFailure.FileUnavailable } => Problems.Result(StatusCodes.Status409Conflict, "match.file_unavailable",
                "This file can't be linked.", "The file is missing, ignored or can't be read, so there's nothing to link.",
                "Check the file is in its library folder and plays, then scan the library again."),
            { Failure: RelinkFailure.ScanRunning } => Problems.Result(StatusCodes.Status409Conflict, "library.scan_running",
                "The library is being scanned.", "Files can't be relinked while their library's scan is running.",
                "Wait for the scan to finish, then try again."),
            { Failure: RelinkFailure.EpisodeNotFound } => Problems.Result(StatusCodes.Status422UnprocessableEntity,
                "match.episode_not_found", "That episode isn't in the catalog.",
                "The metadata provider doesn't list the chosen season or episode for this show.",
                "Check the season and episode numbers, or pick another show."),
            { Failure: RelinkFailure.ProviderUnavailable } => MetadataUnavailable("The catalog couldn't be reached, so nothing changed."),
            _ => Problems.Result(StatusCodes.Status404NotFound, "media_file.not_found", "File not found.",
                "This file isn't in any library. It may have been removed by a scan.", "Reload the list and pick the file again."),
        };
    }

    internal static ProblemHttpResult MetadataUnavailable(string detail = "The catalog couldn't be reached.") =>
        Problems.Result(StatusCodes.Status503ServiceUnavailable, "metadata.unavailable", "The metadata provider didn't answer.",
            detail, "Try again in a moment.");
}
