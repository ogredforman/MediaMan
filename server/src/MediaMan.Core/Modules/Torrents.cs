using System.Diagnostics.CodeAnalysis;
using System.Net;
using MediaMan.Core.Domain;

namespace MediaMan.Core.Modules;

/// <summary>The BitTorrent engine. It only ever binds to the configured VPN interface or SOCKS5 proxy (SPEC §5, §7.8).</summary>
public interface ITorrentEngine
{
    /// <summary>Starts the engine bound to the given network path.</summary>
    Task StartAsync(TorrentNetworkConfig net, CancellationToken ct);

    /// <summary>
    /// Adds a torrent. Throws <see cref="InvalidDataException"/> when the source isn't a torrent, and
    /// <see cref="InvalidOperationException"/> when the engine isn't started or the torrent is already added.
    /// </summary>
    Task<TorrentHandle> AddAsync(TorrentSource src, AddOptions opts, CancellationToken ct);

    Task PauseAsync(InfoHash h, CancellationToken ct);

    Task ResumeAsync(InfoHash h, CancellationToken ct);

    /// <summary>The VPN gate's pause: a flag of its own, kept across restarts, separate from each torrent's pause.</summary>
    Task PauseAllAsync(CancellationToken ct);

    /// <summary>Clears the pause-all flag; torrents the user paused stay paused.</summary>
    Task ResumeAllAsync(CancellationToken ct);

    Task RemoveAsync(InfoHash h, bool deleteData, CancellationToken ct);

    Task SetFilePriorityAsync(InfoHash h, int fileIndex, FilePriority p, CancellationToken ct);

    /// <summary>Sets the speed limits of one torrent, or the global limits when <paramref name="h"/> is null.</summary>
    Task SetSpeedLimitsAsync(InfoHash? h, SpeedLimits limits, CancellationToken ct);

    /// <summary>
    /// Replaces one torrent's seeding limits (null is no limit); it stops seeding at whichever comes first. A torrent that
    /// stopped at its old limits seeds again when the new ones aren't met.
    /// </summary>
    Task SetSeedingLimitsAsync(InfoHash h, double? ratioLimit, TimeSpan? timeLimit, CancellationToken ct);

    IReadOnlyList<TorrentStatus> GetAll();

    /// <summary>Progress, completion and errors.</summary>
    event EventHandler<TorrentEvent> Changed;
}

/// <summary>OS network adapters.</summary>
public interface INetworkInterfaces
{
    IReadOnlyList<NetInterface> List();

    /// <summary>Returns null if the adapter is missing or down.</summary>
    [SuppressMessage("Naming", "CA1716", Justification = "Name fixed by SPEC §10.3; C# is the only consumer.")]
    NetInterface? Get(string id);
}

/// <summary>The leak-check service.</summary>
public interface IPublicIpProbe
{
    Task<IPAddress> GetViaDefaultRouteAsync(CancellationToken ct);

    Task<IPAddress> GetViaTorrentPathAsync(TorrentNetworkConfig net, CancellationToken ct);
}

/// <summary>
/// The network path handed to the engine. <see cref="BindAddress"/> is the VPN interface address in
/// <see cref="VpnMode.Interface"/> mode; <see cref="Socks"/> is set in <see cref="VpnMode.Socks5"/> mode.
/// <see cref="DnsServers"/> (Interface mode) are the DNS servers only the VPN adapter lists: tracker and DHT router names
/// are looked up there from the bound address, and with none they aren't looked up at all (SPEC §7.8).
/// <see cref="BindAddressV6"/> (Interface mode) is the VPN adapter's own IPv6 address, if it has one: IPv6-only UDP trackers
/// and IPv6 peers are reached from it, and without it they aren't reached.
/// </summary>
public sealed record TorrentNetworkConfig(VpnMode Mode, IPAddress? BindAddress, Socks5Proxy? Socks, IReadOnlyList<IPEndPoint>? DnsServers = null, IPAddress? BindAddressV6 = null)
{
    // By value, so the VPN gate sees an unchanged path as unchanged rather than restarting the engine on every check.
    public bool Equals(TorrentNetworkConfig? other) =>
        other is not null && Mode == other.Mode && Equals(BindAddress, other.BindAddress) && Equals(Socks, other.Socks) && Equals(BindAddressV6, other.BindAddressV6)
        && (DnsServers ?? []).SequenceEqual(other.DnsServers ?? []);

