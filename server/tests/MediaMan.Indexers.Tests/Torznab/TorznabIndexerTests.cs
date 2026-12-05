using System.Net;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Fakes;
using MediaMan.Indexers.Http;
using MediaMan.Indexers.Torznab;

namespace MediaMan.Indexers.Tests.Torznab;

public class TorznabIndexerTests
{
    private const string IndexerId = "0191d2a4-0000-7000-8000-000000000002";
    private static readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TorznabIndexer Indexer(FakeIndexerHttp http, string url = "http://localhost:9117/api/v2.0/indexers/example/results/torznab/") =>
        new(IndexerId, "Example", new Uri(url), "k3y", http, new IndexerHttpOptions(UseFlareSolverr: false), _clock);

    // Rules match by URL part and the latest wins, so caps goes after the catch-all search rule.
    private static FakeIndexerHttp Serving(string search = "torznab-search.xml", string caps = "torznab-caps.xml") =>
        new FakeIndexerHttp().Serve("/api?t=", search).Serve("t=caps", caps);

    private static string Query(FakeIndexerHttp http) => http.Requests[^1].Url.Query;

    [Fact]
    public async Task Search_results_carry_links_size_peers_and_date_and_items_without_a_usable_link_are_dropped()
    {
        var results = await Indexer(Serving()).SearchAsync(new SearchQuery { Term = "bunny" }, Ct);

        results.Select(r => r.Title).Should().Equal("Big Buck Bunny 2008 1080p BluRay x264", "Sintel 2010 720p WEB", "Tears of Steel 2012 2160p");
        results.Should().OnlyContain(r => r.IndexerId == IndexerId);
        var bunny = results[0];
        bunny.MagnetUri.Should().StartWith("magnet:?xt=urn:btih:0123456789abcdef");
        bunny.TorrentUrl.Should().Be("http://localhost:9117/dl/example/?jackett_apikey=k&path=1");
        bunny.SizeBytes.Should().Be(1073741824);
        (bunny.Seeders, bunny.Leechers).Should().Be((42, 8), "peers count seeders too");
        bunny.PublishDate.Should().Be(new DateTimeOffset(2026, 11, 30, 10, 15, 0, TimeSpan.Zero));
        var sintel = results[1];
        (sintel.MagnetUri, sintel.TorrentUrl).Should().Be(((string?)null, "https://tracker.example/download/2.torrent"));
        (sintel.SizeBytes, sintel.Seeders, sintel.Leechers).Should().Be((734003200L, 7, 3));
        sintel.PublishDate.Should().Be(new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.FromHours(-5)));
        var tears = results[2];
        tears.MagnetUri.Should().Be("magnet:?xt=urn:btih:fedcba9876543210fedcba9876543210fedcba98&dn=Tears%20of%20Steel%202012%202160p");
        (tears.TorrentUrl, tears.SizeBytes, tears.PublishDate).Should().Be(((string?)null, 5368709120L, (DateTimeOffset?)null));
    }

    [Fact]
    public async Task Caps_are_read_once_and_every_request_goes_to_the_api_path_with_the_key_and_default_timeout()
    {
        var http = Serving();
        var indexer = Indexer(http);

        await indexer.SearchAsync(new SearchQuery { Term = "a" }, Ct);
        await indexer.SearchAsync(new SearchQuery { Term = "b c" }, Ct);

        http.Requests.Select(r => r.Url.Query).Should().Equal("?t=caps&apikey=k3y", "?t=search&q=a&apikey=k3y", "?t=search&q=b%20c&apikey=k3y");
        http.Requests.Should().OnlyContain(r => r.Url.AbsolutePath == "/api/v2.0/indexers/example/results/torznab/api"
            && r.Options.Timeout == TorznabIndexer.DefaultTimeout);
    }

    [Theory]
    [InlineData("http://localhost:9696/1/api")]
    [InlineData("http://localhost:9696/1/api/")]
    [InlineData("http://localhost:9696/1")]
    public async Task The_api_path_is_appended_only_when_missing(string url)
    {
        var http = Serving();

        await Indexer(http, url).SearchAsync(new SearchQuery { Term = "a" }, Ct);

        http.Requests.Should().OnlyContain(r => r.Url.AbsolutePath == "/1/api");
    }

    [Fact]
    public async Task A_movie_search_uses_the_movie_mode_with_the_supported_ids_and_the_movies_category()
    {
        var http = Serving();

        await Indexer(http).SearchAsync(new SearchQuery
        {
            Term = "big buck bunny",
            Kind = TitleKind.Movie,
            ExternalIds = [new ExternalId(ExternalProviders.Tmdb, "movie/10378"), new ExternalId(ExternalProviders.Imdb, "tt1254207"), new ExternalId(ExternalProviders.Tvdb, "1")],
        }, Ct);

        Query(http).Should().Be("?t=movie&q=big%20buck%20bunny&tmdbid=10378&imdbid=tt1254207&cat=2000&apikey=k3y");
    }

    [Fact]
    public async Task A_show_search_uses_the_tv_mode_with_season_and_episode()
    {
        var http = Serving();

        await Indexer(http).SearchAsync(new SearchQuery
        {
            Term = "show",
            Kind = TitleKind.Show,
            Season = 2,
            Episode = 5,
            ExternalIds = [new ExternalId(ExternalProviders.Tvdb, "81189"), new ExternalId(ExternalProviders.Tmdb, "tv/1396")],
        }, Ct);

        Query(http).Should().Be("?t=tvsearch&q=show&season=2&ep=5&tvdbid=81189&cat=5000&apikey=k3y");
    }

    [Fact]
    public async Task Without_the_mode_in_caps_a_show_search_falls_back_to_keywords_in_the_tv_category()
    {
        var http = Serving(caps: "torznab-caps-basic.xml");

        await Indexer(http).SearchAsync(new SearchQuery { Term = "show", Kind = TitleKind.Show, Season = 2, Episode = 5 }, Ct);

        Query(http).Should().Be("?t=search&q=show&cat=5000&apikey=k3y");
    }

    [Fact]
    public async Task An_endpoint_with_releases_tests_healthy_and_one_with_none_tests_degraded()
    {
        (await Indexer(Serving()).TestAsync(Ct)).Should().Be(new IndexerHealth(IndexerHealthStatus.Healthy, null, _clock.UtcNow));

        var empty = await Indexer(Serving("torznab-empty.xml")).TestAsync(Ct);

        empty.Status.Should().Be(IndexerHealthStatus.Degraded);
        empty.Message.Should().Contain("found no releases");
    }

    [Fact]
    public async Task A_torznab_error_tests_failing_with_its_description_and_a_search_throws_it()
    {
        var http = new FakeIndexerHttp().Serve("/api?t=", "torznab-error.xml");

        var health = await Indexer(http).TestAsync(Ct);
        var search = () => Indexer(http).SearchAsync(new SearchQuery { Term = "a" }, Ct);

        health.Status.Should().Be(IndexerHealthStatus.Failing);
        health.Message.Should().Be("Example refused the request: Invalid API Key. Check the URL and API key, then test again.");
        await search.Should().ThrowAsync<TorznabResponseException>().WithMessage(health.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Example rejected the API key.*")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Example answered 503 *")]
    public async Task An_error_status_without_torznab_xml_tests_failing(HttpStatusCode status, string message)
    {
        var http = new FakeIndexerHttp().ServeContent("/api?t=", "<html>nope</html>", "text/html", status);

        var health = await Indexer(http).TestAsync(Ct);

        health.Status.Should().Be(IndexerHealthStatus.Failing);
        health.Message.Should().Match(message);
    }

    [Fact]
    public async Task A_reply_that_isnt_xml_tests_failing()
    {
        var health = await Indexer(new FakeIndexerHttp().ServeContent("/api?t=", "{}", "application/json")).TestAsync(Ct);

        health.Message.Should().StartWith("Example didn't answer with Torznab XML.");
    }

    [Fact]
    public async Task A_timeout_or_unreachable_endpoint_tests_failing()
    {
        var timedOut = await Indexer(new FakeIndexerHttp().TimeOut("/api?t=")).TestAsync(Ct);
        var unreachable = await Indexer(new FakeIndexerHttp().Unreachable("/api?t=")).TestAsync(Ct);

        timedOut.Message.Should().Be("Example didn't answer within 15 seconds. Check that Jackett or Prowlarr is running, then test again.");
        unreachable.Message.Should().StartWith("Example couldn't be reached (Connection refused).");
    }

    [Fact]
    public async Task A_caps_reply_that_isnt_caps_tests_failing_and_isnt_cached()
    {
        var http = Serving(caps: "torznab-search.xml");
        var indexer = Indexer(http);

        var health = await indexer.TestAsync(Ct);
        await indexer.TestAsync(Ct);

        health.Message.Should().StartWith("Example didn't answer with Torznab XML.");
        http.Requests.Should().HaveCount(2).And.OnlyContain(r => r.Url.Query.Contains("t=caps"));
    }

    [Fact]
    public async Task A_redirect_asks_for_the_final_url_without_showing_where_it_points()
    {
        var http = new FakeIndexerHttp().ServeContent("/api?t=", "", "text/html", HttpStatusCode.MovedPermanently,
            new Dictionary<string, string> { ["Location"] = "https://localhost:9117/api?t=caps&apikey=k3y" });

        var health = await Indexer(http).TestAsync(Ct);

        health.Message.Should().Be("Example redirected the request (for example from http to https). Enter the final Torznab URL from Jackett or Prowlarr, then test again.");
    }

    [Fact]
    public async Task A_long_error_description_is_cut_to_200_characters()
    {
        var reply = $"<error code=\"100\" description=\"{new string('x', 500)}\" />";

        var health = await Indexer(new FakeIndexerHttp().ServeContent("/api?t=", reply, "application/xml")).TestAsync(Ct);

        health.Message.Should().Be($"Example refused the request: {new string('x', 200)}…. Check the URL and API key, then test again.");
    }

    [Fact]
    public async Task A_long_error_description_is_not_cut_inside_a_character()
    {
        // The emoji is a surrogate pair at units 199-200; a cut at 200 would leave a lone high surrogate.
        var reply = $"<error code=\"100\" description=\"{new string('x', 199)}\U0001F600{new string('y', 100)}\" />";

        var health = await Indexer(new FakeIndexerHttp().ServeContent("/api?t=", reply, "application/xml")).TestAsync(Ct);

        health.Message.Should().Be($"Example refused the request: {new string('x', 199)}…. Check the URL and API key, then test again.");
    }

    [Fact]
    public async Task A_dtd_is_refused()
    {
        const string bomb = "<?xml version=\"1.0\"?><!DOCTYPE caps [<!ENTITY a \"aaaa\">]><caps>&a;</caps>";

        var health = await Indexer(new FakeIndexerHttp().ServeContent("/api?t=", bomb, "application/xml")).TestAsync(Ct);

        health.Message.Should().StartWith("Example didn't answer with Torznab XML.");
    }

    [Fact]
    public async Task A_cloudflare_challenge_tests_failing_with_the_challenge_message_not_a_rejected_key()
    {
        var health = await Indexer(Serving().Block("t=caps")).TestAsync(Ct);

        health.Status.Should().Be(IndexerHealthStatus.Failing);
        health.Message.Should().Be(CloudflareChallenge.Message("Example"));
    }

    [Fact]
    public async Task A_torrent_link_gives_the_file_or_the_magnet_it_redirects_to_and_an_error_status_throws_without_the_url()
    {
        const string magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Bunny";
        var http = new FakeIndexerHttp()
            .ServeContent("dl/example/?path=1", "", "text/plain", HttpStatusCode.Found, new Dictionary<string, string> { ["Location"] = "/dl/example/file?path=1" })
            .ServeContent("dl/example/file?path=1", "d4:infod4:name5:Bunnyee", "application/x-bittorrent")
            .ServeContent("dl/example/?path=2", "", "text/plain", HttpStatusCode.Found, new Dictionary<string, string> { ["Location"] = magnet })
            .ServeContent("dl/example/?path=3", "gone", "text/plain", HttpStatusCode.NotFound);
        var indexer = Indexer(http);

        var file = await indexer.FetchTorrentAsync(new Uri("http://localhost:9117/dl/example/?path=1"), Ct);
        var redirected = await indexer.FetchTorrentAsync(new Uri("http://localhost:9117/dl/example/?path=2"), Ct);
        var missing = () => indexer.FetchTorrentAsync(new Uri("http://localhost:9117/dl/example/?path=3"), Ct);

        file.Should().BeOfType<TorrentFile>().Which.Content.Length.Should().Be(23);
        redirected.Should().Be(new MagnetLink(magnet));
        (await missing.Should().ThrowAsync<TorznabResponseException>()).Which.Message.Should().Be(
            "Example answered 404 instead of sending the torrent. Search again, or test the indexer in Settings → Indexers.");
    }
}
