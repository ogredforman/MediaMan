using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Library.Matching;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Hosting;
using MediaMan.Server.LibraryApi;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MediaMan.Server.Releases;

/// <summary>The contract's <c>QualityFilter</c>: chips on the wire, parsed and bounded by <see cref="Parse"/>.</summary>
public sealed record QualityFilterDto(
    string[]? Resolutions = null,
    string[]? DynamicRanges = null,
    string[]? BitrateTiers = null,
    string[]? Codecs = null,
    string[]? Sources = null,
    string[]? Audio = null,
    string[]? Languages = null)
{
    /// <summary>The contract's per-group bounds: the enum groups have few values, the text groups more.</summary>
    public const int MaxEnumChips = 10;
    public const int MaxTextChips = 20;
    public const int MaxChipLength = 40;

    public static QualityFilterDto From(QualityFilter f) => new(
        [.. f.Resolutions.Select(r => LibraryQueries.ResolutionName(r)!)],
        [.. f.DynamicRanges.Select(Wire.Name)],
        [.. f.BitrateTiers.Select(Wire.Name)],
        [.. f.Codecs], [.. f.Sources], [.. f.Audio], [.. f.Languages]);

    /// <summary>The chips; each bad group adds its problem to <paramref name="errors"/> under <paramref name="prefix"/> and the group's name.</summary>
    public QualityFilter Parse(string prefix, Dictionary<string, string[]> errors)
    {
        return new QualityFilter
        {
            Resolutions = Chips<Resolution>(Resolutions, "resolutions", MaxEnumChips, TryResolution),
            DynamicRanges = Chips<DynamicRange>(DynamicRanges, "dynamicRanges", MaxEnumChips, Wire.TryParse),
            BitrateTiers = Chips<BitrateTier>(BitrateTiers, "bitrateTiers", MaxEnumChips, Wire.TryParse),
            Codecs = Chips<string>(Codecs, "codecs", MaxTextChips, Text),
            Sources = Chips<string>(Sources, "sources", MaxTextChips, Text),
            Audio = Chips<string>(Audio, "audio", MaxTextChips, Text),
            Languages = Chips<string>(Languages, "languages", MaxTextChips, (string? v, out string r) => Core.Languages.IsKnown(r = v ?? "")),
        };

        IReadOnlyList<T> Chips<T>(string[]? values, string group, int max, TryParse<T> parse)
        {
            values ??= [];
            if (values.Length > max)
            {
                errors[prefix + group] = [$"Pick at most {max} chips in this group."];
                return [];
            }

            var parsed = new List<T>();
            foreach (var value in values)
            {
                if (!parse(value, out var chip))
                {
                    errors[prefix + group] = [$"'{Shorten(value)}' isn't one of this chip group's values; pick from the chips shown."];
                    return [];
                }

                parsed.Add(chip);
            }

            return parsed;
        }

        static bool Text(string? value, out string result) =>
            !string.IsNullOrWhiteSpace(result = value?.Trim() ?? "") && result.Length <= MaxChipLength;
    }

    private delegate bool TryParse<T>(string? value, out T result);

    internal static bool TryResolution(string? value, out Resolution result)
    {
        foreach (var candidate in Enum.GetValues<Resolution>())
        {
            if (LibraryQueries.ResolutionName(candidate) == value)
            {
                result = candidate;
                return true;
            }
        }

        result = default;
        return false;
    }

    private static string Shorten(string? value) => value is null ? "" : value.Length > MaxChipLength ? value[..MaxChipLength] + "…" : value;
}

public sealed record ReleaseSearchRequest(string? TitleRef, int? Season = null, int[]? Episodes = null, QualityFilterDto? Filter = null)
{
    public const int MaxEpisodes = 100;

    /// <summary>The search, or the problems keyed by field (the contract's bounds).</summary>
    public (GetSearch? Search, Dictionary<string, string[]> Errors) Validate()
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(TitleRef) || TitleRef.Length > CatalogEndpoints.MaxQueryLength)
        {
            errors["titleRef"] = ["Give the title's catalog id, e.g. tmdb:movie/603, from a catalog search."];
        }

        if (Season is < 0 or > 1000)
        {
            errors["season"] = ["A season is a number from 0 (specials) to 1000."];
        }

        var episodes = Episodes ?? [];
        if (episodes.Length > 0 && Season is null)
        {
            errors["episodes"] = ["Episodes need their season. Pick the season too."];
        }
        else if (episodes.Length > MaxEpisodes || episodes.Any(e => e is < 1 or > 10000) || episodes.Distinct().Count() != episodes.Length)
        {
            errors["episodes"] = [$"Pick up to {MaxEpisodes} different episode numbers, each 1 or more."];
        }

        var filter = (Filter ?? new QualityFilterDto()).Parse("filter.", errors);
        return errors.Count > 0 ? (null, errors) : (new GetSearch(TitleRef!.Trim(), Season, episodes, filter), errors);
    }
}

public sealed record RawReleaseSearchRequest(string? Query, string? Kind = null, Guid[]? IndexerIds = null, QualityFilterDto? Filter = null)
{
    public const int MaxQueryLength = 200;
    public const int MaxIndexers = 50;

