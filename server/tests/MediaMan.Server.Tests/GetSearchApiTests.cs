using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Fakes;
using MediaMan.Server.Releases;
using MediaMan.Server.Tests.Conformance;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MediaMan.Server.Tests;

/// <summary>The "Get" search (SPEC §7.6) over Torznab feeds on <see cref="FakeIndexerHttp"/> and <see cref="FakeMetadataProvider"/>.</summary>
public sealed class GetSearchApiTests : IAsyncDisposable
{
    private const string Matrix = "tmdb:movie/603";
    private const string BreakingBad = "tmdb:tv/1396";

    private readonly FakeMetadataProvider _provider = new();
    private readonly MediaManFactory _factory;

    public GetSearchApiTests()
    {
        _factory = new MediaManFactory { ConfigureServices = s => s.AddSingleton<IMetadataProvider>(_provider) };
        _factory.IndexerHttp.Serve("t=caps", "torznab-caps.xml");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    [Fact]
    public async Task A_movie_search_keeps_the_title_classifies_flags_and_ranks_by_chips_then_seeders()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        await AddFeedAsync(client, "One", "one.test");
        _factory.IndexerHttp.Serve("one.test/api?t=movie", "torznab-get-movie.xml");

        var result = await SearchAsync(client, new
        {
            titleRef = Matrix,
            filter = new { resolutions = Of("1080p"), languages = Of("de") },
        });

        var items = result.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("title").GetString()).Should().Equal(
            "The Matrix 1999 1080p WEB GERMAN",
            "The.Matrix.1999.1080p.WEB.mkv.exe",
            "The Matrix 1999 1080p BluRay x264",
            "The.Matrix.1999.2160p.UHD.BluRay.x265.HDR-GRP");
        items.Select(i => i.GetProperty("chipMatches").GetInt32()).Should().Equal(2, 1, 1, 0);
        items.Select(i => i.GetProperty("dangerous").GetBoolean()).Should().Equal(false, true, false, false);
        items.Select(i => i.GetProperty("indexerName").GetString()).Should().AllBe("One");
        items.Select(i => i.GetProperty("id").GetString()).Should().OnlyHaveUniqueItems();

        // 136 minutes: 10 GB at 1080p is 4.4 GB/h (High), 60 GB at 2160p 26.5 GB/h (Max), 3 GB at 1080p 1.3 GB/h (Low).
        var quality = items.ToDictionary(i => i.GetProperty("title").GetString()!, i => i.GetProperty("quality"));
        quality["The Matrix 1999 1080p BluRay x264"].GetProperty("bitrateTier").GetString().Should().Be("high");
        quality["The.Matrix.1999.2160p.UHD.BluRay.x265.HDR-GRP"].GetProperty("bitrateTier").GetString().Should().Be("max");
        quality["The.Matrix.1999.2160p.UHD.BluRay.x265.HDR-GRP"].GetProperty("dynamicRange").GetString().Should().Be("hdr");
        quality["The.Matrix.1999.2160p.UHD.BluRay.x265.HDR-GRP"].GetProperty("resolution").GetString().Should().Be("2160p");
        quality["The Matrix 1999 1080p WEB GERMAN"].GetProperty("bitrateTier").GetString().Should().Be("low");
        quality["The Matrix 1999 1080p WEB GERMAN"].GetProperty("languages").EnumerateArray().Select(l => l.GetString()).Should().Equal("de");
        result.GetProperty("failedSources").EnumerateArray().Should().BeEmpty();

        _factory.IndexerHttp.Requests.Should().Contain(r => r.Url.Query.Contains("t=movie", StringComparison.Ordinal)
            && r.Url.Query.Contains("tmdbid=603", StringComparison.Ordinal) && r.Url.Query.Contains("cat=2000", StringComparison.Ordinal));

        // The ids stay findable for a download to start from them.
        var cache = _factory.Services.GetRequiredService<ReleaseCache>();
        var cached = cache.Get(items[0].GetProperty("id").GetString()!);
        cached!.Release.Title.Should().Be("The Matrix 1999 1080p WEB GERMAN");
        cached.Release.MagnetUri.Should().Contain("cccccccc");
        cached.TitleRef.ToString().Should().Be(Matrix);

