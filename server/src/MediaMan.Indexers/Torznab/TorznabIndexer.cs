using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Indexers.Cardigann;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Torznab;

/// <summary>The endpoint answered with a Torznab error, an error status, or a reply that isn't Torznab XML; the message says why and what to do.</summary>
public sealed class TorznabResponseException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// One Torznab endpoint (a Jackett or Prowlarr indexer): reads its capabilities once per instance, then searches with the
/// mode and parameters it supports. Build one per use, as with <c>CardigannIndexer</c>.
/// </summary>
/// <param name="id">The configured indexer's id (<c>Guid.ToString("D")</c>).</param>
/// <param name="baseUrl">The Torznab feed URL as Jackett or Prowlarr shows it; <c>/api</c> is appended unless it's already there.</param>
/// <param name="apiKey">Already decrypted; sent as the <c>apikey</c> query parameter.</param>
public sealed class TorznabIndexer(
    string id,
    string name,
    Uri baseUrl,
    string? apiKey,
    IIndexerHttp http,
    IndexerHttpOptions options,
    IClock clock) : IIndexer
{
    /// <summary>Per request, when <see cref="IndexerHttpOptions.Timeout"/> isn't set (SPEC §7.6 searches each indexer for 15 s).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private readonly IndexerHttpOptions _options = options.Timeout is null ? options with { Timeout = DefaultTimeout } : options;
    private readonly string _api = baseUrl.AbsoluteUri.TrimEnd('/') is var url && url.EndsWith("/api", StringComparison.OrdinalIgnoreCase) ? url : url + "/api";
    private Dictionary<string, HashSet<string>>? _caps;

    public string Id => id;

    /// <exception cref="TorznabResponseException">The endpoint answered with an error or a reply that isn't Torznab.</exception>
    /// <exception cref="HttpRequestException">The endpoint couldn't be reached.</exception>
    /// <exception cref="TaskCanceledException">A request timed out, or <paramref name="ct"/> was cancelled.</exception>
    public async Task<IReadOnlyList<ReleaseResult>> SearchAsync(SearchQuery q, CancellationToken ct)
    {
        _caps ??= await FetchAsync("t=caps", ct) is { Name.LocalName: "caps" } caps ? ParseCaps(caps) : throw NotTorznab(null);
        var (mode, category) = q.Kind switch
        {
            TitleKind.Movie when _caps.ContainsKey("movie") => ("movie", "2000"),
            TitleKind.Show when _caps.ContainsKey("tvsearch") => ("tvsearch", "5000"),
            _ => ("search", q.Kind switch { TitleKind.Movie => "2000", TitleKind.Show => "5000", _ => null }),
        };
        var supported = _caps.GetValueOrDefault(mode) ?? ["q"];
        var query = new List<string> { $"t={mode}" };
        Add("q", q.Term.Length > 0 ? q.Term : null);
        Add("season", q.Season?.ToString(CultureInfo.InvariantCulture));
        Add("ep", q.Episode?.ToString(CultureInfo.InvariantCulture));
        foreach (var external in q.ExternalIds)
        {
            // TMDB ids carry the kind (tmdb:movie/603, ADR 0006); Torznab wants the number.
            Add(external.Provider + "id", external.Provider == ExternalProviders.Tmdb ? external.Value[(external.Value.IndexOf('/') + 1)..] : external.Value);
        }

        if (category is not null)
        {
            query.Add("cat=" + category);
        }

        return ParseItems(await FetchAsync(string.Join('&', query), ct));

        void Add(string param, string? value)
        {
            if (value is not null && supported.Contains(param) && !query.Exists(p => p.StartsWith(param + "=", StringComparison.Ordinal)))
            {
                query.Add($"{param}={Uri.EscapeDataString(value)}");
            }
        }
    }

    /// <summary>Reads the capabilities and searches with no keywords, as Prowlarr's test does; never throws for an endpoint problem.</summary>
    public async Task<IndexerHealth> TestAsync(CancellationToken ct)
    {
        string problem;
        try
        {
            var results = await SearchAsync(new SearchQuery { Term = "" }, ct);
            return results.Count > 0
                ? new IndexerHealth(IndexerHealthStatus.Healthy, null, clock.UtcNow)
                : new IndexerHealth(IndexerHealthStatus.Degraded,
                    $"{name} answered but found no releases. Check the indexer in Jackett or Prowlarr, then test again.", clock.UtcNow);
        }
        catch (TorznabResponseException e)
        {
            problem = e.Message;
        }
        catch (FlareSolverrException e)
        {
            problem = e.Message;
        }
        catch (HttpRequestException e)
        {
            problem = $"{name} couldn't be reached ({e.Message}). Check the URL and that Jackett or Prowlarr is running, then test again.";
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            problem = string.Create(CultureInfo.InvariantCulture,
                $"{name} didn't answer within {_options.Timeout!.Value.TotalSeconds:0} seconds. Check that Jackett or Prowlarr is running, then test again.");
        }

        return new IndexerHealth(IndexerHealthStatus.Failing, problem, clock.UtcNow);
    }

    /// <summary>Fetches the link as given: Jackett and Prowlarr put the key in their download links themselves.</summary>
    /// <exception cref="TorznabResponseException">The reply isn't a torrent; the message says why.</exception>
    public async Task<TorrentSource> FetchTorrentAsync(Uri torrentUrl, CancellationToken ct)
    {
        var (source, status) = await new CardigannSession(http, _options).FetchTorrentAsync(TorrentLinks.Check(torrentUrl), ct);
        return source ?? throw new TorznabResponseException(TorrentLinks.NotATorrent(name, status));
    }

    private async Task<XElement> FetchAsync(string query, CancellationToken ct)
    {
        var key = string.IsNullOrEmpty(apiKey) ? "" : "&apikey=" + Uri.EscapeDataString(apiKey);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_api}?{query}{key}");
        using var response = await http.SendAsync(request, _options, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        XElement? root = null;
        try
        {
            // The endpoint isn't trusted: no DTDs, so no entity expansion.
            using var reader = XmlReader.Create(new StringReader(body), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            root = XDocument.Load(reader).Root;
        }
        catch (XmlException) when (!response.IsSuccessStatusCode)
        {
        }
        catch (XmlException e)
        {
            throw NotTorznab(e);
        }

        if (root?.Name.LocalName == "error")
        {
            throw new TorznabResponseException(
                $"{name} refused the request: {Shorten((string?)root.Attribute("description")) ?? "no reason given"}. Check the URL and API key, then test again.");
        }

        if (!response.IsSuccessStatusCode || root is null)
        {
            if (CloudflareChallenge.IsChallenge(response.StatusCode, body))
            {
                throw new TorznabResponseException(CloudflareChallenge.Message(name));
            }

            // The Location header isn't shown: a redirect can carry the apikey query parameter.
            throw new TorznabResponseException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => $"{name} rejected the API key. Copy it again from Jackett or Prowlarr, then test again.",
                >= HttpStatusCode.Ambiguous and < HttpStatusCode.BadRequest =>
                    $"{name} redirected the request (for example from http to https). Enter the final Torznab URL from Jackett or Prowlarr, then test again.",
                _ => $"{name} answered {(int)response.StatusCode} {response.ReasonPhrase}. Check the URL and that Jackett or Prowlarr is running, then test again.",
            });
        }

        return root;
    }

    private TorznabResponseException NotTorznab(Exception? inner) =>
        new($"{name} didn't answer with Torznab XML. Check that the URL is a Torznab feed URL from Jackett or Prowlarr, then test again.", inner);

    /// <summary>The endpoint's error text, cut to 200 characters so a runaway reply can't flood the message.</summary>
    private static string? Shorten(string? text)
    {
        if (text is not { Length: > 200 })
        {
            return text;
        }

        // Cut on a text-element boundary so a surrogate pair or combining sequence is never split.
        var cut = 0;
        for (int next; (next = cut + StringInfo.GetNextTextElementLength(text, cut)) <= 200; cut = next)
        {
        }

        return text[..cut] + "…";
    }

    /// <summary>Search modes the endpoint says are available (<c>search</c>, <c>tvsearch</c>, <c>movie</c>), each with its supported parameters.</summary>
    private static Dictionary<string, HashSet<string>> ParseCaps(XElement caps)
    {
        var modes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var mode in caps.Element("searching")?.Elements() ?? [])
        {
            var key = mode.Name.LocalName switch { "search" => "search", "tv-search" => "tvsearch", "movie-search" => "movie", _ => null };
            if (key is not null && (string?)mode.Attribute("available") == "yes")
            {
                modes[key] = new HashSet<string>(
                    ((string?)mode.Attribute("supportedParams") ?? "q").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                    StringComparer.Ordinal);
            }
        }

        return modes;
    }

    private List<ReleaseResult> ParseItems(XElement rss)
    {
        var results = new List<ReleaseResult>();
        foreach (var item in rss.Element("channel")?.Elements("item") ?? [])
        {
            var attrs = item.Elements().Where(e => e.Name.LocalName == "attr")
                .GroupBy(e => (string?)e.Attribute("name") ?? "")
                .ToDictionary(g => g.Key, g => (string?)g.First().Attribute("value"), StringComparer.OrdinalIgnoreCase);
            var title = ((string?)item.Element("title"))?.Trim();

            // Links come from the endpoint, so only magnets and http(s) URLs are kept (no file:, ftp: and the like).
            var links = new[] { attrs.GetValueOrDefault("magneturl"), (string?)item.Element("link"), (string?)item.Element("enclosure")?.Attribute("url") };
            var magnet = links.FirstOrDefault(l => l is not null && l.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase));
            var torrentUrl = links.FirstOrDefault(l => Uri.TryCreate(l, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps));
            if (magnet is null && attrs.GetValueOrDefault("infohash") is { Length: > 0 } hash)
            {
                magnet = $"magnet:?xt=urn:btih:{hash}&dn={Uri.EscapeDataString(title ?? hash)}";
            }

            if (string.IsNullOrEmpty(title) || (magnet is null && torrentUrl is null))
            {
                continue;
            }

            var seeders = Int(attrs.GetValueOrDefault("seeders")) ?? 0;
            results.Add(new ReleaseResult
            {
                IndexerId = id,
                Title = title,
                MagnetUri = magnet,
                TorrentUrl = torrentUrl,
                SizeBytes = Long((string?)item.Element("size")) ?? Long(attrs.GetValueOrDefault("size")) ?? Long((string?)item.Element("enclosure")?.Attribute("length")) ?? 0,
                Seeders = seeders,
                Leechers = Int(attrs.GetValueOrDefault("leechers")) ?? Math.Max(0, (Int(attrs.GetValueOrDefault("peers")) ?? seeders) - seeders),
                PublishDate = DateTimeOffset.TryParse((string?)item.Element("pubDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null,
                Parsed = new ParsedRelease(),
            });
        }

        return results;
    }

    private static int? Int(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static long? Long(string? s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
}
