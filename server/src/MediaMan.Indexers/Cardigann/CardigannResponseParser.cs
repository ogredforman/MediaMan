using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using MediaMan.Core.Domain;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Cardigann;

/// <summary>A search response can't be read; the message says what the indexer sent.</summary>
public sealed class CardigannResponseException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Turns a search response into results with the definition's <c>rows</c> and <c>fields</c> (Cardigann <c>search</c> block).</summary>
public static class CardigannResponseParser
{
    internal static readonly HtmlParser Html = new();

    /// <summary>
    /// One result per row with a title and a magnet, torrent link or infohash; other rows are skipped. A row is also skipped when a
    /// field that isn't <c>optional</c> and has no <c>default</c> finds nothing. Links resolve against the site link, sizes use
    /// binary units, and dates without a zone are UTC. <see cref="ReleaseResult.Parsed"/> is left empty: the Get service parses
    /// the title, since modules don't call each other (SPEC §10.2).
    /// </summary>
    /// <param name="config">From <see cref="CardigannSettings.Resolve"/>.</param>
    /// <param name="path">The search path the page answers, for its response type.</param>
    /// <param name="now">From <c>IClock</c>, for the relative-date filters.</param>
    /// <exception cref="CardigannResponseException">The indexer answered with an error status or a body that isn't valid JSON.</exception>
    /// <exception cref="CardigannDefinitionException">A selector is invalid, or a field uses a filter or template outside the supported subset.</exception>
    public static IReadOnlyList<ReleaseResult> Parse(
        CardigannDefinition definition, IReadOnlyDictionary<string, string> config, CardigannSearchPath path, IndexerPage page,
        string indexerId, DateTimeOffset now)
    {
        if (!page.IsSuccess)
        {
            throw new CardigannResponseException(CloudflareChallenge.IsChallenge(page.Status, page.Body)
                ? CloudflareChallenge.Message(definition.Name)
                : $"{definition.Name} answered the search with HTTP {(int)page.Status}. Try again later, or test the indexer in its settings.");
        }

        var search = definition.Search ?? throw new CardigannDefinitionException($"The definition '{definition.Id}' has no search block.");
        var rowSelector = search.Rows?.Selector
            ?? throw new CardigannDefinitionException($"The definition '{definition.Id}' has no rows selector.");
        var site = CardigannSettings.SiteOf(config);
        var results = new List<ReleaseResult>();
        try
        {
            // Every selector (rows, field, case, remove) runs inside this block.
            var rows = string.Equals(path.Response?.Type, "json", StringComparison.OrdinalIgnoreCase)
                ? JsonRows(definition, page.Body, rowSelector)
                : HtmlRows(page.Body, rowSelector);
            foreach (var row in rows)
            {
                var variables = CardigannSettings.Variables(config);
                if (ReadFields(search.Fields, row, variables, now) is { } fields && ToResult(fields, site, indexerId) is { } result)
                {
                    results.Add(result);
                }
            }
        }
        catch (DomException ex)
        {
            throw new CardigannDefinitionException(
                $"The definition '{definition.Id}' has a CSS selector MediaMan can't read ({ex.Message}). Update the definitions, or disable this indexer.", ex);
        }

        return results;
    }

    private static IEnumerable<IRow> HtmlRows(string body, string selector) =>
        Html.ParseDocument(body).QuerySelectorAll(selector).Select(e => new HtmlRow(e));

