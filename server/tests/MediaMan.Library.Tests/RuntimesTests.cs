using MediaMan.Library.Importing;

namespace MediaMan.Library.Tests;

public sealed class RuntimesTests
{
    [Theory]
    [InlineData(new int[0], null)]
    [InlineData(new[] { 0, -3 }, null)]
    [InlineData(new[] { 44 }, 44)]
    [InlineData(new[] { 50, 40, 45 }, 45)]
    [InlineData(new[] { 22, 59 }, 41)]
    [InlineData(new[] { 0, 30, 31 }, 31)]
    public void Median_of_positive_runtimes_rounds_halves_up(int[] minutes, int? expected) =>
        Runtimes.Median(minutes.Select(m => (int?)m).Append(null)).Should().Be(expected);

    [Theory]
    [InlineData(new[] { 0, 90, 1, 40, 1, 44 }, 42)]
    [InlineData(new[] { 0, 90, 0, 30, 1, 0 }, 60)]
    [InlineData(new int[0], null)]
    public void Show_median_leaves_out_specials_unless_they_are_all_there_is(int[] seasonMinutePairs, int? expected) =>
        Runtimes.ShowMedian(seasonMinutePairs.Chunk(2).Select(p => (p[0], (int?)p[1]))).Should().Be(expected);

    [Theory]
    [InlineData(null, null)]
    [InlineData(0.0, null)]
    [InlineData(89.0, 1)]
    [InlineData(90.0, 2)]
    [InlineData(7020.0, 117)]
    public void Minutes_from_probed_seconds(double? seconds, int? expected) =>
        Runtimes.FromSeconds(seconds).Should().Be(expected);
}
