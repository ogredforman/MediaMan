using MediaMan.Fakes;
using MediaMan.Indexers.Cardigann;

namespace MediaMan.Indexers.Tests.Cardigann;

public class CardigannDefinitionLoaderTests
{
    internal static CardigannDefinition Fixture(string key) =>
        CardigannDefinitionLoader.Load(File.ReadAllText(Path.Combine(FakeDefinitionSource.DefaultFixtureDirectory, key + ".yml")));

    [Fact]
    public void Loads_the_private_html_fixture_with_settings_login_and_search()
    {
        var definition = Fixture("examplehtml");

        definition.Id.Should().Be("examplehtml");
        definition.Name.Should().Be("Example HTML");
        definition.Type.Should().Be("private");
        definition.Links.Should().Equal("https://examplehtml.invalid/");
        definition.Caps.CategoryMappings.Select(m => (m.Id, m.Cat)).Should().Equal(
            ("1", "Movies"), ("2", "Movies/HD"), ("5", "TV"), ("6", "TV/HD"));
        definition.Caps.Modes["tv-search"].Should().Equal("q", "season", "ep", "imdbid");
        definition.Settings.Select(s => (s.Name, s.Type, s.Default)).Should().Equal(
            ("username", "text", null), ("password", "password", null), ("freeleech", "checkbox", "false"));
        definition.Login!.Method.Should().Be("form");
        definition.Login.Form.Should().Be("form#login");
        definition.Login.Inputs.Should().ContainKey("keeplogged").WhoseValue.Should().Be("1");
        definition.Login.Error.Single().Selector.Should().Be("div.error");
        definition.Login.Test!.Path.Should().Be("index.php");
        definition.Search!.Paths.Single().Path.Should().Be("browse.php");
        definition.Search.KeywordsFilters.Single().ArgList().Should().HaveCount(2);
    }

    [Fact]
    public void Loads_the_public_json_fixture_without_a_login()
    {
        var definition = Fixture("examplejson");

        definition.Login.Should().BeNull();
        definition.Settings.Should().BeEmpty();
        definition.Search!.Inputs.Keys.Should().Equal("query", "imdb", "tmdb", "category");
    }

    [Fact]
    public void Ignores_keys_it_does_not_model()
    {
        var definition = CardigannDefinitionLoader.Load("""
            id: extra
            requestDelay: 2
            links: [https://extra.invalid/]
            legacylinks: [https://old.invalid/]
            search:
              path: search
              headers: {User-Agent: [x]}
            """);

        definition.Search!.AllPaths().Single().Path.Should().Be("search");
    }

    [Theory]
    [InlineData("id: [unclosed", "isn't valid Cardigann YAML")]
    [InlineData("", "is empty")]
    [InlineData("links: [https://a.invalid/]\nsearch: {path: s}", "has no id")]
    [InlineData("id: a\nsearch: {path: s}", "has no http or https site link")]
    [InlineData("id: a\nlinks: [ftp://a.invalid/]\nsearch: {path: s}", "has no http or https site link")]
    [InlineData("id: a\nlinks: [https://a.invalid/]", "has no search path")]
    public void Rejects_a_definition_it_cannot_use(string yaml, string message)
    {
        var load = () => CardigannDefinitionLoader.Load(yaml);

        load.Should().Throw<CardigannDefinitionException>().WithMessage($"*{message}*");
    }

    [Fact]
    public void Resolves_settings_from_defaults_user_values_and_the_site_link()
    {
        var definition = Fixture("examplehtml");

        var config = CardigannSettings.Resolve(definition, new Dictionary<string, string> { ["username"] = "alice", ["freeleech"] = "true" });
        var defaults = CardigannSettings.Resolve(definition, new Dictionary<string, string> { ["sitelink"] = "https://mirror.invalid" });

        config.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["username"] = "alice",
            ["password"] = "",
            ["freeleech"] = "True",
            ["sitelink"] = "https://examplehtml.invalid/",
        });
        defaults["freeleech"].Should().BeEmpty();
        defaults["sitelink"].Should().Be("https://mirror.invalid/");
    }

    [Fact]
    public void A_select_outside_its_options_falls_back_to_the_default_and_a_bad_site_link_is_ignored()
    {
        var definition = CardigannDefinitionLoader.Load("""
            id: sel
            links: [https://sel.invalid/]
            settings:
              - {name: sort, type: select, default: added, options: {added: Added, seeders: Seeders}}
              - {name: note, type: info, label: Read me}
            search: {path: s}
            """);

        var config = CardigannSettings.Resolve(
            definition, new Dictionary<string, string> { ["sort"] = "size", ["sitelink"] = "javascript:alert(1)" });

        config.Should().BeEquivalentTo(new Dictionary<string, string> { ["sort"] = "added", ["sitelink"] = "https://sel.invalid/" });
    }
}
