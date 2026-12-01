using System.Net;
using MediaMan.Core.Modules;

namespace MediaMan.Indexers.Http;

/// <summary>
/// The real <see cref="IIndexerHttp"/>: one pooled <see cref="HttpClient"/> for every indexer. Cookies and redirects are left to
/// <c>CardigannSession</c>, so a cookie set on a redirect isn't lost. Bodies are capped, as indexer pages are untrusted.
/// Nothing is logged: search URLs can carry an API key or passkey (SPEC §9).
/// </summary>
public sealed class HttpIndexerHttp : IIndexerHttp, IDisposable
{
    public const long MaxResponseBytes = 10 * 1024 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(100);

    // Sites behind Cloudflare and many trackers turn away clients that don't look like a browser.
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly HttpClient _http;

    /// <param name="handler">For tests; by default a pooled <see cref="SocketsHttpHandler"/> without cookies or redirects.</param>
    public HttpIndexerHttp(HttpMessageHandler? handler = null)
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
    }

    /// <exception cref="TaskCanceledException">Wrapping a <see cref="TimeoutException"/> when <see cref="IndexerHttpOptions.Timeout"/> passes, as <see cref="HttpClient"/> does.</exception>
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, IndexerHttpOptions o, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        ArgumentNullException.ThrowIfNull(o);
        // UseFlareSolverr is honoured from PLAN 4.6; until then every request goes straight to the site.
        var timeout = o.Timeout ?? DefaultTimeout;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(timeout);
        try
        {
            return await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timer.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                $"The request timed out after {timeout.TotalSeconds} seconds.", new TimeoutException(e.Message, e));
        }
    }

    public void Dispose() => _http.Dispose();
}
