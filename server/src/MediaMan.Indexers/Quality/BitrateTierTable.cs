using MediaMan.Core.Domain;

namespace MediaMan.Indexers.Quality;

/// <summary>
/// Where Medium, High and Max start for one resolution, in GB (10⁹ bytes) per hour of runtime. Medium and High
/// start at their bound ("0.7–1.5" is Medium from 0.7); Max starts above its bound ("&gt; 3").
/// </summary>
public sealed record TierBounds(double Medium, double High, double Max);

/// <summary>The editable bitrate tier table (SPEC §8 quality).</summary>
public sealed record BitrateTierTable(IReadOnlyDictionary<Resolution, TierBounds> Bounds)
{
    public static BitrateTierTable Default { get; } = new(new Dictionary<Resolution, TierBounds>
    {
        [Resolution.P720] = new(0.7, 1.5, 3),
        [Resolution.P1080] = new(1.5, 4, 10),
        [Resolution.P1440] = new(2.5, 6, 14),
        [Resolution.P2160] = new(4, 10, 25),
    });
}
