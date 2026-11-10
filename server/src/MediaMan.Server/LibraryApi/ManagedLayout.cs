using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaMan.Server.LibraryApi;

/// <summary>
/// Where imported files go under a Managed library's root: <c>Movies/Title (Year)/</c> and
/// <c>Shows/Title (Year)/Season NN/</c> (SPEC §7.7 step 3). Only ever applied to a Managed root.
/// </summary>
public static partial class ManagedLayout
{
    // Under every file system's 255-unit name limit with room for " (Year)", and short enough to keep whole paths readable.
    private const int MaxTitleBytes = 120;

    // Windows' invalid file name characters on every OS, so a library copied between systems stays readable.
    private static readonly SearchValues<char> _invalid = SearchValues.Create(
        "<>\"/\\|?*" + new string([.. Enumerable.Range(0, 32).Select(c => (char)c)]));

    // Windows device names, reserved even with an extension (CON.txt); applied on every OS for the same reason.
    private static readonly FrozenSet<string> _reserved = new[] { "CON", "PRN", "AUX", "NUL", "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³" }
        .Concat(Enumerable.Range(0, 10).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" }))
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static string MovieFolder(string root, string name, int? year) =>
        Path.Combine(root, "Movies", FolderName(name, year));

    public static string SeasonFolder(string root, string name, int? year, int season) =>
        Path.Combine(root, "Shows", FolderName(name, year), $"Season {season:00}");

    /// <summary>
    /// <c>Title (Year)</c> with the characters no file system takes removed, e.g. <c>Mission: Impossible</c> → <c>Mission - Impossible</c>,
    /// the title cut to 120 UTF-8 bytes, and a Windows device name given a trailing <c>_</c> (<c>NUL</c> → <c>NUL_</c>).
    /// </summary>
    public static string FolderName(string name, int? year)
    {
        ArgumentNullException.ThrowIfNull(name);
        // Whitespace first, so tabs and newlines become spaces before control characters are dropped.
        var spaced = Whitespace().Replace(name.Replace(": ", " - ", StringComparison.Ordinal).Replace(':', '-').Replace('/', '-'), " ");
        var safe = Clean(Truncate(Clean(string.Concat(spaced.Where(c => !_invalid.Contains(c))))));
        if (safe.Length == 0)
        {
            safe = "Untitled";
        }

        var folder = year is { } y ? $"{safe} ({y})" : safe;
        var stem = folder.Split('.')[0].TrimEnd(' ');
        return _reserved.Contains(stem) ? folder.Insert(stem.Length, "_") : folder;
    }

    private static string Clean(string name) => Whitespace().Replace(name, " ").Trim().Trim('.').Trim();

    // Whole text elements only, so a cut never splits a surrogate pair or a combining sequence.
    private static string Truncate(string name)
    {
        if (Encoding.UTF8.GetByteCount(name) <= MaxTitleBytes)
        {
            return name;
        }

        var kept = new StringBuilder();
        var bytes = 0;
        var elements = StringInfo.GetTextElementEnumerator(name);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            bytes += Encoding.UTF8.GetByteCount(element);
            if (bytes > MaxTitleBytes)
            {
                break;
            }

            kept.Append(element);
        }

        return kept.ToString();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
