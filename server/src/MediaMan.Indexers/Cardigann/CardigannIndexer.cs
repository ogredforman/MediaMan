using System.Globalization;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Cardigann;

/// <summary>
/// One configured Cardigann indexer: signs in once per instance (cookies kept in its <see cref="IndexerSession"/>), then builds,
/// fetches and parses the definition's search requests. Build one per use; it isn't meant to be shared across parallel searches.
/// </summary>
/// <param name="id">The configured indexer's id (<c>Guid.ToString("D")</c>).</param>
/// <param name="settings">The user's settings with secrets already decrypted.</param>
public sealed class CardigannIndexer(
    string id,
    CardigannDefinition definition,
    IReadOnlyDictionary<string, string> settings,
    IIndexerHttp http,
    IndexerHttpOptions options,
    IClock clock) : IIndexer
{
    /// <summary>Per request, when <see cref="IndexerHttpOptions.Timeout"/> isn't set (SPEC §7.6 searches each indexer for 15 s).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private readonly IndexerHttpOptions _options = options.Timeout is null ? options with { Timeout = DefaultTimeout } : options;
    private IndexerSession? _session;

    public string Id => id;

    private string Name => definition.Name.Length > 0 ? definition.Name : definition.Id;

    /// <exception cref="CardigannResponseException">The sign-in failed (its message says why), or the site answered with an error status or bad JSON.</exception>
    /// <exception cref="CardigannDefinitionException">The definition can't be used for this search.</exception>
    /// <exception cref="HttpRequestException">The site couldn't be reached.</exception>
    /// <exception cref="TaskCanceledException">A request timed out, or <paramref name="ct"/> was cancelled.</exception>
    public async Task<IReadOnlyList<ReleaseResult>> SearchAsync(SearchQuery q, CancellationToken ct)
    {
        var config = CardigannSettings.Resolve(definition, settings);
        var session = await SignInAsync(config, ct);
        var results = new List<ReleaseResult>();
        foreach (var request in CardigannRequestBuilder.Build(definition, config, q))
        {
            var page = await session.FetchAsync(request.ToHttpRequest(), ct);
            results.AddRange(CardigannResponseParser.Parse(definition, config, request.SearchPath!, page, id, clock.UtcNow));
        }

        return results;
    }

    /// <summary>
    /// With a <c>download</c> block, <paramref name="torrentUrl"/> is the release's details page: the magnet or .torrent link is
    /// read from it first.
    /// </summary>
    /// <exception cref="CardigannResponseException">The sign-in failed, or the reply isn't a torrent (its message says why).</exception>
    /// <exception cref="CardigannDefinitionException">The definition's download block can't be used.</exception>
    public async Task<TorrentSource> FetchTorrentAsync(Uri torrentUrl, CancellationToken ct)
    {
        var config = CardigannSettings.Resolve(definition, settings);
        var session = await SignInAsync(config, ct);
        var url = TorrentLinks.Check(torrentUrl);
        if (definition.Download is not null)
        {
            var page = await session.FetchAsync(new HttpRequestMessage(HttpMethod.Get, url), ct);
            var link = CardigannDownload.FindLink(definition, config, page)
                ?? throw new CardigannResponseException(
                    $"{Name}'s release page has no magnet or torrent link. The site may have changed: update the indexer definitions, then try again.");
            if (CardigannResponseParser.IsMagnet(link))
            {
                return new MagnetLink(link);
            }

            url = TorrentLinks.Check(new Uri(link));
        }

        var (source, status) = await session.FetchTorrentAsync(url, ct);
        return source ?? throw new CardigannResponseException(TorrentLinks.NotATorrent(Name, status));
    }

    /// <summary>Signs in and searches with no keywords, as Prowlarr's test does; never throws for a site or definition problem.</summary>
    public async Task<IndexerHealth> TestAsync(CancellationToken ct)
    {
        string problem;
        try
        {
            var results = await SearchAsync(new SearchQuery { Term = "" }, ct);
            return results.Count > 0
                ? new IndexerHealth(IndexerHealthStatus.Healthy, null, clock.UtcNow)
                : new IndexerHealth(IndexerHealthStatus.Degraded,
                    $"{Name} signed in and searched, but found no releases. The site may have changed: update the indexer definitions, then test again.",
                    clock.UtcNow);
        }
        catch (CardigannResponseException e)
        {
            problem = e.Message;
        }
        catch (FlareSolverrException e)
        {
            problem = e.Message;
        }
        catch (CardigannDefinitionException e)
        {
            problem = $"{Name}'s definition can't be used: {e.Message} Update the indexer definitions, then test again.";
        }
        catch (HttpRequestException e)
        {
            problem = $"{Name} couldn't be reached ({e.Message}). Check that the site is up and your internet connection works, then test again.";
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            problem = string.Create(CultureInfo.InvariantCulture,
                $"{Name} didn't answer within {_options.Timeout!.Value.TotalSeconds:0} seconds. Check that the site is up, then test again.");
        }

        return new IndexerHealth(IndexerHealthStatus.Failing, problem, clock.UtcNow);
    }

    private async Task<IndexerSession> SignInAsync(IReadOnlyDictionary<string, string> config, CancellationToken ct)
    {
        if (_session is { } signedIn)
        {
            return signedIn;
        }

        var session = new IndexerSession(http, _options);
        var login = await CardigannLogin.LoginAsync(definition, config, session, ct);
        if (!login.Succeeded)
        {
            throw new CardigannResponseException(login.Error!);
        }

        return _session = session;
    }
}
