using System.Net;
using MediaMan.Core.Modules;
using MediaMan.Fakes;

namespace MediaMan.Core.Tests.Fakes;

public sealed class FakeIndexerTests
{
    private static IndexerHttpOptions Direct => new(UseFlareSolverr: false);
    private static IndexerHttpOptions ViaFlareSolverr => new(UseFlareSolverr: true);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> GetAsync(FakeIndexerHttp http, string url, IndexerHttpOptions o) =>
        http.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), o, Ct);

    [Fact]
    public async Task Http_serves_fixtures_by_url_part_with_their_media_type_and_404s_the_rest()
    {
        var http = new FakeIndexerHttp()
            .Serve("examplehtml.invalid/browse.php", "examplehtml-search.html")
            .Serve("examplejson.invalid/api", "examplejson-search.json");

        using var html = await GetAsync(http, "https://examplehtml.invalid/browse.php?search=bunny", Direct);
        using var json = await GetAsync(http, "https://examplejson.invalid/api/v1/torrents?query=sintel", Direct);
        using var missing = await GetAsync(http, "https://examplehtml.invalid/other.php", Direct);

        html.StatusCode.Should().Be(HttpStatusCode.OK);
        html.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        (await html.Content.ReadAsStringAsync(Ct)).Should().Contain("Big.Buck.Bunny.2008.1080p.BluRay.x264-FIXTURE");
        json.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        (await json.Content.ReadAsStringAsync(Ct)).Should().Contain("\"total\": 3");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Http_latest_rule_wins()
    {
        var http = new FakeIndexerHttp()
            .ServeContent("examplehtml.invalid", "old", "text/plain")
            .ServeContent("examplehtml.invalid", "new", "text/plain");

        using var response = await GetAsync(http, "https://examplehtml.invalid/", Direct);

        (await response.Content.ReadAsStringAsync(Ct)).Should().Be("new");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Http_blocks_look_like_cloudflare_even_through_flaresolverr(HttpStatusCode status)
    {
        var http = new FakeIndexerHttp().Block("examplehtml.invalid", status);

        using var response = await GetAsync(http, "https://examplehtml.invalid/browse.php", ViaFlareSolverr);

        response.StatusCode.Should().Be(status);
        response.Headers.Server.ToString().Should().Be("cloudflare");
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(FakeIndexerHttp.ChallengePage);
    }

    [Fact]
    public async Task Http_timeout_throws_what_httpclient_throws()
    {
        var http = new FakeIndexerHttp().TimeOut("examplehtml.invalid");

        var thrown = await FluentActions.Awaiting(() => GetAsync(http, "https://examplehtml.invalid/", Direct))
            .Should().ThrowAsync<TaskCanceledException>();
        thrown.Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task Http_unreachable_throws_what_httpclient_throws()
    {
        var http = new FakeIndexerHttp().Unreachable("examplehtml.invalid");

        await FluentActions.Awaiting(() => GetAsync(http, "https://examplehtml.invalid/", Direct))
            .Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData(false, true, HttpStatusCode.Forbidden)]
    [InlineData(true, true, HttpStatusCode.OK)]
    [InlineData(true, false, HttpStatusCode.Forbidden)]
    public async Task Http_challenge_is_passed_only_by_flaresolverr_when_solvable(bool useFlareSolverr, bool solvable, HttpStatusCode expected)
    {
        var http = new FakeIndexerHttp().Challenge("examplehtml.invalid/browse.php", "examplehtml-search.html", solvable);

        using var response = await GetAsync(http, "https://examplehtml.invalid/browse.php", new IndexerHttpOptions(useFlareSolverr));

        response.StatusCode.Should().Be(expected);
        var body = await response.Content.ReadAsStringAsync(Ct);
        if (expected == HttpStatusCode.OK)
        {
            body.Should().Contain("table id=\"torrents\"");
        }
        else
        {
            body.Should().Be(FakeIndexerHttp.ChallengePage);
        }
    }

    [Fact]
    public async Task Http_records_method_url_body_and_options()
    {
        var http = new FakeIndexerHttp().Serve("login.php", "examplehtml-login.html");
        using var form = new FormUrlEncodedContent([new("username", "alice"), new("password", "pw")]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://examplehtml.invalid/login.php") { Content = form };

        using var response = await http.SendAsync(request, ViaFlareSolverr, Ct);

        response.RequestMessage.Should().BeSameAs(request);
        http.Requests.Should().Equal(new FakeIndexerRequest(
            HttpMethod.Post, new Uri("https://examplehtml.invalid/login.php"), "username=alice&password=pw", ViaFlareSolverr));
    }

    [Fact]
    public async Task Definitions_lists_the_fixtures_sorted_with_urls_under_the_source()
    {
        var source = new FakeDefinitionSource();
        var from = new Uri("https://definitions.invalid/v10/");

        var files = await source.FetchAsync(from, Ct);

        files.Select(f => f.Key).Should().Equal("exampledetails", "examplehtml", "examplejson");
        files[1].SourceUrl.Should().Be(new Uri("https://definitions.invalid/v10/examplehtml.yml"));
        files[1].Yaml.Should().Contain("id: examplehtml");
        source.Requests.Should().Equal(from);
    }

    [Fact]
    public async Task Definitions_add_replaces_by_key_and_fail_next_fails_once()
    {
        var source = new FakeDefinitionSource().Add("examplehtml", "id: examplehtml\n# v2").FailNext();
        var from = new Uri("https://definitions.invalid/");

        await FluentActions.Awaiting(() => source.FetchAsync(from, Ct)).Should().ThrowAsync<HttpRequestException>();
        var files = await source.FetchAsync(from, Ct);

        files.Single(f => f.Key == "examplehtml").Yaml.Should().Be("id: examplehtml\n# v2");
        files.Should().HaveCount(3);
    }
}
