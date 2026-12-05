using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MediaMan.Server.Settings;
using MediaMan.Server.Tests.Conformance;

namespace MediaMan.Server.Tests;

/// <summary>Saved quality profiles, the last-used chips and the tier table (SPEC §8 quality, §7.6 step 2).</summary>
public sealed class QualityApiTests : IAsyncDisposable
{
    private readonly MediaManFactory _factory = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    [Fact]
    public async Task A_user_saves_renames_lists_and_deletes_their_own_profiles()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        using var other = _factory.CreateClient(await _factory.CreateUserAsync(Ct));

        var fourK = await CreateAsync(client, new { name = " 4K HDR ", filter = new { resolutions = Of("2160p"), dynamicRanges = Of("hdr", "dolbyVision") } });
        fourK.GetProperty("name").GetString().Should().Be("4K HDR");
        fourK.GetProperty("filter").GetProperty("dynamicRanges").EnumerateArray().Select(v => v.GetString()).Should().Equal("hdr", "dolbyVision");
        var small = await CreateAsync(client, new { name = "anime small", filter = new { bitrateTiers = Of("low"), languages = Of("ja") } });
        await CreateAsync(other, new { name = "Theirs" });

        (await NamesAsync(client)).Should().Equal("4K HDR", "anime small");
        (await NamesAsync(other)).Should().Equal("Theirs");

        var id = small.GetProperty("id").GetGuid();
        using var renamed = await client.PutAsJsonAsync($"/quality/profiles/{id}", new { name = "Anime", filter = new { codecs = Of("x265") } }, Ct);
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(renamed, Ct);
        var saved = await renamed.Content.ReadFromJsonAsync<JsonElement>(Ct);
        saved.GetProperty("filter").GetProperty("codecs")[0].GetString().Should().Be("x265");
        saved.GetProperty("filter").GetProperty("languages").GetArrayLength().Should().Be(0, "the chips are replaced, not merged");
        (await NamesAsync(client)).Should().Equal("4K HDR", "Anime");

        // Another user's profile reads as not found, to change or delete.
        using var notMine = await other.PutAsJsonAsync($"/quality/profiles/{id}", new { name = "Mine now" }, Ct);
        notMine.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await ContractDocument.Instance.AssertConformsAsync(notMine, Ct);
        (await notMine.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().Should().Be("quality.not_found");
        using var notMineDelete = await other.DeleteAsync(new Uri($"/quality/profiles/{id}", UriKind.Relative), Ct);
        notMineDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var deleted = await client.DeleteAsync(new Uri($"/quality/profiles/{id}", UriKind.Relative), Ct);
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await NamesAsync(client)).Should().Equal("4K HDR");
        using var again = await client.DeleteAsync(new Uri($"/quality/profiles/{id}", UriKind.Relative), Ct);
        again.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Profiles_with_a_bad_name_or_chips_are_refused_by_field_and_capped_per_user()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        var first = await CreateAsync(client, new { name = "Best" });

        (await InvalidAsync(client.PostAsJsonAsync("/quality/profiles", new { name = "  " }, Ct))).Should().Equal("name");
        (await InvalidAsync(client.PostAsJsonAsync("/quality/profiles", new { name = new string('x', 61) }, Ct))).Should().Equal("name");
        (await InvalidAsync(client.PostAsJsonAsync("/quality/profiles", new { name = "BEST" }, Ct))).Should().Equal("name");
        (await InvalidAsync(client.PostAsJsonAsync("/quality/profiles", new { name = "Ok", filter = new { resolutions = Of("480p") } }, Ct)))
            .Should().Equal("filter.resolutions");

        // Renaming a profile to its own name, in another case, is fine.
        using var same = await client.PutAsJsonAsync($"/quality/profiles/{first.GetProperty("id").GetGuid()}", new { name = "BEST" }, Ct);
        same.StatusCode.Should().Be(HttpStatusCode.OK);

        for (var i = 1; i < QualityEndpoints.MaxProfiles; i++)
        {
            await CreateAsync(client, new { name = $"Profile {i}" });
        }

        using var tooMany = await client.PostAsJsonAsync("/quality/profiles", new { name = "One more" }, Ct);
        tooMany.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await ContractDocument.Instance.AssertConformsAsync(tooMany, Ct);
        (await tooMany.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().Should().Be("quality.profile_limit");
    }