    private static IEnumerable<IRow> JsonRows(CardigannDefinition definition, string body, string selector)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw new CardigannResponseException(
                $"{definition.Name} didn't answer the search with valid JSON. The site may be down or its API changed; test the indexer in its settings.", e);
        }

        var rows = selector == "$" ? root : JsonRow.Find(root, selector);
        return rows is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().Select(e => new JsonRow(e)) : [];
    }

    /// <returns>Field name → value (null when optional and absent); null when the row must be skipped.</returns>
    private static Dictionary<string, string?>? ReadFields(
        Dictionary<string, CardigannField> fields, IRow row, Dictionary<string, object?> variables, DateTimeOffset now)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, field) in fields)
        {
            var value = field.Text is not null ? CardigannTemplate.Render(field.Text, variables) : row.Read(field, variables);
            if (value is not null)
            {
                value = CardigannFilters.Apply(value, field.Filters, now).Trim();
            }
            else if (field.Default is not null)
            {
                value = CardigannTemplate.Render(field.Default, variables);
            }
            else if (!field.Optional)
            {
                return null;
            }

            values[name] = value;
            variables[".Result." + name] = value;
        }

        return values;
    }

    private static ReleaseResult? ToResult(Dictionary<string, string?> fields, Uri site, string indexerId)
    {
        var title = Value(fields, "title");
        // Links come from the site, so only magnets and http(s) URLs are kept (no file:, ftp: and the like).
        var magnet = Value(fields, "magnet") is { } m && IsMagnet(m) ? m : null;
        var download = Value(fields, "download");
        string? torrentUrl = null;
        if (download is not null && IsMagnet(download))
        {
            magnet ??= download;
        }
        else if (download is not null && Uri.TryCreate(site, download, out var url) && url.Scheme is "http" or "https")
        {
            torrentUrl = url.AbsoluteUri;
        }

        if (magnet is null && Value(fields, "infohash") is { } hash)
        {
            magnet = $"magnet:?xt=urn:btih:{hash}&dn={Uri.EscapeDataString(title ?? hash)}";
        }

        if (title is null || (magnet is null && torrentUrl is null))
        {
            return null;
        }

        return new ReleaseResult
        {
            IndexerId = indexerId,
            Title = title,
            MagnetUri = magnet,
            TorrentUrl = torrentUrl,
            SizeBytes = ParseSize(Value(fields, "size")),
            Seeders = ParseCount(Value(fields, "seeders")),
            Leechers = ParseCount(Value(fields, "leechers")),
            PublishDate = ParseDate(Value(fields, "date")),
            Parsed = new ParsedRelease(),
        };
    }

    internal static bool IsMagnet(string link) => link.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase);

    private static string? Value(Dictionary<string, string?> fields, string name) =>
        fields.GetValueOrDefault(name) is { Length: > 0 } value ? value : null;

    /// <summary>"1.37 GB", "1,024 MiB" or a plain byte count; 0 when unreadable. Commas are thousands separators; units are binary, as in Jackett.</summary>
    public static long ParseSize(string? text)
    {
        if (text is null)
        {
            return 0;
        }

        var match = Regex.Match(
            text.Replace(",", "", StringComparison.Ordinal), @"([\d.]+)\s*([KMGTP]?)i?B?", RegexOptions.IgnoreCase);
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return 0;
        }

        var power = "KMGTP".IndexOf(char.ToUpperInvariant(match.Groups[2].Value.FirstOrDefault('B')), StringComparison.Ordinal) + 1;
        return (long)Math.Round(number * Math.Pow(1024, power));
    }

    private static int ParseCount(string? text)
    {
        var digits = new string([.. (text ?? "").Where(char.IsAsciiDigit)]);
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : 0;
    }

    private static DateTimeOffset? ParseDate(string? text)
    {
        if (text is null)
        {
            return null;
        }

        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var unix))
        {
            return unix > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(unix) : DateTimeOffset.FromUnixTimeSeconds(unix);
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    }

    internal interface IRow
    {
        /// <summary>The field's raw value before filters; null when nothing matches.</summary>
        string? Read(CardigannField field, IReadOnlyDictionary<string, object?> variables);
    }

    internal sealed class HtmlRow(IElement row) : IRow
    {
        public string? Read(CardigannField field, IReadOnlyDictionary<string, object?> variables)
        {
            // Selectors are templates too (e.g. {{ .Config.sitelink }}), as in Prowlarr.
            var query = field.Selector is { } s && s.Contains("{{", StringComparison.Ordinal) ? CardigannTemplate.Render(s, variables) : field.Selector;
            var element = string.IsNullOrWhiteSpace(query) ? row : row.QuerySelector(query);
            if (element is null)
            {
                return null;
            }

            if (field.Case is not null)
            {
                foreach (var (selector, template) in field.Case)
                {
                    if (selector == "*" || element.Matches(selector) || element.QuerySelector(selector) is not null)
                    {
                        return CardigannTemplate.Render(template, variables);
                    }
                }

                return null;
            }

            if (field.Attribute is not null)
            {
                return element.GetAttribute(field.Attribute);
            }

            if (field.Remove is not null)
            {
                element = (IElement)element.Clone();
                foreach (var removed in element.QuerySelectorAll(field.Remove).ToList())
                {
                    removed.Remove();
                }
            }

            return element.TextContent;
        }
    }

    private sealed class JsonRow(JsonElement row) : IRow
    {
        public string? Read(CardigannField field, IReadOnlyDictionary<string, object?> variables)
        {
            var value = string.IsNullOrWhiteSpace(field.Selector) ? row : Find(row, field.Selector);
            return value?.ValueKind switch
            {
                null or JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => value.Value.GetString(),
                _ => value.Value.GetRawText(),
            };
        }

        internal static JsonElement? Find(JsonElement element, string path)
        {
            foreach (var part in path.Split('.'))
            {
                if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(part, out element))
                {
                    return null;
                }
            }

            return element;
        }
    }
}
