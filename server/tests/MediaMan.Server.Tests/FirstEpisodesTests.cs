using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Server.Downloads;

namespace MediaMan.Server.Tests;

public sealed class FirstEpisodesTests
{
    private const long Big = 500L * 1024 * 1024;

    private static TorrentFileStatus[] Files(params (string Path, long Size, FilePriority Priority)[] files) =>
        [.. files.Select((f, i) => new TorrentFileStatus(i, f.Path, f.Size, 0, f.Priority))];

    [Fact]
    public void The_first_two_episodes_are_picked_by_season_then_episode_with_specials_last()
    {
        var files = Files(
            ("Show/Season 2/Show.S02E01.mkv", Big, FilePriority.Normal),
            ("Show/Specials/Show.S00E01.mkv", Big, FilePriority.Normal),
            ("Show/Season 1/Show.S01E02.mkv", Big, FilePriority.Normal),
            ("Show/Season 1/Show.S01E01.mkv", Big, FilePriority.Normal));

        FirstEpisodes.Pick(files).Should().Equal(3, 2);
        FirstEpisodes.Pick(files, 4).Should().Equal(3, 2, 0, 1);
    }

    [Fact]
    public void Only_wanted_episode_videos_count()
    {
        var files = Files(
            ("Show.S01/Show.S01E01.sample.mkv", 10, FilePriority.Normal),
            ("Show.S01/Featurettes/Show.S01E01.Behind.mkv", Big, FilePriority.Normal),
            ("Show.S01/Show.S01E01.nfo", 10, FilePriority.Normal),
            ("Show.S01/Show.S01E01.mkv.exe", Big, FilePriority.Normal),
            ("Show.S01/Show.S01E01.mkv", Big, FilePriority.Skip),
            ("Show.S01/Show.Pilot.Commentary.mkv", Big, FilePriority.Normal),
            ("Show.S01/Show.S01E02.mkv", Big, FilePriority.Normal),
            ("Show.S01/Show.S01E03.mkv", Big, FilePriority.Normal));

        FirstEpisodes.Pick(files).Should().Equal(6, 7);
    }

    [Fact]
    public void A_movie_or_an_empty_list_picks_nothing()
    {
        FirstEpisodes.Pick(Files(("Alien (1979)/Alien.1979.1080p.mkv", Big, FilePriority.Normal))).Should().BeEmpty();
        FirstEpisodes.Pick([]).Should().BeEmpty();
    }
}
