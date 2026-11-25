using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Fakes;
using MediaMan.Library.Housekeeping;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Library.Tests;

public sealed class LibraryHousekeeperTests : IAsyncLifetime
{
    private readonly FakeClock _clock = new();
    private readonly Guid _libraryId = Guid.CreateVersion7();
    private TempDatabase _db = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TempDatabase.CreateMigratedAsync(Ct);
        await using var context = _db.CreateContext();
        context.Libraries.Add(new Core.Domain.Library
        {
            Id = _libraryId,
            Name = "Media",
            Kind = LibraryKind.External,
            ContentType = ContentType.Mixed,
            RootPaths = [Path.Combine(Path.GetTempPath(), "media")],
        });
        await context.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task An_unlinked_movie_goes_with_its_artwork_and_a_linked_one_stays()
    {
        var (orphan, _) = await AddMovieAsync("Alien", linked: false);
        var (kept, _) = await AddMovieAsync("Aliens", linked: true);
        await using (var context = _db.CreateContext())
        {
            context.Artwork.Add(new Artwork { Id = Guid.CreateVersion7(), TitleId = orphan, Type = ArtworkType.Poster, Url = "https://img.example/a.jpg" });
            await context.SaveChangesAsync(Ct);
        }

        (await PruneAsync()).Should().Be(new HousekeepingResult(1, 0, 1));

        await using var read = _db.CreateContext();
        (await read.Titles.Select(t => t.Id).ToListAsync(Ct)).Should().Equal(kept);
        (await read.Artwork.AnyAsync(Ct)).Should().BeFalse();
        (await PruneAsync()).Should().Be(new HousekeepingResult(0, 0, 0));
    }

