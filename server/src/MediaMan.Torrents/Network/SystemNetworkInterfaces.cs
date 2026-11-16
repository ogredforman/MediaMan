using System.Net;
using System.Net.NetworkInformation;
using MediaMan.Core.Modules;

namespace MediaMan.Torrents.Network;

/// <summary>The OS network adapters, through <see cref="NetworkInterface"/> (a GUID id on Windows, the adapter name on Linux and macOS).</summary>
public sealed class SystemNetworkInterfaces : INetworkInterfaces
{
    public IReadOnlyList<NetInterface> List() => [.. NetworkInterface.GetAllNetworkInterfaces().Select(ToNet)];

    public NetInterface? Get(string id) =>
        NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == id) is { } adapter && ToNet(adapter) is { IsUp: true } net
            ? net
            : null;

    // Linux reports loopback, WireGuard and tun adapters as Unknown rather than Up, yet they carry traffic once addressed.
    private static NetInterface ToNet(NetworkInterface n)
    {
        var properties = n.GetIPProperties();
        IReadOnlyList<IPAddress> addresses = [.. properties.UnicastAddresses.Select(a => a.Address)];
        var isUp = n.OperationalStatus == OperationalStatus.Up || (n.OperationalStatus == OperationalStatus.Unknown && addresses.Count > 0);
        return new(n.Id, n.Name, isUp, addresses, n.Description, [.. properties.DnsAddresses]);
    }
}
