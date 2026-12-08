using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MediaMan.Data;
using MediaMan.Server.Tests.Conformance;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MediaMan.Server.Tests;

/// <summary>Definition import and indexer management (SPEC §8 indexers [M]) on <see cref="MediaMan.Fakes.FakeDefinitionSource"/>.</summary>
public sealed class IndexersApiTests
{
    private const string Password = "the tracker password";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Importing_adds_the_definitions_and_importing_again_updates_only_changed_ones()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);

        var first = await ImportAsync(client, new { });
        first.GetProperty("sourceUrl").GetString().Should().Be("https://indexers.prowlarr.com/master/11/package.zip");
        first.GetProperty("added").GetInt32().Should().Be(3);
        factory.Definitions.Requests.Should().ContainSingle();

        var yaml = await File.ReadAllTextAsync(Path.Combine(MediaMan.Fakes.FakeDefinitionSource.DefaultFixtureDirectory, "examplejson.yml"), Ct);
        factory.Definitions.Add("examplejson", yaml.Replace("name: ", "name: Renamed ", StringComparison.Ordinal))
            .Add("broken", "id: broken\nlinks: [not a site]");
        var second = await ImportAsync(client, new { url = "https://example.test/defs.zip" });
        second.GetProperty("added").GetInt32().Should().Be(0);
        second.GetProperty("updated").GetInt32().Should().Be(1);
        second.GetProperty("unchanged").GetInt32().Should().Be(2);
        second.GetProperty("skipped").EnumerateArray().Single().GetProperty("key").GetString().Should().Be("broken");

        using var list = await client.GetAsync(new Uri("/indexer-definitions", UriKind.Relative), Ct);
        await ContractDocument.Instance.AssertConformsAsync(list, Ct);
        var items = (await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("key").GetString()).Should().BeEquivalentTo(["exampledetails", "examplehtml", "examplejson"]);
        var json = items.Single(i => i.GetProperty("key").GetString() == "examplejson");
        json.GetProperty("name").GetString().Should().StartWith("Renamed ");
        json.GetProperty("sourceUrl").GetString().Should().Be("https://example.test/defs.zip");
        items.Single(i => i.GetProperty("key").GetString() == "examplehtml").GetProperty("settings").EnumerateArray()
            .Select(s => s.GetProperty("type").GetString()).Should().Equal("text", "password", "checkbox");
    }

    [Fact]
    public async Task A_failed_download_or_a_bad_url_changes_nothing()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);

        factory.Definitions.FailNext();
        using var failed = await client.PostAsJsonAsync("/indexer-definitions/import", new { }, Ct);
        failed.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        await ContractDocument.Instance.AssertConformsAsync(failed, Ct);
        (await failed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().Should().Be("indexers.source_unavailable");

        using var bad = await client.PostAsJsonAsync("/indexer-definitions/import", new { url = "ftp://example.test/defs.zip" }, Ct);
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ContractDocument.Instance.AssertConformsAsync(bad, Ct);

        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().IndexerDefinitions.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task The_FlareSolverr_address_is_saved_read_back_and_cleared()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);

        using var empty = await client.GetAsync(new Uri("/settings/indexers", UriKind.Relative), Ct);
        await ContractDocument.Instance.AssertConformsAsync(empty, Ct);
        (await empty.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("flareSolverrUrl", out _).Should().BeFalse();

        using var saved = await client.PutAsJsonAsync("/settings/indexers", new { flareSolverrUrl = " http://localhost:8191 " }, Ct);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(saved, Ct);
        using var read = await client.GetAsync(new Uri("/settings/indexers", UriKind.Relative), Ct);
        (await read.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("flareSolverrUrl").GetString().Should().Be("http://localhost:8191");
        (await StoredAsync()).Should().Be("http://localhost:8191", "HttpIndexerHttp reads this setting");

        foreach (var wrong in new[] { "ftp://localhost:8191", "localhost:8191" })
        {
            using var bad = await client.PutAsJsonAsync("/settings/indexers", new { flareSolverrUrl = wrong }, Ct);
            bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            await ContractDocument.Instance.AssertConformsAsync(bad, Ct);
            var problem = await bad.Content.ReadFromJsonAsync<JsonElement>(Ct);
            problem.GetProperty("code").GetString().Should().Be("indexers.invalid");
            problem.GetProperty("errors").GetProperty("flareSolverrUrl")[0].GetString().Should().Contain("http://localhost:8191");
        }

        (await StoredAsync()).Should().Be("http://localhost:8191", "a rejected address leaves the saved one");

        using var cleared = await client.PutAsJsonAsync("/settings/indexers", new { flareSolverrUrl = "" }, Ct);
        cleared.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(cleared, Ct);
        (await StoredAsync()).Should().BeNull();

        async Task<string?> StoredAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Settings
                .Where(s => s.Key == MediaMan.Server.Indexers.IndexerService.FlareSolverrUrlKey).Select(s => s.Value).SingleOrDefaultAsync(Ct);
        }
    }

    [Fact]
    public async Task An_indexer_stores_its_password_encrypted_and_never_returns_it()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);
        var definitionId = await DefinitionIdAsync(client, "examplehtml");

        using var created = await client.PostAsJsonAsync("/indexers", new
        {
            name = " Example ",
            definitionId,
            settings = new Dictionary<string, string> { ["username"] = "me", ["password"] = Password, ["freeleech"] = "True" },
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        await ContractDocument.Instance.AssertConformsAsync(created, Ct);
        (await created.Content.ReadAsStringAsync(Ct)).Should().NotContain(Password);
        var indexer = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = indexer.GetProperty("id").GetGuid();
        created.Headers.Location!.ToString().Should().Be($"/indexers/{id}");
        indexer.GetProperty("name").GetString().Should().Be("Example");
        indexer.GetProperty("type").GetString().Should().Be("cardigann");
        indexer.GetProperty("enabled").GetBoolean().Should().BeTrue();
        indexer.GetProperty("definitionKey").GetString().Should().Be("examplehtml");
        indexer.GetProperty("settings").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["username", "freeleech"]);
        indexer.GetProperty("secretsSet").EnumerateArray().Select(s => s.GetString()).Should().Equal("password");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Indexers.SingleAsync(i => i.Id == id, Ct);
            row.Settings["password"].Should().NotBe(Password);
            scope.ServiceProvider.GetRequiredService<ISecretProtector>().Unprotect(row.Settings["password"]).Should().Be(Password);
        }

        // A save without the password keeps it; disabling is a PATCH too.
        using var updated = await client.PatchAsJsonAsync($"/indexers/{id}", new
        {
            enabled = false,
            settings = new Dictionary<string, string> { ["username"] = "you" },
        }, Ct);
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(updated, Ct);
        var after = await updated.Content.ReadFromJsonAsync<JsonElement>(Ct);
        after.GetProperty("enabled").GetBoolean().Should().BeFalse();
        after.GetProperty("settings").GetProperty("username").GetString().Should().Be("you");
        after.GetProperty("settings").TryGetProperty("freeleech", out _).Should().BeFalse("settings replaces the saved values");
        after.GetProperty("secretsSet").EnumerateArray().Select(s => s.GetString()).Should().Equal("password");

        // An empty password clears it.
        using var cleared = await client.PatchAsJsonAsync($"/indexers/{id}", new { settings = new Dictionary<string, string> { ["password"] = "" } }, Ct);
        (await cleared.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("secretsSet").GetArrayLength().Should().Be(0);

        using var list = await client.GetAsync(new Uri("/indexers", UriKind.Relative), Ct);
        await ContractDocument.Instance.AssertConformsAsync(list, Ct);
        using var one = await client.GetAsync(new Uri($"/indexers/{id}", UriKind.Relative), Ct);
        await ContractDocument.Instance.AssertConformsAsync(one, Ct);

        (await client.DeleteAsync(new Uri($"/indexers/{id}", UriKind.Relative), Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var gone = await client.GetAsync(new Uri($"/indexers/{id}", UriKind.Relative), Ct);
        gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await ContractDocument.Instance.AssertConformsAsync(gone, Ct);
        (await client.DeleteAsync(new Uri($"/indexers/{id}", UriKind.Relative), Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PatchAsJsonAsync($"/indexers/{id}", new { enabled = true }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Settings_an_updated_definition_no_longer_declares_are_not_returned()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);
        var definitionId = await DefinitionIdAsync(client, "examplehtml");
        using var created = await client.PostAsJsonAsync("/indexers", new
        {
            name = "Example",
            definitionId,
            settings = new Dictionary<string, string> { ["username"] = "me", ["freeleech"] = "True" },
        }, Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();

        var yaml = await File.ReadAllTextAsync(Path.Combine(MediaMan.Fakes.FakeDefinitionSource.DefaultFixtureDirectory, "examplehtml.yml"), Ct);
        factory.Definitions.Add("examplehtml", yaml.Replace("name: freeleech", "name: halfleech", StringComparison.Ordinal));
        (await ImportAsync(client, new { url = "https://example.test/defs.zip" })).GetProperty("updated").GetInt32().Should().Be(1);

        var indexer = await client.GetFromJsonAsync<JsonElement>($"/indexers/{id}", Ct);
        indexer.GetProperty("settings").EnumerateObject().Select(p => p.Name).Should().Equal("username");
    }

    [Fact]
    public async Task A_text_setting_named_like_a_credential_is_a_secret_too()
    {
        // Community definitions declare API keys and cookies as plain `text`.
        await using var factory = new MediaManFactory();
        var yaml = await File.ReadAllTextAsync(Path.Combine(MediaMan.Fakes.FakeDefinitionSource.DefaultFixtureDirectory, "examplejson.yml"), Ct);
        factory.Definitions.Add("keyed", yaml.Replace("settings: []", "settings:\n  - name: apikey\n    type: text\n  - name: info_key\n    type: info_key", StringComparison.Ordinal));
        using var client = await factory.CreateSignedInClientAsync(Ct);
        var definitionId = await DefinitionIdAsync(client, "keyed");

        using var created = await client.PostAsJsonAsync("/indexers", new
        {
            name = "Keyed",
            definitionId,
            settings = new Dictionary<string, string> { ["apikey"] = Password },
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        (await created.Content.ReadAsStringAsync(Ct)).Should().NotContain(Password);
        var indexer = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        indexer.GetProperty("secretsSet").EnumerateArray().Select(s => s.GetString()).Should().Equal("apikey");

        await using var scope = factory.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Indexers.SingleAsync(Ct);
        row.Settings["apikey"].Should().NotBe(Password);

        using var info = await client.PostAsJsonAsync("/indexers", new
        {
            name = "Keyed",
            definitionId,
            settings = new Dictionary<string, string> { ["info_key"] = "x" },
        }, Ct);
        info.StatusCode.Should().Be(HttpStatusCode.BadRequest, "an info_* field is a note, not a value");
    }

    [Fact]
    public async Task Invalid_fields_are_reported_by_field()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);
        var definitionId = await DefinitionIdAsync(client, "examplehtml");

        using var missing = await client.PostAsJsonAsync("/indexers", new { name = " ", definitionId = Guid.NewGuid() }, Ct);
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ContractDocument.Instance.AssertConformsAsync(missing, Ct);
        var problem = await missing.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().Should().Be("indexers.invalid");
        problem.GetProperty("errors").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["name", "definitionId"]);

        using var unknown = await client.PostAsJsonAsync("/indexers", new
        {
            name = "Example",
            definitionId,
            settings = new Dictionary<string, string> { ["apikey"] = "x" },
        }, Ct);
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await unknown.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("settings.apikey", out _).Should().BeTrue();

        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Indexers.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Testing_an_indexer_records_its_health_keeping_the_last_success_and_the_last_error()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);
        var id = await CreateWorkingIndexerAsync(factory, client);

        // A disabled indexer can still be tested; the saved password is decrypted for the sign-in only.
        var healthy = await TestIndexerAsync(client, id);
        healthy.GetProperty("status").GetString().Should().Be("healthy");
        healthy.GetProperty("lastSuccessAt").GetDateTimeOffset().Should().Be(healthy.GetProperty("checkedAt").GetDateTimeOffset());
        healthy.TryGetProperty("lastError", out _).Should().BeFalse();
        factory.IndexerHttp.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.Body!.Contains("password=the+tracker+password"));

        factory.IndexerHttp.Block("browse.php", HttpStatusCode.ServiceUnavailable);
        var failing = await TestIndexerAsync(client, id);
        failing.GetProperty("status").GetString().Should().Be("failing");
        failing.GetProperty("message").GetString().Should().Contain("Cloudflare challenge").And.NotContain(Password);
        failing.GetProperty("lastError").GetString().Should().Be(failing.GetProperty("message").GetString());
        failing.GetProperty("lastErrorAt").GetDateTimeOffset().Should().Be(failing.GetProperty("checkedAt").GetDateTimeOffset());
        failing.GetProperty("lastSuccessAt").GetDateTimeOffset().Should().Be(healthy.GetProperty("lastSuccessAt").GetDateTimeOffset());

        using var stored = await client.GetAsync(new Uri($"/indexers/{id}", UriKind.Relative), Ct);
        (await stored.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("health").GetProperty("status").GetString().Should().Be("failing");

        using var missing = await client.PostAsync(new Uri($"/indexers/{Guid.NewGuid()}/test", UriKind.Relative), null, Ct);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await ContractDocument.Instance.AssertConformsAsync(missing, Ct);
    }

    [Fact]
    public async Task A_test_that_cant_read_a_saved_secret_or_find_the_definition_fails_and_keeps_the_last_success()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);
        var id = await CreateWorkingIndexerAsync(factory, client);
        var lastSuccessAt = (await TestIndexerAsync(client, id)).GetProperty("lastSuccessAt").GetDateTimeOffset();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            var row = await db.Indexers.SingleAsync(i => i.Id == id, Ct);
            row.Settings = new Dictionary<string, string>(row.Settings) { ["password"] = "not a protected secret" };
            await db.SaveChangesAsync(Ct);
        }

        var unreadable = await TestIndexerAsync(client, id);
        AssertFailing(unreadable, "can't be read", lastSuccessAt);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            await db.IndexerDefinitions.ExecuteDeleteAsync(Ct);
            (await db.Indexers.SingleAsync(i => i.Id == id, Ct)).DefinitionId.Should().BeNull();
        }

        var removed = await TestIndexerAsync(client, id);
        AssertFailing(removed, "definition was removed", lastSuccessAt);
    }

    [Fact]
    public async Task A_torznab_indexer_keeps_its_api_key_encrypted_and_tests_against_the_feed()
    {
        const string apiKey = "the jackett api key";
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);

        using var created = await client.PostAsJsonAsync("/indexers", new
        {
            name = "Jackett",
            type = "torznab",
            settings = new Dictionary<string, string> { ["url"] = "http://jackett.test/api/v2.0/indexers/all/results/torznab", ["apikey"] = apiKey },
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        await ContractDocument.Instance.AssertConformsAsync(created, Ct);
        (await created.Content.ReadAsStringAsync(Ct)).Should().NotContain(apiKey);
        var indexer = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = indexer.GetProperty("id").GetGuid();
        indexer.GetProperty("type").GetString().Should().Be("torznab");
        indexer.TryGetProperty("definitionId", out _).Should().BeFalse();
        indexer.GetProperty("settings").EnumerateObject().Select(p => p.Name).Should().Equal("url");
        indexer.GetProperty("secretsSet").EnumerateArray().Select(s => s.GetString()).Should().Equal("apikey");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Indexers.SingleAsync(i => i.Id == id, Ct);
            scope.ServiceProvider.GetRequiredService<ISecretProtector>().Unprotect(row.Settings["apikey"]).Should().Be(apiKey);
        }

        // A new URL without the key keeps the key.
        using var updated = await client.PatchAsJsonAsync($"/indexers/{id}", new
        {
            settings = new Dictionary<string, string> { ["url"] = "http://prowlarr.test/1/" },
        }, Ct);
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(updated, Ct);
        var after = await updated.Content.ReadFromJsonAsync<JsonElement>(Ct);
        after.GetProperty("settings").GetProperty("url").GetString().Should().Be("http://prowlarr.test/1/");
        after.GetProperty("secretsSet").EnumerateArray().Select(s => s.GetString()).Should().Equal("apikey");

        factory.IndexerHttp.Serve("/api?t=", "torznab-search.xml").Serve("t=caps", "torznab-caps.xml");
        var healthy = await TestIndexerAsync(client, id);
        healthy.GetProperty("status").GetString().Should().Be("healthy");
        factory.IndexerHttp.Requests.Should().Contain(r => r.Url.ToString().StartsWith("http://prowlarr.test/1/api?t=caps", StringComparison.Ordinal)
            && r.Url.Query.Contains("apikey=the%20jackett%20api%20key", StringComparison.Ordinal));

        factory.IndexerHttp.Unreachable("/api?t=");
        var failing = await TestIndexerAsync(client, id);
        failing.GetProperty("status").GetString().Should().Be("failing");
        failing.GetProperty("message").GetString().Should().NotContain(apiKey);
    }

    [Fact]
    public async Task Invalid_torznab_fields_are_reported_by_field()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);

        async Task<string[]> ErrorsAsync(object body)
        {
            using var response = await client.PostAsJsonAsync("/indexers", body, Ct);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            await ContractDocument.Instance.AssertConformsAsync(response, Ct);
            return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateObject().Select(p => p.Name)];
        }

        (await ErrorsAsync(new { name = "Feed", type = "torznab" })).Should().Equal("settings.url");
        (await ErrorsAsync(new { name = "Feed", type = "torznab", settings = new Dictionary<string, string> { ["url"] = "/relative" } }))
            .Should().Equal("settings.url");
        (await ErrorsAsync(new { name = "Feed", type = "torznab", settings = new Dictionary<string, string> { ["url"] = "ftp://x.test/" } }))
            .Should().Equal("settings.url");
        (await ErrorsAsync(new { name = "Feed", type = "torznab", definitionId = Guid.NewGuid(), settings = new Dictionary<string, string> { ["url"] = "http://x.test/", ["passkey"] = "x" } }))
            .Should().BeEquivalentTo(["definitionId", "settings.passkey"]);
        using (var extra = await client.PostAsJsonAsync("/indexers", new { name = "Feed", type = "torznab", settings = new Dictionary<string, string> { ["url"] = "http://x.test/", ["passkey"] = "x" } }, Ct))
        {
            (await extra.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("settings.passkey")[0].GetString()
                .Should().Be("A Torznab indexer takes only url and apikey. Remove this setting, then save.");
        }

        (await ErrorsAsync(new { name = "Feed", type = "rss" })).Should().Equal("type");
        (await ErrorsAsync(new { name = "Feed" })).Should().Equal("definitionId");

        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Indexers.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task A_torznab_patch_keeps_the_saved_url_and_reports_a_bad_one()
    {
        const string url = "http://jackett.test/api/v2.0/indexers/all/results/torznab";
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);
        using var created = await client.PostAsJsonAsync("/indexers", new
        {
            name = "Jackett",
            type = "torznab",
            settings = new Dictionary<string, string> { ["url"] = url, ["apikey"] = "old key" },
        }, Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();

        using var keyOnly = await client.PatchAsJsonAsync($"/indexers/{id}", new { settings = new Dictionary<string, string> { ["apikey"] = "new key" } }, Ct);
        keyOnly.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(keyOnly, Ct);
        var after = await keyOnly.Content.ReadFromJsonAsync<JsonElement>(Ct);
        after.GetProperty("settings").GetProperty("url").GetString().Should().Be(url);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Indexers.SingleAsync(i => i.Id == id, Ct);
            scope.ServiceProvider.GetRequiredService<ISecretProtector>().Unprotect(row.Settings["apikey"]).Should().Be("new key");
        }

        using var badUrl = await client.PatchAsJsonAsync($"/indexers/{id}", new { settings = new Dictionary<string, string> { ["url"] = "ftp://x.test/" } }, Ct);
        badUrl.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ContractDocument.Instance.AssertConformsAsync(badUrl, Ct);
        var errors = (await badUrl.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        errors.EnumerateObject().Select(p => p.Name).Should().Equal("settings.url");
        errors.GetProperty("settings.url")[0].GetString().Should().Contain("apikey");
    }

    private static void AssertFailing(JsonElement health, string message, DateTimeOffset lastSuccessAt)
    {
        health.GetProperty("status").GetString().Should().Be("failing");
        health.GetProperty("message").GetString().Should().Contain(message).And.NotContain(Password);
        health.GetProperty("lastError").GetString().Should().Be(health.GetProperty("message").GetString());
        health.GetProperty("lastErrorAt").GetDateTimeOffset().Should().Be(health.GetProperty("checkedAt").GetDateTimeOffset());
        health.GetProperty("lastSuccessAt").GetDateTimeOffset().Should().Be(lastSuccessAt);
    }

    /// <summary>A disabled examplehtml indexer whose sign-in and search pages <see cref="MediaManFactory.IndexerHttp"/> serves.</summary>
    private static async Task<Guid> CreateWorkingIndexerAsync(MediaManFactory factory, HttpClient client)
    {
        var definitionId = await DefinitionIdAsync(client, "examplehtml");
        using var created = await client.PostAsJsonAsync("/indexers", new
        {
            name = "Example",
            definitionId,
            settings = new Dictionary<string, string> { ["username"] = "me", ["password"] = Password },
            enabled = false,
        }, Ct);
        factory.IndexerHttp
            .Serve("login.php", "examplehtml-login.html", new Dictionary<string, string> { ["Set-Cookie"] = "session=abc123; Path=/" })
            .Serve("index.php", "examplehtml-index.html")
            .Serve("browse.php", "examplehtml-search.html");
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> TestIndexerAsync(HttpClient client, Guid id)
    {
        using var response = await client.PostAsync(new Uri($"/indexers/{id}/test", UriKind.Relative), null, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("health");
    }

    private static async Task<JsonElement> ImportAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/indexer-definitions/import", body, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<Guid> DefinitionIdAsync(HttpClient client, string key)
    {
        await ImportAsync(client, new { });
        var list = await client.GetFromJsonAsync<JsonElement>("/indexer-definitions", Ct);
        return list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == key).GetProperty("id").GetGuid();
    }
}
