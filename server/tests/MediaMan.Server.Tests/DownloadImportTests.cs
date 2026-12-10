using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Fakes;
using MediaMan.Server.Downloads;
using MediaMan.Server.Tests.Conformance;
using MediaMan.Server.Torrents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MediaMan.Server.Tests;

/// <summary>
/// Import on completion (SPEC §7.7 steps 2–4) over <see cref="FakeTorrentEngine"/> in temp folders: video files are
/// hardlinked into the Managed layout on completion, or moved there once seeding ends when they can't be linked; a
/// target title is kept through a <see cref="MatchOverride"/>; <c>download.imported</c> tells the UI.
/// </summary>
public sealed class DownloadImportTests : IAsyncLifetime
{
    private static readonly MagnetLink _alien = new("magnet:?xt=urn:btih:" + new string('a', 40));
    private static readonly MagnetLink _show = new("magnet:?xt=urn:btih:" + new string('b', 40));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"));
    private MediaManFactory _factory = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeTorrentEngine Engine => _factory.TorrentEngine;

    private string Library => Path.Combine(_root, "Library");

    private string Downloads => Path.Combine(Library, ".downloads");

    /// <summary>The library's own files, without the seed copies in its download folder.</summary>
    private string[] LibraryFiles() =>
        [.. Directory.GetFiles(Library, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(Downloads + Path.DirectorySeparatorChar, StringComparison.Ordinal))];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task A_finished_movie_is_hardlinked_into_the_layout_and_kept_on_its_target_title()
    {
        await StartAsync();
        var titleId = await AddTitleAsync(TitleKind.Movie, "Alien", 1979, "movie/348");
        Engine.Declare(_alien, "Alien (1979)", [new FakeTorrentFile("Alien (1979)/Alien.1979.1080p.mkv", 1000), new FakeTorrentFile("Alien (1979)/notes.txt", 10)]);
        using var events = await OpenEventsAsync();
        var id = await AddAsync(_alien, titleId);

        Engine.Complete(InfoHash.Parse(_alien.Uri[^40..]));
        var imported = await events.NextAsync("download.imported");
        ContractDocument.Instance.Validate(ContractDocument.ComponentSchema("DownloadImportedEvent"), imported).Should().BeEmpty();
        imported.GetProperty("id").GetString().Should().Be(id);
        imported.GetProperty("files").GetInt32().Should().Be(1);

        var placed = Path.Combine(Library, "Movies", "Alien (1979)", "Alien.1979.1080p.mkv");
        File.Exists(placed).Should().BeTrue();
        File.Exists(Path.Combine(Downloads, "Alien (1979)", "Alien.1979.1080p.mkv")).Should().BeTrue("it seeds from the download folder");
        LibraryFiles().Should().ContainSingle("only video files are imported");

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        var chosen = await db.MatchOverrides.SingleAsync(Ct);
        chosen.Path.Should().Be(placed);
        chosen.TitleRef.Should().Be(ExternalId.Parse("tmdb:movie/348"));
        chosen.Kind.Should().Be(TitleKind.Movie);
        (await db.DownloadFiles.SingleAsync(f => f.Index == 0, Ct)).ImportPath.Should().Be(placed);
        (await db.DownloadFiles.SingleAsync(f => f.Index == 1, Ct)).ImportPath.Should().BeNull();
    }

    [Fact]
    public async Task A_season_pack_with_no_target_goes_under_its_parsed_name_to_be_matched_and_skipped_files_stay_out()
    {
        await StartAsync();
        Engine.Declare(_show, "Show.Name.S01.1080p", [
            new FakeTorrentFile("Show.Name.S01.1080p/Show.Name.S01E01.1080p.mkv", 1000),
            new FakeTorrentFile("Show.Name.S01.1080p/Show.Name.S01E02.1080p.mkv", 1000),
            new FakeTorrentFile("Show.Name.S01.1080p/Show.Name.S01E01.sample.mkv", 10),
            new FakeTorrentFile("Show.Name.S01.1080p/Featurettes/Making.Of.mkv", 1000),
        ]);
        using var events = await OpenEventsAsync();
        var id = await AddAsync(_show, null);
        using (var skip = await _client.PutAsJsonAsync($"/downloads/{id}/files/1", new { priority = "skip" }, Ct))
        {
            skip.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        Engine.Complete(InfoHash.Parse(_show.Uri[^40..]));
        (await events.NextAsync("download.imported")).GetProperty("files").GetInt32().Should().Be(1);

        LibraryFiles()
            .Should().Equal(Path.Combine(Library, "Shows", "Show Name", "Season 01", "Show.Name.S01E01.1080p.mkv"));
        await using var scope = _factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().MatchOverrides.AnyAsync(Ct))
            .Should().BeFalse("with no target title the scan matches it (SPEC §7.2)");
    }

