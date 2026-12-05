using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Fakes;
using MediaMan.Server.Releases;

namespace MediaMan.Server.Tests;

/// <summary>Which releases a "Get" keeps, their runtime and chip matches (SPEC §7.6), and how long results stay cached.</summary>
public sealed class GetRulesTests
{
    private static readonly TitleDetails _movie = new()
    {
        Id = ExternalId.Parse("tmdb:movie/603"),
        Kind = TitleKind.Movie,
        Name = "The Matrix",
        Year = 1999,
        RuntimeMinutes = 136,
    };

    private static readonly TitleDetails _show = new()
    {
        Id = ExternalId.Parse("tmdb:tv/1396"),
        Kind = TitleKind.Show,
        Name = "Breaking Bad",
        Year = 2008,
        RuntimeMinutes = 47,
        Seasons = [new SeasonSummary(1, "Season 1", 7)],
    };

    [Theory]
    [InlineData("The Matrix", 1999, null, "", true)]
    [InlineData("The Matrix", 2000, null, "", true)] // a year off, as release years often are
    [InlineData("The Matrix", 2001, null, "", false)]
    [InlineData("The Matrix", null, null, "", true)]
    [InlineData("Matrix", 1999, null, "", false)]
    [InlineData("The Matrix Reloaded", 2003, null, "", false)]
    [InlineData("The Matrix", 1999, 1, "", false)] // a movie names no season
    [InlineData(null, 1999, null, "", false)]
    public void A_movie_release_matches_by_title_and_year(string? title, int? year, int? season, string episodes, bool matches) =>
        GetRules.Matches(Parsed(title, year, season, episodes), _movie, null, []).Should().Be(matches);

    [Theory]
    [InlineData(1, "", "", true)] // the season pack, for the whole season
    [InlineData(1, "2", "", false)] // an episode isn't the whole season
    [InlineData(1, "", "2", true)] // the season pack holds the chosen episode
    [InlineData(1, "2", "2,3", true)]
    [InlineData(1, "4,5", "2,3", false)]
    [InlineData(2, "2", "2", false)]
    [InlineData(null, "", "", false)]
    public void A_show_release_matches_the_season_and_chosen_episodes(int? season, string releaseEpisodes, string chosen, bool matches) =>
        GetRules.Matches(Parsed("Breaking Bad", null, season, releaseEpisodes), _show, 1, Numbers(chosen)).Should().Be(matches);

    [Theory]
    [InlineData(TitleKind.Movie, null, "", 136)]
    [InlineData(TitleKind.Show, 1, "2", 47)]
    [InlineData(TitleKind.Show, 1, "2,3", 94)]
    [InlineData(TitleKind.Show, 1, "", 329)] // 7 episodes
    [InlineData(TitleKind.Show, 3, "", null)] // a season the provider doesn't list
    public void The_runtime_covers_the_episodes_in_the_release(TitleKind kind, int? season, string episodes, int? minutes) =>
        GetRules.RuntimeOf(Parsed("x", null, season, episodes), kind == TitleKind.Movie ? _movie : _show)
            .Should().Be(minutes is { } m ? TimeSpan.FromMinutes(m) : null);

    [Fact]
    public void No_runtime_means_no_runtime() =>
        GetRules.RuntimeOf(Parsed("x", null, null, ""), _movie with { RuntimeMinutes = null }).Should().BeNull();

    [Fact]
    public void Each_non_empty_chip_group_the_release_matches_counts_once()
    {
        var quality = new ReleaseQuality
        {
            Resolution = Resolution.P1080,
            DynamicRange = DynamicRange.Hdr,
            BitrateTier = BitrateTier.High,
            Codec = "x265",
            Source = "BluRay",
            Audio = "DTS",
            Languages = ["en", "de"],
        };

        GetRules.ChipMatches(quality, new QualityFilter()).Should().Be(0);
        GetRules.ChipMatches(quality, new QualityFilter
        {
            Resolutions = [Resolution.P1080, Resolution.P2160],
            DynamicRanges = [DynamicRange.Hdr],
            BitrateTiers = [BitrateTier.High],
            Codecs = ["X265"], // chip text matches regardless of case
            Sources = ["BluRay"],
            Audio = ["DTS"],
            Languages = ["de", "fr"],
        }).Should().Be(7);
        GetRules.ChipMatches(quality, new QualityFilter
        {
            Resolutions = [Resolution.P720],
            DynamicRanges = [DynamicRange.Sdr],
            Languages = ["fr"],
            Codecs = ["x265"],
        }).Should().Be(1);
        GetRules.ChipMatches(quality with { Resolution = null, BitrateTier = null, Codec = null }, new QualityFilter
        {
            Resolutions = [Resolution.P1080],
            BitrateTiers = [BitrateTier.High],
            Codecs = ["x265"],
        }).Should().Be(0);
    }

    [Fact]
    public void Cached_results_expire_after_their_lifetime()
    {
        var clock = new FakeClock();
        var cache = new ReleaseCache(clock);
        var release = new CachedRelease(
            new ReleaseResult { IndexerId = "x", Title = "The Matrix 1999", Parsed = new ParsedRelease() }, _movie.Id, null, []);

        var id = cache.Add(release);
        cache.Get(id).Should().Be(release);
        cache.Get("unknown").Should().BeNull();

        clock.Advance(ReleaseCache.Lifetime - TimeSpan.FromSeconds(1));
        cache.Get(id).Should().Be(release);
        clock.Advance(TimeSpan.FromSeconds(1));
        cache.Get(id).Should().BeNull();
    }

    [Fact]
    public void Searching_again_keeps_the_same_id_and_renews_it()
    {
        var clock = new FakeClock();
        var cache = new ReleaseCache(clock);
        var release = Release("magnet:?xt=urn:btih:aaaa");

        var id = cache.Add(release);
        clock.Advance(ReleaseCache.Lifetime - TimeSpan.FromSeconds(1));
        cache.Add(release with { Release = release.Release with { Seeders = 9 } }).Should().Be(id);
        clock.Advance(TimeSpan.FromMinutes(1));

        cache.Get(id)!.Release.Seeders.Should().Be(9);
        cache.Count.Should().Be(1);
        id.Should().NotContain("aaaa");
        cache.Add(release with { Season = 1 }).Should().NotBe(id);
    }

    [Fact]
    public void Past_capacity_one_trim_drops_the_oldest_down_to_the_trim_size()
    {
        var clock = new FakeClock();
        var cache = new ReleaseCache(clock);

        var first = cache.Add(Release("magnet:first"));
        clock.Advance(TimeSpan.FromSeconds(1));
        var ids = Enumerable.Range(0, ReleaseCache.Capacity).Select(i => cache.Add(Release($"magnet:{i}"))).ToList();

        cache.Get(first).Should().BeNull();
        cache.Count.Should().Be(ReleaseCache.TrimTo);
        ids[^1].Should().Match(id => cache.Get(id) != null);
        cache.Add(Release("magnet:one more"));
        cache.Count.Should().Be(ReleaseCache.TrimTo + 1);
    }

    private static CachedRelease Release(string magnet) =>
        new(new ReleaseResult { IndexerId = "x", Title = "t", MagnetUri = magnet, Parsed = new ParsedRelease() }, _movie.Id, null, []);

    private static ParsedRelease Parsed(string? title, int? year, int? season, string episodes) =>
        new() { Title = title, Year = year, Season = season, Episodes = Numbers(episodes) };

    private static int[] Numbers(string list) =>
        [.. list.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];
}
