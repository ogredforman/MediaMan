using System.Globalization;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Indexers.Cardigann;
using MediaMan.Indexers.Http;
using MediaMan.Indexers.Torznab;
using MediaMan.Library.Matching;
using MediaMan.Parsing;
using MediaMan.Server.Indexers;
using MediaMan.Server.Settings;

namespace MediaMan.Server.Releases;

/// <summary>What a "Get" searches for: a catalog title, a show's season and chosen episodes, and the chips to rank by.</summary>
public sealed record GetSearch(string? TitleRef, int? Season, IReadOnlyList<int> Episodes, QualityFilter Filter);

/// <summary>An advanced raw search (SPEC §8 indexers): free text as typed, optionally one kind and only some indexers (empty = every enabled one).</summary>
public sealed record RawSearch(string Query, TitleKind? Kind, IReadOnlyList<Guid> IndexerIds, QualityFilter Filter);

/// <summary>A matched release with its cache id, its indexer's name, its chip matches and whether its name is dangerous.</summary>
public sealed record FoundRelease(string Id, Guid IndexerId, string IndexerName, ReleaseResult Release, int ChipMatches, bool Dangerous);

/// <summary>How long one indexer call may take before it counts as failed (SPEC §7.6: 15 s); injectable so tests can shorten it.</summary>
public sealed record IndexerCallOptions(TimeSpan Timeout)
{
    public static readonly IndexerCallOptions Default = new(TimeSpan.FromSeconds(15));
}

/// <summary>An indexer that failed during a search, with the user-facing reason (SPEC §7.6 step 6).</summary>
public sealed record FailedSource(Guid IndexerId, string Name, string Reason);

/// <summary>
/// The search's outcome: <see cref="Status"/> is the title lookup's; with it found, either <see cref="Errors"/> (a request
/// that doesn't fit the title, by field) or the ranked releases and failed sources.
/// </summary>
public sealed record GetSearchOutcome(
    CatalogTitleStatus Status,
    IReadOnlyList<FoundRelease> Releases,
    IReadOnlyList<FailedSource> FailedSources,
    Dictionary<string, string[]>? Errors = null);