    [Fact]
    public async Task File_paths_recorded_without_the_torrent_folder_are_corrected_and_imported()
    {
        await StartAsync();
        Engine.Declare(_show, "Show.Name.S01", [
            new FakeTorrentFile("Show.Name.S01/Show.Name.S01E01.mkv", 1000),
            new FakeTorrentFile("Show.Name.S01/Show.Name.S01E02.mkv", 1000),
        ]);
        using var events = await OpenEventsAsync();
        await AddAsync(_show, null);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            // What 0.3.1's engine recorded: paths without the multi-file torrent's own folder, where nothing is on disk.
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            foreach (var file in await db.DownloadFiles.ToListAsync(Ct))
            {
                file.Path = file.Path.Split('/')[^1];
            }

            await db.SaveChangesAsync(Ct);
        }

        Engine.Complete(InfoHash.Parse(_show.Uri[^40..]));
        (await events.NextAsync("download.imported")).GetProperty("files").GetInt32().Should().Be(2);

        LibraryFiles().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_finished_episode_of_a_pack_still_downloading_is_imported_and_its_file_names_its_playable()
    {
        await StartAsync(s =>
        {
            s.AddSingleton<IMetadataProvider>(new FakeMetadataProvider());
            s.AddSingleton<IMediaProbe>(new FakeMediaProbe());
        });
        var titleId = await AddTitleAsync(TitleKind.Show, "Breaking Bad", 2008, "tv/1396");
        Engine.Declare(_show, "Breaking.Bad.S01.1080p", [
            new FakeTorrentFile("Breaking.Bad.S01.1080p/Breaking.Bad.S01E01.1080p.mkv", 1000),
            new FakeTorrentFile("Breaking.Bad.S01.1080p/Breaking.Bad.S01E02.1080p.mkv", 1000),
        ]);
        using var events = await OpenEventsAsync();
        var id = await AddAsync(_show, titleId);
        var hash = InfoHash.Parse(_show.Uri[^40..]);
        var season = Path.Combine(Library, "Shows", "Breaking Bad (2008)", "Season 01");

        Engine.CompleteFile(hash, 0);
        (await events.NextAsync("download.imported")).GetProperty("files").GetInt32().Should().Be(1);
        LibraryFiles().Should().Equal(Path.Combine(season, "Breaking.Bad.S01E01.1080p.mkv"));
        var playable = await events.NextAsync("download.updated", d => d.GetProperty("files")[0].TryGetProperty("playableId", out _));
        ContractDocument.Instance.Validate(ContractDocument.ComponentSchema("Download"), playable).Should().BeEmpty();
        playable.GetProperty("state").GetString().Should().Be("downloading");
        playable.GetProperty("files")[1].TryGetProperty("playableId", out _).Should().BeFalse("it is still downloading");

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            var episodeOne = await (
                from p in db.Playables
                join e in db.Episodes on p.EpisodeId equals e.Id
                join s in db.Seasons on e.SeasonId equals s.Id
                where s.TitleId == titleId && s.Number == 1 && e.Number == 1
                select p.Id).SingleAsync(Ct);
            playable.GetProperty("files")[0].GetProperty("playableId").GetGuid().Should().Be(episodeOne);
        }

        using (var response = await _client.GetAsync(new Uri($"/downloads/{id}", UriKind.Relative), Ct))
        {
            await ContractDocument.Instance.AssertConformsAsync(response, Ct);
            var files = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("files");
            files[0].GetProperty("playableId").GetString().Should().Be(playable.GetProperty("files")[0].GetProperty("playableId").GetString());
        }

