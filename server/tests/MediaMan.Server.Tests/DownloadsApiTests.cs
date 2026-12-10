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
/// The Downloads API (SPEC §7.7, §8 torrents [M]) over <see cref="FakeTorrentEngine"/>: add by magnet or .torrent, only
/// while the VPN gate is open; list and get with live status; pause, resume and remove; live <c>download.*</c> events.
/// </summary>
public sealed class DownloadsApiTests : IAsyncLifetime
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private const string Magnet = "magnet:?xt=urn:btih:" + Hash + "&dn=Alien";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"));
    private MediaManFactory _factory = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeTorrentEngine Engine => _factory.TorrentEngine;

    public async ValueTask InitializeAsync()
    {
        _factory = new MediaManFactory { DataDirectory = Path.Combine(_root, "data"), KeepDataDirectory = true };
        _client = await _factory.CreateSignedInClientAsync(Ct);
        Engine.Declare(new MagnetLink(Magnet), "Alien (1979)", [new FakeTorrentFile("Alien (1979)/Alien.mkv", 1000), new FakeTorrentFile("Alien (1979)/notes.txt", 10)]);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Nothing_starts_until_the_vpn_gate_is_open()
    {
        await AssertProblemAsync(await PostAsync(new { magnet = Magnet }), HttpStatusCode.Conflict, "downloads.vpn_not_ready");
        Engine.GetAll().Should().BeEmpty();

        await OpenGateAsync();
        using var added = await PostAsync(new { magnet = Magnet });
        added.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_magnet_is_added_with_the_default_seeding_limits_and_listed_with_its_live_status()
    {
        await OpenGateAsync();
        using var added = await PostAsync(new { magnet = Magnet });
        added.StatusCode.Should().Be(HttpStatusCode.Created);
        await ContractDocument.Instance.AssertConformsAsync(added, Ct);
        var download = await ReadAsync(added);
        var id = download.GetProperty("id").GetString();
        added.Headers.Location!.ToString().Should().Be($"/downloads/{id}");
        download.GetProperty("infoHash").GetString().Should().Be(Hash);
        download.GetProperty("name").GetString().Should().Be("Alien (1979)");
        download.GetProperty("seedRatioLimit").GetDouble().Should().Be(2.0);
        download.GetProperty("seedTimeLimitHours").GetInt32().Should().Be(168);
        download.GetProperty("files").GetArrayLength().Should().Be(2);

        Engine.Advance(InfoHash.Parse(Hash), 50);
        var listed = await GetAsync("/downloads");
        var item = listed.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("id").GetString().Should().Be(id);
        item.GetProperty("progress").GetDouble().Should().Be(0.5);
        item.GetProperty("state").GetString().Should().Be("downloading");

        var one = await GetAsync($"/downloads/{id}");
        one.GetProperty("files")[0].GetProperty("path").GetString().Should().Be("Alien (1979)/Alien.mkv");
        one.GetProperty("files")[0].GetProperty("priority").GetString().Should().Be("normal");
        Engine.Started.Should().ContainSingle();
    }

    [Fact]
    public async Task A_torrent_file_is_added_for_a_library_title()
    {
        var file = "d4:infod4:name5:Aliened"u8.ToArray();
        Engine.Declare(new TorrentFile(file), "Alien", [new FakeTorrentFile("Alien.mkv", 1000)]);
        var titleId = Guid.CreateVersion7();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            db.Titles.Add(new Title { Id = titleId, Kind = TitleKind.Movie, Name = "Alien" });
            await db.SaveChangesAsync(Ct);
        }

        await OpenGateAsync();
        using var added = await PostAsync(new { torrentFile = Convert.ToBase64String(file), targetTitleId = titleId });
        added.StatusCode.Should().Be(HttpStatusCode.Created);
        var download = await ReadAsync(added);
        download.GetProperty("targetTitleId").GetGuid().Should().Be(titleId);
        download.GetProperty("name").GetString().Should().Be("Alien");
    }

    [Fact]
    public async Task Bad_sources_duplicates_and_unknown_titles_are_refused_with_the_next_step()
    {
        await OpenGateAsync();
        await AssertInvalidAsync(new { }, "magnet");
        await AssertInvalidAsync(new { magnet = Magnet, torrentFile = "ZA==" }, "magnet");
        await AssertInvalidAsync(new { magnet = "https://example.org/alien.torrent" }, "magnet");
        await AssertInvalidAsync(new { torrentFile = "not base64!" }, "torrentFile");
        await AssertInvalidAsync(new { torrentFile = new string('A', 14_000_000) }, "torrentFile");

        await AssertProblemAsync(await PostAsync(new { magnet = "magnet:?xt=urn:btih:" + new string('9', 40) }), HttpStatusCode.BadRequest, "downloads.invalid_source");
        await AssertProblemAsync(await PostAsync(new { magnet = Magnet, targetTitleId = Guid.CreateVersion7() }), HttpStatusCode.NotFound, "title.not_found");

        (await PostAsync(new { magnet = Magnet })).Dispose();
        await AssertProblemAsync(await PostAsync(new { magnet = Magnet }), HttpStatusCode.Conflict, "downloads.duplicate");
        (await GetAsync("/downloads")).GetProperty("items").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task A_download_is_paused_and_resumed()
    {
        await OpenGateAsync();
        var id = await AddAsync();

        using (var paused = await _client.PostAsync(new Uri($"/downloads/{id}/pause", UriKind.Relative), null, Ct))
        {
            paused.StatusCode.Should().Be(HttpStatusCode.OK);
            await ContractDocument.Instance.AssertConformsAsync(paused, Ct);
            (await ReadAsync(paused)).GetProperty("state").GetString().Should().Be("paused");
        }

        using (var resumed = await _client.PostAsync(new Uri($"/downloads/{id}/resume", UriKind.Relative), null, Ct))
        {
            resumed.StatusCode.Should().Be(HttpStatusCode.OK);
            (await ReadAsync(resumed)).GetProperty("state").GetString().Should().NotBe("paused");
        }

        Engine.Calls.Should().ContainInOrder($"Pause {Hash}", $"Resume {Hash}");
        await AssertProblemAsync(
            await _client.PostAsync(new Uri($"/downloads/{Guid.CreateVersion7()}/pause", UriKind.Relative), null, Ct),
            HttpStatusCode.NotFound, "downloads.not_found");
    }

    [Fact]
    public async Task A_skipped_file_leaves_the_download_and_is_never_written()
    {
        await OpenGateAsync();
        var id = await AddAsync();

        using (var set = await _client.PutAsJsonAsync($"/downloads/{id}/files/1", new { priority = "skip" }, Ct))
        {
            set.StatusCode.Should().Be(HttpStatusCode.OK);
            await ContractDocument.Instance.AssertConformsAsync(set, Ct);
            var download = await ReadAsync(set);
            download.GetProperty("files")[1].GetProperty("priority").GetString().Should().Be("skip");
            download.GetProperty("totalBytes").GetInt64().Should().Be(1000);
        }

        (await _client.PutAsJsonAsync($"/downloads/{id}/files/0", new { priority = "high" }, Ct)).Dispose();
        (await GetAsync($"/downloads/{id}")).GetProperty("files")[0].GetProperty("priority").GetString().Should().Be("high");
        Engine.Complete(InfoHash.Parse(Hash));
        var folder = Path.Combine(_factory.DataDirectory, "downloads", "Alien (1979)");
        File.Exists(Path.Combine(folder, "Alien.mkv")).Should().BeTrue();
        File.Exists(Path.Combine(folder, "notes.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task Dangerous_files_are_skipped_on_add_flagged_recorded_and_never_written()
    {
        var file = "d4:infod4:name5:Aliened"u8.ToArray();
        Engine.Declare(new TorrentFile(file), "Alien", [
            new FakeTorrentFile("Alien/Alien.mkv", 1000), new FakeTorrentFile("Alien/Codec Setup.EXE", 50), new FakeTorrentFile("Alien/run.bat.", 5)]);
        await OpenGateAsync();
        using var added = await PostAsync(new { torrentFile = Convert.ToBase64String(file) });
        added.StatusCode.Should().Be(HttpStatusCode.Created);
        await ContractDocument.Instance.AssertConformsAsync(added, Ct);
        var download = await ReadAsync(added);
        var id = download.GetProperty("id").GetString()!;
        var files = download.GetProperty("files");
        files.EnumerateArray().Select(f => (f.GetProperty("priority").GetString(), f.GetProperty("dangerous").GetBoolean()))
            .Should().Equal(("normal", false), ("skip", true), ("skip", true));
        download.GetProperty("totalBytes").GetInt64().Should().Be(1000);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var rows = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().DownloadFiles.OrderBy(f => f.Index).ToListAsync(Ct);
            rows.Select(f => (f.Path, f.Dangerous, f.Skipped, f.Priority)).Should().Equal(
                ("Alien/Alien.mkv", false, false, FilePriority.Normal),
                ("Alien/Codec Setup.EXE", true, true, FilePriority.Skip),
                ("Alien/run.bat.", true, true, FilePriority.Skip));
        }

        await AssertProblemAsync(
            await _client.PutAsJsonAsync($"/downloads/{id}/files/1", new { priority = "high" }, Ct), HttpStatusCode.Conflict, "downloads.file_dangerous");
        using (var skip = await _client.PutAsJsonAsync($"/downloads/{id}/files/1", new { priority = "skip" }, Ct))
        {
            skip.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var low = await _client.PutAsJsonAsync($"/downloads/{id}/files/0", new { priority = "low" }, Ct))
        {
            low.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().DownloadFiles.SingleAsync(f => f.Index == 0, Ct);
            row.Priority.Should().Be(FilePriority.Low);
        }

        var hash = InfoHash.Parse(download.GetProperty("infoHash").GetString()!);
        Engine.Calls.Should().Contain($"Resume {hash}", "a .torrent starts paused and resumes once its dangerous files are skipped");
        download.GetProperty("state").GetString().Should().NotBe("paused");
        Engine.Complete(hash);
        var folder = Path.Combine(_factory.DataDirectory, "downloads", "Alien");
        File.Exists(Path.Combine(folder, "Alien.mkv")).Should().BeTrue();
        Directory.GetFiles(folder).Should().ContainSingle();
    }

    [Fact]
    public async Task A_dangerous_file_the_engine_reports_later_is_skipped_on_its_next_update()
    {
        await OpenGateAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var stream = await _client.GetAsync(new Uri("/events", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(timeout.Token));
        const string magnet = "magnet:?xt=urn:btih:fedcba9876543210fedcba9876543210fedcba98&dn=Pack";
        var hash = Engine.Declare(new MagnetLink(magnet), "Pack", [new FakeTorrentFile("Pack/movie.mkv", 1000), new FakeTorrentFile("Pack/install.ps1", 5)]);
        using (var added = await PostAsync(new { magnet }))
        {
            added.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        // Stands in for a magnet whose file list arrives after the add: the engine reports the file wanted again.
        await Engine.SetFilePriorityAsync(hash, 1, FilePriority.Normal, Ct);
        Engine.Advance(hash, 10);
        var update = await NextEventAsync(
            reader, "download.updated", d => d.GetProperty("progress").GetDouble() == 0.1, timeout.Token);
        update.GetProperty("files")[1].GetProperty("priority").GetString().Should().Be("skip");
        Engine.GetAll().Single(s => s.InfoHash == hash).Files[1].Priority.Should().Be(FilePriority.Skip);
    }

    [Fact]
    public async Task A_season_pack_file_can_put_its_first_episodes_first()
    {
        var file = "d4:infod4:name4:Packed"u8.ToArray();
        Engine.Declare(new TorrentFile(file), "Show.S01", _packFiles);
        await OpenGateAsync();
        using var added = await PostAsync(new { torrentFile = Convert.ToBase64String(file), prioritizeFirstEpisodes = true });
        added.StatusCode.Should().Be(HttpStatusCode.Created);
        await ContractDocument.Instance.AssertConformsAsync(added, Ct);
        (await ReadAsync(added)).GetProperty("files").EnumerateArray().Select(f => f.GetProperty("priority").GetString())
            .Should().Equal("normal", "high", "high", "skip");
        Engine.GetAll().Single().Files.Select(f => f.Priority)
            .Should().Equal(FilePriority.Normal, FilePriority.High, FilePriority.High, FilePriority.Skip);
        Engine.Calls.Should().Contain($"Resume {Engine.GetAll().Single().InfoHash}", "set while the .torrent was still paused");
        (await RecordedPrioritiesAsync()).Should().Equal(FilePriority.Normal, FilePriority.High, FilePriority.High, FilePriority.Skip);
    }

    [Fact]
    public async Task A_magnets_first_episodes_go_first_once_its_metadata_arrives_and_a_later_choice_stands()
    {
        await OpenGateAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var stream = await _client.GetAsync(new Uri("/events", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(timeout.Token));
        const string magnet = "magnet:?xt=urn:btih:fedcba9876543210fedcba9876543210fedcba98&dn=Show.S01";
        var hash = Engine.Declare(new MagnetLink(magnet), "Show.S01", _packFiles, metadataLater: true);
        string id;
        using (var added = await PostAsync(new { magnet, prioritizeFirstEpisodes = true }))
        {
            added.StatusCode.Should().Be(HttpStatusCode.Created);
            var download = await ReadAsync(added);
            download.GetProperty("state").GetString().Should().Be("fetchingMetadata");
            download.GetProperty("files").GetArrayLength().Should().Be(0);
            id = download.GetProperty("id").GetString()!;
        }

        (await RecordedPrioritiesAsync()).Should().BeEmpty();
        Engine.ArriveMetadata(hash);
        await NextEventAsync(reader, "download.updated", d => d.GetProperty("files").GetArrayLength() == 4, timeout.Token);
        Engine.GetAll().Single().Files.Select(f => f.Priority)
            .Should().Equal(FilePriority.Normal, FilePriority.High, FilePriority.High, FilePriority.Skip);
        (await RecordedPrioritiesAsync()).Should().Equal(FilePriority.Normal, FilePriority.High, FilePriority.High, FilePriority.Skip);

        using (var normal = await _client.PutAsJsonAsync($"/downloads/{id}/files/1", new { priority = "normal" }, Ct))
        {
            normal.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        Engine.Advance(hash, 10);
        var update = await NextEventAsync(
            reader, "download.updated", d => d.GetProperty("progress").GetDouble() == 0.1, timeout.Token);
        update.GetProperty("files")[1].GetProperty("priority").GetString().Should().Be("normal");
        Engine.GetAll().Single().Files[1].Priority.Should().Be(FilePriority.Normal);
    }

    [Fact]
    public async Task Without_asking_a_pack_keeps_the_engines_priorities()
    {
        var file = "d4:infod4:name4:Packed"u8.ToArray();
        Engine.Declare(new TorrentFile(file), "Show.S01", _packFiles);
        await OpenGateAsync();
        using var added = await PostAsync(new { torrentFile = Convert.ToBase64String(file) });
        added.StatusCode.Should().Be(HttpStatusCode.Created);
        (await RecordedPrioritiesAsync()).Should().Equal(FilePriority.Normal, FilePriority.Normal, FilePriority.Normal, FilePriority.Skip);
    }

    private static readonly FakeTorrentFile[] _packFiles =
    [
        new("Show.S01/Show.S01E03.mkv", 1000), new("Show.S01/Show.S01E01.mkv", 1000), new("Show.S01/Show.S01E02.mkv", 1000),
        new("Show.S01/Show.S01E01.mkv.scr", 1000),
    ];

    private async Task<List<FilePriority>> RecordedPrioritiesAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().DownloadFiles
            .OrderBy(f => f.Index).Select(f => f.Priority).ToListAsync(Ct);
    }

    [Fact]
    public async Task Unknown_files_bad_priorities_and_a_stopped_engine_are_refused_with_the_next_step()
    {
        await OpenGateAsync();
        var id = await AddAsync();

        await AssertProblemAsync(await _client.PutAsJsonAsync($"/downloads/{id}/files/2", new { priority = "low" }, Ct), HttpStatusCode.NotFound, "downloads.file_not_found");
        await AssertProblemAsync(
            await _client.PutAsJsonAsync($"/downloads/{Guid.CreateVersion7()}/files/0", new { priority = "low" }, Ct), HttpStatusCode.NotFound, "downloads.not_found");
        await AssertProblemAsync(await _client.PutAsJsonAsync($"/downloads/{id}/files/0", new { priority = "urgent" }, Ct), HttpStatusCode.BadRequest, "bad_request");
        await AssertProblemAsync(await _client.PutAsJsonAsync($"/downloads/{id}/limits", new { seedRatioLimit = 0 }, Ct), HttpStatusCode.BadRequest, "bad_request");
        await AssertProblemAsync(await _client.PutAsJsonAsync($"/downloads/{id}/limits", new { uploadLimitBytesPerSecond = 0 }, Ct), HttpStatusCode.BadRequest, "bad_request");
        await AssertProblemAsync(await _client.PutAsJsonAsync($"/downloads/{Guid.CreateVersion7()}/limits", new { }, Ct), HttpStatusCode.NotFound, "downloads.not_found");
    }

    [Fact]
    public async Task Changes_wait_for_the_vpn_while_the_engine_is_stopped()
    {
        var id = Guid.CreateVersion7();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            db.Downloads.Add(new Download { Id = id, InfoHash = InfoHash.Parse(Hash), Name = "Alien", SavePath = _root, RequestedBy = (await db.Users.FirstAsync(Ct)).Id });
            await db.SaveChangesAsync(Ct);
        }

        await AssertProblemAsync(await _client.PutAsJsonAsync($"/downloads/{id}/files/0", new { priority = "low" }, Ct), HttpStatusCode.Conflict, "downloads.vpn_not_ready");
        await AssertProblemAsync(await _client.PutAsJsonAsync($"/downloads/{id}/limits", new { }, Ct), HttpStatusCode.Conflict, "downloads.vpn_not_ready");
    }

    [Fact]
    public async Task A_downloads_limits_are_replaced_and_reach_the_engine_and_its_record()
    {
        await OpenGateAsync();
        var id = await AddAsync();
        var hash = InfoHash.Parse(Hash);

        using (var set = await _client.PutAsJsonAsync(
            $"/downloads/{id}/limits", new { downloadLimitBytesPerSecond = 50_000, seedRatioLimit = 1.5, seedTimeLimitHours = 12 }, Ct))
        {
            set.StatusCode.Should().Be(HttpStatusCode.OK);
            await ContractDocument.Instance.AssertConformsAsync(set, Ct);
            var download = await ReadAsync(set);
            download.GetProperty("downloadLimitBytesPerSecond").GetInt64().Should().Be(50_000);
            download.TryGetProperty("uploadLimitBytesPerSecond", out _).Should().BeFalse();
            download.GetProperty("seedRatioLimit").GetDouble().Should().Be(1.5);
            download.GetProperty("seedTimeLimitHours").GetInt32().Should().Be(12);
        }

        Engine.LimitsOf(hash).Should().Be(new SpeedLimits(50_000, null));
        Engine.SeedingLimitsOf(hash).Should().Be((1.5, TimeSpan.FromHours(12)));

        (await _client.PutAsJsonAsync($"/downloads/{id}/limits", new { }, Ct)).Dispose();
        Engine.LimitsOf(hash).Should().Be(SpeedLimits.Unlimited);
        Engine.SeedingLimitsOf(hash).Should().Be(((double?)null, (TimeSpan?)null));
        var one = await GetAsync($"/downloads/{id}");
        one.TryGetProperty("seedRatioLimit", out _).Should().BeFalse();
        one.TryGetProperty("downloadLimitBytesPerSecond", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Removing_keeps_the_files_unless_asked_to_delete_them()
    {
        await OpenGateAsync();
        var id = await AddAsync();
        Engine.Complete(InfoHash.Parse(Hash));
        var movie = Path.Combine(_factory.DataDirectory, "downloads", "Alien (1979)", "Alien.mkv");
        File.Exists(movie).Should().BeTrue();

        var importGate = _factory.Services.GetRequiredService<DownloadImporter.Gate>();
        var playables = _factory.Services.GetRequiredService<DownloadPlayables>();
        await importGate.Semaphore.WaitAsync(Ct);
        importGate.Done[Guid.Parse(id)] = (DownloadState.Seeding, null); // as an import pass leaves it
        importGate.Semaphore.Release();
        playables.Set(Guid.Parse(id), new Dictionary<int, Guid> { [0] = Guid.NewGuid() });

        using (var removed = await _client.DeleteAsync(new Uri($"/downloads/{id}", UriKind.Relative), Ct))
        {
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        File.Exists(movie).Should().BeTrue();
        await AssertProblemAsync(await _client.GetAsync(new Uri($"/downloads/{id}", UriKind.Relative), Ct), HttpStatusCode.NotFound, "downloads.not_found");
        importGate.Done.Should().NotContainKey(Guid.Parse(id), "a removed download's import state goes with it");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            (await playables.GetAsync(db, new Download { Id = Guid.Parse(id), Name = "Alien", SavePath = _root }, refresh: false, Ct)).Should().BeEmpty("its cached playables are gone, so the join runs again");
        }

        Engine.GetAll().Should().BeEmpty();

        id = await AddAsync();
        Engine.Complete(InfoHash.Parse(Hash));
        using (var deleted = await _client.DeleteAsync(new Uri($"/downloads/{id}?deleteData=true", UriKind.Relative), Ct))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        File.Exists(movie).Should().BeFalse();
        (await GetAsync("/downloads")).GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Progress_completion_and_removal_arrive_as_events_and_the_state_is_recorded()
    {
        await OpenGateAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var stream = await _client.GetAsync(new Uri("/events", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(timeout.Token));

        var id = await AddAsync();
        Engine.Advance(InfoHash.Parse(Hash), 25);
        var progress = await NextEventAsync(reader, "download.updated", d => d.GetProperty("progress").GetDouble() == 0.25, timeout.Token);
        ContractDocument.Instance.Validate(ContractDocument.ComponentSchema("Download"), progress).Should().BeEmpty();
        progress.GetProperty("id").GetString().Should().Be(id);

        Engine.Complete(InfoHash.Parse(Hash));
        await NextEventAsync(reader, "download.updated", d => d.GetProperty("state").GetString() == "seeding", timeout.Token);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Downloads.SingleAsync(Ct);
            row.State.Should().Be(DownloadState.Seeding);
            row.Progress.Should().Be(1);
        }

        (await _client.DeleteAsync(new Uri($"/downloads/{id}", UriKind.Relative), Ct)).Dispose();
        var removed = await NextEventAsync(reader, "download.removed", _ => true, timeout.Token);
        removed.GetProperty("id").GetString().Should().Be(id);
        ContractDocument.Instance.Validate(ContractDocument.ComponentSchema("DownloadRemovedEvent"), removed).Should().BeEmpty();
    }

    [Fact]
    public async Task Torrents_download_to_the_Managed_library_that_fits_the_title_else_the_oldest_else_the_data_folder()
    {
        await OpenGateAsync();
        (await SavePathOfAsync(await AddAsync())).Should().Be(Path.Combine(_factory.DataDirectory, "downloads"), "no Managed library yet");

        var showDownloads = await AddManagedAsync("Shows", "shows");
        var movieDownloads = await AddManagedAsync("Movies", "movies");
        var titleId = Guid.CreateVersion7();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            db.Titles.Add(new Title { Id = titleId, Kind = TitleKind.Movie, Name = "Heat" });
            await db.SaveChangesAsync(Ct);
        }

        var heat = new MagnetLink("magnet:?xt=urn:btih:" + new string('b', 40));
        var dune = new MagnetLink("magnet:?xt=urn:btih:" + new string('c', 40));
        Engine.Declare(heat, "Heat", [new FakeTorrentFile("Heat.mkv", 1000)]);
        Engine.Declare(dune, "Dune", [new FakeTorrentFile("Dune.mkv", 1000)]);
        using var forMovie = await PostAsync(new { magnet = heat.Uri, targetTitleId = titleId });
        using var unknown = await PostAsync(new { magnet = dune.Uri });

        (await SavePathOfAsync((await ReadAsync(forMovie)).GetProperty("id").GetString()!)).Should().Be(movieDownloads);
        (await SavePathOfAsync((await ReadAsync(unknown)).GetProperty("id").GetString()!)).Should().Be(showDownloads, "with no title, the oldest Managed library");
        Directory.Exists(movieDownloads).Should().BeTrue();
    }

    [Fact]
    public async Task A_chosen_Managed_library_wins_over_the_default_and_an_unknown_or_External_one_starts_nothing()
    {
        await OpenGateAsync();
        var showDownloads = await AddManagedAsync("Shows", "shows");
        var movieDownloads = await AddManagedAsync("Movies", "movies");
        var externalRoot = Path.Combine(_root, "External");
        Directory.CreateDirectory(externalRoot);
        (await _client.PostAsJsonAsync("/libraries", new { name = "External", kind = "external", contentType = "mixed", rootPaths = new[] { externalRoot } }, Ct)).Dispose();
        Guid showsId, moviesId, externalId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var libraries = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Libraries.AsNoTracking().ToListAsync(Ct);
            (showsId, moviesId, externalId) = (libraries.Single(l => l.Name == "Shows").Id, libraries.Single(l => l.Name == "Movies").Id, libraries.Single(l => l.Name == "External").Id);
        }

        await AssertProblemAsync(await PostAsync(new { magnet = Magnet, libraryId = Guid.NewGuid() }), HttpStatusCode.NotFound, "library.not_found");
        await AssertProblemAsync(await PostAsync(new { magnet = Magnet, libraryId = externalId }), HttpStatusCode.Conflict, "library.not_managed");
        Engine.GetAll().Should().BeEmpty();

        using var chosen = await PostAsync(new { magnet = Magnet, libraryId = moviesId });
        chosen.StatusCode.Should().Be(HttpStatusCode.Created);
        await ContractDocument.Instance.AssertConformsAsync(chosen, Ct);
        var download = await ReadAsync(chosen);
        download.GetProperty("libraryId").GetGuid().Should().Be(moviesId, "the choice beats the oldest library, the default with no title");
        (await SavePathOfAsync(download.GetProperty("id").GetString()!)).Should().Be(movieDownloads);

        var dune = new MagnetLink("magnet:?xt=urn:btih:" + new string('c', 40));
        Engine.Declare(dune, "Dune", [new FakeTorrentFile("Dune.mkv", 1000)]);
        using var byDefault = await PostAsync(new { magnet = dune.Uri });
        var defaulted = await ReadAsync(byDefault);
        defaulted.GetProperty("libraryId").GetGuid().Should().Be(showsId, "the default pick is recorded too");
        (await SavePathOfAsync(defaulted.GetProperty("id").GetString()!)).Should().Be(showDownloads);
    }

    [Fact]
    public async Task A_chosen_Managed_library_made_before_download_folders_says_it_has_none()
    {
        await OpenGateAsync();
        await AddManagedAsync("Movies", "movies");
        Guid moviesId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            var library = await db.Libraries.SingleAsync(Ct);
            library.DownloadPath = null; // as a Managed library made before the download path existed
            await db.SaveChangesAsync(Ct);
            moviesId = library.Id;
        }

        await AssertProblemAsync(await PostAsync(new { magnet = Magnet, libraryId = moviesId }), HttpStatusCode.Conflict, "library.no_download_folder");
        Engine.GetAll().Should().BeEmpty();
    }

    [Fact]
    public async Task A_download_folder_that_cannot_be_created_is_reported_with_what_to_do()
    {
        await OpenGateAsync();
        var downloads = await AddManagedAsync("Movies", "movies");
        Directory.Delete(downloads);
        await File.WriteAllTextAsync(downloads, "a file where the folder should be", Ct);

        await AssertProblemAsync(await PostAsync(new { magnet = Magnet }), HttpStatusCode.Conflict, "downloads.folder_unavailable");
        Engine.GetAll().Should().BeEmpty();
    }

    private async Task<string> AddManagedAsync(string name, string contentType)
    {
        var root = Path.Combine(_root, name);
        using var response = await _client.PostAsJsonAsync("/libraries", new
        {
            name,
            kind = "managed",
            contentType,
            rootPaths = new[] { root },
        }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return Path.Combine(root, ".downloads");
    }

    private async Task<string> SavePathOfAsync(string downloadId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        return (await db.Downloads.AsNoTracking().SingleAsync(d => d.Id == Guid.Parse(downloadId), Ct)).SavePath;
    }

    /// <summary>A healthy interface path, as in <see cref="TorrentSettingsApiTests"/>.</summary>
    private async Task OpenGateAsync()
    {
        _factory.NetworkInterfaces.Set("wg0", "WireGuard", "10.64.0.2");
        (await _client.PutAsJsonAsync("/settings/vpn", new { mode = "interface", interfaceId = "wg0" }, Ct)).Dispose();
        var gate = _factory.Services.GetRequiredService<VpnGate>();
        gate.RequestCheck();
        await gate.TickAsync(Ct);
        gate.IsOpen.Should().BeTrue();
    }

    private async Task<string> AddAsync()
    {
        using var added = await PostAsync(new { magnet = Magnet });
        added.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await ReadAsync(added)).GetProperty("id").GetString()!;
    }

    private Task<HttpResponseMessage> PostAsync(object body) => _client.PostAsJsonAsync("/downloads", body, Ct);

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await _client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return await ReadAsync(response);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private async Task AssertInvalidAsync(object body, string field)
    {
        using var response = await PostAsync(body);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, field);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        var problem = await ReadAsync(response);
        problem.GetProperty("code").GetString().Should().Be("bad_request");
        problem.GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue(field);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            response.StatusCode.Should().Be(status, code);
            await ContractDocument.Instance.AssertConformsAsync(response, Ct);
            var problem = await ReadAsync(response);
            problem.GetProperty("code").GetString().Should().Be(code);
            problem.GetProperty("action").GetString().Should().NotBeNullOrWhiteSpace();
        }
    }

    /// <summary>Reads SSE frames until one of <paramref name="type"/> whose data matches; returns that data.</summary>
    private static async Task<JsonElement> NextEventAsync(StreamReader reader, string type, Func<JsonElement, bool> match, CancellationToken ct)
    {
        string? eventType = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventType = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal) && eventType == type)
            {
                var data = JsonDocument.Parse(line[5..]).RootElement.GetProperty("data").Clone();
                if (match(data))
                {
                    return data;
                }
            }
        }

        throw new InvalidOperationException($"The event stream ended before a matching {type} event.");
    }
}
