using MediaMan.Core.Modules;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Tests.Http;

public class HttpIndexerHttpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Never answers, so only a timeout or the caller's cancellation ends the request.</summary>
    private sealed class SilentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task The_options_timeout_ends_the_request_as_HttpClient_would()
    {
        using var http = new HttpIndexerHttp(new SilentHandler());

        var thrown = await FluentActions.Awaiting(() => http.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "https://site.invalid/"), new IndexerHttpOptions(false, TimeSpan.FromMilliseconds(50)), Ct))
            .Should().ThrowAsync<TaskCanceledException>();
        thrown.Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_reported_as_a_timeout()
    {
        using var http = new HttpIndexerHttp(new SilentHandler());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(50);

        var thrown = await FluentActions.Awaiting(() => http.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "https://site.invalid/"), new IndexerHttpOptions(false, TimeSpan.FromMinutes(1)), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        thrown.Which.InnerException.Should().NotBeOfType<TimeoutException>();
    }
}
