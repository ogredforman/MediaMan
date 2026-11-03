using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Library.Scanning;
using MediaMan.Parsing;

namespace MediaMan.Server.Downloads;

/// <summary>"Prioritize first episodes" for season packs (SPEC §7.7 step 1): which files go to high priority.</summary>
public static class FirstEpisodes
{
    public const int Count = 2;

    /// <summary>
    /// The indexes of the first <paramref name="count"/> episode files, by season then episode with specials last. Only
    /// wanted video files the scan would keep count: no skipped, dangerous, sample or extras files, and none without an episode.
    /// </summary>
    public static IReadOnlyList<int> Pick(IReadOnlyList<TorrentFileStatus> files, int count = Count) =>
    [
        .. files
            .Where(f => f.Priority != FilePriority.Skip && !DangerousFiles.Is(f.Path))
            .Select(f => (File: f, Segments: f.Path.Split('/')))
            .Where(x => ScanRules.ShouldScan(x.Segments[^1], x.File.SizeBytes) && !x.Segments[..^1].Any(ScanRules.IsExtrasFolder))
            .Select(x => (x.File.Index, Parsed: ReleaseParser.Parse(x.Segments[^1], x.Segments[..^1])))
            .Where(x => x.Parsed.Episodes.Count > 0 || x.Parsed.AbsoluteEpisode is not null)
            .OrderBy(x => x.Parsed.Season == 0)
            .ThenBy(x => x.Parsed.Season ?? 1)
            .ThenBy(x => x.Parsed.Episodes.Count > 0 ? x.Parsed.Episodes.Min() : x.Parsed.AbsoluteEpisode)
            .ThenBy(x => x.Index)
            .Take(count)
            .Select(x => x.Index),
    ];
}
