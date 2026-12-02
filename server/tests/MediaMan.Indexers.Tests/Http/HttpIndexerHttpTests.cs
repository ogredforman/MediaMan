using System.Net;
using System.Text;
using System.Text.Json;
using MediaMan.Core.Modules;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Tests.Http;

public class HttpIndexerHttpTests
{
    private const string Solved = """
        {"status":"ok","message":"Challenge solved!","solution":{"url":"https://site.invalid/browse.php?page=1","status":200,
         "response":"<html>results</html>","cookies":[{"name":"cf_clearance","value":"abc","domain":".site.invalid"}],"userAgent":"Chrome"}}
        """;

    private static readonly Uri _flareSolverr = new("http://flaresolverr.invalid:8191/");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IndexerHttpOptions ViaFlareSolverr => new(UseFlareSolverr: true, TimeSpan.FromSeconds(30));

    /// <summary>Never answers, so only a timeout or the caller's cancellation ends the request.</summary>
    private sealed class SilentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    /// <summary>Records each request with its body and answers with <paramref name="answer"/> (plays the site or FlareSolverr).</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string? Body)> Received { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Received.Add((request, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return answer(request);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpIndexerHttp Http(StubHandler handler) => new(handler, _ => Task.FromResult<Uri?>(_flareSolverr));

    private static HttpRequestMessage Get(string url = "https://site.invalid/") => new(HttpMethod.Get, url);

