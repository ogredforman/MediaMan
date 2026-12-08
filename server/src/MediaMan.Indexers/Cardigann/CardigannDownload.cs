using System.Text.RegularExpressions;
using AngleSharp.Dom;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Cardigann;

/// <summary>Reads a result's details page with the definition's <c>download</c> block (selectors in order, then <c>infohash</c>).</summary>
public static partial class CardigannDownload
{
    /// <returns>A magnet, or an absolute http(s) .torrent URL resolved against the page; null when the page has neither.</returns>
    /// <exception cref="CardigannResponseException">The site answered with an error status or a Cloudflare challenge.</exception>
    /// <exception cref="CardigannDefinitionException">A selector is invalid, or uses a filter or template outside the supported subset.</exception>
    public static string? FindLink(CardigannDefinition definition, IReadOnlyDictionary<string, string> config, IndexerPage page)
    {
        if (!page.IsSuccess)
        {
            throw new CardigannResponseException(CloudflareChallenge.IsChallenge(page.Status, page.Body)
                ? CloudflareChallenge.Message(definition.Name)
                : $"{definition.Name} answered {(int)page.Status} for the release's page. Search again, or test the indexer in Settings → Indexers.");
        }

        var block = definition.Download ?? throw new ArgumentException("The definition has no download block.", nameof(definition));
        var variables = CardigannSettings.Variables(config);
        try
        {
            var root = new CardigannResponseParser.HtmlRow(CardigannResponseParser.Html.ParseDocument(page.Body).DocumentElement);
            foreach (var selector in block.Selectors)
            {
                // Links come from the site, so only magnets and http(s) URLs are kept, as in search results.
                if (Read(root, selector, variables) is not { } link)
                {
                    continue;
                }

                if (CardigannResponseParser.IsMagnet(link))
                {
                    return link;
                }

                if (Uri.TryCreate(page.Url, link, out var url) && url.Scheme is "http" or "https")
                {
                    return url.AbsoluteUri;
                }
            }

            if (block.Infohash is { Hash: { } hashField } infohash && Read(root, hashField, variables) is { } hash
                && InfohashPattern().IsMatch(hash))
            {
                var title = infohash.Title is { } titleField ? Read(root, titleField, variables) : null;
                return $"magnet:?xt=urn:btih:{Uri.EscapeDataString(hash)}&dn={Uri.EscapeDataString(title ?? hash)}";
            }
        }
        catch (DomException ex)
        {
            throw new CardigannDefinitionException(
                $"The definition '{definition.Id}' has a CSS selector MediaMan can't read ({ex.Message}). Update the definitions, or disable this indexer.", ex);
        }

        return null;
    }

    // A v1 infohash, hex or base32; anything else would put site text into the magnet.
    [GeneratedRegex("^(?:[0-9a-fA-F]{40}|[A-Za-z2-7]{32})$")]
    private static partial Regex InfohashPattern();

    private static string? Read(CardigannResponseParser.HtmlRow root, CardigannField field, Dictionary<string, object?> variables) =>
        root.Read(field, variables) is { } raw && CardigannFilters.Apply(raw, field.Filters).Trim() is { Length: > 0 } value ? value : null;
}
