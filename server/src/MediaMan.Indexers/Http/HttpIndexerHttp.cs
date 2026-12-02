using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MediaMan.Core.Modules;

namespace MediaMan.Indexers.Http;

/// <summary>
/// The real <see cref="IIndexerHttp"/>: one pooled <see cref="HttpClient"/> for every indexer. Cookies and redirects are left to
/// <c>CardigannSession</c>, so a cookie set on a redirect isn't lost. Bodies are capped, as indexer pages are untrusted.
/// With <see cref="IndexerHttpOptions.UseFlareSolverr"/> the request goes to FlareSolverr's <c>/v1</c> API instead, and its
/// answer is turned back into the site's response. Nothing is logged: search URLs can carry an API key or passkey (SPEC §9).
/// </summary>
public sealed class HttpIndexerHttp : IIndexerHttp, IDisposable
{
    public const long MaxResponseBytes = 10 * 1024 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(100);

    // Sites behind Cloudflare and many trackers turn away clients that don't look like a browser.
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // FlareSolverr and Chrome errors quote the URL, which can carry an API key or passkey (SPEC §9).
    private static readonly Regex _urls = new(@"\b(?:https?|wss?)://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<Uri?>> _flareSolverrUrl;

    /// <param name="handler">For tests; by default a pooled <see cref="SocketsHttpHandler"/> without cookies or redirects.</param>
    /// <param name="flareSolverrUrl">The server-wide FlareSolverr address, read per request; null when none is set.</param>
    public HttpIndexerHttp(HttpMessageHandler? handler = null, Func<CancellationToken, Task<Uri?>>? flareSolverrUrl = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxResponseBytes,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _flareSolverrUrl = flareSolverrUrl ?? (_ => Task.FromResult<Uri?>(null));
    }

    /// <exception cref="TaskCanceledException">Wrapping a <see cref="TimeoutException"/> when <see cref="IndexerHttpOptions.Timeout"/> passes, as <see cref="HttpClient"/> does.</exception>
    /// <exception cref="FlareSolverrException">FlareSolverr is on but has no address, can't be reached, can't send the request, or failed to load the page.</exception>
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, IndexerHttpOptions o, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        ArgumentNullException.ThrowIfNull(o);
        var timeout = o.Timeout ?? DefaultTimeout;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(timeout);
        try
        {
            return o.UseFlareSolverr
                ? await SendThroughFlareSolverrAsync(req, timeout, timer.Token)
                : await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timer.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                $"The request timed out after {timeout.TotalSeconds} seconds.", new TimeoutException(e.Message, e));
        }
    }

    private async Task<HttpResponseMessage> SendThroughFlareSolverrAsync(HttpRequestMessage req, TimeSpan timeout, CancellationToken ct)
    {
        var url = req.RequestUri ?? throw new ArgumentException("The request has no URL.", nameof(req));
        var flareSolverr = await _flareSolverrUrl(ct) ?? throw new FlareSolverrException(
            "This indexer is set to use FlareSolverr, but no FlareSolverr address is set. Add it in Settings → Indexers, or turn FlareSolverr off for this indexer.");

        string? postData = null;
        if (req.Method == HttpMethod.Post)
        {
            if (req.Content is { } content && content.Headers.ContentType?.MediaType != "application/x-www-form-urlencoded")
            {
                throw new FlareSolverrException(
                    "FlareSolverr can only send form posts, and this site needs another kind of request. Turn FlareSolverr off for this indexer.");
            }

            postData = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
        }
        else if (req.Method != HttpMethod.Get)
        {
            throw new FlareSolverrException(
                $"FlareSolverr can only send GET and POST requests, and this site needs {req.Method}. Turn FlareSolverr off for this indexer.");
        }

        // FlareSolverr v2+ takes no request headers: only the cookies are carried over.
        var cookies = req.Headers.TryGetValues("Cookie", out var cookieHeaders)
            ? cookieHeaders.SelectMany(h => h.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(c => c.Split('=', 2))
                .Where(p => p.Length == 2 && p[0].Length > 0)
                .Select(p => new FlareSolverrCookie(p[0], p[1], url.Host, "/"))
                .ToList()
            : null;
        var command = new FlareSolverrRequest(
            postData is null ? "request.get" : "request.post", url.AbsoluteUri, postData, cookies is { Count: > 0 } ? cookies : null,
            // A little under our own timeout, so FlareSolverr gives up first and its reason reaches the user.
            (int)Math.Min(Math.Max(timeout.TotalMilliseconds - 5000, timeout.TotalMilliseconds / 2), int.MaxValue));

        // Without a trailing slash, a path prefix (http://host/flaresolverr) would lose its last segment when v1 is resolved.
        var endpoint = new Uri(flareSolverr.AbsolutePath.EndsWith('/') ? flareSolverr : new Uri(flareSolverr.AbsoluteUri + "/"), "v1");
        HttpResponseMessage answer;
        try
        {
            answer = await _http.PostAsJsonAsync(endpoint, command, _json, ct);
        }
        catch (HttpRequestException e)
        {
            throw new FlareSolverrException(
                $"FlareSolverr at {flareSolverr.GetLeftPart(UriPartial.Authority)} couldn't be reached ({e.Message}). Check that it's running and the address in Settings → Indexers is right, then test again.",
                e);
        }

        FlareSolverrResponse? reply;
        using (answer)
        {
            try
            {
                reply = await answer.Content.ReadFromJsonAsync<FlareSolverrResponse>(_json, ct);
            }
            catch (JsonException)
            {
                reply = null;
            }
        }

        if (reply is not { Status: "ok", Solution: { } solution })
        {
            throw new FlareSolverrException(reply?.Message is { Length: > 0 } message
                ? $"FlareSolverr couldn't load the page: {Shorten(_urls.Replace(message, "(the page)"))}. Check that FlareSolverr is running and up to date, then test again."
                : $"The address in Settings → Indexers didn't answer like FlareSolverr (HTTP {(int)answer.StatusCode}). Check the address, then test again.");
        }

        // shortcut: the page is always text/html, so a JSON API comes back wrapped in Chrome's <pre> viewer; unwrap it if a JSON indexer needs FlareSolverr.
        var response = new HttpResponseMessage((HttpStatusCode)solution.Status)
        {
            Content = new StringContent(solution.Response ?? "", Encoding.UTF8, "text/html"),
            // The browser followed any redirects: the final URL is where cookies and relative links belong.
            RequestMessage = new HttpRequestMessage(req.Method, Uri.TryCreate(solution.Url, UriKind.Absolute, out var final) ? final : url),
        };
        foreach (var cookie in solution.Cookies ?? [])
        {
            response.Headers.TryAddWithoutValidation("Set-Cookie", string.Create(CultureInfo.InvariantCulture, $"{cookie.Name}={cookie.Value}; Path=/"));
        }

        return response;
    }

    /// <summary>FlareSolverr's error text, cut to 200 characters so a runaway reply can't flood the message.</summary>
    private static string Shorten(string text)
    {
        if (text.Length <= 200)
        {
            return text;
        }

        var info = new StringInfo(text);
        return info.LengthInTextElements <= 200 ? text : info.SubstringByTextElements(0, 200) + "…";
    }

    public void Dispose() => _http.Dispose();

    private sealed record FlareSolverrRequest(string Cmd, string Url, string? PostData, List<FlareSolverrCookie>? Cookies, int MaxTimeout);

    private sealed record FlareSolverrCookie(string Name, string Value, string? Domain = null, string? Path = null);

    private sealed record FlareSolverrResponse(string? Status, string? Message, FlareSolverrSolution? Solution);

    private sealed record FlareSolverrSolution(string? Url, int Status, string? Response, List<FlareSolverrCookie>? Cookies);
}

/// <summary>FlareSolverr couldn't fetch a page for an indexer; the message is user-facing and says what to do next.</summary>
public sealed class FlareSolverrException(string message, Exception? inner = null) : HttpRequestException(message, inner);
