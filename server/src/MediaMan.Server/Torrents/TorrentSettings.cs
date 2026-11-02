using System.Globalization;
using System.Text.Json.Serialization;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.Torrents;

/// <summary>
/// The contract's <c>TorrentSettings</c>: global speed limits in bytes per second and the seeding limits new downloads
/// get (SPEC §8 torrents, §13). Null is no limit. Stored in <c>torrents.*</c> Settings; a missing one is the default.
/// </summary>
public sealed record TorrentSettings(
    long? DownloadLimitBytesPerSecond = null,
    long? UploadLimitBytesPerSecond = null,
    double? SeedRatioLimit = null,
    int? SeedTimeLimitHours = null)
{
    public const string DownloadLimitKey = "torrents.downloadLimitBytesPerSecond";
    public const string UploadLimitKey = "torrents.uploadLimitBytesPerSecond";
    public const string SeedRatioKey = "torrents.seedRatioLimit";
    public const string SeedTimeKey = "torrents.seedTimeLimitHours";

    /// <summary>SPEC §13: seed to ratio 2.0 or for 7 days, whichever comes first; no speed limits.</summary>
    public static readonly TorrentSettings Default = new(SeedRatioLimit: 2.0, SeedTimeLimitHours: 7 * 24);

    // A setting with this value is an explicit "no limit", unlike a missing one, which is the default.
    private const string None = "none";

    [JsonIgnore]
    public SpeedLimits SpeedLimits => new(DownloadLimitBytesPerSecond, UploadLimitBytesPerSecond);

    /// <summary>Why the settings can't be saved, keyed by field; empty when they can.</summary>
    public Dictionary<string, string[]> Problems()
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (DownloadLimitBytesPerSecond is <= 0)
        {
            errors["downloadLimitBytesPerSecond"] = ["A download limit must be above zero. Leave it empty for no limit."];
        }

        if (UploadLimitBytesPerSecond is <= 0)
        {
            errors["uploadLimitBytesPerSecond"] = ["An upload limit must be above zero. Leave it empty for no limit."];
        }

        if (SeedRatioLimit is { } ratio && (!double.IsFinite(ratio) || ratio <= 0 || ratio > 1000))
        {
            errors["seedRatioLimit"] = ["A seeding ratio must be above 0 and at most 1000. Leave it empty to seed with no ratio limit."];
        }

        if (SeedTimeLimitHours is < 1 or > 87600)
        {
            errors["seedTimeLimitHours"] = ["A seeding time must be between 1 hour and 10 years. Leave it empty to seed with no time limit."];
        }

        return errors;
    }

    public static async Task<TorrentSettings> LoadAsync(MediaManDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);

        var stored = await db.Settings.AsNoTracking()
            .Where(s => s.Key == DownloadLimitKey || s.Key == UploadLimitKey || s.Key == SeedRatioKey || s.Key == SeedTimeKey)
            .ToDictionaryAsync(s => s.Key, s => s.Value, StringComparer.Ordinal, cancellationToken);
        return new TorrentSettings(
            Read(stored, DownloadLimitKey, Default.DownloadLimitBytesPerSecond, long.Parse),
            Read(stored, UploadLimitKey, Default.UploadLimitBytesPerSecond, long.Parse),
            Read(stored, SeedRatioKey, Default.SeedRatioLimit, double.Parse),
            Read(stored, SeedTimeKey, Default.SeedTimeLimitHours, int.Parse));
    }

    public async Task SaveAsync(MediaManDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);

        await SetAsync(db, DownloadLimitKey, DownloadLimitBytesPerSecond?.ToString(CultureInfo.InvariantCulture), cancellationToken);
        await SetAsync(db, UploadLimitKey, UploadLimitBytesPerSecond?.ToString(CultureInfo.InvariantCulture), cancellationToken);
        await SetAsync(db, SeedRatioKey, SeedRatioLimit?.ToString("R", CultureInfo.InvariantCulture), cancellationToken);
        await SetAsync(db, SeedTimeKey, SeedTimeLimitHours?.ToString(CultureInfo.InvariantCulture), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static T? Read<T>(Dictionary<string, string> stored, string key, T? fallback, Func<string, IFormatProvider, T> parse)
        where T : struct =>
        !stored.TryGetValue(key, out var value) ? fallback
        : value == None ? null
        : parse(value, CultureInfo.InvariantCulture);

    private static async Task SetAsync(MediaManDbContext db, string key, string? value, CancellationToken cancellationToken)
    {
        var text = value ?? None;
        var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (setting is null)
        {
            db.Settings.Add(new Setting { Key = key, Value = text });
        }
        else
        {
            setting.Value = text;
        }
    }
}
