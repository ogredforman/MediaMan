using System.Net;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Fakes;
using MediaMan.Indexers.Cardigann;

namespace MediaMan.Indexers.Tests.Cardigann;

public class CardigannIndexerTests
{
    private const string IndexerId = "0191d2a4-0000-7000-8000-000000000001";
    private static readonly Dictionary<string, string> _session = new() { ["Set-Cookie"] = "session=abc123; Path=/" };
    private static readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CardigannIndexer Indexer(FakeIndexerHttp http, string key = "examplehtml") => new(
        IndexerId,
        CardigannDefinitionLoaderTests.Fixture(key),
        new Dictionary<string, string> { ["username"] = "alice", ["password"] = "s3cret" },
        http,
        new IndexerHttpOptions(UseFlareSolverr: false),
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
}
