using System.Net;
using System.Net.Http.Headers;
using MediaMan.Core.Modules;
using MediaMan.Fakes;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Tests.Http;

public class IndexerSessionTests
{
    private static readonly IndexerHttpOptions _direct = new(UseFlareSolverr: false);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_redirect_is_followed_as_a_get_that_carries_the_cookie_it_set_and_the_requests_headers()
    {
        var http = new FakeIndexerHttp()
            .ServeContent("login.php", "", "text/html", HttpStatusCode.Found,
                new Dictionary<string, string> { ["Set-Cookie"] = "session=abc123; Path=/", ["Location"] = "/index.php" })
            .Serve("index.php", "examplehtml-index.html");

        var page = await new IndexerSession(http, _direct).FetchAsync(
            new HttpRequestMessage(HttpMethod.Post, "https://examplehtml.invalid/login.php")
            {
                Content = new StringContent("a=1"),
                Headers = { Referrer = new Uri("https://examplehtml.invalid/login.php") },
            }, Ct);

        page.Status.Should().Be(HttpStatusCode.OK);
        page.Url.AbsoluteUri.Should().Be("https://examplehtml.invalid/index.php");
        http.Requests.Select(r => (r.Method, r.Url.AbsoluteUri, r.Cookie)).Should().Equal(
            (HttpMethod.Post, "https://examplehtml.invalid/login.php", null),
            (HttpMethod.Get, "https://examplehtml.invalid/index.php", "session=abc123"));
        foreach (var r in http.Requests)
        {
            r.Headers.Should().ContainKey("Referer").WhoseValue.Should().Be("https://examplehtml.invalid/login.php");
        }
    }

    [Fact]
    public async Task A_cross_origin_redirect_drops_the_authorization_header_but_keeps_the_others()
    {
        var http = new FakeIndexerHttp()
            .ServeContent("start", "", "text/html", HttpStatusCode.Found, new Dictionary<string, string> { ["Location"] = "https://other.invalid/landing" })
            .Serve("landing", "examplehtml-index.html");

        await new IndexerSession(http, _direct).FetchAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://examplehtml.invalid/start")
            {
                Headers =
                {
                    Authorization = new AuthenticationHeaderValue("Bearer", "secret"),
                    Referrer = new Uri("https://examplehtml.invalid/"),
                },
            }, Ct);

        http.Requests.Should().HaveCount(2);
        http.Requests[0].Headers.Should().ContainKey("Authorization");
        http.Requests[1].Url.Host.Should().Be("other.invalid");
        http.Requests[1].Headers.Should().NotContainKey("Authorization").And.ContainKey("Referer");
    }

    [Fact]
    public async Task A_same_origin_redirect_keeps_the_authorization_header()
    {
        var http = new FakeIndexerHttp()
            .ServeContent("start", "", "text/html", HttpStatusCode.Found, new Dictionary<string, string> { ["Location"] = "/landing" })
            .Serve("landing", "examplehtml-index.html");

        await new IndexerSession(http, _direct).FetchAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://examplehtml.invalid/start")
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", "secret") },
            }, Ct);

        http.Requests.Select(r => r.Url.AbsoluteUri).Should().Equal(
            "https://examplehtml.invalid/start", "https://examplehtml.invalid/landing");
        foreach (var r in http.Requests)
        {
            r.Headers.Should().ContainKey("Authorization").WhoseValue.Should().Be("Bearer secret");
        }
    }

    [Fact]
    public async Task A_307_repeats_the_post_and_a_redirect_loop_stops_after_the_limit()
    {
        var http = new FakeIndexerHttp()
            .ServeContent("start", "", "text/html", HttpStatusCode.TemporaryRedirect, new Dictionary<string, string> { ["Location"] = "/loop" })
            .ServeContent("loop", "", "text/html", HttpStatusCode.Found, new Dictionary<string, string> { ["Location"] = "/loop" });

        var page = await new IndexerSession(http, _direct).FetchAsync(
            new HttpRequestMessage(HttpMethod.Post, "https://examplehtml.invalid/start") { Content = new StringContent("a=1") }, Ct);

        page.Status.Should().Be(HttpStatusCode.Found);
        http.Requests.Should().HaveCount(IndexerSession.MaxRedirects + 1);
        http.Requests[1].Should().Match<FakeIndexerRequest>(r => r.Method == HttpMethod.Post && r.Body == "a=1");
        http.Requests.Skip(2).Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }
}
