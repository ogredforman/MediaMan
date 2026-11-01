using MediaMan.Data;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.LibraryApi;

internal static class PlayableTitles
{
    /// <summary>The Title holding <paramref name="playableId"/>, or null when there's no such Playable.</summary>
    public static Task<Guid?> TitleIdOfAsync(this MediaManDbContext db, Guid playableId, CancellationToken ct) =>
        (from p in db.Playables
         where p.Id == playableId
         // A movie's Playable points at its Title; an episode's goes through its Season.
         select p.TitleId ?? (
             from e in db.Episodes
             join s in db.Seasons on e.SeasonId equals s.Id
             where e.Id == p.EpisodeId
             select (Guid?)s.TitleId).FirstOrDefault())
        .FirstOrDefaultAsync(ct);
}
