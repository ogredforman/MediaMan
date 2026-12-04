using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Library.Matching;

namespace MediaMan.Server.Releases;

/// <summary>Which releases a "Get" keeps, the runtime their bitrate tier is measured against, and their chip matches (pure; SPEC §7.6).</summary>
public static class GetRules
{
    /// <summary>The least <see cref="TitleSimilarity.Score"/> a release's parsed title needs to count as the title.</summary>
    public const double MinTitleScore = 0.8;

    /// <summary>
    /// Whether a release is the title asked for: its parsed name is close to the title's, a movie's year is within one of
    /// the release's (when both are known) and it names no season, and a show's release is the season asked for: the
    /// season pack, or with <paramref name="episodes"/> one naming any of them.
    /// </summary>
    public static bool Matches(ParsedRelease parsed, TitleDetails title, int? season, IReadOnlyList<int> episodes)
    {
        if (parsed.Title is null || TitleSimilarity.Score(parsed.Title, title.Name) < MinTitleScore)
        {
            return false;
        }

        if (title.Kind == TitleKind.Movie)
        {
            return parsed.Season is null && parsed.Episodes.Count == 0
                && (parsed.Year is null || title.Year is null || Math.Abs(parsed.Year.Value - title.Year.Value) <= 1);
        }

        return parsed.Season == season
            && (parsed.Episodes.Count == 0 || (episodes.Count > 0 && parsed.Episodes.Any(episodes.Contains)));
    }

    /// <summary>
    /// The running time a release holds: the movie's, or the show's episode runtime times the episodes in the release (a
    /// season pack has the whole season). Null when the provider gives no runtime or episode count.
    /// </summary>
    public static TimeSpan? RuntimeOf(ParsedRelease parsed, TitleDetails title)
    {
        if (title.RuntimeMinutes is not { } minutes)
        {
            return null;
        }

        if (title.Kind == TitleKind.Movie)
        {
            return TimeSpan.FromMinutes(minutes);
        }

        var count = parsed.Episodes.Count > 0
            ? parsed.Episodes.Count
            : title.Seasons.FirstOrDefault(s => s.Number == parsed.Season)?.EpisodeCount ?? 0;
        return count > 0 ? TimeSpan.FromMinutes(minutes * count) : null;
    }

    /// <summary>How many of the filter's non-empty chip groups the quality matches (languages: any one of them).</summary>
    public static int ChipMatches(ReleaseQuality q, QualityFilter f)
    {
        var matches = 0;
        Count(f.Resolutions, q.Resolution is { } r && f.Resolutions.Contains(r));
        Count(f.DynamicRanges, f.DynamicRanges.Contains(q.DynamicRange));
        Count(f.BitrateTiers, q.BitrateTier is { } t && f.BitrateTiers.Contains(t));
        Count(f.Codecs, In(f.Codecs, q.Codec));
        Count(f.Sources, In(f.Sources, q.Source));
        Count(f.Audio, In(f.Audio, q.Audio));
        Count(f.Languages, q.Languages.Any(l => In(f.Languages, l)));
        return matches;

        void Count<T>(IReadOnlyList<T> group, bool match) => matches += group.Count > 0 && match ? 1 : 0;
        static bool In(IReadOnlyList<string> group, string? value) =>
            value is not null && group.Contains(value, StringComparer.OrdinalIgnoreCase);
    }
}
