using System.Net;
using System.Net.Sockets;
using System.Text;
using MediaMan.Core.Modules;

namespace MediaMan.Torrents.Network;

/// <summary>
/// The leak check (SPEC §7.8): asks a "what is my IP" endpoint that replies with the caller's address as plain text, once over
/// the default route and once over the same bound or SOCKS5 sockets the engine uses.
/// </summary>
public sealed class HttpPublicIpProbe(Func<Uri> endpoint) : IPublicIpProbe
{
    /// <summary>IPv4-only, so both routes are always compared in the same address family.</summary>
    public static readonly Uri DefaultEndpoint = new("https://api.ipify.org");

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // An address in text is at most 45 characters; anything longer isn't a reply we understand.
    private const int MaxReplyBytes = 64;

    public async Task<IPAddress> GetViaDefaultRouteAsync(CancellationToken ct)
    {
        // A system proxy would hide the address torrent sockets would leak from, so it's off here too.
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout };
        return await AskAsync(http, ct).ConfigureAwait(false);
    }

    public async Task<IPAddress> GetViaTorrentPathAsync(TorrentNetworkConfig net, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(net);
        using var http = PathFactories.CreateHttpClient(net, new ConnectionAudit());
        http.Timeout = Timeout;
        return await AskAsync(http, ct).ConfigureAwait(false);
    }

    private async Task<IPAddress> AskAsync(HttpClient http, CancellationToken ct)
    {
        using var response = await http.GetAsync(endpoint(), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[MaxReplyBytes + 1];
            var length = 0;
            int read;
            while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false)) > 0)
            {
                length += read;
            }

            var text = Encoding.ASCII.GetString(buffer, 0, length).Trim();
            // TryParse also takes short IPv4 forms ("1" is 0.0.0.1), so an IPv4 reply must read back as written.
            return length <= MaxReplyBytes && IPAddress.TryParse(text, out var address)
                && (address.AddressFamily != AddressFamily.InterNetwork || address.ToString() == text)
                ? address
                : throw new FormatException("The leak-check endpoint didn't reply with an IP address.");
        }
    }
}
