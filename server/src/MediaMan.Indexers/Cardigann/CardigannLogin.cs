using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using MediaMan.Core.Modules;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Cardigann;

/// <summary>A page fetched from an indexer: where it ended up, its status and its body.</summary>
public sealed record CardigannPage(Uri Url, HttpStatusCode Status, string Body)
{
    public bool IsSuccess => (int)Status is >= 200 and < 300;
}

/// <summary>
/// One indexer's HTTP conversation through <see cref="IIndexerHttp"/>, keeping the site's cookies between requests. Redirects are
/// followed here, not by the HTTP client, so a cookie set on a redirect (the usual answer to a sign-in) is kept and sent on.
/// </summary>
public sealed class CardigannSession(IIndexerHttp http, IndexerHttpOptions options)
{
    public const int MaxRedirects = 5;

    public CookieContainer Cookies { get; } = new();

    /// <summary>Sends the request and follows up to <see cref="MaxRedirects"/> http(s) redirects; past that, the redirect itself is returned.</summary>
    public Task<CardigannPage> FetchAsync(HttpRequestMessage request, CancellationToken ct) =>
        SendAsync(request, async (response, at) => new CardigannPage(at, response.StatusCode, await response.Content.ReadAsStringAsync(ct)), ct);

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

public sealed record CardigannLoginResult(bool Succeeded, string? Error)
{
    public static readonly CardigannLoginResult Ok = new(true, null);

    public static CardigannLoginResult Fail(string error) => new(false, error);
}

/// <summary>Signs in to a site per the definition's <c>login</c> block (<c>form</c>, <c>post</c>, <c>get</c> or <c>cookie</c>).</summary>
public static class CardigannLogin
{
    /// <summary>
    /// Signs in and leaves the site's cookies in <paramref name="session"/>. A definition without a login block succeeds at once. Fails with
    /// a user-facing message when the site answers with an error status, an <c>error</c> selector matches, or the <c>test</c> page
    /// doesn't show the account as signed in. Network failures and timeouts are thrown, for the caller to report.
    /// </summary>
    /// <exception cref="CardigannDefinitionException">The definition's login block can't be used.</exception>
    public static async Task<CardigannLoginResult> LoginAsync(
        CardigannDefinition definition, IReadOnlyDictionary<string, string> config, CardigannSession session, CancellationToken ct)
    {
        var login = definition.Login;
        if (login is null)
        {
            return CardigannLoginResult.Ok;
        }

        var name = definition.Name.Length > 0 ? definition.Name : definition.Id;
        var site = CardigannSettings.SiteOf(config);
        var variables = CardigannSettings.Variables(config);
        var inputs = login.Inputs
            .Select(i => new KeyValuePair<string, string>(i.Key, CardigannTemplate.Render(i.Value, variables)))
            .ToList();
        var url = CardigannTemplate.Url(site, CardigannTemplate.Render(login.Path ?? "", variables));
        CardigannPage? page;
        switch ((login.Method ?? "post").ToLowerInvariant())
        {
            case "cookie":
                var problem = AddCookies(session, site, inputs.FirstOrDefault(i => i.Key == "cookie").Value ?? "");
                if (problem is not null)
                {
                    return CardigannLoginResult.Fail($"The cookie for {name} isn't valid ({problem}). Copy it again from your browser and save it in the indexer's settings.");
                }

                page = null;
                break;
            case "get":
                page = await session.FetchAsync(new HttpRequestMessage(HttpMethod.Get, WithQuery(url, inputs)), ct);
                break;
            case "post":
                page = await session.FetchAsync(Post(url, inputs), ct);
                break;
            case "form":
                var formPage = await session.FetchAsync(new HttpRequestMessage(HttpMethod.Get, url), ct);
                if (!formPage.IsSuccess)
                {
                    return StatusFailure(name, formPage);
                }

                var selector = login.Form ?? "form";
                if (Select(Parse(formPage.Body), selector) is not IHtmlFormElement form)
                {
                    return CardigannLoginResult.Fail(
                        $"{name}'s login page has no login form ({selector}). The site may have changed: update the indexer definitions, then try again.");
                }

                var fields = Merge(FormFields(form), inputs);
                var action = login.SubmitPath is { } submitPath
                    ? CardigannTemplate.Url(site, CardigannTemplate.Render(submitPath, variables))
                    : CardigannTemplate.Url(formPage.Url, form.GetAttribute("action") ?? "");
                page = await session.FetchAsync(
                    string.Equals(form.GetAttribute("method"), "get", StringComparison.OrdinalIgnoreCase)
                        ? new HttpRequestMessage(HttpMethod.Get, WithQuery(action, fields))
                        : Post(action, fields),
                    ct);
                break;
            default:
                return CardigannLoginResult.Fail(
                    $"{name} signs in with the '{login.Method}' method, which MediaMan doesn't support yet. Add the site through Jackett or Prowlarr (Torznab) instead.");
        }

        if (page is not null)
        {
            if (!page.IsSuccess)
            {
                return StatusFailure(name, page);
            }

            if (ErrorOn(Parse(page.Body), login.Error) is { } error)
            {
                return CardigannLoginResult.Fail(
                    $"{name} rejected the sign-in: {error}. Check the username and password in the indexer's settings.");
            }
        }

        if (login.Test is { } test)
        {
            var testPage = await session.FetchAsync(
                new HttpRequestMessage(HttpMethod.Get, CardigannTemplate.Url(site, CardigannTemplate.Render(test.Path ?? "", variables))), ct);
            var signedIn = testPage.IsSuccess
                && (string.IsNullOrEmpty(test.Selector) || Select(Parse(testPage.Body), test.Selector) is not null);
            if (!signedIn)
            {
                return CardigannLoginResult.Fail(
                    $"{name} didn't show the account as signed in after the sign-in. Check the username and password (or the cookie) in the indexer's settings.");
            }
        }

        return CardigannLoginResult.Ok;
    }

