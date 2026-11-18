using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;

namespace MediaMan.Torrents.Network;

/// <summary>
/// Looks up tracker and DHT router names without leaving the torrent path (SPEC §7.8). In Interface mode a DNS query goes
/// from a socket bound to the VPN address to the DNS servers only the VPN adapter lists, and with none nothing is looked
/// up, so a name never reaches a resolver outside the tunnel. Opt-out mode uses the OS resolver. SOCKS5 needs neither: the
/// proxy resolves names.
/// </summary>
internal sealed class PathResolver(TorrentNetworkConfig net, ConnectionAudit audit)
{
    public const string NoDnsServer =
        "Tracker names can't be looked up because the VPN adapter has no DNS server of its own. Turn on your VPN app's DNS option (in a WireGuard config, a DNS = line) and reconnect.";

    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(2);

    /// <summary>True in opt-out mode, where names go to the OS resolver.</summary>
    public bool UsesOsResolver => net.Mode == VpnMode.NoneAccepted;

    /// <summary>The <paramref name="family"/> (A or AAAA) addresses of <paramref name="host"/>; empty when the name doesn't exist. Throws <see cref="IOException"/> when it can't be looked up.</summary>
    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct, AddressFamily family = AddressFamily.InterNetwork)
    {
        var bare = host.Trim('[', ']');
        // An IPv4 literal must round-trip: TryParse (and Uri.CheckHostName) take an all-digit name such as "123" as 0.0.0.123
        if (IPAddress.TryParse(bare, out var literal) && (literal.AddressFamily == AddressFamily.InterNetworkV6 || literal.ToString() == bare))
        {
            return literal.AddressFamily == family ? [literal] : [];
        }

        if (net.Mode == VpnMode.NoneAccepted)
        {
            return await Dns.GetHostAddressesAsync(host, family, ct);
        }

        if (net.Mode != VpnMode.Interface || net.DnsServers is not { Count: > 0 } servers)
        {
            throw new IOException(NoDnsServer);
        }

        var id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1);
        var query = Query(host, id, family);
        var bind = PathFactories.BindAddressOf(net);
        IOException? failure = null;
        foreach (var server in servers)
        {
            using var udp = new UdpClient(new IPEndPoint(bind, 0));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                audit.Count(ConnectionAudit.Dns);
                await udp.SendAsync(query, server, ct);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_wait);
                try
                {
                    while (true)
                    {
                        var reply = await udp.ReceiveAsync(timeout.Token);
                        if (reply.RemoteEndPoint.Equals(server) && Parse(reply.Buffer, id, family) is { } addresses)
                        {
                            return addresses;
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                }
                catch (IOException e)
                {
                    failure = e; // this server refused or garbled the answer: try the next one
                    break;
                }
            }
        }

        throw failure ?? new IOException($"The VPN's DNS server didn't answer for {host}. Check that the VPN is connected.");
    }

    /// <summary>A recursive A (or AAAA for IPv6) query for <paramref name="host"/> (RFC 1035 §4.1).</summary>
    internal static byte[] Query(string host, ushort id, AddressFamily family = AddressFamily.InterNetwork)
    {
        var name = host.TrimEnd('.');
        var labels = name.Split('.');
        if (name.Length is 0 or > 253 || labels.Any(l => l.Length is 0 or > 63 || !l.All(char.IsAscii)))
        {
            throw new IOException($"\"{host}\" isn't a host name that can be looked up.");
        }

        var query = new byte[name.Length + 18];
        BinaryPrimitives.WriteUInt16BigEndian(query, id);
        query[2] = 0x01; // recursion desired
        query[5] = 1;    // one question
        var at = 12;
        foreach (var label in labels)
        {
            query[at++] = (byte)label.Length;
            at += Encoding.ASCII.GetBytes(label, query.AsSpan(at));
        }

        query[at + 2] = family == AddressFamily.InterNetworkV6 ? (byte)28 : (byte)1; // after the root label: QTYPE AAAA or A
        query[at + 4] = 1; // QCLASS IN
        return query;
    }

    /// <summary>The answer's A (or AAAA) records (empty for a name that doesn't exist), or null for a datagram that isn't the answer.</summary>
    internal static IPAddress[]? Parse(byte[] reply, ushort id, AddressFamily family = AddressFamily.InterNetwork)
    {
        if (reply.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(reply) != id || (reply[2] & 0x80) == 0)
        {
            return null;
        }

        var code = reply[3] & 0x0F;
        if (code == 3)
        {
            return [];
        }

        if (code != 0)
        {
            throw new IOException($"The VPN's DNS server refused the lookup (code {code}).");
        }

        try
        {
            var span = reply.AsSpan();
            var at = 12;
            for (var q = BinaryPrimitives.ReadUInt16BigEndian(span[4..]); q > 0; q--)
            {
                at = SkipName(span, at) + 4;
            }

            // A recursive server puts the CNAME chain and the final A records together in the answer section.
            var (wanted, size) = family == AddressFamily.InterNetworkV6 ? (28, 16) : (1, 4);
            var found = new List<IPAddress>();
            for (var a = BinaryPrimitives.ReadUInt16BigEndian(span[6..]); a > 0; a--)
            {
                at = SkipName(span, at);
                var type = BinaryPrimitives.ReadUInt16BigEndian(span[at..]);
                var length = BinaryPrimitives.ReadUInt16BigEndian(span[(at + 8)..]);
                at += 10;
                if (type == wanted && length == size)
                {
                    found.Add(new IPAddress(span.Slice(at, size)));
                }

                at += length;
            }

            return [.. found];
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new IOException("The VPN's DNS server sent an answer that can't be read.", e);
        }
    }

    private static int SkipName(ReadOnlySpan<byte> reply, int at)
    {
        while (true)
        {
            var length = reply[at];
            if (length == 0)
            {
                return at + 1;
            }

            if ((length & 0xC0) == 0xC0)
            {
                return at + 2; // a compression pointer ends the name
            }

            at += 1 + length;
        }
    }
}
