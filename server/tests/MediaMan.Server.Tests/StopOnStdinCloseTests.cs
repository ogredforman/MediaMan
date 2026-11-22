using System.IO.Pipes;
using MediaMan.Server.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaMan.Server.Tests;

/// <summary>The server stops when the desktop app closes its stdin pipe, or the app dies with it (PLAN 3.5.15).</summary>
public sealed class StopOnStdinCloseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Stops_the_server_when_the_pipe_closes()
    {
        using var writer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var reader = new AnonymousPipeClientStream(PipeDirection.In, writer.ClientSafePipeHandle);
        var lifetime = new RecordingLifetime();
        using var service = new StopOnStdinClose(reader, lifetime, NullLogger<StopOnStdinClose>.Instance);
        await service.StartAsync(Ct);
        writer.WriteByte(1);
        Assert.False(lifetime.StopRequested.Task.IsCompleted);

        writer.Dispose();

        await lifetime.StopRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task Stops_promptly_without_stopping_the_server_when_the_host_stops_first()
    {
        using var writer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var reader = new AnonymousPipeClientStream(PipeDirection.In, writer.ClientSafePipeHandle);
        var lifetime = new RecordingLifetime();
        using var service = new StopOnStdinClose(reader, lifetime, NullLogger<StopOnStdinClose>.Instance);
        await service.StartAsync(Ct);

        await service.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.False(lifetime.StopRequested.Task.IsCompleted);
    }

    private sealed class RecordingLifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource StopRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => StopRequested.TrySetResult();
    }
}