    [Fact]
    public async Task The_last_used_chips_are_remembered_per_user()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);
        using var other = _factory.CreateClient(await _factory.CreateUserAsync(Ct));

        var empty = await LastAsync(client);
        empty.EnumerateObject().Should().OnlyContain(p => p.Value.GetArrayLength() == 0, "nothing is remembered yet");

        using var saved = await client.PutAsJsonAsync("/quality/last-filter", new { resolutions = Of("1080p"), sources = Of(" BluRay ") }, Ct);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(saved, Ct);

        var last = await LastAsync(client);
        last.GetProperty("resolutions").EnumerateArray().Select(v => v.GetString()).Should().Equal("1080p");
        last.GetProperty("sources").EnumerateArray().Select(v => v.GetString()).Should().Equal("BluRay");
        (await LastAsync(other)).GetProperty("resolutions").GetArrayLength().Should().Be(0);

        (await InvalidAsync(client.PutAsJsonAsync("/quality/last-filter", new { bitrateTiers = Of("huge") }, Ct))).Should().Equal("bitrateTiers");
        (await LastAsync(client)).GetProperty("resolutions").GetArrayLength().Should().Be(1, "a refused filter leaves the saved one");
    }

    [Fact]
    public async Task The_tier_table_starts_at_the_defaults_and_saves_only_rising_rows_for_every_resolution()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);

        var start = await TiersAsync(client);
        start.GetProperty("rows").ToString().Should().Be(start.GetProperty("defaults").ToString());
        Row(start, "1080p").Should().Be((1.5, 4, 10));

        var rows = new[] { R("720p", 1, 2, 3), R("1080p", 2, 5, 12), R("1440p", 3, 7, 15), R("2160p", 5, 12, 30) };
        using var saved = await client.PutAsJsonAsync("/settings/quality/tiers", new { rows }, Ct);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(saved, Ct);
        var read = await TiersAsync(client);
        Row(read, "1080p").Should().Be((2, 5, 12));
        Row(read, "2160p").Should().Be((5, 12, 30));
        Row(read, "720p").Should().Be((1, 2, 3));
        read.GetProperty("defaults").ToString().Should().Be(start.GetProperty("defaults").ToString());

        (await InvalidAsync(Put([R("720p", 1, 2, 3), R("1080p", 2, 5, 12), R("1440p", 3, 7, 15)]))).Should().Equal("rows");
        (await InvalidAsync(Put([R("720p", 1, 2, 3), R("720p", 2, 5, 12), R("1440p", 3, 7, 15), R("2160p", 5, 12, 30)]))).Should().Equal("rows");
        (await InvalidAsync(Put([R("720p", 1, 2, 3), R("1080p", 5, 5, 12), R("1440p", 3, 7, 15), R("2160p", 5, 12, 30)]))).Should().Equal("rows.1080p");
        (await InvalidAsync(Put([R("720p", 0, 2, 3), R("1080p", 2, 5, 12), R("1440p", 3, 7, 15), R("2160p", 5, 12, 30)]))).Should().Equal("rows.720p");
        (await InvalidAsync(Put([R("720p", 1, 2, 3), R("1080p", 2, 5, 12), R("1440p", 3, 7, 15), R("2160p", 5, 12, 1000.5)]))).Should().Equal("rows.2160p");
        Row(await TiersAsync(client), "1080p").Should().Be((2, 5, 12), "a refused table leaves the saved one");

        // At the bound is allowed.
        using var atBound = await Put([R("720p", 1, 2, 3), R("1080p", 2, 5, 12), R("1440p", 3, 7, 15), R("2160p", 5, 12, 1000)]);
        atBound.StatusCode.Should().Be(HttpStatusCode.OK);

        Task<HttpResponseMessage> Put(object[] r) => client.PutAsJsonAsync("/settings/quality/tiers", new { rows = r }, Ct);
    }

    private static object R(string resolution, double medium, double high, double max) => new { resolution, medium, high, max };

    private static (double, double, double) Row(JsonElement settings, string resolution)
    {
        var row = settings.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("resolution").GetString() == resolution);
        return (row.GetProperty("medium").GetDouble(), row.GetProperty("high").GetDouble(), row.GetProperty("max").GetDouble());
    }

    private static string[] Of(params string[] values) => values;

    [Fact]
    public async Task Concurrent_creates_with_the_same_name_save_one_and_refuse_the_rest_by_name()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.PostAsJsonAsync("/quality/profiles", new { name = "Race" }, Ct)));
        try
        {
            responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
            foreach (var refused in responses.Where(r => r.StatusCode != HttpStatusCode.Created))
            {
                refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync(Ct));
                var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
                problem.GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().Equal("name");
            }
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }

        (await NamesAsync(client)).Should().Equal("Race");
    }

    private static async Task<JsonElement> CreateAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/quality/profiles", body, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<IEnumerable<string>> NamesAsync(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/quality/profiles", UriKind.Relative), Ct);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        var list = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return [.. list.GetProperty("items").EnumerateArray().Select(p => p.GetProperty("name").GetString()!)];
    }

    private static async Task<JsonElement> LastAsync(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/quality/last-filter", UriKind.Relative), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<JsonElement> TiersAsync(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/settings/quality/tiers", UriKind.Relative), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<IEnumerable<string>> InvalidAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().Should().Be("quality.invalid");
        return [.. problem.GetProperty("errors").EnumerateObject().Select(e => e.Name)];
    }
}
