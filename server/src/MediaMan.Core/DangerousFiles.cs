namespace MediaMan.Core;

/// <summary>Files a download skips and flags because they could run code if opened (SPEC §5 Never execute downloads).</summary>
public static class DangerousFiles
{
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(
        [".exe", ".msi", ".bat", ".cmd", ".scr", ".lnk", ".ps1", ".vbs", ".js", ".jar", ".com", ".pif"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="path"/> (a torrent path, '/' or '\' separated) has a dangerous extension. Trailing dots and
    /// spaces are ignored, because Windows drops them and would run <c>setup.exe.</c> as <c>setup.exe</c>.
    /// </summary>
    public static bool Is(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = path.TrimEnd('.', ' ');
        var dot = name.LastIndexOf('.');
        return dot > name.LastIndexOfAny(['/', '\\']) && Extensions.Contains(name[dot..]);
    }
}
