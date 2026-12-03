using MediaMan.Core.Domain;
using MediaMan.Indexers.Quality;

namespace MediaMan.Indexers.Tests.Quality;

public class QualityClassifierTests
{
    private static readonly QualityClassifier _classifier = new(BitrateTierTable.Default);
    private static readonly TimeSpan _twoHours = TimeSpan.FromHours(2);

    private static long Bytes(double gbPerHour) => (long)Math.Round(gbPerHour * 2 * 1e9);

    [Theory]
    [InlineData(Resolution.P720, 0.69, BitrateTier.Low)]
    [InlineData(Resolution.P720, 0.7, BitrateTier.Medium)]
    [InlineData(Resolution.P720, 1.49, BitrateTier.Medium)]
    [InlineData(Resolution.P720, 1.5, BitrateTier.High)]
    [InlineData(Resolution.P720, 3, BitrateTier.High)]
    [InlineData(Resolution.P720, 3.01, BitrateTier.Max)]
    [InlineData(Resolution.P1080, 1.49, BitrateTier.Low)]
    [InlineData(Resolution.P1080, 1.5, BitrateTier.Medium)]
    [InlineData(Resolution.P1080, 4, BitrateTier.High)]
    [InlineData(Resolution.P1080, 10, BitrateTier.High)]
    [InlineData(Resolution.P1080, 10.01, BitrateTier.Max)]
    [InlineData(Resolution.P1440, 2.49, BitrateTier.Low)]
    [InlineData(Resolution.P1440, 2.5, BitrateTier.Medium)]
    [InlineData(Resolution.P1440, 6, BitrateTier.High)]
    [InlineData(Resolution.P1440, 14, BitrateTier.High)]
    [InlineData(Resolution.P1440, 14.01, BitrateTier.Max)]
    [InlineData(Resolution.P2160, 3.99, BitrateTier.Low)]
    [InlineData(Resolution.P2160, 4, BitrateTier.Medium)]
    [InlineData(Resolution.P2160, 9.99, BitrateTier.Medium)]
    [InlineData(Resolution.P2160, 10, BitrateTier.High)]
    [InlineData(Resolution.P2160, 25, BitrateTier.High)]
    [InlineData(Resolution.P2160, 25.01, BitrateTier.Max)]
    public void Tier_follows_the_table_at_its_boundaries(Resolution resolution, double gbPerHour, BitrateTier expected)
    {
        var quality = _classifier.Classify(new ParsedRelease { Resolution = resolution }, Bytes(gbPerHour), _twoHours);

        Assert.Equal(expected, quality.BitrateTier);
    }

    [Theory]
    [InlineData(null, DynamicRange.Sdr)]
    [InlineData("Dolby Vision", DynamicRange.DolbyVision)]
    [InlineData("HDR10+", DynamicRange.Hdr)]
    [InlineData("HDR10", DynamicRange.Hdr)]
    [InlineData("HLG", DynamicRange.Hdr)]
    [InlineData("HDR", DynamicRange.Hdr)]
    public void Dynamic_range_comes_from_the_hdr_format(string? hdrFormat, DynamicRange expected)
    {
        var quality = _classifier.Classify(new ParsedRelease { HdrFormat = hdrFormat }, 0, null);

        Assert.Equal(expected, quality.DynamicRange);
    }

    [Fact]
    public void No_tier_without_a_resolution_a_runtime_or_a_size()
    {
        var hd = new ParsedRelease { Resolution = Resolution.P1080 };

        Assert.Null(_classifier.Classify(new ParsedRelease(), Bytes(5), _twoHours).BitrateTier);
        Assert.Null(_classifier.Classify(hd, Bytes(5), null).BitrateTier);
        Assert.Null(_classifier.Classify(hd, Bytes(5), TimeSpan.Zero).BitrateTier);
        Assert.Null(_classifier.Classify(hd, 0, _twoHours).BitrateTier);
    }

    [Fact]
    public void Copies_the_parsed_tags()
    {
        var parsed = new ParsedRelease
        {
            Resolution = Resolution.P2160,
            Codec = "HEVC",
            Source = "BluRay",
            Audio = "TrueHD Atmos",
            Languages = ["fr", "en"],
        };

        var quality = _classifier.Classify(parsed, Bytes(20), _twoHours);

        Assert.Equal(Resolution.P2160, quality.Resolution);
        Assert.Equal("HEVC", quality.Codec);
        Assert.Equal("BluRay", quality.Source);
        Assert.Equal("TrueHD Atmos", quality.Audio);
        Assert.Equal(["fr", "en"], quality.Languages);
    }

    [Fact]
    public void Uses_an_edited_table()
    {
        var table = new BitrateTierTable(new Dictionary<Resolution, TierBounds> { [Resolution.P1080] = new(1, 2, 3) });

        var quality = new QualityClassifier(table).Classify(new ParsedRelease { Resolution = Resolution.P1080 }, Bytes(2.5), _twoHours);

        Assert.Equal(BitrateTier.High, quality.BitrateTier);
    }
}
