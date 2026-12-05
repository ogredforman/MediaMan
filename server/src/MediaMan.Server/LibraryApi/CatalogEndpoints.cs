using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Library.Matching;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MediaMan.Server.LibraryApi;

public sealed record CatalogSearchResult(IReadOnlyList<CatalogCandidate> Items);

public sealed record CatalogCandidate(
    string TitleRef, string Kind, string Name, int? Year, string? Overview, string? PosterUrl, Guid? LibraryTitleId = null);

public sealed record CatalogSeason(int Number, string? Name, int EpisodeCount);

public sealed record CatalogCollectionPart(string TitleRef, string Name, int? Year, string? PosterUrl, Guid? LibraryTitleId);

public sealed record CatalogCollectionDetail(string Name, IReadOnlyList<CatalogCollectionPart> Parts);

public sealed record CatalogTitleDetail(
    string TitleRef,
    string Kind,
    string Name,
    int? Year,
    string? Overview,
    IReadOnlyList<string> Genres,
    double? Rating,
    int? RuntimeMinutes,
    string? PosterUrl,
    string? BackdropUrl,
    IReadOnlyList<CatalogSeason>? Seasons,
    Guid? LibraryTitleId,
    CatalogCollectionDetail? Collection = null);

/// <summary>
/// The metadata provider's catalog: search for Fix match and "Not in library", and a catalog title's detail
/// (SPEC §7.3, §7.6 step 1, §8 browsing, §11 Search).
/// </summary>
public static class CatalogEndpoints
{
    public const int MaxQueryLength = 200;

    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/catalog/search", SearchCatalogAsync).RequiresPermission(Permissions.LibraryView);
        app.MapGet("/catalog/title", GetCatalogTitleAsync).RequiresPermission(Permissions.LibraryView);
        return app;
    }

    private static async Task<Results<Ok<CatalogSearchResult>, ProblemHttpResult>> SearchCatalogAsync(
        string? query, int? year, string? kind, MatchFixer fixer, LibraryQueries library, CancellationToken ct)
    {
        var name = query?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxQueryLength)
        {
            return CatalogInvalid($"Enter a title to search for, up to {MaxQueryLength} characters.");
        }

        if (year is < 1870 or > 2200)
        {
            return CatalogInvalid($"{year} isn't a release year.");
        }

        TitleKind? titleKind = null;
        if (kind is not null)
        {
            if (!Wire.TryParse<TitleKind>(kind, out var parsed))
            {
                return CatalogInvalid($"'{kind}' isn't a title kind; use movie or show.");
            }

            titleKind = parsed;
        }

        var results = await fixer.SearchAsync(new TitleQuery(name, year, titleKind), ct);
        if (results is null)
        {
            return MatchEndpoints.MetadataUnavailable();
        }

        var inLibrary = await library.LibraryTitleIdsAsync(results.Select(c => c.Id), ct);
        return TypedResults.Ok(new CatalogSearchResult([.. results.Select(c => new CatalogCandidate(
            c.Id.ToString(), Wire.Name(c.Kind), c.Name, c.Year, c.Overview, c.PosterUrl,
            inLibrary.TryGetValue(c.Id.ToString(), out var titleId) ? titleId : null))]));
    }

    private static async Task<Results<Ok<CatalogTitleDetail>, ProblemHttpResult>> GetCatalogTitleAsync(
        string? @ref, MatchFixer fixer, LibraryQueries library, CancellationToken ct)
    {
        // An oversized ref can't be a provider id, so it's treated as invalid without a provider call.
        var lookup = await fixer.LookUpTitleAsync(@ref?.Length > MaxQueryLength ? null : @ref, ct);
        switch (lookup.Status)
        {
            case CatalogTitleStatus.Invalid:
                return Problems.Result(StatusCodes.Status400BadRequest, "catalog.invalid", "This isn't a catalog title.",
                    "The link doesn't carry a title id from the metadata provider.", "Search for the title and open it from the results.");
            case CatalogTitleStatus.NotFound:
                return Problems.Result(StatusCodes.Status404NotFound, "catalog.not_found", "Title not found.",
                    "The metadata provider doesn't know this title; it may have been removed.", "Search for the title again.");
            case CatalogTitleStatus.Unavailable:
                return MatchEndpoints.MetadataUnavailable();
        }

        var t = lookup.Details!;
        var collection = t.Collection is { } summary ? await fixer.LookUpCollectionAsync(summary, ct) : null;
        var inLibrary = await library.LibraryTitleIdsAsync([t.Id, .. collection?.Parts.Select(p => p.Id) ?? []], ct);
        Guid? LibraryId(ExternalId id) => inLibrary.TryGetValue(id.ToString(), out var titleId) ? titleId : null;
        return TypedResults.Ok(new CatalogTitleDetail(
            t.Id.ToString(),
            Wire.Name(t.Kind),
            t.Name,
            t.Year,
            t.Overview,
            t.Genres,
            t.Rating,
            t.RuntimeMinutes,
            t.Artwork.FirstOrDefault(a => a.Type == ArtworkType.Poster)?.Url,
            t.Artwork.FirstOrDefault(a => a.Type == ArtworkType.Backdrop)?.Url,
            t.Kind == TitleKind.Show ? [.. t.Seasons.Select(s => new CatalogSeason(s.Number, s.Name, s.EpisodeCount))] : null,
            LibraryId(t.Id),
            collection is null ? null : new CatalogCollectionDetail(collection.Name, [.. collection.Parts.Select(p =>
                new CatalogCollectionPart(p.Id.ToString(), p.Name, p.Year, p.PosterUrl, LibraryId(p.Id)))])));
    }

    private static ProblemHttpResult CatalogInvalid(string detail) =>
        Problems.Result(StatusCodes.Status400BadRequest, "catalog.invalid", "The search can't run.", detail, "Change the search and try again.");
}
