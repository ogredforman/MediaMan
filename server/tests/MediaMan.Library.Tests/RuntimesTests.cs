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
    [InlineData(null, null)]
    [InlineData(0.0, null)]
    [InlineData(89.0, 1)]
    [InlineData(90.0, 2)]
    [InlineData(7020.0, 117)]
    public void Minutes_from_probed_seconds(double? seconds, int? expected) =>
        Runtimes.FromSeconds(seconds).Should().Be(expected);
}
