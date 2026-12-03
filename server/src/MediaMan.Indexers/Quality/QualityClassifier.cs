using MediaMan.Core.Domain;
using MediaMan.Core.Modules;

namespace MediaMan.Indexers.Quality;

/// <summary>Derives a release's quality chips from its parsed name, size and runtime (SPEC §7.6, §8 quality).</summary>
public sealed class QualityClassifier(BitrateTierTable table) : IQualityClassifier
{
    private const double BytesPerGb = 1e9;

    public ReleaseQuality Classify(ParsedRelease r, long sizeBytes, TimeSpan? runtime) => new()
    {
        Resolution = r.Resolution,
        DynamicRange = r.HdrFormat switch
        {
            null => DynamicRange.Sdr,
            "Dolby Vision" => DynamicRange.DolbyVision,
            _ => DynamicRange.Hdr,
        },
        BitrateTier = Tier(r.Resolution, sizeBytes, runtime),
        Codec = r.Codec,
        Source = r.Source,
        Audio = r.Audio,
        Languages = r.Languages,
    };

    private BitrateTier? Tier(Resolution? resolution, long sizeBytes, TimeSpan? runtime)
    {
        if (resolution is not { } res || !table.Bounds.TryGetValue(res, out var b)
            || runtime is not { TotalHours: > 0 } rt || sizeBytes <= 0)
        {
            return null;
        }

        var gbPerHour = sizeBytes / BytesPerGb / rt.TotalHours;
        return gbPerHour > b.Max ? BitrateTier.Max
            : gbPerHour >= b.High ? BitrateTier.High
            : gbPerHour >= b.Medium ? BitrateTier.Medium
            : BitrateTier.Low;
    }
}