    [Fact]
    public async Task A_season_without_playables_goes_and_the_show_goes_with_its_last_season()
    {
        var showId = Guid.CreateVersion7();
        Guid linkedFile;
        await using (var context = _db.CreateContext())
        {
            context.Titles.Add(new Title { Id = showId, Kind = TitleKind.Show, Name = "Example Show" });
            AddSeason(context, showId, 1, out var s1e1, out _);
            var s2 = AddSeason(context, showId, 2, out var s2e1, out _);
            linkedFile = AddLinkedPlayable(context, Playable.ForEpisode(Guid.CreateVersion7(), s1e1));
            context.Playables.Add(Playable.ForEpisode(Guid.CreateVersion7(), s2e1)); // its file was purged
            context.Artwork.Add(new Artwork { Id = Guid.CreateVersion7(), SeasonId = s2, Type = ArtworkType.Poster, Url = "https://img.example/s2.jpg" });
            await context.SaveChangesAsync(Ct);
        }

        (await PruneAsync()).Should().Be(new HousekeepingResult(1, 1, 0));
        await using (var read = _db.CreateContext())
        {
            (await read.Seasons.Select(s => s.Number).ToListAsync(Ct)).Should().Equal(1);
            (await read.Episodes.CountAsync(Ct)).Should().Be(2, "a kept season keeps its whole episode list");
            (await read.Artwork.AnyAsync(Ct)).Should().BeFalse();
        }

        await using (var context = _db.CreateContext())
        {
            await context.MediaFiles.Where(f => f.Id == linkedFile).ExecuteDeleteAsync(Ct);
        }

        (await PruneAsync()).Should().Be(new HousekeepingResult(1, 1, 1));
        await using var after = _db.CreateContext();
        (await after.Titles.AnyAsync(Ct)).Should().BeFalse();
        (await after.Episodes.AnyAsync(Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task A_recently_watched_orphan_is_kept_until_the_grace_period_passes()
    {
        var (titleId, playableId) = await AddMovieAsync("Alien", linked: false);
        await using (var context = _db.CreateContext())
        {
            var role = new Role { Id = Guid.CreateVersion7(), Name = "Viewer" };
            var user = new User { Id = Guid.CreateVersion7(), Username = "viewer", RoleId = role.Id, CreatedAt = _clock.UtcNow };
            var profile = new Profile { Id = Guid.CreateVersion7(), UserId = user.Id, Name = "Viewer" };
            context.AddRange(role, user, profile);
            context.WatchStates.Add(new WatchState { ProfileId = profile.Id, PlayableId = playableId, PositionSeconds = 60, DurationSeconds = 6000, LastWatchedAt = _clock.UtcNow });
            await context.SaveChangesAsync(Ct);
        }

        _clock.Advance(LibraryHousekeeper.WatchedGrace - TimeSpan.FromDays(1));
        (await PruneAsync()).Should().Be(new HousekeepingResult(0, 0, 0));

        _clock.Advance(TimeSpan.FromDays(2));
        (await PruneAsync()).Should().Be(new HousekeepingResult(1, 0, 1));
        await using var read = _db.CreateContext();
        (await read.Titles.AnyAsync(t => t.Id == titleId, Ct)).Should().BeFalse();
        (await read.WatchStates.AnyAsync(Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task A_title_a_download_targets_is_kept()
    {
        var titleId = Guid.CreateVersion7();
        await using (var context = _db.CreateContext())
        {
            var role = new Role { Id = Guid.CreateVersion7(), Name = "Admin" };
            var user = new User { Id = Guid.CreateVersion7(), Username = "owner", RoleId = role.Id, CreatedAt = _clock.UtcNow };
            context.AddRange(role, user, new Title { Id = titleId, Kind = TitleKind.Movie, Name = "Alien" });
            context.Downloads.Add(new Download
            {
                Id = Guid.CreateVersion7(),
                InfoHash = InfoHash.Parse(new string('a', 40)),
                Name = "Alien.1979",
                SavePath = Path.Combine("managed", "downloads"),
                RequestedBy = user.Id,
                TargetTitleId = titleId,
            });
            await context.SaveChangesAsync(Ct);
        }

        (await PruneAsync()).Should().Be(new HousekeepingResult(0, 0, 0));
    }

    private async Task<HousekeepingResult> PruneAsync()
    {
        await using var context = _db.CreateContext();
        return await new LibraryHousekeeper(context, _clock).PruneAsync(Ct);
    }

    private async Task<(Guid TitleId, Guid PlayableId)> AddMovieAsync(string name, bool linked)
    {
        await using var context = _db.CreateContext();
        var titleId = Guid.CreateVersion7();
        context.Titles.Add(new Title { Id = titleId, Kind = TitleKind.Movie, Name = name });
        var playable = Playable.ForMovie(Guid.CreateVersion7(), titleId);
        if (linked)
        {
            AddLinkedPlayable(context, playable);
        }
        else
        {
            context.Playables.Add(playable);
        }

        await context.SaveChangesAsync(Ct);
        return (titleId, playable.Id);
    }

    private Guid AddLinkedPlayable(Data.MediaManDbContext context, Playable playable)
    {
        var file = new MediaFile { Id = Guid.CreateVersion7(), LibraryId = _libraryId, Path = Path.Combine("media", playable.Id + ".mkv") };
        context.Playables.Add(playable);
        context.MediaFiles.Add(file);
        context.FileLinks.Add(new FileLink { MediaFileId = file.Id, PlayableId = playable.Id, Part = 1 });
        return file.Id;
    }

    private static Guid AddSeason(Data.MediaManDbContext context, Guid showId, int number, out Guid episode1, out Guid episode2)
    {
        var season = new Season { Id = Guid.CreateVersion7(), TitleId = showId, Number = number };
        episode1 = Guid.CreateVersion7();
        episode2 = Guid.CreateVersion7();
        context.Seasons.Add(season);
        context.Episodes.AddRange(
            new Episode { Id = episode1, SeasonId = season.Id, Number = 1 },
            new Episode { Id = episode2, SeasonId = season.Id, Number = 2 });
        return season.Id;
    }
}
