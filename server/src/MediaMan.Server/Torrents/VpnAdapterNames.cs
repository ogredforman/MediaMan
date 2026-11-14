using System.Text.RegularExpressions;

namespace MediaMan.Server.Torrents;

/// <summary>
/// Name-based VPN adapter suggestions for "Detect my VPN" (SPEC §7.8), the fallback when no adapter appears while the
/// user turns the VPN on. Whole words only, so "Teredo Tunneling Pseudo-Interface" isn't one.
/// </summary>
public static partial class VpnAdapterNames
{
    public static bool LooksLikeVpn(string name, string description) => Pattern().IsMatch(name) || Pattern().IsMatch(description);

    [GeneratedRegex(@"\b(wireguard|wintun|nordlynx|tap|tunnel|u?tun\d*|wg\d+|proton\d*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