    private static CardigannLoginResult StatusFailure(string name, CardigannPage page) => CardigannLoginResult.Fail(
        CloudflareChallenge.IsChallenge(page.Status, page.Body) ? CloudflareChallenge.Message(name) :
        $"{name} answered the sign-in with HTTP {(int)page.Status}. Check that the site is up, then test the indexer again.");

    private static IDocument Parse(string html) => new HtmlParser().ParseDocument(html);

    private static IElement? Select(IDocument document, string selector)
    {
        try
        {
            return document.QuerySelector(selector);
        }
        catch (DomException e)
        {
            throw new CardigannDefinitionException($"The definition's selector '{selector}' isn't valid CSS ({e.Message}).", e);
        }
    }

    private static string? ErrorOn(IDocument document, IEnumerable<CardigannErrorBlock> errors)
    {
        foreach (var error in errors)
        {
            if (Select(document, error.Selector) is not { } match)
            {
                continue;
            }

            var message = error.Message?.Text
                ?? (error.Message?.Selector is { } messageSelector ? Select(document, messageSelector)?.TextContent : null)
                ?? match.TextContent;
            var trimmed = message.Trim();
            return trimmed.Length > 0 ? trimmed : "the site reported an error";
        }

        return null;
    }

    // The form's own fields, as a browser would submit them: named inputs (ticked checkboxes and radios only), selects and text areas.
    private static List<KeyValuePair<string, string>> FormFields(IHtmlFormElement form)
    {
        var fields = new List<KeyValuePair<string, string>>();
        foreach (var element in form.QuerySelectorAll("input[name], select[name], textarea[name]"))
        {
            var fieldName = element.GetAttribute("name")!;
            switch (element)
            {
                case IHtmlInputElement input when input.Type is "checkbox" or "radio" && !input.IsChecked:
                case IHtmlInputElement { Type: "submit" or "button" or "image" or "reset" or "file" }:
                    break;
                case IHtmlInputElement input:
                    fields.Add(new(fieldName, input.Value));
                    break;
                case IHtmlSelectElement select:
                    fields.Add(new(fieldName, select.Value ?? ""));
                    break;
                case IHtmlTextAreaElement textArea:
                    fields.Add(new(fieldName, textArea.Value));
                    break;
            }
        }

        return fields;
    }

    // The definition's inputs replace the form's fields of the same name in place; the rest are added after them.
    private static List<KeyValuePair<string, string>> Merge(
        List<KeyValuePair<string, string>> fields, List<KeyValuePair<string, string>> inputs)
    {
        var given = inputs.ToDictionary(i => i.Key, i => i.Value, StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<KeyValuePair<string, string>>();
        foreach (var field in fields)
        {
            if (!given.TryGetValue(field.Key, out var value))
            {
                merged.Add(field);
            }
            else if (used.Add(field.Key))
            {
                merged.Add(new(field.Key, value));
            }
        }

        merged.AddRange(inputs.Where(i => used.Add(i.Key)));
        return merged;
    }

    private static HttpRequestMessage Post(Uri url, IEnumerable<KeyValuePair<string, string>> fields) =>
        new(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields) };

    private static Uri WithQuery(Uri url, IEnumerable<KeyValuePair<string, string>> fields) => CardigannRequestBuilder.WithQuery(
        url, string.Join('&', fields.Select(f => Uri.EscapeDataString(f.Key) + "=" + Uri.EscapeDataString(f.Value))));

    // "uid=1; pass=abc" as copied from a browser; returns a problem description, or null when every cookie was added.
    private static string? AddCookies(CardigannSession session, Uri site, string header)
    {
        var pairs = header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pairs.Length == 0)
        {
            return "it's empty";
        }

        foreach (var pair in pairs)
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0)
            {
                return "a part of it has no name=value"; // never echo the value: it's a secret
            }

            try
            {
                session.Cookies.Add(site, new Cookie(pair[..equals].Trim(), pair[(equals + 1)..].Trim()));
            }
            catch (CookieException)
            {
                return "it has characters a cookie can't hold";
            }
        }

        return null;
    }
}
