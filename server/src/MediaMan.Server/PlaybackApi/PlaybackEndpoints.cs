using MediaMan.Core;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MediaMan.Server.PlaybackApi;

/// <summary>
/// Playback through the client-capability negotiation (SPEC §4, §7.4, §7.5): <c>POST /playback/sessions</c>, and the
/// stream and subtitle files its session-signed URLs point at.
/// </summary>
public static class PlaybackEndpoints
{
    public static IEndpointRouteBuilder MapPlaybackEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/playback/sessions", CreateSessionAsync).RequiresPermission(Permissions.LibraryView);
        app.MapPut("/playables/{playableId}/progress", ReportProgressAsync).RequiresPermission(Permissions.LibraryView);
        // The viewer's own choice, like progress, so viewing the library is enough.
        app.MapPut("/playables/{playableId}/track-choice", SetTrackChoiceAsync).RequiresPermission(Permissions.LibraryView);
        // Players load these without a token, so the session's signed URL stands in for it.
        app.MapGet("/media-files/{mediaFileId}/stream", StreamAsync).RequiresPermission(Permissions.LibraryView).AllowsSessionSignedUrl();
        app.MapGet("/media-files/{mediaFileId}/subtitles/{subtitleId}", SubtitleAsync)
            .RequiresPermission(Permissions.LibraryView).AllowsSessionSignedUrl();
        return app;
    }

    private static async Task<Results<Ok<PlaybackSessionDto>, ProblemHttpResult>> CreateSessionAsync(
        CreatePlaybackSessionRequest request, HttpContext http, PlaybackService playback, CancellationToken ct)
    {
        switch (request.Capabilities?.Player)
        {
            case "mpv":
                break;
            case "browser":
                return Problems.Result(StatusCodes.Status501NotImplemented, "playback.player_unsupported", "Can't play in the browser yet.",
                    "This server can only play to the MediaMan desktop app for now.", "Open this title in the desktop app to play it.");
            default:
                return Problems.Result(StatusCodes.Status400BadRequest, "playback.invalid", "Playback request not understood.",
                    "The request must say which player it's for: 'mpv' or 'browser'.", "Update the app, then try again.");
        }

        // The session is needed too: the URLs are signed for it. A session without a profile has no watch state to resume.
        if (http.Features.Get<CurrentUser>() is not { ProfileId: { } profileId, SessionId: { } sessionId })
        {
            return Problems.Result(StatusCodes.Status409Conflict, "profile.required", "Pick a profile first.",
                "Watch progress is kept per profile, and this session hasn't picked one.", "Choose who's watching, then press Play again.");
        }

        var (session, failure) = await playback.CreateDirectStreamAsync(request.PlayableId, profileId, sessionId, ct);
        return failure switch
        {
            null => TypedResults.Ok(session),
            PlaybackFailure.PlayableNotFound => Problems.Result(StatusCodes.Status404NotFound, "playable.not_found", "Nothing to play here.",
                "This movie or episode doesn't exist any more. A rescan may have removed it.", "Go back to the title and try again."),
            _ => Problems.Result(StatusCodes.Status409Conflict, "playback.no_file", "No file to play.",
                "None of this title's files can be found on disk.", "Reconnect the drive that holds it, then scan the library again."),
        };
    }

    private static async Task<Results<Ok<WatchProgressDto>, ProblemHttpResult>> ReportProgressAsync(
        Guid playableId, WatchProgressReport? report, HttpContext http, ProgressService progress, CancellationToken ct)
    {
        if (report?.PositionSeconds is not (>= 0 and var position) || report?.DurationSeconds is not (>= 0 and var duration)
            || !double.IsFinite(position) || !double.IsFinite(duration))
        {
            return Problems.Result(StatusCodes.Status400BadRequest, "progress.invalid", "Progress not understood.",
                "The report needs a position and a duration of zero or more seconds.", "Update the app, then play again.");
        }

        if (http.Features.Get<CurrentUser>() is not { ProfileId: { } profileId })
        {
            return Problems.Result(StatusCodes.Status409Conflict, "profile.required", "Pick a profile first.",
                "Watch progress is kept per profile, and this session hasn't picked one.", "Choose who's watching, then press Play again.");
        }

        return await progress.ReportAsync(playableId, profileId, position, duration, ct) is { } recorded
            ? TypedResults.Ok(recorded)
            : Problems.Result(StatusCodes.Status404NotFound, "playable.not_found", "Nothing to play here.",
                "This movie or episode doesn't exist any more. A rescan may have removed it.", "Go back to the title and try again.");
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> SetTrackChoiceAsync(
        Guid playableId, TrackChoiceRequest? request, HttpContext http, TrackChoiceService trackChoices, CancellationToken ct)
    {
        var off = request?.SubtitlesOff == true;
        if (request is null || (request.Audio is null && request.Subtitle is null && !off) || (request.Subtitle is not null && off)
            || !Fits(request.Audio) || !Fits(request.Subtitle))
        {
            return Problems.Result(StatusCodes.Status400BadRequest, "track_choice.invalid", "Track choice not understood.",
                "It needs an audio track, a subtitle track or subtitles off (not a track and off together), with a language of at most 35 characters and a title of at most 200.",
                "Update the app, then pick the track again.");
        }

        if (http.Features.Get<CurrentUser>() is not { ProfileId: { } profileId })
        {
            return Problems.Result(StatusCodes.Status409Conflict, "profile.required", "Pick a profile first.",
                "Track choices are kept per profile, and this session hasn't picked one.", "Choose who's watching, then pick the track again.");
        }

        return await trackChoices.SetAsync(profileId, playableId, request.Audio, request.Subtitle, off, ct)
            ? TypedResults.NoContent()
            : Problems.Result(StatusCodes.Status404NotFound, "playable.not_found", "Nothing to play here.",
                "This movie or episode doesn't exist any more. A rescan may have removed it.", "Go back to the title and try again.");

        static bool Fits(TrackPickDto? pick) => pick is null || (pick.Language is not { Length: > 35 } && pick.Title is not { Length: > 200 });
    }

    private static async Task<Results<PhysicalFileHttpResult, ProblemHttpResult>> StreamAsync(
        Guid mediaFileId, PlaybackService playback, HttpResponse response, CancellationToken ct)
    {
        if (await playback.StreamAsync(mediaFileId, ct) is not { } stream)
        {
            return Problems.Result(StatusCodes.Status404NotFound, "media_file.unavailable", "This file can't be played.",
                "The file isn't on disk any more, or it doesn't hold a movie or episode.", "Go back to the title and press Play again.");
        }

        response.Headers.XContentTypeOptions = "nosniff";
        return TypedResults.PhysicalFile(stream.Path, stream.ContentType, enableRangeProcessing: true);
    }

    private static async Task<Results<PhysicalFileHttpResult, ProblemHttpResult>> SubtitleAsync(
        Guid mediaFileId, string subtitleId, PlaybackService playback, HttpResponse response, CancellationToken ct)
    {
        if (await playback.SubtitleAsync(mediaFileId, subtitleId, ct) is not { } subtitle)
        {
            return Problems.Result(StatusCodes.Status404NotFound, "subtitle.not_found", "Subtitle not found.",
                "The subtitle file isn't next to the video any more.", "Press Play again to get the current subtitles.");
        }

        response.Headers.XContentTypeOptions = "nosniff";
        return TypedResults.PhysicalFile(subtitle.Path, subtitle.ContentType);
    }
}
