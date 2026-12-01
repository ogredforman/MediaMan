using System.Globalization;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;

namespace MediaMan.Indexers.Cardigann;

/// <summary>One search request; <see cref="Form"/> is the body of a POST, null for a GET (whose inputs are in <see cref="Url"/>).</summary>
public sealed record CardigannRequest(HttpMethod Method, Uri Url, IReadOnlyList<KeyValuePair<string, string>>? Form)
{
    /// <summary>The search path the request was built from, for <see cref="CardigannResponseParser.Parse"/>.</summary>
    public CardigannSearchPath? SearchPath { get; init; }

    public HttpRequestMessage ToHttpRequest() =>
        new(Method, Url) { Content = Form is null ? null : new FormUrlEncodedContent(Form) };
}

/// <summary>Builds a definition's search requests for a <see cref="SearchQuery"/> (Cardigann <c>search</c> block).</summary>
public static class CardigannRequestBuilder
{
    private const string RawInput = "$raw";

    /// <summary>
    /// One request per search path that serves the query's categories. Template variables: <c>.Keywords</c> (the term plus
    /// <c>S01E02</c> or <c>S01</c>, through the <c>keywordsfilters</c>), <c>.Query.Keywords</c> (the term), <c>.Query.Season</c>,
    /// <c>.Query.Ep</c>, <c>.Query.Year</c>, <c>.Categories</c> (the site ids mapped to Movies or TV) and, only where the
    /// definition's search mode lists them, <c>.Query.IMDBID</c>, <c>.Query.IMDBIDShort</c>, <c>.Query.TMDBID</c> and <c>.Query.TVDBID</c>.
    /// Empty inputs are dropped unless <c>allowemptyinputs</c> is set; <c>$raw</c> is appended as written.
    /// </summary>
    /// <param name="config">From <see cref="CardigannSettings.Resolve"/>.</param>
    public static IReadOnlyList<CardigannRequest> Build(
        CardigannDefinition definition, IReadOnlyDictionary<string, string> config, SearchQuery query)
    {
        var search = definition.Search ?? throw new CardigannDefinitionException($"The definition '{definition.Id}' has no search block.");
        var supported = SupportedParameters(definition, query.Kind);
        var categories = CategoriesFor(definition, query.Kind);
        var variables = CardigannSettings.Variables(config);
        variables[".Query.Keywords"] = query.Term;
        variables[".Keywords"] = CardigannFilters.Apply(Keywords(query), search.KeywordsFilters);
        variables[".Query.Season"] = query.Season?.ToString(CultureInfo.InvariantCulture);
        variables[".Query.Ep"] = query.Episode?.ToString(CultureInfo.InvariantCulture);
        variables[".Query.Year"] = query.Year?.ToString(CultureInfo.InvariantCulture);
        variables[".Categories"] = categories;
        if (supported.Contains("imdbid") && IdOf(query, ExternalProviders.Imdb) is { } imdb)
        {
            variables[".Query.IMDBID"] = imdb;
            variables[".Query.IMDBIDShort"] = imdb.StartsWith("tt", StringComparison.Ordinal) ? imdb[2..] : imdb;
        }

        if (supported.Contains("tmdbid") && IdOf(query, ExternalProviders.Tmdb) is { } tmdb)
        {
            variables[".Query.TMDBID"] = tmdb[(tmdb.LastIndexOf('/') + 1)..]; // "movie/603" → "603" (ADR 0006)
        }

        if (supported.Contains("tvdbid") && IdOf(query, ExternalProviders.Tvdb) is { } tvdb)
        {
            variables[".Query.TVDBID"] = tvdb;
        }

        var site = CardigannSettings.SiteOf(config);
        var requests = new List<CardigannRequest>();
        foreach (var path in search.AllPaths())
        {
            if (path.Categories.Count > 0 && categories.Count > 0 && !categories.Intersect(path.Categories).Any())
            {
                continue;
            }

            var inputs = new Dictionary<string, string>(path.InheritInputs ? search.Inputs : [], StringComparer.Ordinal);
            foreach (var (key, value) in path.Inputs)
            {
                inputs[key] = value;
            }

            var pairs = new List<KeyValuePair<string, string>>();
            var raw = "";
            foreach (var (key, template) in inputs)
            {
                var value = CardigannTemplate.Render(template, variables);
                if (key == RawInput)
                {
                    raw = value.Trim('&');
                }
                else if (value.Length > 0 || search.AllowEmptyInputs)
                {
                    pairs.Add(new(key, value));
                }
            }

            var url = CardigannTemplate.Url(site, CardigannTemplate.Render(path.Path, variables));
            if (string.Equals(path.Method, "post", StringComparison.OrdinalIgnoreCase))
            {
                requests.Add(new CardigannRequest(HttpMethod.Post, url, [.. pairs, .. ParseRaw(raw)]) { SearchPath = path });
            }
            else
            {
                var queryString = string.Join('&', pairs
                    .Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))
                    .Append(raw)
                    .Where(p => p.Length > 0));
                requests.Add(new CardigannRequest(HttpMethod.Get, WithQuery(url, queryString), null) { SearchPath = path });
            }
        }

        return requests;
    }

    internal static Uri WithQuery(Uri url, string queryString) => queryString.Length == 0
        ? url
        : new Uri(url.AbsoluteUri + (url.Query.Length > 0 ? "&" : "?") + queryString);

    private static string Keywords(SearchQuery query)
    {
        var episode = (query.Season, query.Episode) switch
        {
            ({ } s, { } e) => string.Create(CultureInfo.InvariantCulture, $"S{s:00}E{e:00}"),
            ({ } s, null) => string.Create(CultureInfo.InvariantCulture, $"S{s:00}"),
            _ => "",
        };
        return $"{query.Term} {episode}".Trim();
    }

    private static List<string> SupportedParameters(CardigannDefinition definition, TitleKind? kind)
    {
        var mode = kind switch
        {
            TitleKind.Movie => "movie-search",
            TitleKind.Show => "tv-search",
            _ => "search",
        };
        return definition.Caps.Modes.GetValueOrDefault(mode) ?? definition.Caps.Modes.GetValueOrDefault("search") ?? [];
    }

    private static List<string> CategoriesFor(CardigannDefinition definition, TitleKind? kind)
    {
        var root = kind switch
        {
            TitleKind.Movie => "Movies",
            TitleKind.Show => "TV",
            _ => null,
        };
        return root is null
            ? []
            : [.. definition.Caps.CategoryMappings
                .Where(m => m.Cat == root || m.Cat.StartsWith(root + "/", StringComparison.Ordinal))
                .Select(m => m.Id)
                .Distinct()];
    }

    private static string? IdOf(SearchQuery query, string provider) =>
        query.ExternalIds.FirstOrDefault(id => id.Provider == provider) is { Value: not null } id ? id.Value : null;

    private static IEnumerable<KeyValuePair<string, string>> ParseRaw(string raw) =>
        raw.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair =>
        {
            var equals = pair.IndexOf('=');
            return equals < 0
                ? new KeyValuePair<string, string>(Uri.UnescapeDataString(pair), "")
                : new(Uri.UnescapeDataString(pair[..equals]), Uri.UnescapeDataString(pair[(equals + 1)..]));
        });
}