    /// <summary>The search, or the problems keyed by field (the contract's bounds).</summary>
    public (RawSearch? Search, Dictionary<string, string[]> Errors) Validate()
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var query = Query?.Trim() ?? "";
        if (query.Length is 0 or > MaxQueryLength)
        {
            errors["query"] = [$"Type what to search for, up to {MaxQueryLength} characters."];
        }

        TitleKind? kind = null;
        if (Kind is not null)
        {
            if (Wire.TryParse<TitleKind>(Kind, out var k))
            {
                kind = k;
            }
            else
            {
                errors["kind"] = ["Pick movie or show, or leave it out to search every category."];
            }
        }

        var ids = IndexerIds ?? [];
        if (ids.Length > MaxIndexers || ids.Distinct().Count() != ids.Length)
        {
            errors["indexerIds"] = [$"Pick up to {MaxIndexers} different indexers."];
        }

        var filter = (Filter ?? new QualityFilterDto()).Parse("filter.", errors);
        return errors.Count > 0 ? (null, errors) : (new RawSearch(query, kind, ids, filter), errors);
    }
}

public sealed record ReleaseQualityDto(
    string? Resolution, string DynamicRange, string? BitrateTier, string? Codec, string? Source, string? Audio, IReadOnlyList<string> Languages);

public sealed record ReleaseDto(
    string Id,
    Guid IndexerId,
    string IndexerName,
    string Title,
    long SizeBytes,
    int Seeders,
    int Leechers,
    DateTimeOffset? PublishDate,
    int? Season,
    IReadOnlyList<int>? Episodes,
    ReleaseQualityDto Quality,
    int ChipMatches,
    bool Dangerous);

public sealed record ReleaseSearchResult(IReadOnlyList<ReleaseDto> Items, IReadOnlyList<FailedSource> FailedSources);

/// <summary>The "Get" search (SPEC §7.6) over <see cref="GetSearchService"/>.</summary>
public static class GetEndpoints
{
    public static IEndpointRouteBuilder MapGetEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/catalog/releases", SearchAsync).RequiresPermission(Permissions.DownloadsCreate);
        app.MapPost("/releases/search", RawSearchAsync).RequiresPermission(Permissions.DownloadsCreate);
        return app;
    }

    private static async Task<Results<Ok<ReleaseSearchResult>, ValidationProblem, ProblemHttpResult>> SearchAsync(
        ReleaseSearchRequest request, GetSearchService service, CancellationToken ct)
    {
        var (search, errors) = request.Validate();
        if (search is null)
        {
            return Invalid(errors);
        }

        var outcome = await service.SearchAsync(search, ct);
        switch (outcome.Status)
        {
            case CatalogTitleStatus.Invalid:
                return Problems.Result(StatusCodes.Status400BadRequest, "catalog.invalid", "This isn't a catalog title.",
                    "The request doesn't carry a title id from the metadata provider.", "Search for the title and open it from the results.");
            case CatalogTitleStatus.NotFound:
                return Problems.Result(StatusCodes.Status404NotFound, "catalog.not_found", "Title not found.",
                    "The metadata provider doesn't know this title; it may have been removed.", "Search for the title again.");
            case CatalogTitleStatus.Unavailable:
                return MatchEndpoints.MetadataUnavailable();
        }

        if (outcome.Errors is { } fieldErrors)
        {
            return Invalid(fieldErrors);
        }

        return TypedResults.Ok(new ReleaseSearchResult([.. outcome.Releases.Select(ToDto)], outcome.FailedSources));
    }

    private static async Task<Results<Ok<ReleaseSearchResult>, ValidationProblem>> RawSearchAsync(
        RawReleaseSearchRequest request, GetSearchService service, CancellationToken ct)
    {
        var (search, errors) = request.Validate();
        if (search is null)
        {
            return Invalid(errors);
        }

        var (releases, failed, fieldErrors) = await service.RawSearchAsync(search, ct);
        return fieldErrors is null ? TypedResults.Ok(new ReleaseSearchResult([.. releases.Select(ToDto)], failed)) : Invalid(fieldErrors);
    }

    private static ReleaseDto ToDto(FoundRelease f)
    {
        var r = f.Release;
        var q = r.Quality!;
        return new ReleaseDto(
            f.Id, f.IndexerId, f.IndexerName, r.Title, Math.Max(0, r.SizeBytes), Math.Max(0, r.Seeders), Math.Max(0, r.Leechers), r.PublishDate,
            r.Parsed.Season, r.Parsed.Episodes.Count > 0 ? r.Parsed.Episodes : null,
            new ReleaseQualityDto(
                LibraryQueries.ResolutionName(q.Resolution), Wire.Name(q.DynamicRange), q.BitrateTier is { } t ? Wire.Name(t) : null,
                q.Codec, q.Source, q.Audio, [.. q.Languages.Where(Languages.IsKnown)]),
            f.ChipMatches,
            f.Dangerous);
    }

    private static ValidationProblem Invalid(Dictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(errors, "The search can't run as asked.", title: "Check the search.",
            extensions: new Dictionary<string, object?>
            {
                [Problems.CodeKey] = "releases.invalid",
                [Problems.ActionKey] = "Fix the highlighted choices, then search again.",
            });
}
