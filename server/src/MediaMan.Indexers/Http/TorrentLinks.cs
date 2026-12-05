using System.Globalization;
using System.Net;

namespace MediaMan.Indexers.Http;

/// <summary>What the indexers share when fetching a release's .torrent link.</summary>
public static class TorrentLinks
{
    /// <summary>Only http(s) links are fetched; anything else came from a broken result.</summary>
    public static Uri Check(Uri url) => url is { IsAbsoluteUri: true, Scheme: "http" or "https" }
        ? url
        : throw new ArgumentException("A .torrent link must be an absolute http(s) URL.", nameof(url));

    /// <summary>The message for a reply that isn't a torrent; the URL isn't shown, as it can carry the indexer's key.</summary>
    public static string NotATorrent(string indexerName, HttpStatusCode status) => (int)status is >= 200 and < 300
        ? $"{indexerName} sent a page instead of the torrent, perhaps because the sign-in expired. Test the indexer in Settings → Indexers, then try again."
        : string.Create(CultureInfo.InvariantCulture,
            $"{indexerName} answered {(int)status} instead of sending the torrent. Search again, or test the indexer in Settings → Indexers.");
}
