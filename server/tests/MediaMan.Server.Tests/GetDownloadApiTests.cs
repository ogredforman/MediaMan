using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Fakes;
using MediaMan.Server.Releases;
using MediaMan.Server.Tests.Conformance;
using MediaMan.Server.Torrents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MediaMan.Server.Tests;

/// <summary>
/// Starting a download from a Get result (SPEC §7.6 step 5, §7.7): <c>POST /downloads</c> with a <see cref="ReleaseCache"/> id, over
/// <see cref="FakeTorrentEngine"/>, <see cref="FakeIndexerHttp"/> and <see cref="FakeMetadataProvider"/>.
/// </summary>
public sealed class GetDownloadApiTests : IAsyncLifetime
{
    private const string Matrix = "tmdb:movie/603";
    private const string Magnet = "magnet:?xt=urn:btih:cccccccccccccccccccccccccccccccccccccccc&dn=Matrix";
    private const string OtherMagnet = "magnet:?xt=urn:btih:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb&dn=Matrix";

    private readonly FakeMetadataProvider _provider = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"));
    private MediaManFactory _factory = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeTorrentEngine Engine => _factory.TorrentEngine;

    public async ValueTask InitializeAsync()
    {
        _factory = new MediaManFactory { ConfigureServices = s => s.AddSingleton<IMetadataProvider>(_provider) };
        _client = await _factory.CreateSignedInClientAsync(Ct);
        Engine.Declare(new MagnetLink(Magnet), "The Matrix (1999)", [new FakeTorrentFile("The Matrix (1999)/The.Matrix.mkv", 1000)]);
        Engine.Declare(new MagnetLink(OtherMagnet), "The Matrix 1080p", [new FakeTorrentFile("The Matrix 1080p/matrix.mkv", 1000)]);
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
    public async Task A_magnet_result_starts_linked_to_the_title_added_once_from_the_catalog()
    {
        await OpenGateAsync();

        var first = await StartAsync(Cache(new ReleaseResult { IndexerId = Guid.Empty.ToString(), Title = "The Matrix", MagnetUri = Magnet, Parsed = new() }));
        var second = await StartAsync(Cache(new ReleaseResult { IndexerId = Guid.Empty.ToString(), Title = "The Matrix 1080p", MagnetUri = OtherMagnet, Parsed = new() }));

        var titleId = first.GetProperty("targetTitleId").GetGuid();
        second.GetProperty("targetTitleId").GetGuid().Should().Be(titleId, "the second download reuses the title the first one added");
        first.GetProperty("name").GetString().Should().Be("The Matrix (1999)");
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        var title = await db.Titles.SingleAsync(Ct);
        (title.Id, title.Name, title.Kind).Should().Be((titleId, "The Matrix", TitleKind.Movie));
        _provider.TitleRequests.Should().ContainSingle().Which.Should().Be(ExternalId.Parse(Matrix));
        _factory.IndexerHttp.Requests.Should().BeEmpty("a magnet needs no request to the indexer");
    }

    [Fact]
    public async Task A_result_without_a_magnet_fetches_its_torrent_through_the_indexer_that_found_it()
    {
        await OpenGateAsync();
        var indexerId = await AddFeedAsync("One", "one.test");
        const string torrent = "d4:infod4:name6:Matrixee";
        _factory.IndexerHttp.ServeContent("one.test/dl/1", torrent, "application/x-bittorrent");
        var hash = Engine.Declare(new TorrentFile(System.Text.Encoding.ASCII.GetBytes(torrent)), "The Matrix (1999)",
            [new FakeTorrentFile("The Matrix (1999)/The.Matrix.mkv", 1000)]);

        var download = await StartAsync(Cache(new ReleaseResult
        {
            IndexerId = indexerId.ToString(),
            Title = "The Matrix",
            TorrentUrl = "http://one.test/dl/1?apikey=the%20key",
            Parsed = new(),
        }));

        download.GetProperty("infoHash").GetString().Should().Be(hash.ToString());
        download.TryGetProperty("targetTitleId", out _).Should().BeTrue();
        _factory.IndexerHttp.Requests.Should().ContainSingle(r => r.Url.AbsolutePath == "/dl/1");
    }

    [Fact]
    public async Task An_expired_id_a_closed_gate_and_a_bad_body_start_nothing_and_add_no_title()
    {
        var id = Cache(new ReleaseResult { IndexerId = Guid.Empty.ToString(), Title = "The Matrix", MagnetUri = Magnet, Parsed = new() });

        await AssertProblemAsync(await PostAsync(new { releaseId = id }), HttpStatusCode.Conflict, "downloads.vpn_not_ready");
        await AssertProblemAsync(await PostAsync(new { releaseId = "0123456789abcdef0123456789abcdef" }), HttpStatusCode.NotFound, "releases.not_found");
        await AssertProblemAsync(await PostAsync(new { releaseId = id, magnet = Magnet }), HttpStatusCode.BadRequest, "bad_request");
        await AssertProblemAsync(await PostAsync(new { releaseId = new string('a', 65) }), HttpStatusCode.BadRequest, "bad_request");
        await AssertProblemAsync(await PostAsync(new { releaseId = id, libraryId = Guid.NewGuid() }), HttpStatusCode.NotFound, "library.not_found");

        Engine.GetAll().Should().BeEmpty();
        await using var scope = _factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Titles.AnyAsync(Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task A_failing_or_removed_indexer_is_a_502_with_its_reason_and_a_down_catalog_a_503()
    {
        await OpenGateAsync();
        var indexerId = await AddFeedAsync("One", "one.test");
        _factory.IndexerHttp.ServeContent("one.test/dl/1", "gone", "text/plain", HttpStatusCode.NotFound);
        string ViaIndexer(Guid id) => Cache(new ReleaseResult { IndexerId = id.ToString(), Title = "The Matrix", TorrentUrl = "http://one.test/dl/1", Parsed = new() });

        var failing = await AssertProblemAsync(await PostAsync(new { releaseId = ViaIndexer(indexerId) }), HttpStatusCode.BadGateway,
            "releases.source_unavailable");
        failing.GetProperty("detail").GetString().Should().Be("One answered 404 instead of sending the torrent. Search again, or test the indexer in Settings → Indexers.");
        var removed = await AssertProblemAsync(await PostAsync(new { releaseId = ViaIndexer(Guid.NewGuid()) }), HttpStatusCode.BadGateway,
            "releases.source_unavailable");
        removed.GetProperty("detail").GetString().Should().Contain("removed or turned off");

        _provider.FailNext(FakeProviderError.Timeout, calls: 10);
        await AssertProblemAsync(
            await PostAsync(new { releaseId = Cache(new ReleaseResult { IndexerId = indexerId.ToString(), Title = "The Matrix", MagnetUri = Magnet, Parsed = new() }) }),
            HttpStatusCode.ServiceUnavailable, "metadata.unavailable");
        Engine.GetAll().Should().BeEmpty();
    }

    [Fact]
    public async Task A_raw_search_result_starts_with_no_target_title_and_imports_nothing_from_the_catalog()
    {
        await OpenGateAsync();
        var releaseId = _factory.Services.GetRequiredService<ReleaseCache>().Add(new CachedRelease(
            new ReleaseResult { IndexerId = Guid.Empty.ToString(), Title = "The Matrix", MagnetUri = Magnet, Parsed = new() }, null, null, []));
        _provider.FailNext(FakeProviderError.Timeout, calls: 10); // a catalog lookup would fail the download

        var download = await StartAsync(releaseId);

        download.TryGetProperty("targetTitleId", out _).Should().BeFalse();
        await using var scope = _factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Titles.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task A_result_starts_in_the_chosen_Managed_library_and_never_in_an_External_one()
    {
        await OpenGateAsync();
        await AddLibraryAsync("Shows", "managed", "shows");
        var moviesId = await AddLibraryAsync("Movies", "managed", "movies");
        var externalId = await AddLibraryAsync("External", "external", "mixed");

        await AssertProblemAsync(await PostAsync(new { releaseId = Cache(new ReleaseResult { IndexerId = Guid.Empty.ToString(), Title = "The Matrix", MagnetUri = Magnet, Parsed = new() }), libraryId = externalId }),
            HttpStatusCode.Conflict, "library.not_managed");
        Engine.GetAll().Should().BeEmpty();

        using var response = await PostAsync(new { releaseId = Cache(new ReleaseResult { IndexerId = Guid.Empty.ToString(), Title = "The Matrix", MagnetUri = Magnet, Parsed = new() }), libraryId = moviesId });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        var download = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        download.GetProperty("libraryId").GetGuid().Should().Be(moviesId);
        await using var scope = _factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Downloads.AsNoTracking().SingleAsync(Ct)).SavePath
            .Should().Be(Path.Combine(_root, "Movies", ".downloads"));
    }

    private async Task<Guid> AddLibraryAsync(string name, string kind, string contentType)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(root);
        using var response = await _client.PostAsJsonAsync("/libraries", new { name, kind, contentType, rootPaths = new[] { root } }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private string Cache(ReleaseResult release) =>
        _factory.Services.GetRequiredService<ReleaseCache>().Add(new CachedRelease(release, ExternalId.Parse(Matrix), null, []));

    private async Task<JsonElement> StartAsync(string releaseId)
    {
        using var response = await PostAsync(new { releaseId });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private Task<HttpResponseMessage> PostAsync(object body) => _client.PostAsJsonAsync("/downloads", body, Ct);

    private async Task<Guid> AddFeedAsync(string name, string host)
    {
        using var created = await _client.PostAsJsonAsync("/indexers", new
        {
            name,
            type = "torznab",
            settings = new Dictionary<string, string> { ["url"] = $"http://{host}/", ["apikey"] = "the key" },
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private async Task OpenGateAsync()
    {
        _factory.NetworkInterfaces.Set("wg0", "WireGuard", "10.64.0.2");
        (await _client.PutAsJsonAsync("/settings/vpn", new { mode = "interface", interfaceId = "wg0" }, Ct)).Dispose();
        var gate = _factory.Services.GetRequiredService<VpnGate>();
        gate.RequestCheck();
        await gate.TickAsync(Ct);
        gate.IsOpen.Should().BeTrue();
    }

    private static async Task<JsonElement> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync(Ct));
            await ContractDocument.Instance.AssertConformsAsync(response, Ct);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            problem.GetProperty("code").GetString().Should().Be(code);
            problem.GetProperty("action").GetString().Should().NotBeNullOrWhiteSpace();
            return problem;
        }
    }
}
