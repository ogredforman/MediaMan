using System.Net;
using MediaMan.Core.Modules;

namespace MediaMan.Fakes;

/// <summary>
/// An <see cref="IPublicIpProbe"/> returning settable IPs per route (SPEC §10.4). The defaults differ, so the path looks healthy;
/// set them equal to simulate a leak, or set a failure to make a route throw.
/// </summary>
public sealed class FakePublicIpProbe : IPublicIpProbe
{
    private readonly Lock _gate = new();
    private readonly List<TorrentNetworkConfig> _torrentPathConfigs = [];

    public IPAddress DefaultRouteIp { get; set; } = IPAddress.Parse("203.0.113.10");

    public IPAddress TorrentPathIp { get; set; } = IPAddress.Parse("198.51.100.20");

    /// <summary>When set, <see cref="GetViaDefaultRouteAsync"/> throws it.</summary>
    public Exception? DefaultRouteFailure { get; set; }

    /// <summary>When set, <see cref="GetViaTorrentPathAsync"/> throws it.</summary>
    public Exception? TorrentPathFailure { get; set; }

    /// <summary>The configs <see cref="GetViaTorrentPathAsync"/> was called with, in order.</summary>
    public IReadOnlyList<TorrentNetworkConfig> TorrentPathConfigs
    {
        get
        {
            lock (_gate)
            {
                return [.. _torrentPathConfigs];
            }
        }
    }

    public Task<IPAddress> GetViaDefaultRouteAsync(CancellationToken ct) =>
        DefaultRouteFailure is { } failure ? Task.FromException<IPAddress>(failure) : Task.FromResult(DefaultRouteIp);

    public Task<IPAddress> GetViaTorrentPathAsync(TorrentNetworkConfig net, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(net);
        lock (_gate)
        {
            _torrentPathConfigs.Add(net);
        }

        return TorrentPathFailure is { } failure ? Task.FromException<IPAddress>(failure) : Task.FromResult(TorrentPathIp);
    }
}
