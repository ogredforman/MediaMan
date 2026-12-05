using System.Net;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Fakes;
using MediaMan.Indexers.Cardigann;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Tests.Cardigann;

public class CardigannIndexerTests
{
    private const string IndexerId = "0191d2a4-0000-7000-8000-000000000001";
    private static readonly Dictionary<string, string> _session = new() { ["Set-Cookie"] = "session=abc123; Path=/" };
    private static readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CardigannIndexer Indexer(FakeIndexerHttp http, string key = "examplehtml", bool flareSolverr = false) => new(
        IndexerId,
        CardigannDefinitionLoaderTests.Fixture(key),
        new Dictionary<string, string> { ["username"] = "alice", ["password"] = "s3cret" },
        http,
        new IndexerHttpOptions(flareSolverr),
        _clock);

    private static FakeIndexerHttp SignedIn() => new FakeIndexerHttp()
        .Serve("login.php", "examplehtml-login.html", _session)
        .Serve("index.php", "examplehtml-index.html")
        .Serve("browse.php", "examplehtml-search.html");

    [Fact]
    public async Task Searching_signs_in_once_then_returns_the_parsed_results_with_the_session_cookie()
    {
        var http = SignedIn();
        var indexer = Indexer(http);

        var first = await indexer.SearchAsync(new SearchQuery { Term = "big buck bunny" }, Ct);
        await indexer.SearchAsync(new SearchQuery { Term = "sintel" }, Ct);

        first.Should().NotBeEmpty().And.OnlyContain(r => r.IndexerId == IndexerId);
        http.Requests.Count(r => r.Url.AbsolutePath == "/login.php").Should().Be(2, "one GET of the form and one POST, for both searches");
        http.Requests.Where(r => r.Url.AbsolutePath == "/browse.php").Should().HaveCount(2).And.OnlyContain(r => r.Cookie == "session=abc123");
        http.Requests.Should().OnlyContain(r => r.Options.Timeout == CardigannIndexer.DefaultTimeout);
    }

    [Fact]
    public async Task A_public_json_indexer_tests_healthy_without_signing_in()
    {
        var http = new FakeIndexerHttp().Serve("api/v1/torrents", "examplejson-search.json");

        var health = await Indexer(http, "examplejson").TestAsync(Ct);

        health.Should().Be(new IndexerHealth(IndexerHealthStatus.Healthy, null, _clock.UtcNow));
        http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_rejected_sign_in_tests_failing_with_the_sites_message_and_a_search_throws_it()
    {
        var http = new FakeIndexerHttp().Serve("login.php", "examplehtml-login-error.html");

        var health = await Indexer(http).TestAsync(Ct);

        health.Status.Should().Be(IndexerHealthStatus.Failing);
        health.Message.Should().Contain("Invalid username or password").And.NotContain("s3cret");
        await FluentActions.Awaiting(() => Indexer(http).SearchAsync(new SearchQuery { Term = "x" }, Ct))
            .Should().ThrowAsync<CardigannResponseException>().WithMessage("*Invalid username or password*");
    }

    [Fact]
    public async Task A_timeout_tests_failing_and_says_how_long_it_waited()
    {
        var health = await Indexer(SignedIn().TimeOut("browse.php")).TestAsync(Ct);

        health.Status.Should().Be(IndexerHealthStatus.Failing);
        health.Message.Should().StartWith("Example HTML didn't answer within 15 seconds.");
    }

    [Fact]
    public async Task A_search_page_without_releases_tests_degraded()
    {
        var http = SignedIn().ServeContent("browse.php", "<table id=\"torrents\"><tbody></tbody></table>", "text/html");

        var health = await Indexer(http).TestAsync(Ct);

        health.Status.Should().Be(IndexerHealthStatus.Degraded);
        health.Message.Should().Contain("found no releases");
    }

    [Fact]
    public void Health_after_a_check_keeps_the_last_success_and_the_last_error()
    {
        var earlier = _clock.UtcNow.AddHours(-1);
        var failed = new IndexerHealth(IndexerHealthStatus.Failing, "down", _clock.UtcNow)
            .After(new IndexerHealth(IndexerHealthStatus.Healthy, null, earlier, LastSuccessAt: earlier));
        failed.Should().Be(new IndexerHealth(IndexerHealthStatus.Failing, "down", _clock.UtcNow, earlier, "down", _clock.UtcNow));

        var later = _clock.UtcNow.AddHours(1);
        new IndexerHealth(IndexerHealthStatus.Degraded, "empty", later).After(failed)
            .Should().Be(new IndexerHealth(IndexerHealthStatus.Degraded, "empty", later, later, "down", _clock.UtcNow));
    }

    [Theory]
    [InlineData(true, IndexerHealthStatus.Healthy)]
    [InlineData(false, IndexerHealthStatus.Failing)]
    public async Task A_cloudflare_challenged_search_passes_only_through_flaresolverr(bool flareSolverr, IndexerHealthStatus expected)
    {
        var http = SignedIn().Challenge("browse.php", "examplehtml-search.html", solvable: true);

        var health = await Indexer(http, flareSolverr: flareSolverr).TestAsync(Ct);

        health.Status.Should().Be(expected);
        health.Message.Should().Be(flareSolverr ? null : CloudflareChallenge.Message("Example HTML"));
        http.Requests.Should().OnlyContain(r => r.Options.UseFlareSolverr == flareSolverr);
    }

    [Fact]
    public async Task A_challenge_flaresolverr_cant_solve_tests_failing_with_the_challenge_message()
    {
        var http = SignedIn().Challenge("browse.php", "examplehtml-search.html", solvable: false);

        var health = await Indexer(http, flareSolverr: true).TestAsync(Ct);

        health.Status.Should().Be(IndexerHealthStatus.Failing);
        health.Message.Should().Be(CloudflareChallenge.Message("Example HTML"));
    }

    [Fact]
    public async Task A_challenged_sign_in_page_says_so_instead_of_the_status()
    {
        var http = SignedIn().Block("login.php", HttpStatusCode.ServiceUnavailable);

        var health = await Indexer(http).TestAsync(Ct);

        health.Message.Should().Be(CloudflareChallenge.Message("Example HTML"));
    }

    [Fact]
    public async Task A_torrent_link_is_fetched_with_the_sign_in_cookie_and_a_page_instead_of_the_file_throws_for_the_user()
    {
        var http = SignedIn()
            .ServeContent("download.php?id=1", "d8:announce0:e", "application/x-bittorrent")
            .ServeContent("download.php?id=2", "<html>Please sign in</html>", "text/html");
        var indexer = Indexer(http);

        var file = await indexer.FetchTorrentAsync(new Uri("https://examplehtml.invalid/download.php?id=1"), Ct);
        var page = () => indexer.FetchTorrentAsync(new Uri("https://examplehtml.invalid/download.php?id=2"), Ct);

        file.Should().BeOfType<TorrentFile>().Which.Content.ToArray().Should().Equal("d8:announce0:e"u8.ToArray());
        (await page.Should().ThrowAsync<CardigannResponseException>()).Which.Message.Should().Contain("sent a page instead of the torrent");
        http.Requests.Where(r => r.Url.AbsolutePath == "/download.php").Should().HaveCount(2).And.OnlyContain(r => r.Cookie == "session=abc123");
        http.Requests.Count(r => r.Url.AbsolutePath == "/login.php").Should().Be(2, "signed in once for both fetches");
    }
}
