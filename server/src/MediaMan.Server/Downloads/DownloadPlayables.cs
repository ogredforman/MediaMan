using System.Collections.Concurrent;
using MediaMan.Core.Domain;
using MediaMan.Data;

namespace MediaMan.Server.Downloads;

/// <summary>
/// Each download's file-to-playable map as last sent, so the engine's frequent updates don't rerun the join. It changes
/// only when a scan links files or a Fix match relinks one, which writes it here (<see cref="DownloadService.AnnouncePlayableAsync"/>), or when
/// the download's state changes.
/// </summary>
public sealed class DownloadPlayables
{
    private readonly ConcurrentDictionary<Guid, Dictionary<int, Guid>> _byDownload = new();

    public async Task<Dictionary<int, Guid>> GetAsync(MediaManDbContext db, Download row, bool refresh, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!refresh && _byDownload.TryGetValue(row.Id, out var cached))
        {
            return cached;
        }

        var fresh = (await DownloadService.PlayablesAsync(db, [row], ct)).GetValueOrDefault(row.Id) ?? [];
        Set(row.Id, fresh);
        return fresh;
    }

    public void Set(Guid downloadId, Dictionary<int, Guid> playables) => _byDownload[downloadId] = playables;

    public void Forget(Guid downloadId) => _byDownload.TryRemove(downloadId, out _);
}
