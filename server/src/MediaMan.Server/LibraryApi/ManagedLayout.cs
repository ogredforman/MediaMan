using System.Buffers;
using System.Text.RegularExpressions;

namespace MediaMan.Server.LibraryApi;

/// <summary>
/// Where imported files go under a Managed library's root: <c>Movies/Title (Year)/</c> and
/// <c>Shows/Title (Year)/Season NN/</c> (SPEC §7.7 step 3). Only ever applied to a Managed root.
/// </summary>
public static partial class ManagedLayout
{
    // Windows' invalid file name characters on every OS, so a library copied between systems stays readable.
    private static readonly SearchValues<char> _invalid = SearchValues.Create(
        "<>\"/\\|?*" + new string([.. Enumerable.Range(0, 32).Select(c => (char)c)]));

    public static string MovieFolder(string root, string name, int? year) =>
        Path.Combine(root, "Movies", FolderName(name, year));

    public static string SeasonFolder(string root, string name, int? year, int season) =>
        Path.Combine(root, "Shows", FolderName(name, year), $"Season {season:00}");

    /// <summary><c>Title (Year)</c> with the characters no file system takes removed, e.g. <c>Mission: Impossible</c> → <c>Mission - Impossible</c>.</summary>
    public static string FolderName(string name, int? year)
    {
        ArgumentNullException.ThrowIfNull(name);
        var spaced = Whitespace().Replace(name.Replace(": ", " - ", StringComparison.Ordinal).Replace(':', '-').Replace('/', '-'), " ");
        var safe = Whitespace().Replace(string.Concat(spaced.Where(c => !_invalid.Contains(c))), " ").Trim().Trim('.').Trim();
        if (safe.Length == 0)
        {
            safe = "Untitled";
        }

        return year is { } y ? $"{safe} ({y})" : safe;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
