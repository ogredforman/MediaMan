namespace MediaMan.Library.Importing;

/// <summary>Runtime arithmetic shared by the importer and the library API (SPEC §11: show a runtime whenever one is known).</summary>
public static class Runtimes
{
    /// <summary>The median of the positive runtimes, halves rounded up; null when there are none.</summary>
    public static int? Median(IEnumerable<int?> minutes)
    {
        int[] known = [.. minutes.OfType<int>().Where(m => m > 0).Order()];
        if (known.Length == 0)
        {
            return null;
        }

        var middle = known.Length / 2;
        return known.Length % 2 == 1 ? known[middle] : (known[middle - 1] + known[middle] + 1) / 2;
    }

    /// <summary>Whole minutes from a probed duration in seconds; null when unknown or not positive.</summary>
    public static int? FromSeconds(double? seconds) =>
        seconds is > 0 ? (int)Math.Round(seconds.Value / 60, MidpointRounding.AwayFromZero) : null;
}
