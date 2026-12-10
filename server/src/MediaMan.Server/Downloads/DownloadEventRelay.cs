using System.Threading.Channels;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Server.Events;
using MediaMan.Server.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MediaMan.Server.Downloads;

/// <summary>
/// Turns the engine's progress, completion and error events into <c>download.updated</c> events, and records the
/// state on the <c>Download</c> row when it changes, so the list stays right while the engine isn't running.
/// A finished download is imported through <see cref="DownloadImporter"/>: on its updates, and on startup for one that
/// finished while the server was down.
/// </summary>
public sealed partial class DownloadEventRelay : BackgroundService
{
    private readonly ITorrentEngine _engine;
    private readonly IServiceScopeFactory _scopes;
    private readonly EventBroadcaster _events;
    private readonly ILogger<DownloadEventRelay> _logger;
    private bool _sweptWithEngine;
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
        try
        {
            await ImportFinishedAsync(stoppingToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogSweepFailed(_logger, e);
        }

        await foreach (var status in _changes.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await RelayAsync(status, stoppingToken);
                if (!_sweptWithEngine)
                {
                    // The startup sweep ran before the VPN gate started the engine, so it couldn't move waiting files.
                    // Set after it succeeds, so a failed sweep runs again on the next update.
                    await ImportFinishedAsync(stoppingToken);
                    _sweptWithEngine = true;
                }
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

        var changed = row.State != status.State;
        if (changed)
        {
            row.State = status.State;
            row.Progress = Math.Clamp(status.Progress, 0, 1);
            await db.SaveChangesAsync(ct);
        }

        var downloadDirectory = scope.ServiceProvider.GetRequiredService<IOptions<MediaManOptions>>().Value.DownloadDirectory;
        _events.Publish(DownloadService.UpdatedEventType, DownloadDto.From(row, status, downloadDirectory, await scope.ServiceProvider.GetRequiredService<DownloadPlayables>().GetAsync(db, row, refresh: changed, ct)), Permissions.DownloadsCreate);
        await scope.ServiceProvider.GetRequiredService<DownloadImporter>().ProcessAsync(row, status.State, ct);
    }

    private async Task ImportFinishedAsync(CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        var importer = scope.ServiceProvider.GetRequiredService<DownloadImporter>();
        foreach (var row in await db.Downloads.Where(d => d.State == DownloadState.Seeding || d.State == DownloadState.Completed).ToListAsync(ct))
        {
            await importer.ProcessAsync(row, row.State, ct);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Finished downloads couldn't be checked for import on startup")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The update of torrent {InfoHash} couldn't be relayed")]
    private static partial void LogRelayFailed(ILogger logger, string infoHash, Exception exception);
}
