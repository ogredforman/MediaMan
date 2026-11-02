using System.Threading.Channels;
using MediaMan.Core;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Server.Events;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.Downloads;

/// <summary>
/// Turns the engine's progress, completion and error events into <c>download.updated</c> events, and records the
/// state on the <c>Download</c> row when it changes, so the list stays right while the engine isn't running.
/// </summary>
public sealed partial class DownloadEventRelay : BackgroundService
{
    private readonly ITorrentEngine _engine;
    private readonly IServiceScopeFactory _scopes;
    private readonly EventBroadcaster _events;
    private readonly ILogger<DownloadEventRelay> _logger;
    private readonly Channel<TorrentStatus> _changes = Channel.CreateUnbounded<TorrentStatus>(new UnboundedChannelOptions { SingleReader = true });

    public DownloadEventRelay(ITorrentEngine engine, IServiceScopeFactory scopes, EventBroadcaster events, ILogger<DownloadEventRelay> logger)
    {
        _engine = engine;
        _scopes = scopes;
        _events = events;
        _logger = logger;
        _engine.Changed += OnChanged;
    }

    public override void Dispose()
    {
        _engine.Changed -= OnChanged;
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var status in _changes.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await RelayAsync(status, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogRelayFailed(_logger, status.InfoHash.Hex, e);
            }
        }
    }

    private void OnChanged(object? sender, TorrentEvent e) => _changes.Writer.TryWrite(e.Status);

    private async Task RelayAsync(TorrentStatus status, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        var row = await db.Downloads.SingleOrDefaultAsync(d => d.InfoHash == status.InfoHash, ct);
        if (row is null)
        {
            return; // added a moment ago and its row isn't saved yet, or removed: the add or remove sends its own event
        }

        if (await DownloadService.SkipDangerousAsync(db, _engine, row, status, ct))
        {
            status = _engine.GetAll().FirstOrDefault(s => s.InfoHash == status.InfoHash) ?? status;
        }

        if (row.State != status.State)
        {
            row.State = status.State;
            row.Progress = Math.Clamp(status.Progress, 0, 1);
            await db.SaveChangesAsync(ct);
        }

        _events.Publish(DownloadService.UpdatedEventType, DownloadDto.From(row, status), Permissions.DownloadsCreate);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The update of torrent {InfoHash} couldn't be relayed")]
    private static partial void LogRelayFailed(ILogger logger, string infoHash, Exception exception);
}
