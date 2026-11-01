using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Data;
using MediaMan.Server.LibraryApi;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.PlaybackApi;

/// <summary>
/// A profile's audio and subtitle track choice per Title (SPEC §7.4 step 3): recorded from the player, returned with
/// every playback session of the title so the next episode or replay picks the same tracks.
/// </summary>
public sealed class TrackChoiceService(MediaManDbContext db, IClock clock)
{
    /// <summary>
    /// Stores the parts given for the Title holding <paramref name="playableId"/>, keeping the others; false when
    /// there's no such Playable. <paramref name="subtitle"/> and <paramref name="subtitlesOff"/> exclude each other.
    /// </summary>
    public async Task<bool> SetAsync(
        Guid profileId, Guid playableId, TrackPickDto? audio, TrackPickDto? subtitle, bool subtitlesOff, CancellationToken ct)
    {
        if (await db.TitleIdOfAsync(playableId, ct) is not { } titleId)
        {
            return false;
        }

        try
        {
            await SaveAsync(profileId, titleId, audio, subtitle, subtitlesOff, ct);
        }
        catch (DbUpdateException)
        {
            // Another request inserted the row first (a quick second pick): apply this one over it.
            db.ChangeTracker.Clear();
            await SaveAsync(profileId, titleId, audio, subtitle, subtitlesOff, ct);
        }

        return true;
    }

    private async Task SaveAsync(
        Guid profileId, Guid titleId, TrackPickDto? audio, TrackPickDto? subtitle, bool subtitlesOff, CancellationToken ct)
    {
        var preference = await db.TrackPreferences.FirstOrDefaultAsync(t => t.ProfileId == profileId && t.TitleId == titleId, ct);
        if (preference is null)
        {
            preference = new TrackPreference { ProfileId = profileId, TitleId = titleId };
            db.TrackPreferences.Add(preference);
        }

        if (audio is not null)
        {
            preference.AudioChosen = true;
            preference.AudioLanguage = LanguageOf(audio.Language);
            preference.AudioTitle = TitleOf(audio.Title);
            preference.AudioForced = audio.Forced;
            preference.AudioExternal = audio.External;
        }

        if (subtitle is not null)
        {
            preference.SubtitleChoice = SubtitleChoice.Track;
            preference.SubtitleLanguage = LanguageOf(subtitle.Language);
            preference.SubtitleTitle = TitleOf(subtitle.Title);
            preference.SubtitleForced = subtitle.Forced;
            preference.SubtitleExternal = subtitle.External;
        }
        else if (subtitlesOff)
        {
            preference.SubtitleChoice = SubtitleChoice.Off;
            preference.SubtitleLanguage = null;
            preference.SubtitleTitle = null;
            preference.SubtitleForced = false;
            preference.SubtitleExternal = false;
        }

        preference.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The profile's choice for the Title holding <paramref name="playableId"/>, or null when it made none.</summary>
    public async Task<TrackChoiceDto?> ForPlayableAsync(Guid profileId, Guid playableId, CancellationToken ct)
    {
        if (await db.TitleIdOfAsync(playableId, ct) is not { } titleId)
        {
            return null;
        }

        var preference = await db.TrackPreferences.AsNoTracking()
            .FirstOrDefaultAsync(t => t.ProfileId == profileId && t.TitleId == titleId, ct);
        if (preference is null || (!preference.AudioChosen && preference.SubtitleChoice == SubtitleChoice.None))
        {
            return null;
        }

        return new TrackChoiceDto(
            preference.AudioChosen
                ? new TrackMatchDto(TagsOf(preference.AudioLanguage), preference.AudioTitle, preference.AudioForced, preference.AudioExternal)
                : null,
            preference.SubtitleChoice == SubtitleChoice.Track
                ? new TrackMatchDto(TagsOf(preference.SubtitleLanguage), preference.SubtitleTitle, preference.SubtitleForced, preference.SubtitleExternal)
                : null,
            preference.SubtitleChoice == SubtitleChoice.Off);
    }

    // The 639-1 code when known, so an embedded `eng` and an external `en` are one language; else the tag as given.
    private static string? LanguageOf(string? tag) =>
        string.IsNullOrWhiteSpace(tag) ? null : Languages.CodeOf(tag) ?? tag.Trim().ToLowerInvariant();

    private static string? TitleOf(string? title) => string.IsNullOrWhiteSpace(title) ? null : title.Trim();

    private static IReadOnlyList<string> TagsOf(string? language) =>
        language is null ? [] : Languages.IsKnown(language) ? Languages.MatchTags(language) : [language];
}
