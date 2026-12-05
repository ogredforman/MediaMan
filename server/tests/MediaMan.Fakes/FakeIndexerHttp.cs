using System.Net;
using System.Text;
using MediaMan.Core.Modules;

namespace MediaMan.Fakes;

/// <summary>
/// Serves recorded indexer pages with no network (SPEC §10.4): fixtures from <c>server/tests/fixtures/indexers</c>,
/// Cloudflare-style blocks, timeouts and FlareSolverr challenges. Rules match when the URL contains their text; the
/// latest rule wins, and a URL with no rule gets a 404.
/// </summary>
public sealed class FakeIndexerHttp(string? fixtureDirectory = null) : IIndexerHttp
{
    /// <summary>The body of a Cloudflare "Just a moment..." challenge page.</summary>
    public const string ChallengePage =
        "<!DOCTYPE html><html><head><title>Just a moment...</title></head>" +
        "<body><div id=\"challenge-form\">Checking your browser before accessing the site.</div></body></html>";

    private readonly string _fixtureDirectory = fixtureDirectory ?? DefaultFixtureDirectory;
    private readonly Lock _gate = new();
    private readonly List<(string UrlPart, Func<IndexerHttpOptions, CancellationToken, Task<HttpResponseMessage>> Respond)> _rules = [];
    private readonly List<FakeIndexerRequest> _requests = [];

    /// <summary>The fixtures copied next to the test assembly from <c>server/tests/fixtures/indexers</c>.</summary>
    public static string DefaultFixtureDirectory => Path.Combine(AppContext.BaseDirectory, "fixtures", "indexers");

    public IReadOnlyList<FakeIndexerRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>
    /// Serves the fixture file (HTML, JSON or XML by extension) for URLs containing <paramref name="urlPart"/>, with optional response
    /// <paramref name="headers"/> (e.g. <c>Set-Cookie</c>).
    /// </summary>
    public FakeIndexerHttp Serve(string urlPart, string fixture, IReadOnlyDictionary<string, string>? headers = null)
    {
        var (body, mediaType) = LoadFixture(fixture);
        return Add(urlPart, _ => WithHeaders(Content(HttpStatusCode.OK, body, mediaType), headers));
    }

    /// <summary>Serves <paramref name="body"/> for URLs containing <paramref name="urlPart"/>.</summary>
    public FakeIndexerHttp ServeContent(
        string urlPart, string body, string mediaType, HttpStatusCode status = HttpStatusCode.OK, IReadOnlyDictionary<string, string>? headers = null) =>
        Add(urlPart, _ => WithHeaders(Content(status, body, mediaType), headers));

    /// <summary>Answers with a Cloudflare challenge (403 or 503) whether or not FlareSolverr is used.</summary>
    public FakeIndexerHttp Block(string urlPart, HttpStatusCode status = HttpStatusCode.Forbidden) =>
        Add(urlPart, _ => Cloudflare(status));

    /// <summary>Throws what <see cref="HttpClient"/> throws on a timeout: a <see cref="TaskCanceledException"/> wrapping a <see cref="TimeoutException"/>.</summary>
    public FakeIndexerHttp TimeOut(string urlPart) =>
        Add(urlPart, o => throw new TaskCanceledException(
            $"The request timed out after {(o.Timeout ?? TimeSpan.FromSeconds(100)).TotalSeconds} seconds.",
            new TimeoutException("The operation was canceled.")));

    /// <summary>Never answers: waits until the caller gives up, to test the caller's own time limit.</summary>
    public FakeIndexerHttp Hang(string urlPart) =>
        Add(urlPart, async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Unreachable: the delay only ends by cancellation.");
        });

    /// <summary>Throws <paramref name="exception"/>, e.g. a bug-shaped failure no indexer code translates.</summary>
    public FakeIndexerHttp Throw(string urlPart, Exception exception) =>
        Add(urlPart, _ => throw exception);

    /// <summary>Throws what <see cref="HttpClient"/> throws when the host refuses the connection: an <see cref="HttpRequestException"/>.</summary>
    public FakeIndexerHttp Unreachable(string urlPart) =>
        Add(urlPart, _ => throw new HttpRequestException("Connection refused"));

    /// <summary>
    /// Puts the fixture behind a Cloudflare challenge: without FlareSolverr the request gets the 403 challenge page;
    /// with it, a solvable challenge serves the fixture and an unsolvable one still gets the challenge page.
    /// </summary>
    public FakeIndexerHttp Challenge(string urlPart, string fixture, bool solvable)
    {
        var (body, mediaType) = LoadFixture(fixture);
        return Add(urlPart, o => o.UseFlareSolverr && solvable
            ? Content(HttpStatusCode.OK, body, mediaType)
            : Cloudflare(HttpStatusCode.Forbidden));
    }

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, IndexerHttpOptions o, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        ArgumentNullException.ThrowIfNull(o);
        ct.ThrowIfCancellationRequested();
        var url = req.RequestUri ?? throw new ArgumentException("The request has no URL.", nameof(req));
        var body = req.Content is null ? null : await req.Content.ReadAsStringAsync(ct);
        Func<IndexerHttpOptions, CancellationToken, Task<HttpResponseMessage>>? respond;
        lock (_gate)
        {
            var cookie = req.Headers.TryGetValues("Cookie", out var cookies) ? string.Join("; ", cookies) : null;
            var headers = req.Headers.Where(h => !h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
            _requests.Add(new FakeIndexerRequest(req.Method, url, body, o, cookie, headers.Count == 0 ? null : headers));
            respond = _rules.LastOrDefault(r => url.AbsoluteUri.Contains(r.UrlPart, StringComparison.Ordinal)).Respond;
        }

        var response = respond is null ? Content(HttpStatusCode.NotFound, "Not found", "text/plain") : await respond(o, ct);
        response.RequestMessage = req;
        return response;
    }

    private FakeIndexerHttp Add(string urlPart, Func<IndexerHttpOptions, HttpResponseMessage> respond) =>
        Add(urlPart, (o, _) => Task.FromResult(respond(o)));

    private FakeIndexerHttp Add(string urlPart, Func<IndexerHttpOptions, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        ArgumentException.ThrowIfNullOrEmpty(urlPart);
        lock (_gate)
        {
            _rules.Add((urlPart, respond));
        }

        return this;
    }

    private (string Body, string MediaType) LoadFixture(string fixture)
    {
        var mediaType = Path.GetExtension(fixture).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html",
            ".json" => "application/json",
            ".xml" => "application/xml",
            _ => "text/plain",
        };
        return (File.ReadAllText(Path.Combine(_fixtureDirectory, fixture)), mediaType);
    }

    private static HttpResponseMessage Content(HttpStatusCode status, string body, string mediaType) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private static HttpResponseMessage WithHeaders(HttpResponseMessage response, IReadOnlyDictionary<string, string>? headers)
    {
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    private static HttpResponseMessage Cloudflare(HttpStatusCode status)
    {
        var response = Content(status, ChallengePage, "text/html");
        response.Headers.Add("Server", "cloudflare");
        response.Headers.Add("cf-ray", "0000000000000000-AMS");
        return response;
    }
}

/// <summary>One request <see cref="FakeIndexerHttp"/> received; <see cref="Body"/> is the request content as text, <see cref="Cookie"/> its Cookie header, <see cref="Headers"/> its other request headers.</summary>
public sealed record FakeIndexerRequest(
    HttpMethod Method, Uri Url, string? Body, IndexerHttpOptions Options, string? Cookie = null, IReadOnlyDictionary<string, string>? Headers = null);
