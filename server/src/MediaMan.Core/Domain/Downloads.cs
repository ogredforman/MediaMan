namespace MediaMan.Core.Domain;

public enum DownloadState
{
    Queued,
    FetchingMetadata,
    Downloading,
    Paused,
    Seeding,
    Completed,
    Error,
}

public enum FilePriority
{
    Skip,
    Low,
    Normal,
    High,
}

public enum DownloadRequestStatus
{
    Pending,
    Approved,
    Denied,
}

public enum VpnMode
{
    Interface,
    Socks5,
    NoneAccepted,
}

/// <summary>A torrent being downloaded or seeded.</summary>
public class Download
{
    public Guid Id { get; set; }
    public InfoHash InfoHash { get; set; }
    public required string Name { get; set; }
    public DownloadState State { get; set; }
    public double Progress { get; set; }
    public required string SavePath { get; set; }
    public Guid? TargetTitleId { get; set; }

    /// <summary>
    /// The Managed library this download was adopted into after it was saved to the data folder (SPEC §7.7); null for
    /// a download saved to a Managed library's download folder, which belongs to that library.
    /// </summary>
    public Guid? LibraryId { get; set; }
    public Guid RequestedBy { get; set; }
    public double? SeedRatioLimit { get; set; }
    public TimeSpan? SeedTimeLimit { get; set; }

    /// <summary>The first episodes go to high priority once the files are known (SPEC §7.7), which for a magnet can be after a restart.</summary>
    public bool PrioritizeFirstEpisodes { get; set; }
}

/// <summary>A file inside a Download. <see cref="Index"/> is the file position within the torrent.</summary>
public class DownloadFile
{
    public Guid DownloadId { get; set; }
    public int Index { get; set; }
    public required string Path { get; set; }
    public long SizeBytes { get; set; }
    public FilePriority Priority { get; set; }
    public bool Skipped { get; set; }
    public bool Dangerous { get; set; }

    /// <summary>
    /// Where the import places this file in the Managed library layout, chosen once when the file finishes downloading (SPEC §7.7).
    /// Null until then and for files that aren't imported; set with no file there yet, it waits to be moved after seeding.
    /// </summary>
    public string? ImportPath { get; set; }

    /// <summary>
    /// Placed at <see cref="ImportPath"/> but not hardlinked there yet, so it moves there once seeding ends. Cleared once
    /// moved or found in place, so a library file the user deleted is never brought back from the seed copy.
    /// </summary>
    public bool AwaitingMove { get; set; }
}

/// <summary>A user asking for a download. The title may not be in the library yet, so it is an external ref.</summary>
public class DownloadRequest
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public ExternalId TitleRef { get; set; }
    public required ReleaseResult Release { get; set; }
    public QualityFilter Filter { get; set; } = new();
    public DownloadRequestStatus Status { get; set; }
    public Guid? DecidedBy { get; set; }
}

public class SavedQualityProfile
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string Name { get; set; }
    public QualityFilter Filter { get; set; } = new();
}

/// <summary>The torrent network path (SPEC §7.8). <see cref="SocksPassword"/> is a secret and must never be logged.</summary>
public class VpnConfig
{
    public VpnMode Mode { get; set; }
    public string? InterfaceId { get; set; }

    /// <summary>The adapter's name when it was saved, so a VPN that is off (its adapter gone) is still named.</summary>
    public string? InterfaceName { get; set; }

    public string? SocksHost { get; set; }
    public int? SocksPort { get; set; }
    public string? SocksUsername { get; set; }
    public string? SocksPassword { get; set; }
    public int LeakCheckIntervalSeconds { get; set; }
}

/// <summary>Server-wide key/value.</summary>
public class Setting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
}