    [Fact]
    public async Task The_options_timeout_ends_the_request_as_HttpClient_would()
    {
        using var http = new HttpIndexerHttp(new SilentHandler());

        var thrown = await FluentActions.Awaiting(() => http.SendAsync(Get(), new IndexerHttpOptions(false, TimeSpan.FromMilliseconds(50)), Ct))
            .Should().ThrowAsync<TaskCanceledException>();
        thrown.Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_reported_as_a_timeout()
    {
        using var http = new HttpIndexerHttp(new SilentHandler());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(50);

        var thrown = await FluentActions.Awaiting(() => http.SendAsync(Get(), new IndexerHttpOptions(false, TimeSpan.FromMinutes(1)), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        thrown.Which.InnerException.Should().NotBeOfType<TimeoutException>();
    }

    [Theory]
    [InlineData("http://flaresolverr.invalid/prefix")]
    [InlineData("http://flaresolverr.invalid/prefix/")]
    public async Task A_flaresolverr_address_with_a_path_prefix_keeps_it(string address)
    {
        var handler = new StubHandler(_ => Json(Solved));
        using var http = new HttpIndexerHttp(handler, _ => Task.FromResult<Uri?>(new Uri(address)));

        using var response = await http.SendAsync(Get(), ViaFlareSolverr, Ct);

        handler.Received.Should().ContainSingle().Which.Request.RequestUri.Should().Be(new Uri("http://flaresolverr.invalid/prefix/v1"));
    }

    [Fact]
    public async Task A_flaresolverr_address_with_an_encoded_path_prefix_is_not_encoded_twice()
    {
        var handler = new StubHandler(_ => Json(Solved));
        using var http = new HttpIndexerHttp(handler, _ => Task.FromResult<Uri?>(new Uri("http://flaresolverr.invalid/my%20proxy")));

        using var response = await http.SendAsync(Get(), ViaFlareSolverr, Ct);

        handler.Received.Should().ContainSingle().Which.Request.RequestUri!.AbsoluteUri.Should().Be("http://flaresolverr.invalid/my%20proxy/v1");
    }

    [Fact]
    public async Task A_flaresolverr_address_with_a_query_keeps_it_after_v1()
    {
        var handler = new StubHandler(_ => Json(Solved));
        using var http = new HttpIndexerHttp(handler, _ => Task.FromResult<Uri?>(new Uri("http://flaresolverr.invalid/prefix?a=b#frag")));

        using var response = await http.SendAsync(Get(), ViaFlareSolverr, Ct);

        handler.Received.Should().ContainSingle().Which.Request.RequestUri!.AbsoluteUri.Should().Be("http://flaresolverr.invalid/prefix/v1?a=b");
    }

    [Fact]
    public async Task A_get_through_flaresolverr_sends_the_url_and_cookies_and_returns_the_solved_page()
    {
        var handler = new StubHandler(_ => Json(Solved));
        using var http = Http(handler);
        var request = Get("https://site.invalid/browse.php");
        request.Headers.TryAddWithoutValidation("Cookie", "session=s1; uid=7");

        using var response = await http.SendAsync(request, ViaFlareSolverr, Ct);

        var (sent, body) = handler.Received.Should().ContainSingle().Subject;
        (sent.Method, sent.RequestUri).Should().Be((HttpMethod.Post, new Uri("http://flaresolverr.invalid:8191/v1")));
        var command = JsonDocument.Parse(body!).RootElement;
        command.GetProperty("cmd").GetString().Should().Be("request.get");
        command.GetProperty("url").GetString().Should().Be("https://site.invalid/browse.php");
        command.GetProperty("maxTimeout").GetInt32().Should().Be(25000, "FlareSolverr gives up before our 30 s timer");
        command.GetProperty("cookies").EnumerateArray().Select(c => $"{c.GetProperty("name")}={c.GetProperty("value")} {c.GetProperty("domain")}{c.GetProperty("path")}")
            .Should().Equal("session=s1 site.invalid/", "uid=7 site.invalid/");
        command.TryGetProperty("postData", out _).Should().BeFalse();
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be("<html>results</html>");
        response.Headers.GetValues("Set-Cookie").Should().Equal("cf_clearance=abc; Path=/");
        response.RequestMessage!.RequestUri.Should().Be(new Uri("https://site.invalid/browse.php?page=1"), "the browser followed the redirect");
    }

    [Fact]
    public async Task A_form_post_through_flaresolverr_sends_the_form_as_post_data()
    {
        var handler = new StubHandler(_ => Json(Solved));
        using var http = Http(handler);
        var request = new HttpRequestMessage(HttpMethod.Post, "https://site.invalid/login.php")
        {
            Content = new FormUrlEncodedContent([new("username", "alice"), new("password", "s3cret")]),
        };

        using var response = await http.SendAsync(request, ViaFlareSolverr, Ct);

        var command = JsonDocument.Parse(handler.Received.Single().Body!).RootElement;
        command.GetProperty("cmd").GetString().Should().Be("request.post");
        command.GetProperty("postData").GetString().Should().Be("username=alice&password=s3cret");
        command.TryGetProperty("cookies", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Direct_traffic_goes_to_the_site_even_when_a_flaresolverr_address_is_set()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var http = Http(handler);

        using var response = await http.SendAsync(Get(), new IndexerHttpOptions(false), Ct);

        handler.Received.Single().Request.RequestUri.Should().Be(new Uri("https://site.invalid/"));
    }

    [Fact]
    public async Task An_unsolved_challenge_throws_flaresolverrs_reason()
    {
        using var http = Http(new StubHandler(_ => Json(
            """{"status":"error","message":"Error solving the challenge. Timeout after 60.0 seconds"}""", HttpStatusCode.InternalServerError)));

        var thrown = await FluentActions.Awaiting(() => http.SendAsync(Get(), ViaFlareSolverr, Ct)).Should().ThrowAsync<FlareSolverrException>();
        thrown.Which.Message.Should().Be(
            "FlareSolverr couldn't load the page: Error solving the challenge. Timeout after 60.0 seconds. Check that FlareSolverr is running and up to date, then test again.");
    }

    [Fact]
    public async Task A_flaresolverr_error_never_shows_the_url_and_its_api_key()
    {
        using var http = Http(new StubHandler(_ => Json(
            """{"status":"error","message":"Error: net::ERR_CONNECTION_RESET at https://site.invalid/api?apikey=s3cret&t=search"}""", HttpStatusCode.InternalServerError)));

        var thrown = await FluentActions.Awaiting(() => http.SendAsync(Get("https://site.invalid/api?apikey=s3cret&t=search"), ViaFlareSolverr, Ct))
            .Should().ThrowAsync<FlareSolverrException>();
        thrown.Which.Message.Should().Contain("ERR_CONNECTION_RESET at (the page)").And.NotContain("s3cret").And.NotContain("site.invalid");
    }

    [Fact]
    public async Task An_address_that_isnt_flaresolverr_says_so()
    {
        using var http = Http(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>nginx</html>") }));

        var thrown = await FluentActions.Awaiting(() => http.SendAsync(Get(), ViaFlareSolverr, Ct)).Should().ThrowAsync<FlareSolverrException>();
        thrown.Which.Message.Should().Contain("didn't answer like FlareSolverr (HTTP 404)");
    }

    [Fact]
    public async Task An_unreachable_flaresolverr_names_its_address()
    {
        using var http = Http(new StubHandler(_ => throw new HttpRequestException("Connection refused")));

        var thrown = await FluentActions.Awaiting(() => http.SendAsync(Get(), ViaFlareSolverr, Ct)).Should().ThrowAsync<FlareSolverrException>();
        thrown.Which.Message.Should().StartWith("FlareSolverr at http://flaresolverr.invalid:8191 couldn't be reached (Connection refused).");
    }

    [Fact]
    public async Task Flaresolverr_without_an_address_tells_where_to_set_it()
    {
        var handler = new StubHandler(_ => Json(Solved));
        using var http = new HttpIndexerHttp(handler);

        var thrown = await FluentActions.Awaiting(() => http.SendAsync(Get(), ViaFlareSolverr, Ct)).Should().ThrowAsync<FlareSolverrException>();
        thrown.Which.Message.Should().Contain("no FlareSolverr address is set. Add it in Settings → Indexers");
        handler.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Flaresolverr_refuses_methods_and_bodies_it_cant_send()
    {
        var handler = new StubHandler(_ => Json(Solved));
        using var http = Http(handler);

        await FluentActions.Awaiting(() => http.SendAsync(new HttpRequestMessage(HttpMethod.Put, "https://site.invalid/"), ViaFlareSolverr, Ct))
            .Should().ThrowAsync<FlareSolverrException>().WithMessage("*only send GET and POST requests*");
        await FluentActions.Awaiting(() => http.SendAsync(
                new HttpRequestMessage(HttpMethod.Post, "https://site.invalid/api") { Content = new StringContent("{}", Encoding.UTF8, "application/json") },
                ViaFlareSolverr, Ct))
            .Should().ThrowAsync<FlareSolverrException>().WithMessage("*only send form posts*");
        handler.Received.Should().BeEmpty();
    }
}
