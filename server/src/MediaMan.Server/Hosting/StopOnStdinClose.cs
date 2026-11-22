namespace MediaMan.Server.Hosting;

/// <summary>
/// Stops the server when its standard input reaches end of file (<see cref="ServerOptions.StopWhenStdinCloses"/>). The
/// desktop app holds a pipe to it: closing that pipe is a clean stop on every OS (Windows has no SIGTERM), and when the
/// app dies the pipe closes with it, so the server never outlives it (PLAN 3.5.15).
/// </summary>
public sealed partial class StopOnStdinClose(Stream input, IHostApplicationLifetime lifetime, ILogger<StopOnStdinClose> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A blocking read on its own thread: console streams ignore cancellation, so the wait for it is what's cancelled.
        var eof = Task.Factory.StartNew(ReadToEnd, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await eof.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        LogInputClosed(logger);
        lifetime.StopApplication();
    }

    private void ReadToEnd()
    {
        var buffer = new byte[256];
        try
        {
            while (input.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        }
        catch (IOException)
        {
            // A broken pipe is the app going away too.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The desktop app closed its pipe to the server; stopping.")]
    private static partial void LogInputClosed(ILogger logger);
}