/// <summary>
/// The "Get" search (SPEC §7.6 steps 3, 4 and 6), a service so automation can reuse it (SPEC §4): every enabled indexer in
/// parallel, each for at most <see cref="IndexerCallOptions.Timeout"/>; releases that aren't the title, season or episodes dropped; the
/// rest classified, flagged and ranked by chip matches, then seeders, and cached for a download to start from.
/// </summary>
public sealed partial class GetSearchService(
    MatchFixer fixer, IndexerService indexers, QualitySettings quality, ReleaseCache cache, IndexerCallOptions options,
    ILogger<GetSearchService> logger)
{
    public async Task<GetSearchOutcome> SearchAsync(GetSearch search, CancellationToken ct)
    {
        var lookup = await fixer.LookUpTitleAsync(search.TitleRef, ct);
        if (lookup.Details is not { } title)
        {
            return new(lookup.Status, [], []);
        }

        if (ProblemWith(search, title) is { } errors)
        {
            return new(lookup.Status, [], [], errors);
        }

        var query = new SearchQuery
        {
            Term = title.Name,
            Kind = title.Kind,
            Year = title.Kind == TitleKind.Movie ? title.Year : null,
            Season = search.Season,
            Episode = search.Episodes.Count == 1 ? search.Episodes[0] : null,
            ExternalIds = [title.Id, .. title.ExternalIds],
        };
        var sources = await indexers.OpenEnabledAsync(ct);
        var (releases, failed) = await SearchSourcesAsync(
            sources, query, search.Filter,
            parsed => (GetRules.Matches(parsed, title, search.Season, search.Episodes), GetRules.RuntimeOf(parsed, title)),
            r => new CachedRelease(r, title.Id, search.Season, search.Episodes), ct);
        return new(lookup.Status, releases, failed);
    }

    /// <summary>
    /// The advanced raw search (SPEC §8 indexers): the query as typed to the chosen enabled indexers, nothing dropped for
    /// its name, classified with no runtime (so no bitrate tier) and ranked as Get ranks. Results are cached with no title.
    /// </summary>
    public async Task<(IReadOnlyList<FoundRelease> Releases, IReadOnlyList<FailedSource> FailedSources, Dictionary<string, string[]>? Errors)>
        RawSearchAsync(RawSearch search, CancellationToken ct)
    {
        var sources = await indexers.OpenEnabledAsync(ct);
        if (search.IndexerIds.Count > 0)
        {
            if (search.IndexerIds.Any(id => sources.All(s => s.Id != id)))
            {
                return ([], [], new() { ["indexerIds"] = ["One of these indexers was removed or turned off. Refresh the list and pick again."] });
            }

            sources = [.. sources.Where(s => search.IndexerIds.Contains(s.Id))];
        }

        var query = new SearchQuery { Term = search.Query, Kind = search.Kind };
        var (releases, failed) = await SearchSourcesAsync(sources, query, search.Filter, _ => (true, null), r => new CachedRelease(r, null, null, []), ct);
        return (releases, failed, null);
    }

    /// <summary>Searches the sources in parallel; <paramref name="judge"/> says whether a parsed release is kept and its runtime for the tier.</summary>
    private async Task<(IReadOnlyList<FoundRelease>, IReadOnlyList<FailedSource>)> SearchSourcesAsync(
        IReadOnlyList<IndexerSource> sources, SearchQuery query, QualityFilter filter, Func<ParsedRelease, (bool Keep, TimeSpan? Runtime)> judge,
        Func<ReleaseResult, CachedRelease> cacheAs, CancellationToken ct)
    {
        var answers = await Task.WhenAll(sources.Select(s => SearchOneAsync(s, query, ct)));

        var classifier = await quality.ClassifierAsync(ct);
        var found = new List<FoundRelease>();
        foreach (var (source, releases) in sources.Zip(answers, (s, a) => (s, a.Releases)))
        {
            foreach (var release in releases)
            {
                var parsed = ReleaseParser.Parse(release.Title, []);
                var (keep, runtime) = judge(parsed);
                if (!keep)
                {
                    continue;
                }

                var classified = release with { Parsed = parsed, Quality = classifier.Classify(parsed, release.SizeBytes, runtime) };
                var id = cache.Add(cacheAs(classified));
                var dangerous = DangerousFiles.Is(release.Title) || release.DangerousFiles is { Count: > 0 };
                found.Add(new FoundRelease(id, source.Id, source.Name, classified, GetRules.ChipMatches(classified.Quality, filter), dangerous));
            }
        }

        return (
            [.. found.OrderByDescending(f => f.ChipMatches).ThenByDescending(f => f.Release.Seeders)],
            [.. answers.Select(a => a.Failed).OfType<FailedSource>()]);
    }

    private static Dictionary<string, string[]>? ProblemWith(GetSearch search, TitleDetails title)
    {
        if (title.Kind == TitleKind.Movie)
        {
            return search.Season is null && search.Episodes.Count == 0
                ? null
                : new() { ["season"] = ["A movie has no seasons or episodes. Search without them."] };
        }

        return search.Season is null
            ? new() { ["season"] = ["Pick a season of the show to search for."] }
            : null;
    }

    private async Task<(IReadOnlyList<ReleaseResult> Releases, FailedSource? Failed)> SearchOneAsync(
        IndexerSource source, SearchQuery query, CancellationToken ct)
    {
        var (releases, reason) = await CallAsync(source, (indexer, c) => indexer.SearchAsync(query, c), options.Timeout, logger, ct);
        return reason is null ? (releases!, null) : ([], new FailedSource(source.Id, source.Name, reason));
    }

    /// <summary>
    /// Runs <paramref name="call"/> on the source's indexer within <paramref name="limit"/>. A failure comes back as a reason
    /// written for the user, never as an exception; only <paramref name="ct"/> being cancelled throws.
    /// </summary>
    internal static async Task<(T? Value, string? Reason)> CallAsync<T>(
        IndexerSource source, Func<IIndexer, CancellationToken, Task<T>> call, TimeSpan limit, ILogger logger, CancellationToken ct)
    {
        if (source.Indexer is not { } indexer)
        {
            return (default, source.Problem!);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        try
        {
            return (await call(indexer, timeout.Token), null);
        }
        catch (Exception e) when (e is TorznabResponseException or CardigannResponseException or CardigannDefinitionException
            or FlareSolverrException)
        {
            return (default, e.Message); // written for the user, as on the indexer's Test
        }
        catch (HttpRequestException)
        {
            return (default, $"{source.Name} couldn't be reached. Check that the site is up, or test the indexer in Settings → Indexers.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (default, string.Create(CultureInfo.InvariantCulture,
                $"{source.Name} didn't answer within {limit.TotalSeconds:0} seconds. Try again, or test the indexer in Settings → Indexers."));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Only the type: a message may carry the indexer's URL with its key.
            LogIndexerFailed(logger, source.Id, e.GetType().Name);
            return (default, $"{source.Name} failed unexpectedly. Test the indexer in Settings → Indexers.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Indexer {IndexerId} failed with {ExceptionType}")]
    private static partial void LogIndexerFailed(ILogger logger, Guid indexerId, string exceptionType);
}
