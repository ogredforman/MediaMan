using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MediaMan.Core.Modules;
using MonoTorrent.Connections;
using ReusableTasks;

namespace MediaMan.Torrents.Network;

/// <summary>Outbound peer TCP from the bound address only.</summary>
internal sealed class BoundConnector(IPAddress bind, ConnectionAudit audit) : ISocketConnector
{
    public async ReusableTask<Socket> ConnectAsync(Uri uri, CancellationToken token)
    {
        var target = PathFactories.ParsePeer(uri);
        var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            // Opted out of the VPN (bound to any): an IPv6 peer needs the IPv6 any address.
            var local = bind.Equals(IPAddress.Any) && target.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : bind;
            socket.Bind(new IPEndPoint(local, 0));
            audit.Count(ConnectionAudit.Peer);
            await socket.ConnectAsync(target, token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>Outbound peer TCP through a SOCKS5 proxy (RFC 1928 CONNECT, RFC 1929 username and password).</summary>
internal sealed class Socks5Connector(Socks5Proxy proxy, ConnectionAudit audit) : ISocketConnector
{
    public async ReusableTask<Socket> ConnectAsync(Uri uri, CancellationToken token)
    {
        var target = PathFactories.ParsePeer(uri);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            audit.Count(ConnectionAudit.Peer);
            await socket.ConnectAsync(proxy.Host, proxy.Port, token);
            var auth = proxy.Username is not null;
            await SendAsync(socket, auth ? [5, 2, 0, 2] : [5, 1, 0], token);
            var hello = await ReceiveAsync(socket, 2, token);
            if (hello[0] != 5 || hello[1] == 0xFF)
            {
                throw new IOException("The SOCKS5 proxy refused every authentication method.");
            }

            if (hello[1] == 2)
            {
                var user = Encoding.UTF8.GetBytes(proxy.Username ?? "");
                var password = Encoding.UTF8.GetBytes(proxy.Password ?? "");
                if (user.Length > 255 || password.Length > 255)
                {
                    throw new IOException("The SOCKS5 username and password must each be at most 255 bytes. Shorten them in the VPN settings.");
                }

                await SendAsync(socket, [1, (byte)user.Length, .. user, (byte)password.Length, .. password], token);
                if ((await ReceiveAsync(socket, 2, token))[1] != 0)
                {
                    throw new IOException("The SOCKS5 proxy rejected the username or password.");
                }
            }

            var address = target.Address.GetAddressBytes();
            var port = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(port, (ushort)target.Port);
            await SendAsync(socket, [5, 1, 0, (byte)(address.Length == 4 ? 1 : 4), .. address, .. port], token);
            var reply = await ReceiveAsync(socket, 4, token);
            if (reply[1] != 0)
            {
                throw new IOException($"The SOCKS5 proxy couldn't connect to the peer (code {reply[1]}).");
            }

            var rest = reply[3] switch
            {
                1 => 4,
                4 => 16,
                3 => (await ReceiveAsync(socket, 1, token))[0],
                _ => throw new IOException("The SOCKS5 proxy sent a reply MediaMan doesn't understand."),
            };
            await ReceiveAsync(socket, rest + 2, token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task SendAsync(Socket socket, byte[] data, CancellationToken ct) =>
        await socket.SendAsync(data, SocketFlags.None, ct);

    private static async Task<byte[]> ReceiveAsync(Socket socket, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        for (var got = 0; got < count;)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(got), SocketFlags.None, ct);
            if (read == 0)
            {
                throw new IOException("The SOCKS5 proxy closed the connection.");
            }

            got += read;
        }

        return buffer;
    }
}

/// <summary>
/// Windows reports an ICMP port-unreachable from a dead node as WSAECONNRESET on the next UDP receive, which stops
/// MonoTorrent's DHT receive loop for good. Turning off SIO_UDP_CONNRESET is the standard fix (ADR 0012).
/// </summary>
internal sealed class WindowsSafeDhtListener(IPEndPoint endpoint) : MonoTorrent.Connections.Dht.DhtListener(endpoint)
{
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    // MonoTorrent 3.0.2 keeps the socket in a private property; the pinned version is checked by a test.
    private static readonly System.Reflection.PropertyInfo? _client = typeof(MonoTorrent.Connections.UdpListener)
        .GetProperty("Client", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    /// <summary>True when the socket could be reached to turn the reset off (always true off Windows).</summary>
    public bool Patched { get; private set; } = !OperatingSystem.IsWindows();

    protected override void Start(CancellationToken token)
    {
        base.Start(token);
        if (OperatingSystem.IsWindows() && _client?.GetValue(this) is UdpClient client)
        {
            client.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            Patched = true;
        }
    }
}
