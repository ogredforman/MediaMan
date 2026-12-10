using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Library.Importing;
using MediaMan.Server.Downloads;
using MediaMan.Server.Indexers;
using MediaMan.Server.Torrents;

namespace MediaMan.Server.Releases;

/// <summary>A download started from a Get result, or why not; <see cref="Reason"/> is the indexer's problem for <see cref="DownloadFailure.SourceUnavailable"/>.</summary>
public sealed record ReleaseDownloadOutcome(DownloadDto? Download, DownloadFailure Failure, string? Reason = null);

/// <summary>
/// Starts a download from a cached Get result (SPEC §7.6 step 5, §7.7): the result's magnet, or its .torrent fetched through the
/// indexer that found it, linked to the catalog title, which is added to the library first if it isn't there yet.
/// </summary>
public sealed class ReleaseDownloads(
    ReleaseCache cache, VpnGate gate, IndexerService indexers, MetadataImporter importer, DownloadService downloads,
    IndexerCallOptions options, ILogger<ReleaseDownloads> logger)
{
    public async Task<ReleaseDownloadOutcome> StartAsync(string releaseId, Guid? libraryId, Guid requestedBy, bool prioritizeFirstEpisodes, CancellationToken ct)
    {
        if (cache.Get(releaseId) is not { } cached)
        {
            return new(null, DownloadFailure.ReleaseNotFound);
        }

        // Before the title is added to the library, so a bad choice adds nothing.
        if (await downloads.CheckLibraryAsync(libraryId, ct) is var libraryFailure and not DownloadFailure.None)
        {
            return new(null, libraryFailure);
        }

        // Checked before anything is fetched or written; AddAsync checks again, as the gate can close meanwhile.
        if (!gate.IsOpen)
        {
            return new(null, DownloadFailure.VpnNotReady);
        }

        var (source, reason) = await SourceOfAsync(cached.Release, ct);
        if (source is null)
        {
            return new(null, DownloadFailure.SourceUnavailable, reason);
        }

        // A raw search's result has no title: the importer matches its files on completion (SPEC §7.7 step 2).
        Guid? titleId = null;
        if (cached.TitleRef is { } titleRef)
        {
            titleId = await importer.ImportTitleAsync(titleRef, ct);
            if (titleId is null)
            {
                return new(null, DownloadFailure.MetadataUnavailable);
            }
        }

        var (download, failure) = await downloads.AddAsync(source, titleId, libraryId, requestedBy, prioritizeFirstEpisodes, ct);
        return new(download, failure);
    }

    /// <summary>The magnet when there is one (no request to the site, so nothing to fail), else the fetched .torrent.</summary>
    private async Task<(TorrentSource? Source, string? Reason)> SourceOfAsync(ReleaseResult release, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(release.MagnetUri))
        {
            return (new MagnetLink(release.MagnetUri), null);
        }

        var indexerSource = Guid.TryParse(release.IndexerId, out var indexerId)
            ? (await indexers.OpenEnabledAsync(ct)).FirstOrDefault(s => s.Id == indexerId)
            : null;
        if (indexerSource is null)
        {
            return (null, "The indexer that found this release was removed or turned off. Search again.");
        }

        if (!Uri.TryCreate(release.TorrentUrl, UriKind.Absolute, out var url))
        {
            return (null, $"{indexerSource.Name} gave no link for this release. Pick another release.");
        }

        return await GetSearchService.CallAsync(indexerSource, (indexer, c) => indexer.FetchTorrentAsync(url, c), options.Timeout, logger, ct);
    }
}
