namespace MediaMan.Server.PlaybackApi;

/// <summary>What the client can play (contract <c>ClientCapabilities</c>); only <see cref="Player"/> matters for MPV.</summary>
public sealed record ClientCapabilities(
    string? Player,
    IReadOnlyList<string>? Containers = null,
    IReadOnlyList<string>? VideoCodecs = null,
    IReadOnlyList<string>? AudioCodecs = null,
    IReadOnlyList<string>? HdrFormats = null,
    long? MaxBitrate = null,
    IReadOnlyList<string>? SubtitleFormats = null);

public sealed record CreatePlaybackSessionRequest(Guid PlayableId, ClientCapabilities? Capabilities);

public sealed record PlaybackSessionDto(
    Guid PlayableId,
    Guid MediaFileId,
    string Method,
    string Url,
    string Title,
    double? ResumeSeconds,
    double? DurationSeconds,
    IReadOnlyList<SubtitleTrackDto> Subtitles,
    IReadOnlyList<string> AudioLanguages,
    IReadOnlyList<string> SubtitleLanguages,
    bool SubtitlesOnByDefault,
    NextEpisodeDto? PreviousEpisode = null,
    NextEpisodeDto? NextEpisode = null,
    TrackChoiceDto? TrackChoice = null);

public sealed record SubtitleTrackDto(string Url, string Format, string FileName, string? Language, bool Forced);

public sealed record WatchProgressReport(double? PositionSeconds, double? DurationSeconds);

public sealed record WatchedRequest(bool? Watched);

public sealed record TitleWatchedRequest(bool? Watched, int? SeasonNumber);

public sealed record WatchProgressDto(Guid PlayableId, double PositionSeconds, double DurationSeconds, bool Watched, NextEpisodeDto? NextEpisode);

public sealed record NextEpisodeDto(Guid PlayableId, int SeasonNumber, int EpisodeNumber, string Title);

public sealed record TrackPickDto(string? Language, string? Title, bool Forced, bool External);

public sealed record TrackChoiceRequest(TrackPickDto? Audio, TrackPickDto? Subtitle, bool? SubtitlesOff);

public sealed record TrackMatchDto(IReadOnlyList<string> LanguageTags, string? Title, bool Forced, bool External);

public sealed record TrackChoiceDto(TrackMatchDto? Audio, TrackMatchDto? Subtitle, bool SubtitlesOff);
