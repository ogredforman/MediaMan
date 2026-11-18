using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MediaMan.Torrents.Tests;

/// <summary>
/// A DNS server on 127.0.0.1 that answers A and AAAA queries from canned records of that family (an alias answers with a CNAME, then the target's A
/// records behind a compression pointer, as recursive servers do), says NXDOMAIN for anything else, and records who asked what.
/// With <see cref="Silent"/> it reads queries and never answers; with <see cref="SilentFor"/> it ignores only that family's queries.
/// </summary>
internal sealed class FakeDnsServer : IDisposable
{
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly ConcurrentDictionary<string, IPAddress[]> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();

    public FakeDnsServer() => _ = ServeAsync();

    public IPEndPoint EndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

    public ConcurrentQueue<(IPAddress From, string Name)> Queries { get; } = new();

    public bool Silent { get; init; }

    public AddressFamily? SilentFor { get; init; }

    public FakeDnsServer Answer(string name, params IPAddress[] addresses)
    {
        _records[name] = addresses;
        return this;
    }

    public FakeDnsServer Alias(string name, string target)
    {
        _aliases[name] = target;
        return this;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _udp.Dispose();
        _stop.Dispose();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                var received = await _udp.ReceiveAsync(_stop.Token);
                var (name, questionEnd) = ReadName(received.Buffer, 12);
                Queries.Enqueue((received.RemoteEndPoint.Address, name));
                var family = BinaryPrimitives.ReadUInt16BigEndian(received.Buffer.AsSpan(questionEnd)) == 28 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
                if (!Silent && SilentFor != family)
                {
                    await _udp.SendAsync(Reply(received.Buffer, name, questionEnd + 4, family), received.RemoteEndPoint, _stop.Token);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private byte[] Reply(byte[] query, string name, int questionEnd, AddressFamily family)
    {
        var alias = _aliases.GetValueOrDefault(name);
        var addresses = _records.GetValueOrDefault(alias ?? name)?.Where(a => a.AddressFamily == family).ToArray();
        var reply = new List<byte>(query[..questionEnd]);
        reply[2] = 0x81; // response, recursion desired
        reply[3] = (byte)(addresses is null ? 0x83 : 0x80); // recursion available; NXDOMAIN without records
        var answers = (addresses?.Length ?? 0) + (alias is null || addresses is null ? 0 : 1);
        reply[6] = (byte)(answers >> 8);
        reply[7] = (byte)answers;
        ushort owner = 0xC00C; // a pointer to the question's name
        if (alias is not null && addresses is not null)
        {
            var target = Labels(alias);
            reply.AddRange(Record(owner, 5, target));
            owner = (ushort)(0xC000 | (reply.Count - target.Length));
        }

        foreach (var address in addresses ?? [])
        {
            reply.AddRange(Record(owner, family == AddressFamily.InterNetworkV6 ? (ushort)28 : (ushort)1, address.GetAddressBytes()));
        }

        return [.. reply];
    }

    private static byte[] Record(ushort owner, ushort type, byte[] data)
    {
        var record = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt16BigEndian(record, owner);
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(2), type);
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32BigEndian(record.AsSpan(6), 60);
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(10), (ushort)data.Length);
        data.CopyTo(record.AsSpan(12));
        return record;
    }

    private static byte[] Labels(string name) =>
        [.. name.Split('.').SelectMany(l => new[] { (byte)l.Length }.Concat(Encoding.ASCII.GetBytes(l))), 0];

    private static (string Name, int End) ReadName(byte[] buffer, int at)
    {
        var labels = new List<string>();
        while (buffer[at] != 0)
        {
            labels.Add(Encoding.ASCII.GetString(buffer, at + 1, buffer[at]));
            at += 1 + buffer[at];
        }

        return (string.Join('.', labels), at + 1);
    }
}
