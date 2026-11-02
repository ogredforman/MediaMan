using System.Net;
using System.Net.Sockets;
using System.Text;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Torrents.Network;

namespace MediaMan.Torrents.Tests;

/// <summary>The real <see cref="INetworkInterfaces"/> and <see cref="IPublicIpProbe"/>, on loopback only.</summary>
public sealed class NetworkAdapterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Lists_the_loopback_adapter_and_gets_it_by_id()
    {
        var loopback = new SystemNetworkInterfaces().List()
            .First(n => n.Addresses.Any(IPAddress.IsLoopback));

        new SystemNetworkInterfaces().Get(loopback.Id).Should().NotBeNull()
            .And.Subject.As<NetInterface>().Addresses.Should().Contain(a => IPAddress.IsLoopback(a));
    }

    [Fact]
    public void A_missing_adapter_is_null()
    {
        new SystemNetworkInterfaces().Get("no-such-adapter").Should().BeNull();
    }

    [Fact]
    public async Task The_default_route_and_a_bound_path_report_their_own_source_addresses()
    {
        Swarm.SkipUnlessLoopbackAddresses();
        using var echo = new EchoServer();
        var probe = new HttpPublicIpProbe(() => echo.Uri);

        (await probe.GetViaDefaultRouteAsync(Ct)).Should().Be(IPAddress.Loopback);
        (await probe.GetViaTorrentPathAsync(new TorrentNetworkConfig(VpnMode.Interface, Swarm.Leecher, null), Ct))
            .Should().Be(Swarm.Leecher);
    }

    [Fact]
    public async Task A_socks5_path_reports_the_proxy_side_address()
    {
        Swarm.SkipUnlessLoopbackAddresses();
        using var echo = new EchoServer();
        using var relay = new Socks5Relay();
        var probe = new HttpPublicIpProbe(() => echo.Uri);
        var net = new TorrentNetworkConfig(VpnMode.Socks5, null, new Socks5Proxy("127.0.0.1", relay.Port, Socks5Relay.User, Socks5Relay.Password));

        (await probe.GetViaTorrentPathAsync(net, Ct)).Should().Be(Swarm.ProxyOut);
        relay.Connections.Should().Be(1);
    }

    [Theory]
    [InlineData("200 OK", "not an address")]
    [InlineData("200 OK", "")]
    [InlineData("200 OK", "1")]
    [InlineData("200 OK", "10.1")]
    [InlineData("500 Internal Server Error", "203.0.113.10")]
    public async Task A_reply_that_is_not_an_address_throws(string status, string body)
    {
        using var echo = new EchoServer(status, body);
        var probe = new HttpPublicIpProbe(() => echo.Uri);

        await FluentActions.Awaiting(() => probe.GetViaDefaultRouteAsync(Ct)).Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task An_oversized_reply_throws_even_when_it_starts_with_an_address()
    {
        using var echo = new EchoServer("200 OK", "203.0.113.10" + new string(' ', 100));
        var probe = new HttpPublicIpProbe(() => echo.Uri);

        await FluentActions.Awaiting(() => probe.GetViaDefaultRouteAsync(Ct)).Should().ThrowAsync<FormatException>();
    }

    /// <summary>A plain-HTTP "what is my IP" server on 127.0.0.1: replies with the caller's address, or a fixed reply.</summary>
    private sealed class EchoServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public EchoServer(string status = "200 OK", string? body = null)
        {
            _listener.Start();
            _ = ServeAsync(status, body);
        }

        public Uri Uri => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }

        private async Task ServeAsync(string status, string? body)
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    var request = new StringBuilder();
                    var buffer = new byte[1024];
                    while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read == 0)
                        {
                            break;
                        }

                        request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    var reply = body ?? ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();
                    var bytes = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status}\r\nContent-Type: text/plain\r\nContent-Length: {reply.Length}\r\nConnection: close\r\n\r\n{reply}");
                    await stream.WriteAsync(bytes, _stop.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // Stopped.
            }
        }
    }
}
