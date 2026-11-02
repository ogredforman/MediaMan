using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Server.Events;
using MediaMan.Server.Hosting;
using MediaMan.Server.LibraryApi;
using MediaMan.Server.Torrents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MediaMan.Server.Downloads;

public enum DownloadFailure
{
    None,
    NotFound,
    TitleNotFound,
    VpnNotReady,
    InvalidSource,
    Duplicate,
}

/// <summary>The contract's <c>Download</c>; also the data of a <c>download.updated</c> event.</summary>
public sealed record DownloadDto(
    Guid Id,
    string InfoHash,
    string Name,
    string State,
    double Progress,
    long TotalBytes,
    long DownloadedBytes,
    long DownloadRateBytesPerSecond,
    long UploadRateBytesPerSecond,
    int Peers,
    int Seeds,
    double Ratio,
    long? EtaSeconds,
    string? Error,
    Guid? TargetTitleId,
    Guid RequestedBy,
    double? SeedRatioLimit,
    int? SeedTimeLimitHours,
    IReadOnlyList<DownloadFileDto> Files)
{
    /// <summary>The row with the engine's live status; without one (the engine isn't running) the live fields are zero.</summary>
    public static DownloadDto From(Download row, TorrentStatus? live) => new(
        row.Id,
        row.InfoHash.Hex,
        row.Name,
        Wire.Name(live?.State ?? row.State),
        Math.Clamp(live?.Progress ?? row.Progress, 0, 1),
        live?.TotalBytes ?? 0,
        live?.DownloadedBytes ?? 0,
        live?.DownloadRateBytesPerSecond ?? 0,
        live?.UploadRateBytesPerSecond ?? 0,
        live?.Peers ?? 0,
        live?.Seeds ?? 0,
        Math.Max(live?.Ratio ?? 0, 0),
        live?.Eta is { } eta ? (long)Math.Max(eta.TotalSeconds, 0) : null,
        live?.Error,
        row.TargetTitleId,
        row.RequestedBy,
        row.SeedRatioLimit,
        row.SeedTimeLimit is { } time ? (int)time.TotalHours : null,
        live is null ? [] : [.. live.Files.Select(f => new DownloadFileDto(f.Index, f.Path, f.SizeBytes, Math.Clamp(f.Progress, 0, 1), Wire.Name(f.Priority)))]);
}

public sealed record DownloadFileDto(int Index, string Path, long SizeBytes, double Progress, string Priority);

public sealed record DownloadRemovedEvent(Guid Id);

