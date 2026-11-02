namespace MediaMan.Torrents;

internal enum MetadataAction
{
    None,
    DhtLookup,
    Restart,
}

/// <summary>
/// Per-torrent DHT lookup cadence and metadata watchdog (ADR 0012 fix 5). MonoTorrent skips a torrent's first DHT
/// lookup while DHT is still starting and the next is minutes away, and it can sit on connected peers without ever
/// finishing the metadata exchange. The engine asks this every tick.
/// </summary>
internal sealed class MetadataWatch
{
    public static readonly TimeSpan LookupEvery = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan StuckFor = TimeSpan.FromSeconds(20);
    public const int StuckConnections = 5;

    private DateTimeOffset? _lastLookup;
    private DateTimeOffset? _stuckSince;

    public MetadataAction Next(DateTimeOffset now, bool running, bool dhtReady, bool hasMetadata, int openConnections)
    {
        if (!running)
        {
            _lastLookup = null; // a resumed or restarted torrent gets a fresh lookup
            _stuckSince = null;
            return MetadataAction.None;
        }

        if (!hasMetadata && openConnections >= StuckConnections)
        {
            _stuckSince ??= now;
            if (now - _stuckSince >= StuckFor)
            {
                _stuckSince = null;
                _lastLookup = null;
                return MetadataAction.Restart;
            }
        }
        else
        {
            _stuckSince = null;
        }

        if (dhtReady && (_lastLookup is null || (!hasMetadata && now - _lastLookup >= LookupEvery)))
        {
            _lastLookup = now;
            return MetadataAction.DhtLookup;
        }

        return MetadataAction.None;
    }
}
