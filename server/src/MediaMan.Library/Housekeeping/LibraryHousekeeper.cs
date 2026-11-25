using MediaMan.Core;
using MediaMan.Data;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Library.Housekeeping;

/// <summary>Rows removed by one <see cref="LibraryHousekeeper.PruneAsync"/> run.</summary>
public sealed record HousekeepingResult(int Playables, int Seasons, int Titles);

/// <summary>
/// Removes library rows no file points to any more, after a deleted library or root, a relink or a purge (SPEC §6): a
/// Playable with no FileLinks, then a Season none of whose episodes has a Playable, then a Title with neither Playables
/// nor Seasons. Episodes and Artwork go with their owners through the cascade. A Playable watched within
/// <see cref="WatchedGrace"/> is kept with its chain, so a library added again finds the same rows (the importer reuses
/// them by provider id) and the watch history comes back; a Title a Download targets is kept for its import. Only
/// database rows are touched, never files (SPEC §5).
/// </summary>
public sealed class LibraryHousekeeper(MediaManDbContext db, IClock clock)
{
    public static readonly TimeSpan WatchedGrace = TimeSpan.FromDays(90);

    public async Task<HousekeepingResult> PruneAsync(CancellationToken ct)
    {
        var watchedSince = clock.UtcNow - WatchedGrace;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var playables = await db.Playables
            .Where(p => !db.FileLinks.Any(l => l.PlayableId == p.Id)
                && !db.WatchStates.Any(w => w.PlayableId == p.Id && w.LastWatchedAt >= watchedSince))
            .ExecuteDeleteAsync(ct);
        var seasons = await db.Seasons
            .Where(s => !db.Episodes.Any(e => e.SeasonId == s.Id && db.Playables.Any(p => p.EpisodeId == e.Id)))
            .ExecuteDeleteAsync(ct);
        var titles = await db.Titles
            .Where(t => !db.Playables.Any(p => p.TitleId == t.Id)
                && !db.Seasons.Any(s => s.TitleId == t.Id)
                && !db.Downloads.Any(d => d.TargetTitleId == t.Id))
            .ExecuteDeleteAsync(ct);

        await transaction.CommitAsync(ct);
        return new HousekeepingResult(playables, seasons, titles);
    }
}
