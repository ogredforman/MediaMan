using System.Text.Json;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Indexers.Quality;
using MediaMan.Server.LibraryApi;
using MediaMan.Server.Releases;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.Settings;

/// <summary>The contract's <c>BitrateTierRow</c>: one resolution's tier bounds in GB per hour.</summary>
public sealed record BitrateTierRow(string? Resolution, double Medium, double High, double Max);

/// <summary>
/// The editable bitrate tier table (SPEC §8 quality), stored as rows of JSON in the <see cref="TiersKey"/> setting, and
/// the classifier Get uses with it.
/// </summary>
public sealed partial class QualitySettings(MediaManDbContext db, ILogger<QualitySettings> logger)
{
    public const string TiersKey = "quality.bitrateTiers";

    // Internal so a test can reset the warn-once.
    internal static int WarnedBadTiers;

    public static IReadOnlyList<BitrateTierRow> RowsOf(BitrateTierTable table) =>
    [
        .. table.Bounds.OrderBy(b => b.Key)
            .Select(b => new BitrateTierRow(LibraryQueries.ResolutionName(b.Key), b.Value.Medium, b.Value.High, b.Value.Max)),
    ];

    /// <summary>The table, or the problem with it; each row needs a known, unrepeated resolution and 0 &lt; Medium &lt; High &lt; Max ≤ 1000.</summary>
    public static (BitrateTierTable? Table, string? Field, string? Problem) TableOf(IReadOnlyList<BitrateTierRow>? rows)
    {
        var bounds = new Dictionary<Resolution, TierBounds>();
        foreach (var row in rows ?? [])
        {
            if (!QualityFilterDto.TryResolution(row.Resolution, out var resolution) || bounds.ContainsKey(resolution))
            {
                return (null, "rows", "Give one row for each of 720p, 1080p, 1440p and 2160p.");
            }

            if (!(row.Medium > 0 && row.Medium < row.High && row.High < row.Max && row.Max <= 1000))
            {
                return (null, $"rows.{row.Resolution}",
                    "Each tier must start above the one before: 0 < Medium < High < Max, and Max at most 1000 GB per hour.");
            }

            bounds[resolution] = new TierBounds(row.Medium, row.High, row.Max);
        }

        return bounds.Count == Enum.GetValues<Resolution>().Length
            ? (new BitrateTierTable(bounds), null, null)
            : (null, "rows", "Give one row for each of 720p, 1080p, 1440p and 2160p.");
    }

    public async Task<BitrateTierTable> GetTiersAsync(CancellationToken ct)
    {
        var json = await db.Settings.AsNoTracking().Where(s => s.Key == TiersKey).Select(s => s.Value).SingleOrDefaultAsync(ct);
        if (json is null)
        {
            return BitrateTierTable.Default;
        }

        // Only SetTiersAsync writes it, so a bad value means a hand edit; the defaults keep Get working.
        try
        {
            if (TableOf(JsonSerializer.Deserialize<BitrateTierRow[]>(json, JsonSerializerOptions.Web)).Table is { } table)
            {
                return table;
            }
        }
        catch (JsonException)
        {
        }

        if (Interlocked.Exchange(ref WarnedBadTiers, 1) == 0)
        {
            LogBadTiers(logger, TiersKey);
        }

        return BitrateTierTable.Default;
    }

    public async Task SetTiersAsync(BitrateTierTable table, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(RowsOf(table), JsonSerializerOptions.Web);
        var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == TiersKey, ct);
        if (setting is null)
        {
            db.Settings.Add(new Setting { Key = TiersKey, Value = json });
        }
        else
        {
            setting.Value = json;
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<IQualityClassifier> ClassifierAsync(CancellationToken ct) => new QualityClassifier(await GetTiersAsync(ct));

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Key} setting isn't a valid tier table; Get uses the default tiers until it's saved again in Settings → Quality")]
    private static partial void LogBadTiers(ILogger logger, string key);
}
