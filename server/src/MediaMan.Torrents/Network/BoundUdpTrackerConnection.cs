using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MonoTorrent;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.Trackers;
using ReusableTasks;

namespace MediaMan.Torrents.Network;

/// <summary>A BEP 15 UDP tracker client whose socket is bound to the torrent path, unlike MonoTorrent's own (ADR 0012).</summary>
internal sealed class BoundUdpTrackerConnection(Uri uri, IPAddress bind, int listenPort, ConnectionAudit audit) : ITrackerConnection
{
    private const long ProtocolId = 0x41727101980;
    private static readonly TimeSpan _connectionIdLifetime = TimeSpan.FromMinutes(1);
    private long _connectionId;
    private long? _connectedAt;

    public bool CanScrape => false;

    public Uri Uri => uri;

    public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest parameters, CancellationToken token)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(bind, 0));
            // shortcut: the OS resolver, not the bound address, resolves the tracker name, and only IPv4 trackers are tried; see PathFactories.
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, AddressFamily.InterNetwork, token);
            if (addresses.Length == 0)
            {
                throw new IOException($"No IPv4 address for tracker {uri.Host}.");
            }

            var server = new IPEndPoint(addresses[0], uri.Port);
            audit.Count(ConnectionAudit.UdpTracker);
            if (_connectedAt is not { } at || Stopwatch.GetElapsedTime(at) > _connectionIdLifetime)
            {
                var connect = new byte[16];
                BinaryPrimitives.WriteInt64BigEndian(connect, ProtocolId);
                var response = await RoundTripAsync(udp, server, connect, 0, token);
                _connectionId = BinaryPrimitives.ReadInt64BigEndian(response.AsSpan(8));
                _connectedAt = Stopwatch.GetTimestamp();
            }

            var infoHash = parameters.InfoHashes.V1OrV2;
            var announce = new byte[98];
            BinaryPrimitives.WriteInt64BigEndian(announce, _connectionId);
            infoHash.Span[..20].CopyTo(announce.AsSpan(16));
            parameters.PeerId.Span[..20].CopyTo(announce.AsSpan(36));
            BinaryPrimitives.WriteInt64BigEndian(announce.AsSpan(56), parameters.BytesDownloaded);
            BinaryPrimitives.WriteInt64BigEndian(announce.AsSpan(64), parameters.BytesLeft);
            BinaryPrimitives.WriteInt64BigEndian(announce.AsSpan(72), parameters.BytesUploaded);
            BinaryPrimitives.WriteInt32BigEndian(announce.AsSpan(80), parameters.ClientEvent switch
            {
                TorrentEvent.Completed => 1,
                TorrentEvent.Started => 2,
                TorrentEvent.Stopped => 3,
                _ => 0,
            });
            BinaryPrimitives.WriteInt32BigEndian(announce.AsSpan(88), parameters.Key);
            // num_want: BEP 15 allows -1 for "default", but some trackers (MonoTorrent's own) drop such announces.
            BinaryPrimitives.WriteInt32BigEndian(announce.AsSpan(92), 200);
            BinaryPrimitives.WriteUInt16BigEndian(announce.AsSpan(96), (ushort)listenPort);
            var reply = await RoundTripAsync(udp, server, announce, 1, token);

            var interval = TimeSpan.FromSeconds(BinaryPrimitives.ReadInt32BigEndian(reply.AsSpan(8)));
            var peers = new List<PeerInfo>();
            for (var i = 20; i + 6 <= reply.Length; i += 6)
            {
                var ip = new IPAddress(reply.AsSpan(i, 4));
                peers.Add(new PeerInfo(new Uri($"ipv4://{ip}:{BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(i + 4))}")));
            }

            return new AnnounceResponse(TrackerState.Ok, new() { [infoHash] = peers }, null, interval, new(), "", "");
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return new AnnounceResponse(TrackerState.Offline, new(), null, null, new(), "", e.Message);
        }
    }

    public ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest parameters, CancellationToken token) =>
        ReusableTask.FromResult(new ScrapeResponse(TrackerState.Offline, new(), "", "Scrape is not supported."));

    private static async Task<byte[]> RoundTripAsync(UdpClient udp, IPEndPoint server, byte[] request, int action, CancellationToken ct)
    {
        var transactionId = Random.Shared.Next();
        // connect and announce both carry the action at 8 and the transaction id at 12
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(8), action);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(12), transactionId);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await udp.SendAsync(request, server, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    var response = (await udp.ReceiveAsync(timeout.Token)).Buffer;
                    if (response.Length < 8 || BinaryPrimitives.ReadInt32BigEndian(response.AsSpan(4)) != transactionId)
                    {
                        continue;
                    }

                    var got = BinaryPrimitives.ReadInt32BigEndian(response);
                    if (got == 3)
                    {
                        throw new IOException(Encoding.UTF8.GetString(response, 8, response.Length - 8));
                    }

                    if (got == action && response.Length >= (action == 0 ? 16 : 20))
                    {
                        return response;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        throw new TimeoutException("The UDP tracker did not answer.");
    }
}