    public override int GetHashCode() => HashCode.Combine(Mode, BindAddress, BindAddressV6, Socks, DnsServers?.Count ?? 0);
}

/// <summary>SOCKS5 proxy settings. <see cref="ToString"/> redacts the password so it can never reach a log (SPEC §9).</summary>
public sealed record Socks5Proxy(string Host, int Port, string? Username, string? Password)
{
    public override string ToString() =>
        $"Socks5Proxy {{ Host = {Host}, Port = {Port}, Username = {Username}, Password = {(Password is null ? "<none>" : "***")} }}";
}

/// <summary>Where a torrent comes from: a magnet link or the bytes of a .torrent file.</summary>
public abstract record TorrentSource;

public sealed record MagnetLink(string Uri) : TorrentSource;

public sealed record TorrentFile(ReadOnlyMemory<byte> Content) : TorrentSource;

public sealed record AddOptions
{
    public required string SavePath { get; init; }
    public bool StartPaused { get; init; }
    public double? SeedRatioLimit { get; init; }
    public TimeSpan? SeedTimeLimit { get; init; }
}

/// <summary>Speed limits in bytes per second; null is unlimited, and a limit must be above zero.</summary>
public sealed record SpeedLimits(long? DownloadBytesPerSecond, long? UploadBytesPerSecond)
{
    public static readonly SpeedLimits Unlimited = new(null, null);

    public long? DownloadBytesPerSecond { get; init; } = Positive(DownloadBytesPerSecond, nameof(DownloadBytesPerSecond));

    public long? UploadBytesPerSecond { get; init; } = Positive(UploadBytesPerSecond, nameof(UploadBytesPerSecond));

    // 0 means unlimited to MonoTorrent, so "upload nothing" would silently become "upload everything".
    private static long? Positive(long? value, string name) =>
        value is <= 0 ? throw new ArgumentOutOfRangeException(name, value, "A speed limit must be above zero; use no limit instead of 0.") : value;
}

public sealed record TorrentHandle(InfoHash InfoHash, string Name);

public sealed record TorrentStatus
{
    public required InfoHash InfoHash { get; init; }
    public required string Name { get; init; }
    public DownloadState State { get; init; }
    public double Progress { get; init; }
    public long TotalBytes { get; init; }
    public long DownloadedBytes { get; init; }
    public long DownloadRateBytesPerSecond { get; init; }
    public long UploadRateBytesPerSecond { get; init; }
    public int Peers { get; init; }
    public int Seeds { get; init; }
    public double Ratio { get; init; }
    public TimeSpan? Eta { get; init; }
    public string? Error { get; init; }

    /// <summary>The torrent's own speed limits, on top of the global ones.</summary>
    public SpeedLimits Limits { get; init; } = SpeedLimits.Unlimited;
    public IReadOnlyList<TorrentFileStatus> Files { get; init; } = [];
}

/// <summary>One file of a torrent. <see cref="Path"/> is relative to the save path and '/'-separated, so it includes a multi-file torrent's own folder.</summary>
public sealed record TorrentFileStatus(int Index, string Path, long SizeBytes, double Progress, FilePriority Priority);

public enum TorrentEventKind
{
    Progress,
    Completed,
    Error,
}

public sealed record TorrentEvent(TorrentEventKind Kind, TorrentStatus Status);

/// <summary>
/// An adapter; <paramref name="Description"/> is the OS's longer label (on Windows the driver, e.g. "WireGuard Tunnel"), and
/// <paramref name="DnsServers"/> the DNS servers the OS lists for it.
/// </summary>
public sealed record NetInterface(string Id, string Name, bool IsUp, IReadOnlyList<IPAddress> Addresses, string Description = "", IReadOnlyList<IPAddress>? DnsServers = null);