        // A later update with no state change reuses the playables it already sent rather than running the join again.
        var progress = playable.GetProperty("progress").GetDouble();
        Engine.Advance(hash, 10);
        var later = await events.NextAsync("download.updated", d => d.GetProperty("progress").GetDouble() > progress);
        later.GetProperty("files")[0].GetProperty("playableId").GetString().Should().Be(playable.GetProperty("files")[0].GetProperty("playableId").GetString());

        Engine.Complete(hash);
        (await events.NextAsync("download.imported")).GetProperty("files").GetInt32().Should().Be(1, "the first episode is already in place");
        LibraryFiles().Should().BeEquivalentTo([Path.Combine(season, "Breaking.Bad.S01E01.1080p.mkv"), Path.Combine(season, "Breaking.Bad.S01E02.1080p.mkv")]);
    }

    [Fact]
    public async Task A_finished_file_that_cannot_be_linked_waits_and_moves_with_the_rest_once_seeding_ends()
    {
        await StartAsync(services => services.AddSingleton<FileLinker>((_, _) => false));
        Engine.Declare(_show, "Show.Name.S01.1080p", [
            new FakeTorrentFile("Show.Name.S01.1080p/Show.Name.S01E01.1080p.mkv", 1000),
            new FakeTorrentFile("Show.Name.S01.1080p/Show.Name.S01E02.1080p.mkv", 1000),
        ]);
        using var events = await OpenEventsAsync();
        await AddAsync(_show, null);
        var hash = InfoHash.Parse(_show.Uri[^40..]);

        Engine.CompleteFile(hash, 0);
        await ProcessAllAsync();
        LibraryFiles().Should().BeEmpty("on another volume it stays put while the torrent runs");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var files = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().DownloadFiles.OrderBy(f => f.Index).ToListAsync(Ct);
            files[0].ImportPath.Should().NotBeNull();
            files[0].AwaitingMove.Should().BeTrue();
            files[1].ImportPath.Should().BeNull("it hasn't finished");
        }

        Engine.Complete(hash);
        Engine.FinishSeeding(hash);
        (await events.NextAsync("download.imported", d => d.GetProperty("files").GetInt32() == 2)).Should().NotBeNull();
        LibraryFiles().Should().HaveCount(2);
    }

    [Fact]
    public async Task Files_that_cannot_be_linked_move_into_the_layout_once_seeding_ends()
    {
        await StartAsync(services => services.AddSingleton<FileLinker>((_, _) => false));
        var titleId = await AddTitleAsync(TitleKind.Movie, "Alien", 1979, "movie/348");
        Engine.Declare(_alien, "Alien", [new FakeTorrentFile("Alien.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        await AddAsync(_alien, titleId);
        var hash = InfoHash.Parse(_alien.Uri[^40..]);
        var placed = Path.Combine(Library, "Movies", "Alien (1979)", "Alien.mkv");

        Engine.Complete(hash);
        await events.NextAsync("download.updated", d => d.GetProperty("state").GetString() == "seeding");
        File.Exists(placed).Should().BeFalse("on another volume it stays put while seeding");

        Engine.FinishSeeding(hash);
        (await events.NextAsync("download.imported")).GetProperty("files").GetInt32().Should().Be(1);
        File.Exists(placed).Should().BeTrue();
        File.Exists(Path.Combine(Downloads, "Alien.mkv")).Should().BeFalse();
        Engine.GetAll().Should().BeEmpty("the torrent leaves the engine before its files move");
    }

    [Fact]
    public async Task A_hardlinked_file_the_user_deleted_is_not_moved_back_when_seeding_ends_or_on_restart()
    {
        await StartAsync();
        var titleId = await AddTitleAsync(TitleKind.Movie, "Alien", 1979, "movie/348");
        Engine.Declare(_alien, "Alien", [new FakeTorrentFile("Alien.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        await AddAsync(_alien, titleId);
        var hash = InfoHash.Parse(_alien.Uri[^40..]);
        var placed = Path.Combine(Library, "Movies", "Alien (1979)", "Alien.mkv");
        Engine.Complete(hash);
        await events.NextAsync("download.imported");

        File.Delete(placed);
        Engine.FinishSeeding(hash);
        await events.NextAsync("download.updated", d => d.GetProperty("state").GetString() == "completed");
        await ProcessAllAsync(); // as the startup sweep does

        File.Exists(placed).Should().BeFalse("the user deleted it from the library");
        File.Exists(Path.Combine(Downloads, "Alien.mkv")).Should().BeTrue("the seed copy stays in the download folder");
        await using var scope = _factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().DownloadFiles.SingleAsync(Ct)).AwaitingMove.Should().BeFalse();
    }

    [Fact]
    public async Task A_failure_part_way_never_links_a_file_twice_and_the_rest_moves_after_seeding()
    {
        var calls = 0;
        await StartAsync(services => services.AddSingleton<FileLinker>((source, destination) =>
            ++calls == 2 ? throw new IOException("The disk went away.") : HardLink.TryCreate(source, destination)));
        Engine.Declare(_show, "Show.Name.S01", [
            new FakeTorrentFile("Show.Name.S01/Show.Name.S01E01.mkv", 1000),
            new FakeTorrentFile("Show.Name.S01/Show.Name.S01E02.mkv", 1000),
        ]);
        using var events = await OpenEventsAsync();
        await AddAsync(_show, null);
        var hash = InfoHash.Parse(_show.Uri[^40..]);
        Engine.Complete(hash);
        (await events.NextAsync("download.imported")).GetProperty("files").GetInt32().Should().Be(1, "the first file was linked before the failure");

        await ProcessAllAsync();
        await ProcessAllAsync();
        Engine.FinishSeeding(hash);
        (await events.NextAsync("download.imported")).GetProperty("files").GetInt32().Should().Be(1, "the second file is moved");

        var season = Path.Combine(Library, "Shows", "Show Name", "Season 01");
        LibraryFiles().Order(StringComparer.Ordinal)
            .Should().Equal(Path.Combine(season, "Show.Name.S01E01.mkv"), Path.Combine(season, "Show.Name.S01E02.mkv"));
    }

    [Fact]
    public async Task With_a_download_folder_shared_by_two_libraries_a_show_goes_to_the_one_that_takes_shows()
    {
        await StartAsync(managed: false);
        var shared = Path.Combine(_root, "Shared downloads");
        await ShareDownloadFolderAsync(shared, await AddManagedAsync("Movies", "movies"), await AddManagedAsync("Shows", "shows"));
        var titleId = await AddTitleAsync(TitleKind.Show, "Show Name", 2020, "tv/1");
        Engine.Declare(_show, "Show.Name.S01E01", [new FakeTorrentFile("Show.Name.S01E01.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        await AddAsync(_show, titleId);

        Engine.Complete(InfoHash.Parse(_show.Uri[^40..]));
        await events.NextAsync("download.imported");
        File.Exists(Path.Combine(_root, "Shows", "Shows", "Show Name (2020)", "Season 01", "Show.Name.S01E01.mkv")).Should().BeTrue();
        Directory.Exists(Path.Combine(_root, "Movies", "Shows")).Should().BeFalse();
    }

    [Fact]
    public async Task Importing_again_places_nothing_more_and_a_download_with_no_Managed_library_stays_where_it_is()
    {
        await StartAsync(managed: false);
        Engine.Declare(_alien, "Alien", [new FakeTorrentFile("Alien.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        await AddAsync(_alien, null);
        Engine.Complete(InfoHash.Parse(_alien.Uri[^40..]));
        await events.NextAsync("download.updated", d => d.GetProperty("state").GetString() == "seeding");

        await ProcessAllAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        (await db.DownloadFiles.SingleAsync(Ct)).ImportPath.Should().BeNull();
        File.Exists(Path.Combine(_factory.DataDirectory, "downloads", "Alien.mkv")).Should().BeTrue();
    }

    [Fact]
    public async Task Running_the_import_again_changes_nothing()
    {
        await StartAsync();
        var titleId = await AddTitleAsync(TitleKind.Movie, "Alien", 1979, "movie/348");
        Engine.Declare(_alien, "Alien", [new FakeTorrentFile("Alien.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        await AddAsync(_alien, titleId);
        Engine.Complete(InfoHash.Parse(_alien.Uri[^40..]));
        await events.NextAsync("download.imported");

        await ProcessAllAsync();
        await ProcessAllAsync();
        LibraryFiles().Should().ContainSingle();
        await using var scope = _factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().MatchOverrides.CountAsync(Ct)).Should().Be(1);
    }

    [Fact]
    public async Task A_download_that_finished_while_the_server_was_down_is_imported_on_startup()
    {
        await StartAsync();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            var row = new Download
            {
                Id = Guid.CreateVersion7(),
                InfoHash = InfoHash.Parse(_alien.Uri[^40..]),
                Name = "Alien",
                State = DownloadState.Seeding,
                Progress = 1,
                SavePath = Downloads,
                RequestedBy = (await db.Users.FirstAsync(Ct)).Id,
            };
            db.Downloads.Add(row);
            db.DownloadFiles.Add(new DownloadFile { DownloadId = row.Id, Index = 0, Path = "Alien.1979.mkv", SizeBytes = 1000, Priority = FilePriority.Normal });
            await db.SaveChangesAsync(Ct);
        }

        await File.WriteAllTextAsync(Path.Combine(Downloads, "Alien.1979.mkv"), "video", Ct);
        _client.Dispose();
        await _factory.DisposeAsync();

        _factory = new MediaManFactory { DataDirectory = Path.Combine(_root, "data"), KeepDataDirectory = true };
        _client = _factory.CreateClient();
        var placed = Path.Combine(Library, "Movies", "Alien (1979)", "Alien.1979.mkv");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!File.Exists(placed))
        {
            await Task.Delay(50, timeout.Token); // the startup sweep runs in a hosted service; no event to wait on
        }
    }

    [Fact]
    public async Task Finished_downloads_in_the_data_folder_are_hardlinked_into_a_library_that_adopts_them()
    {
        await StartAsync(managed: false);
        Engine.Declare(_alien, "Alien (1979)", [new FakeTorrentFile("Alien (1979)/Alien.1979.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        var id = await AddAsync(_alien, null);
        Engine.Complete(InfoHash.Parse(_alien.Uri[^40..]));
        await events.NextAsync("download.updated", d => d.GetProperty("state").GetString() == "seeding");
        var libraryId = await AddManagedAsync("Library", "mixed");
        (await AwaitingLibraryAsync(id)).Should().BeTrue("it sits in the data folder with no library");

        (await AdoptAsync(libraryId)).Should().Be(1);
        (await events.NextAsync("download.imported")).GetProperty("id").GetString().Should().Be(id);
        File.Exists(Path.Combine(Library, "Movies", "Alien (1979)", "Alien.1979.mkv")).Should().BeTrue();
        File.Exists(Path.Combine(_factory.DataDirectory, "downloads", "Alien (1979)", "Alien.1979.mkv")).Should().BeTrue("it keeps seeding from the data folder");
        (await AdoptAsync(libraryId)).Should().Be(0, "only downloads not adopted yet are adopted");
        (await AwaitingLibraryAsync(id)).Should().BeFalse("a library adopted it");
    }

    [Fact]
    public async Task An_adopted_download_still_running_is_imported_when_it_finishes_and_moved_after_seeding_off_volume()
    {
        await StartAsync(services => services.AddSingleton<FileLinker>((_, _) => false), managed: false);
        Engine.Declare(_alien, "Alien", [new FakeTorrentFile("Alien.1979.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        await AddAsync(_alien, null);
        var hash = InfoHash.Parse(_alien.Uri[^40..]);
        (await AdoptAsync(await AddManagedAsync("Library", "mixed"))).Should().Be(1);
        var placed = Path.Combine(Library, "Movies", "Alien (1979)", "Alien.1979.mkv");

        Engine.Complete(hash);
        await events.NextAsync("download.updated", d => d.GetProperty("state").GetString() == "seeding");
        File.Exists(placed).Should().BeFalse("on another volume it stays put while seeding");

        Engine.FinishSeeding(hash);
        (await events.NextAsync("download.imported")).GetProperty("files").GetInt32().Should().Be(1);
        File.Exists(placed).Should().BeTrue();
        File.Exists(Path.Combine(_factory.DataDirectory, "downloads", "Alien.1979.mkv")).Should().BeFalse();
    }

    [Fact]
    public async Task Only_an_existing_Managed_library_adopts_downloads()
    {
        await StartAsync(managed: false);
        Directory.CreateDirectory(Path.Combine(_root, "External"));
        using var external = await _client.PostAsJsonAsync("/libraries", new
        {
            name = "External",
            kind = "external",
            contentType = "mixed",
            rootPaths = new[] { Path.Combine(_root, "External") },
        }, Ct);
        external.StatusCode.Should().Be(HttpStatusCode.Created, await external.Content.ReadAsStringAsync(Ct));
        var externalId = (await external.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();

        using var notManaged = await _client.PostAsync(new Uri($"/libraries/{externalId}/adopt-downloads", UriKind.Relative), null, Ct);
        notManaged.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await notManaged.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().Should().Be("library.not_managed");
        await ContractDocument.Instance.AssertConformsAsync(notManaged, Ct);

        using var missing = await _client.PostAsync(new Uri($"/libraries/{Guid.CreateVersion7()}/adopt-downloads", UriKind.Relative), null, Ct);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await ContractDocument.Instance.AssertConformsAsync(missing, Ct);
    }
    [Fact]
    public async Task A_bare_magnet_named_year_first_is_listed_after_its_import_with_no_manual_scan()
    {
        // PLAN 3.5.1: "(1973) - Title" parsed as the title "1973) - Title" with no year, so it never matched.
        await StartAsync(s =>
        {
            s.AddSingleton<IMetadataProvider>(new FakeMetadataProvider());
            s.AddSingleton<IMediaProbe>(new FakeMediaProbe());
        });
        var matrix = new MagnetLink("magnet:?xt=urn:btih:" + new string('c', 40));
        Engine.Declare(matrix, "(1999) - The Matrix", [new FakeTorrentFile("(1999) - The Matrix/(1999) - The Matrix.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        await AddAsync(matrix, null);

        Engine.Complete(InfoHash.Parse(matrix.Uri[^40..]));
        var libraryId = (await events.NextAsync("download.imported")).GetProperty("libraryId").GetString();
        var scanned = await events.NextAsync("scan.progress", d => d.GetProperty("libraryId").GetString() == libraryId
            && d.GetProperty("scan").GetProperty("state").GetString() == "idle"
            && d.GetProperty("scan").GetProperty("lastScan").GetProperty("counts").GetProperty("added").GetInt32() > 0);

        scanned.GetProperty("scan").GetProperty("lastScan").GetProperty("counts").GetProperty("linked").GetInt32().Should().Be(1);
        File.Exists(Path.Combine(Library, "Movies", "The Matrix (1999)", "(1999) - The Matrix.mkv")).Should().BeTrue();
        using var titles = await _client.GetAsync(new Uri("/titles", UriKind.Relative), Ct);
        var items = (await titles.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items");
        items.EnumerateArray().Select(t => (t.GetProperty("name").GetString(), t.GetProperty("year").GetInt32()))
            .Should().Equal(("The Matrix", 1999));
    }

    [Fact]
    public async Task A_fix_match_on_a_seeding_download_announces_its_new_playable()
    {
        await StartAsync(s =>
        {
            s.AddSingleton<IMetadataProvider>(new FakeMetadataProvider());
            s.AddSingleton<IMediaProbe>(new FakeMediaProbe());
        });
        var titleId = await AddTitleAsync(TitleKind.Movie, "Alien", 1979, "movie/348");
        Engine.Declare(_alien, "Alien (1979)", [new FakeTorrentFile("Alien (1979)/Alien.1979.1080p.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        var id = Guid.Parse(await AddAsync(_alien, titleId));
        Engine.Complete(InfoHash.Parse(_alien.Uri[^40..]));
        var before = (await events.NextAsync("download.updated", d => d.GetProperty("files")[0].TryGetProperty("playableId", out _)))
            .GetProperty("files")[0].GetProperty("playableId").GetGuid();

        Guid mediaFileId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            mediaFileId = (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().MediaFiles.SingleAsync(Ct)).Id;
        }

        using (var fixedMatch = await _client.PutAsJsonAsync(new Uri($"/media-files/{mediaFileId}/match", UriKind.Relative), new { titleRef = "tmdb:movie/11" }, Ct))
        {
            fixedMatch.StatusCode.Should().Be(HttpStatusCode.OK, await fixedMatch.Content.ReadAsStringAsync(Ct));
        }

        var after = (await events.NextAsync("download.updated", d => d.GetProperty("files")[0].TryGetProperty("playableId", out var p) && p.GetGuid() != before))
            .GetProperty("files")[0].GetProperty("playableId").GetGuid();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            var row = await db.Downloads.SingleAsync(Ct);
            (await _factory.Services.GetRequiredService<DownloadPlayables>().GetAsync(db, row, refresh: false, Ct))[0]
                .Should().Be(after, "the next engine update with no state change sends the new playable, not the cached old one");
            row.Id.Should().Be(id);
        }
    }

    [Fact]
    public async Task A_scan_whose_download_announcement_fails_still_finishes_and_lists_the_title()
    {
        await StartAsync(s =>
        {
            s.AddSingleton<IMetadataProvider>(new FakeMetadataProvider());
            s.AddSingleton<IMediaProbe>(new FakeMediaProbe());
        });
        var libraryId = await AddManagedAsync("Films", "movies");
        var movie = Path.Combine(_root, "Films", "Alien (1979)", "Alien.1979.1080p.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(movie)!);
        await File.WriteAllTextAsync(movie, "video", Ct);
        Engine.GetAllFailure = new InvalidOperationException("engine unavailable");
        using var events = await OpenEventsAsync();

        using (var scan = await _client.PostAsync(new Uri($"/libraries/{libraryId}/scan", UriKind.Relative), null, Ct))
        {
            scan.IsSuccessStatusCode.Should().BeTrue();
        }

        var scanned = await events.NextAsync("scan.progress", d => d.GetProperty("libraryId").GetGuid() == libraryId
            && d.GetProperty("scan").GetProperty("state").GetString() == "idle"
            && d.GetProperty("scan").TryGetProperty("lastScan", out var last) && last.GetProperty("counts").GetProperty("linked").GetInt32() > 0);
        scanned.GetProperty("scan").GetProperty("lastScan").GetProperty("counts").GetProperty("linked").GetInt32().Should().Be(1);
        using var titles = await _client.GetAsync(new Uri("/titles", UriKind.Relative), Ct);
        (await titles.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).Should().Equal("Alien");
    }

    [Fact]
    public async Task An_update_with_the_same_state_and_finished_files_as_the_last_import_skips_it()
    {
        await StartAsync();
        Engine.Declare(_alien, "Alien", [new FakeTorrentFile("Alien.mkv", 1000)]);
        using var events = await OpenEventsAsync();
        await AddAsync(_alien, null);
        Engine.Complete(InfoHash.Parse(_alien.Uri[^40..]));
        await events.NextAsync("download.imported");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().DownloadFiles
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.ImportPath, (string?)null), Ct);
        }

        await ProcessAllAsync();
        LibraryFiles().Should().ContainSingle("nothing changed since the import, so it isn't looked at again");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().DownloadFiles.SingleAsync(Ct)).ImportPath.Should().BeNull();
        }
    }

    [Fact]
    public void A_hardlink_is_the_same_file_under_a_second_name()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "a.mkv");
        var link = Path.Combine(_root, "b.mkv");
        File.WriteAllText(source, "one");

        HardLink.TryCreate(source, link).Should().BeTrue();
        File.WriteAllText(link, "two");
        File.ReadAllText(source).Should().Be("two");
        HardLink.TryCreate(source, link).Should().BeFalse("the name is taken");
    }

    private async Task StartAsync(Action<IServiceCollection>? services = null, bool managed = true)
    {
        _factory = new MediaManFactory { DataDirectory = Path.Combine(_root, "data"), KeepDataDirectory = true, ConfigureServices = services };
        _client = await _factory.CreateSignedInClientAsync(Ct);
        if (managed)
        {
            await AddManagedAsync("Library", "mixed");
        }

        _factory.NetworkInterfaces.Set("wg0", "WireGuard", "10.64.0.2");
        (await _client.PutAsJsonAsync("/settings/vpn", new { mode = "interface", interfaceId = "wg0" }, Ct)).Dispose();
        var gate = _factory.Services.GetRequiredService<VpnGate>();
        gate.RequestCheck();
        await gate.TickAsync(Ct);
        gate.IsOpen.Should().BeTrue();
    }

    /// <summary>Libraries made before MediaMan chose the download folder (PLAN 3.5.5) may share one.</summary>
    private async Task ShareDownloadFolderAsync(string shared, params Guid[] libraryIds)
    {
        Directory.CreateDirectory(shared);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        await db.Libraries.Where(l => libraryIds.Contains(l.Id)).ExecuteUpdateAsync(u => u.SetProperty(l => l.DownloadPath, shared), Ct);
    }

    private async Task<Guid> AddManagedAsync(string name, string contentType)
    {
        using var response = await _client.PostAsJsonAsync("/libraries", new
        {
            name,
            kind = "managed",
            contentType,
            rootPaths = new[] { Path.Combine(_root, name) },
        }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private async Task<Guid> AddTitleAsync(TitleKind kind, string name, int year, string tmdb)
    {
        var id = Guid.CreateVersion7();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        db.Titles.Add(new Title { Id = id, Kind = kind, Name = name, Year = year, ExternalIds = new TitleExternalIds { Tmdb = tmdb } });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<string> AddAsync(MagnetLink magnet, Guid? targetTitleId)
    {
        using var added = await _client.PostAsJsonAsync("/downloads", new { magnet = magnet.Uri, targetTitleId }, Ct);
        added.StatusCode.Should().Be(HttpStatusCode.Created);
        return JsonDocument.Parse(await added.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("id").GetString()!;
    }

    private async Task<bool> AwaitingLibraryAsync(string id)
    {
        using var response = await _client.GetAsync(new Uri($"/downloads/{id}", UriKind.Relative), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("awaitingLibrary").GetBoolean();
    }

    private async Task<int> AdoptAsync(Guid libraryId)
    {
        using var response = await _client.PostAsync(new Uri($"/libraries/{libraryId}/adopt-downloads", UriKind.Relative), null, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("adopted").GetInt32();
    }

    /// <summary>What the startup sweep does, run in the test so its effect can be checked right after.</summary>
    private async Task ProcessAllAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        var importer = scope.ServiceProvider.GetRequiredService<DownloadImporter>();
        foreach (var row in await db.Downloads.ToListAsync(Ct))
        {
            await importer.ProcessAsync(row, row.State, Ct);
        }
    }

    private async Task<EventReader> OpenEventsAsync()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var response = await _client.GetAsync(new Uri("/events", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        return new EventReader(response, new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token)), timeout);
    }

    private sealed class EventReader(HttpResponseMessage response, StreamReader reader, CancellationTokenSource timeout) : IDisposable
    {
        /// <summary>Reads SSE frames until one of <paramref name="type"/> whose data matches; returns that data.</summary>
        public async Task<JsonElement> NextAsync(string type, Func<JsonElement, bool>? match = null)
        {
            string? eventType = null;
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    eventType = line[6..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal) && eventType == type)
                {
                    var data = JsonDocument.Parse(line[5..]).RootElement.GetProperty("data").Clone();
                    if (match?.Invoke(data) ?? true)
                    {
                        return data;
                    }
                }
            }

            throw new InvalidOperationException($"The event stream ended before a matching {type} event.");
        }

        public void Dispose()
        {
            reader.Dispose();
            response.Dispose();
            timeout.Dispose();
        }
    }
}