/// <summary>
/// Downloads (SPEC §7.7, §8 torrents): a <see cref="Download"/> row is the record, the engine has the live status.
/// Torrents start only while the VPN gate is open (§7.8).
/// </summary>
public sealed class DownloadService(
    MediaManDbContext db, ITorrentEngine engine, VpnGate gate, EventBroadcaster events, IOptions<MediaManOptions> options, IClock clock)
{
    public const string UpdatedEventType = "download.updated";
    public const string RemovedEventType = "download.removed";

    public async Task<IReadOnlyList<DownloadDto>> ListAsync(CancellationToken ct)
    {
        var rows = await db.Downloads.AsNoTracking().ToListAsync(ct);
        var live = engine.GetAll().ToDictionary(s => s.InfoHash);
        return [.. rows.OrderByDescending(r => r.Id).Select(r => DownloadDto.From(r, live.GetValueOrDefault(r.InfoHash)))];
    }

    public async Task<DownloadDto?> GetAsync(Guid id, CancellationToken ct) =>
        await db.Downloads.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct) is { } row ? Dto(row) : null;

    public async Task<(DownloadDto? Download, DownloadFailure Failure)> AddAsync(
        TorrentSource source, Guid? targetTitleId, Guid requestedBy, CancellationToken ct)
    {
        if (targetTitleId is { } titleId && !await db.Titles.AnyAsync(t => t.Id == titleId, ct))
        {
            return (null, DownloadFailure.TitleNotFound);
        }

        if (!gate.IsOpen)
        {
            return (null, DownloadFailure.VpnNotReady);
        }

        var settings = await TorrentSettings.LoadAsync(db, ct);
        var savePath = options.Value.DownloadDirectory;
        Directory.CreateDirectory(savePath);
        var seedTime = settings.SeedTimeLimitHours is { } hours ? TimeSpan.FromHours(hours) : (TimeSpan?)null;
        TorrentHandle handle;
        try
        {
            handle = await engine.AddAsync(
                source, new AddOptions { SavePath = savePath, SeedRatioLimit = settings.SeedRatioLimit, SeedTimeLimit = seedTime }, ct);
        }
        catch (InvalidDataException)
        {
            return (null, DownloadFailure.InvalidSource);
        }
        catch (InvalidOperationException)
        {
            // A running engine refuses only a torrent it already has; a stopped one means the gate closed meanwhile.
            return (null, gate.IsOpen ? DownloadFailure.Duplicate : DownloadFailure.VpnNotReady);
        }

        var row = new Download
        {
            Id = Ids.New(clock),
            InfoHash = handle.InfoHash,
            Name = handle.Name,
            State = DownloadState.Queued,
            SavePath = savePath,
            TargetTitleId = targetTitleId,
            RequestedBy = requestedBy,
            SeedRatioLimit = settings.SeedRatioLimit,
            SeedTimeLimit = seedTime,
        };
        if (await db.Downloads.AnyAsync(d => d.InfoHash == handle.InfoHash, ct))
        {
            // The engine had lost a torrent its row still lists; the add gave it back to that row.
            return (null, DownloadFailure.Duplicate);
        }

        db.Downloads.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            // Without its row the torrent would download invisibly; the files it has are kept.
            try
            {
                await engine.RemoveAsync(handle.InfoHash, deleteData: false, CancellationToken.None);
            }
            catch (Exception cleanup) when (cleanup is not OperationCanceledException)
            {
                // Keep the save's error, which is the one that matters.
            }

            throw;
        }

        var dto = Dto(row);
        events.Publish(UpdatedEventType, dto, Permissions.DownloadsCreate);
        return (dto, DownloadFailure.None);
    }

    public Task<(DownloadDto? Download, DownloadFailure Failure)> PauseAsync(Guid id, CancellationToken ct) =>
        ChangeAsync(id, engine.PauseAsync, ct);

    public Task<(DownloadDto? Download, DownloadFailure Failure)> ResumeAsync(Guid id, CancellationToken ct) =>
        ChangeAsync(id, engine.ResumeAsync, ct);

    public async Task<DownloadFailure> RemoveAsync(Guid id, bool deleteData, CancellationToken ct)
    {
        var row = await db.Downloads.SingleOrDefaultAsync(d => d.Id == id, ct);
        if (row is null)
        {
            return DownloadFailure.NotFound;
        }

        try
        {
            await engine.RemoveAsync(row.InfoHash, deleteData, ct);
        }
        catch (InvalidOperationException)
        {
            return DownloadFailure.VpnNotReady;
        }
        catch (KeyNotFoundException)
        {
            // The engine no longer has it; dropping the row is all that's left.
        }

        db.Downloads.Remove(row);
        await db.SaveChangesAsync(ct);
        events.Publish(RemovedEventType, new DownloadRemovedEvent(id), Permissions.DownloadsCreate);
        return DownloadFailure.None;
    }

    private async Task<(DownloadDto? Download, DownloadFailure Failure)> ChangeAsync(
        Guid id, Func<InfoHash, CancellationToken, Task> change, CancellationToken ct)
    {
        var row = await db.Downloads.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        if (row is null)
        {
            return (null, DownloadFailure.NotFound);
        }

        try
        {
            await change(row.InfoHash, ct);
        }
        catch (InvalidOperationException)
        {
            return (null, DownloadFailure.VpnNotReady);
        }
        catch (KeyNotFoundException)
        {
            return (null, DownloadFailure.NotFound);
        }

        var dto = Dto(row);
        events.Publish(UpdatedEventType, dto, Permissions.DownloadsCreate);
        return (dto, DownloadFailure.None);
    }

    private DownloadDto Dto(Download row) =>
        DownloadDto.From(row, engine.GetAll().FirstOrDefault(s => s.InfoHash == row.InfoHash));
}
