using System.Text.Json;
using System.Text.Json.Serialization;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;

namespace MediaMan.Torrents;

/// <summary>
/// What the engine needs to bring its torrents back after a restart (SPEC §9 resilience): each torrent's source, save path,
/// pause flag, file priorities, limits and seeding progress, plus the global limits. Piece progress lives in MonoTorrent's
/// own fast-resume and magnet-metadata caches next to it.
/// </summary>
internal sealed class TorrentStateStore(string directory)
{
    private static readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path = Path.Combine(directory, "torrents.json");

    public async Task<SavedState> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_path))
        {
            return new SavedState();
        }

        await using var stream = File.OpenRead(_path);
        try
        {
            return await JsonSerializer.DeserializeAsync<SavedState>(stream, _json, ct) ?? new SavedState();
        }
        catch (JsonException e)
        {
            throw new InvalidDataException(
                $"The torrent list {_path} is damaged, so the torrent engine can't start. Move it aside to start with an empty list; the downloaded files are not affected.", e);
        }
    }

    /// <summary>Writes to a temporary file and moves it over the old one, so a crash never leaves half a file.</summary>
    public async Task SaveAsync(SavedState state, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var temp = _path + ".tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, state, _json, ct);
        }

        File.Move(temp, _path, overwrite: true);
    }
}

internal sealed class SavedState
{
    public SpeedLimits GlobalLimits { get; set; } = SpeedLimits.Unlimited;

    /// <summary>Set by pause-all (the VPN kill switch), separately from each torrent's own pause, so resume-all keeps the user's pauses.</summary>
    public bool AllPaused { get; set; }

    public List<SavedTorrent> Torrents { get; set; } = [];
}

internal sealed class SavedTorrent
{
    public required string InfoHash { get; init; }

    public string? Magnet { get; init; }

    /// <summary>The .torrent file's bytes, when added from one.</summary>
    public byte[]? TorrentFile { get; init; }

    public required string SavePath { get; init; }

    public bool Paused { get; set; }

    /// <summary>Priorities set by index; applied once the torrent has metadata.</summary>
    public Dictionary<int, FilePriority> Priorities { get; set; } = [];

    public SpeedLimits Limits { get; set; } = SpeedLimits.Unlimited;

    public double? SeedRatioLimit { get; init; }

    public TimeSpan? SeedTimeLimit { get; init; }

    /// <summary>When the wanted files finished downloading; the seeding time limit counts from here.</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Bytes uploaded over every session, for the seeding ratio.</summary>
    public long UploadedBytes { get; set; }

    /// <summary>True once a seeding limit was met: the torrent stays stopped and reports Completed.</summary>
    public bool Finished { get; set; }
}
