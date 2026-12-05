using System.Net;
using MediaMan.Core.Modules;

namespace MediaMan.Indexers.Http;

/// <summary>A page fetched from an indexer: where it ended up, its status and its body.</summary>
public sealed record IndexerPage(Uri Url, HttpStatusCode Status, string Body)
{
    public bool IsSuccess => (int)Status is >= 200 and < 300;
}

/// <summary>
/// One indexer's HTTP conversation through <see cref="IIndexerHttp"/>, keeping the site's cookies between requests. Redirects are
/// followed here, not by the HTTP client, so a cookie set on a redirect (the usual answer to a sign-in) is kept and sent on.
/// </summary>
public sealed class IndexerSession(IIndexerHttp http, IndexerHttpOptions options)
{
    public const int MaxRedirects = 5;

    public CookieContainer Cookies { get; } = new();

    /// <summary>Sends the request and follows up to <see cref="MaxRedirects"/> http(s) redirects; past that, the redirect itself is returned.</summary>
    public Task<IndexerPage> FetchAsync(HttpRequestMessage request, CancellationToken ct) =>
        SendAsync(request, async (response, at) => new IndexerPage(at, response.StatusCode, await response.Content.ReadAsStringAsync(ct)), ct);

    /// <summary>
    /// Fetches a .torrent link as <see cref="FetchAsync"/> does: the file, or the magnet a redirect points to. Null when the reply is
    /// neither (an error status, or a page such as a sign-in form), with <paramref name="status"/> saying what came back.
    /// </summary>
    public async Task<(TorrentSource? Source, HttpStatusCode Status)> FetchTorrentAsync(Uri url, CancellationToken ct) =>
        await SendAsync(new HttpRequestMessage(HttpMethod.Get, url), async (response, _) =>
        {
            if (response.Headers.Location is { IsAbsoluteUri: true, Scheme: "magnet" } magnet)
            {
                return ((TorrentSource?)new MagnetLink(magnet.OriginalString), response.StatusCode);
            }

            var body = response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(ct) : [];
            // A .torrent is a bencoded dictionary, so it starts with 'd'; anything else is a page, not the file.
            return (body is [(byte)'d', ..] ? new TorrentFile(body) : null, response.StatusCode);
        }, ct);

    private async Task<T> SendAsync<T>(HttpRequestMessage request, Func<HttpResponseMessage, Uri, Task<T>> read, CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            var url = request.RequestUri ?? throw new ArgumentException("The request has no URL.", nameof(request));
            var method = request.Method;
            byte[]? body = null;
            System.Net.Http.Headers.MediaTypeHeaderValue? bodyType = null;
            HttpResponseMessage response;
            // Kept for the next hop (e.g. Referer); the Cookie header is rebuilt from the jar on every hop.
            var headers = request.Headers.Where(h => !h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)).ToList();
            using (request)
            {
                if (request.Content is { } content)
                {
                    body = await content.ReadAsByteArrayAsync(ct);
                    bodyType = content.Headers.ContentType;
                }

                var cookie = Cookies.GetCookieHeader(url);
                if (cookie.Length > 0)
                {
                    request.Headers.TryAddWithoutValidation("Cookie", cookie);
                }

                response = await http.SendAsync(request, options, ct);
            }

            using (response)
            {
                var at = response.RequestMessage?.RequestUri ?? url;
                KeepCookies(at, response);
                var status = (int)response.StatusCode;
                if (hop < MaxRedirects && status is 301 or 302 or 303 or 307 or 308
                    && response.Headers.Location is { } location
                    && new Uri(at, location) is { Scheme: "http" or "https" } next)
                {
                    // 307 and 308 repeat the request as it was; the others turn it into a GET, as browsers do.
                    request = status is 307 or 308
                        ? new HttpRequestMessage(method, next)
                        {
                            Content = body is null ? null : new ByteArrayContent(body) { Headers = { ContentType = bodyType } },
                        }
                        : new HttpRequestMessage(HttpMethod.Get, next);
                    // Credentials go only to the origin they were meant for, as HttpClient does.
                    var crossOrigin = Uri.Compare(at, next, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0;
                    foreach (var (name, values) in headers)
                    {
                        if (crossOrigin && name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        request.Headers.TryAddWithoutValidation(name, values);
                    }

                    continue;
                }

                return await read(response, at);
            }
        }
    }

    private void KeepCookies(Uri at, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            return;
        }

        foreach (var setCookie in setCookies)
        {
            try
            {
                Cookies.SetCookies(at, setCookie);
            }
            catch (CookieException)
            {
                // A malformed cookie is ignored, as a browser would.
            }
        }
    }
}