        // Searching again, even with other chips, keeps the ids, so results on screen stay downloadable and the cache doesn't grow.
        var again = await SearchAsync(client, new { titleRef = Matrix, filter = new { resolutions = Of("2160p") } });
        again.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString())
            .Should().BeEquivalentTo(items.Select(i => i.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task Releases_are_classified_against_the_saved_tier_table()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        await AddFeedAsync(client, "One", "one.test");
        _factory.IndexerHttp.Serve("one.test/api?t=movie", "torznab-get-movie.xml");
        using var saved = await client.PutAsJsonAsync("/settings/quality/tiers", new
        {
            rows = new object[]
            {
                new { resolution = "720p", medium = 0.7, high = 1.5, max = 3 },
                new { resolution = "1080p", medium = 2, high = 5, max = 12 },
                new { resolution = "1440p", medium = 2.5, high = 6, max = 14 },
                new { resolution = "2160p", medium = 4, high = 10, max = 25 },
            },
        }, Ct);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await SearchAsync(client, new { titleRef = Matrix });

        // 10 GB at 1080p over 136 minutes is 4.4 GB/h: High by the defaults, Medium once High starts at 5.
        result.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("title").GetString() == "The Matrix 1999 1080p BluRay x264")
            .GetProperty("quality").GetProperty("bitrateTier").GetString().Should().Be("medium");
    }

    [Fact]
    public async Task An_indexer_that_hangs_throws_unexpectedly_or_lost_its_definition_fails_alone_with_its_reason()
    {
        await using var factory = new MediaManFactory
        {
            ConfigureServices = s => s.AddSingleton<IMetadataProvider>(_provider)
                .AddSingleton(new IndexerCallOptions(TimeSpan.FromMilliseconds(200))),
        };
        factory.IndexerHttp.Serve("t=caps", "torznab-caps.xml");
        using var client = await factory.CreateSignedInClientAsync(Ct);
        await AddFeedAsync(client, "One", "one.test");
        await AddFeedAsync(client, "Hangs", "hangs.test");
        await AddFeedAsync(client, "Buggy", "buggy.test");
        await AddDefinedIndexerAsync(client, "Defined");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().IndexerDefinitions.ExecuteDeleteAsync(Ct);
        }

        factory.IndexerHttp.Serve("one.test/api?t=movie", "torznab-get-movie.xml")
            .Hang("hangs.test/api?t=movie")
            .Throw("buggy.test/api?t=movie", new InvalidOperationException("http://buggy.test/api?apikey=the key"));

        var result = await SearchAsync(client, new { titleRef = Matrix });

        result.GetProperty("items").GetArrayLength().Should().Be(4);
        var failed = result.GetProperty("failedSources").EnumerateArray()
            .ToDictionary(f => f.GetProperty("name").GetString()!, f => f.GetProperty("reason").GetString()!);
        failed.Keys.Should().BeEquivalentTo(["Hangs", "Buggy", "Defined"]);
        failed["Hangs"].Should().StartWith("Hangs didn't answer within");
        failed["Buggy"].Should().Be("Buggy failed unexpectedly. Test the indexer in Settings → Indexers.");
        failed["Defined"].Should().Contain("definition was removed");
    }

    [Fact]
    public async Task Failing_indexers_are_listed_with_their_reason_and_the_others_still_answer()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        await AddFeedAsync(client, "One", "one.test");
        await AddFeedAsync(client, "Slow", "slow.test");
        await AddFeedAsync(client, "Down", "down.test");
        var off = await AddFeedAsync(client, "Off", "off.test");
        using (var disabled = await client.PatchAsJsonAsync($"/indexers/{off}", new { enabled = false }, Ct))
        {
            disabled.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        _factory.IndexerHttp.Serve("one.test/api?t=movie", "torznab-get-movie.xml")
            .Serve("off.test/api?t=movie", "torznab-get-movie.xml")
            .TimeOut("slow.test/api?t=movie")
            .Unreachable("down.test/api?t=movie");

        var result = await SearchAsync(client, new { titleRef = Matrix });

        result.GetProperty("items").GetArrayLength().Should().Be(4);
        var failed = result.GetProperty("failedSources").EnumerateArray()
            .ToDictionary(f => f.GetProperty("name").GetString()!, f => f.GetProperty("reason").GetString()!);
        failed.Keys.Should().BeEquivalentTo(["Slow", "Down"]);
        failed["Slow"].Should().Contain("didn't answer");
        failed["Down"].Should().Contain("couldn't be reached");
        failed.Values.Should().NotContain(r => r.Contains("the key", StringComparison.Ordinal));
        _factory.IndexerHttp.Requests.Should().NotContain(r => r.Url.Host == "off.test");
    }

    [Fact]
    public async Task A_show_search_keeps_the_season_pack_and_the_chosen_episodes()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        await AddFeedAsync(client, "One", "one.test");
        _factory.IndexerHttp.Serve("one.test/api?t=tvsearch", "torznab-get-show.xml");

        var episode = await SearchAsync(client, new { titleRef = BreakingBad, season = 1, episodes = Of(2) });
        var items = episode.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("title").GetString()).Should().Equal("Breaking.Bad.S01E02.720p.WEB", "Breaking.Bad.S01.1080p.BluRay.x264");
        items[0].GetProperty("episodes").EnumerateArray().Select(e => e.GetInt32()).Should().Equal(2);
        items[1].TryGetProperty("episodes", out _).Should().BeFalse();
        // 47-minute episodes: one at 0.5 GB is 0.64 GB/h (Low); the 7-episode pack at 20 GB is 3.6 GB/h (Medium).
        items.Select(i => i.GetProperty("quality").GetProperty("bitrateTier").GetString()).Should().Equal("low", "medium");
        _factory.IndexerHttp.Requests.Should().Contain(r => r.Url.Query.Contains("season=1", StringComparison.Ordinal)
            && r.Url.Query.Contains("ep=2", StringComparison.Ordinal) && r.Url.Query.Contains("tvdbid=81189", StringComparison.Ordinal));

        var season = await SearchAsync(client, new { titleRef = BreakingBad, season = 1 });
        season.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString())
            .Should().Equal("Breaking.Bad.S01.1080p.BluRay.x264");
    }

    [Fact]
    public async Task Requests_that_dont_fit_the_title_or_the_contract_are_refused_by_field()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);

        (await InvalidAsync(client, new { titleRef = Matrix, season = 1 })).Should().Equal("season");
        (await InvalidAsync(client, new { titleRef = BreakingBad })).Should().Equal("season");
        (await InvalidAsync(client, new { titleRef = BreakingBad, episodes = Of(1) })).Should().Equal("episodes");
        (await InvalidAsync(client, new { titleRef = Matrix, filter = new { resolutions = Of("480p") } })).Should().Equal("filter.resolutions");
        (await InvalidAsync(client, new { titleRef = Matrix, filter = new { languages = Of("xx") } })).Should().Equal("filter.languages");
        (await InvalidAsync(client, new { titleRef = Matrix, filter = new { resolutions = Enumerable.Repeat("1080p", 11).ToList() } }))
            .Should().Equal("filter.resolutions");
        (await InvalidAsync(client, new { titleRef = Matrix, filter = new { codecs = Enumerable.Repeat("x265", 21).ToList() } }))
            .Should().Equal("filter.codecs");

        using var notCatalog = await client.PostAsJsonAsync("/catalog/releases", new { titleRef = "not a ref" }, Ct);
        notCatalog.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ContractDocument.Instance.AssertConformsAsync(notCatalog, Ct);
        (await notCatalog.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().Should().Be("catalog.invalid");

        using var unknown = await client.PostAsJsonAsync("/catalog/releases", new { titleRef = "tmdb:movie/999999999" }, Ct);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await ContractDocument.Instance.AssertConformsAsync(unknown, Ct);

        _provider.FailNext(FakeProviderError.Timeout);
        using var down = await client.PostAsJsonAsync("/catalog/releases", new { titleRef = Matrix }, Ct);
        down.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        await ContractDocument.Instance.AssertConformsAsync(down, Ct);
    }

    [Fact]
    public async Task A_raw_search_sends_the_query_as_typed_and_keeps_every_release_ranked_and_cached_without_a_title()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        await AddFeedAsync(client, "One", "one.test");
        _factory.IndexerHttp.Serve("one.test/api?t=search", "torznab-get-movie.xml");

        var result = await RawSearchAsync(client, new { query = " matrix 1080p ", filter = new { resolutions = Of("1080p") } });

        var items = result.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("title").GetString()).Should().Contain(["The Matrix Reloaded 2003 1080p BluRay", "Sintel 2010 720p WEB"],
            "a raw search drops nothing for its name");
        items.Should().HaveCount(7);
        items.Select(i => i.GetProperty("chipMatches").GetInt32()).Should().BeInDescendingOrder();
        items.Where(i => i.GetProperty("quality").TryGetProperty("bitrateTier", out _)).Should().BeEmpty(
            "there's no runtime to divide the size by");
        items.Single(i => i.GetProperty("title").GetString() == "The.Matrix.1999.1080p.WEB.mkv.exe").GetProperty("dangerous").GetBoolean().Should().BeTrue();
        _factory.IndexerHttp.Requests.Should().Contain(r => r.Url.Query.Contains("q=matrix%201080p", StringComparison.Ordinal)
            && !r.Url.Query.Contains("cat=", StringComparison.Ordinal));

        var cached = _factory.Services.GetRequiredService<ReleaseCache>().Get(items[0].GetProperty("id").GetString()!);
        cached!.TitleRef.Should().BeNull();

        _factory.IndexerHttp.Serve("one.test/api?t=movie", "torznab-get-movie.xml");
        await RawSearchAsync(client, new { query = "matrix", kind = "movie" });
        _factory.IndexerHttp.Requests.Should().Contain(r => r.Url.Query.Contains("t=movie", StringComparison.Ordinal)
            && r.Url.Query.Contains("cat=2000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_raw_search_asks_only_the_chosen_indexers_and_lists_the_ones_that_fail()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        var one = await AddFeedAsync(client, "One", "one.test");
        var down = await AddFeedAsync(client, "Down", "down.test");
        await AddFeedAsync(client, "Skipped", "skipped.test");
        _factory.IndexerHttp.Serve("one.test/api?t=search", "torznab-get-movie.xml")
            .Serve("skipped.test/api?t=search", "torznab-get-movie.xml")
            .Unreachable("down.test/api?t=search");

        var result = await RawSearchAsync(client, new { query = "matrix", indexerIds = Of(one, down) });

        result.GetProperty("items").EnumerateArray().Should().OnlyContain(i => i.GetProperty("indexerName").GetString() == "One");
        result.GetProperty("failedSources").EnumerateArray().Select(f => f.GetProperty("name").GetString()).Should().Equal("Down");
        _factory.IndexerHttp.Requests.Should().NotContain(r => r.Url.Host == "skipped.test");
    }

    [Fact]
    public async Task Raw_searches_that_dont_fit_the_contract_or_name_an_unknown_indexer_are_refused_by_field()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        var off = await AddFeedAsync(client, "Off", "off.test");
        using (var disabled = await client.PatchAsJsonAsync($"/indexers/{off}", new { enabled = false }, Ct))
        {
            disabled.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await RawInvalidAsync(client, new { query = "  " })).Should().Equal("query");
        (await RawInvalidAsync(client, new { query = new string('a', 201) })).Should().Equal("query");
        (await RawInvalidAsync(client, new { query = "matrix", kind = "episode" })).Should().Equal("kind");
        (await RawInvalidAsync(client, new { query = "matrix", indexerIds = Of(off, off) })).Should().Equal("indexerIds");
        (await RawInvalidAsync(client, new { query = "matrix", indexerIds = Of(off) })).Should().Equal("indexerIds");
        (await RawInvalidAsync(client, new { query = "matrix", indexerIds = Of(Guid.NewGuid()) })).Should().Equal("indexerIds");
        (await RawInvalidAsync(client, new { query = "matrix", filter = new { resolutions = Of("480p") } })).Should().Equal("filter.resolutions");
        _factory.IndexerHttp.Requests.Should().NotContain(r => r.Url.Host == "off.test");
    }

    private static async Task<JsonElement> RawSearchAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/releases/search", body, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<IEnumerable<string>> RawInvalidAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/releases/search", body, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().Should().Be("releases.invalid");
        return problem.GetProperty("errors").EnumerateObject().Select(p => p.Name).ToList();
    }

    private static List<T> Of<T>(params T[] items) => [.. items];

    private static async Task<Guid> AddFeedAsync(HttpClient client, string name, string host)
    {
        using var created = await client.PostAsJsonAsync("/indexers", new
        {
            name,
            type = "torznab",
            settings = new Dictionary<string, string> { ["url"] = $"http://{host}/", ["apikey"] = "the key" },
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private static async Task AddDefinedIndexerAsync(HttpClient client, string name)
    {
        using (var imported = await client.PostAsJsonAsync("/indexer-definitions/import", new { }, Ct))
        {
            imported.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var list = await client.GetFromJsonAsync<JsonElement>("/indexer-definitions", Ct);
        var definitionId = list.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("key").GetString() == "examplehtml").GetProperty("id").GetGuid();
        using var created = await client.PostAsJsonAsync("/indexers", new
        {
            name,
            definitionId,
            settings = new Dictionary<string, string> { ["username"] = "me", ["password"] = "secret" },
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private static async Task<JsonElement> SearchAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/catalog/releases", body, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<IEnumerable<string>> InvalidAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/catalog/releases", body, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().Should().Be("releases.invalid");
        return problem.GetProperty("errors").EnumerateObject().Select(p => p.Name).ToList();
    }
}
