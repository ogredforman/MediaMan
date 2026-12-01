using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Indexers.Cardigann;

namespace MediaMan.Indexers.Tests.Cardigann;

public class CardigannRequestBuilderTests
{
    private static readonly ExternalId _matrixImdb = new(ExternalProviders.Imdb, "tt0133093");
    private static readonly ExternalId _matrixTmdb = new(ExternalProviders.Tmdb, "movie/603");

    private static IReadOnlyList<CardigannRequest> Build(
        string key, SearchQuery query, Dictionary<string, string>? settings = null)
    {
        var definition = CardigannDefinitionLoaderTests.Fixture(key);
        return CardigannRequestBuilder.Build(definition, CardigannSettings.Resolve(definition, settings ?? []), query);
    }

    [Fact]
    public void A_movie_search_with_an_imdb_id_searches_by_it_in_the_movie_categories()
    {
        var request = Build("examplehtml", new SearchQuery { Term = "The Matrix", Kind = TitleKind.Movie, ExternalIds = [_matrixImdb] })
            .Single();

        request.Method.Should().Be(HttpMethod.Get);
        request.Form.Should().BeNull();
        request.Url.AbsoluteUri.Should().Be("https://examplehtml.invalid/browse.php?search=tt0133093&c1=1&c2=1");
    }

    [Fact]
    public void A_show_episode_search_puts_the_episode_in_the_keywords_through_the_filters()
    {
        var request = Build("examplehtml", new SearchQuery { Term = "Breaking Bad", Kind = TitleKind.Show, Season = 1, Episode = 2 },
            new() { ["freeleech"] = "true" }).Single();

        request.Url.AbsoluteUri.Should().Be(
            "https://examplehtml.invalid/browse.php?search=Breaking%20Bad%20S1E2&freeleech=1&c5=1&c6=1");
    }

    [Fact]
    public void A_search_with_no_kind_uses_every_category_and_ignores_ids_the_plain_mode_lacks()
    {
        var request = Build("examplehtml", new SearchQuery { Term = "matrix", ExternalIds = [_matrixImdb] }).Single();

        request.Url.AbsoluteUri.Should().Be("https://examplehtml.invalid/browse.php?search=matrix");
    }

    [Fact]
    public void The_json_fixture_sends_the_imdb_and_tmdb_ids_its_movie_mode_supports()
    {
        var request = Build("examplejson", new SearchQuery
        {
            Term = "The Matrix",
            Kind = TitleKind.Movie,
            ExternalIds = [_matrixImdb, _matrixTmdb],
        }).Single();

        request.Url.AbsoluteUri.Should().Be(
            "https://examplejson.invalid/api/v1/torrents?query=The%20Matrix&imdb=tt0133093&tmdb=603&category=movies%2C");
    }

    [Fact]
    public void The_json_fixture_drops_ids_its_tv_mode_lacks_and_a_season_search_adds_the_season()
    {
        var request = Build("examplejson", new SearchQuery
        {
            Term = "Breaking Bad",
            Kind = TitleKind.Show,
            Season = 3,
            ExternalIds = [_matrixImdb],
        }).Single();

        request.Url.AbsoluteUri.Should().Be("https://examplejson.invalid/api/v1/torrents?query=Breaking%20Bad%20S03&category=tv%2C");
    }

    [Fact]
    public void The_users_site_link_replaces_the_definitions()
    {
        var request = Build("examplejson", new SearchQuery { Term = "x" }, new() { ["sitelink"] = "https://mirror.invalid/sub" })
            .Single();

        request.Url.AbsoluteUri.Should().Be("https://mirror.invalid/sub/api/v1/torrents?query=x");
    }

    [Fact]
    public void A_path_that_is_not_a_valid_url_is_a_definition_error()
    {
        var definition = CardigannDefinitionLoader.Load("""
            id: badpath
            links: [https://bad.invalid/]
            caps:
              modes: {search: [q]}
            search:
              paths:
                - path: "http://[bad"
            """);
        var config = CardigannSettings.Resolve(definition, new Dictionary<string, string>());

        var build = () => CardigannRequestBuilder.Build(definition, config, new SearchQuery { Term = "x" });

        build.Should().Throw<CardigannDefinitionException>().WithMessage("*\"http://[bad\"*valid URL*");
    }

    private const string MultiPath = """
        id: multi
        links: [https://multi.invalid/]
        caps:
          categorymappings:
            - {id: 10, cat: Movies}
            - {id: 20, cat: TV}
          modes: {search: [q], movie-search: [q], tv-search: [q, season, ep]}
        search:
          allowemptyinputs: true
          inputs:
            q: "{{ .Keywords }}"
            empty: ""
          paths:
            - path: "{{ if .Keywords }}search{{ else }}latest{{ end }}"
              categories: [10]
            - path: tv/search
              method: post
              categories: [20]
              inputs:
                q: "{{ .Query.Keywords }}"
                season: "{{ .Query.Season }}"
                $raw: "cat=20&sort=seeders&"
            - path: all
              inheritinputs: false
              inputs: {page: 1}
        """;

    [Fact]
    public void Paths_are_chosen_by_category_and_post_paths_send_a_form_with_their_own_inputs()
    {
        var definition = CardigannDefinitionLoader.Load(MultiPath);
        var config = CardigannSettings.Resolve(definition, new Dictionary<string, string>());

        var show = CardigannRequestBuilder.Build(definition, config, new SearchQuery { Term = "Lost", Kind = TitleKind.Show, Season = 2 });
        var movie = CardigannRequestBuilder.Build(definition, config, new SearchQuery { Term = "", Kind = TitleKind.Movie });

        show.Select(r => (r.Method, r.Url.AbsoluteUri)).Should().Equal(
            (HttpMethod.Post, "https://multi.invalid/tv/search"),
            (HttpMethod.Get, "https://multi.invalid/all?page=1"));
        show[0].Form.Should().Equal(
            new("q", "Lost"), new("empty", ""), new("season", "2"), new("cat", "20"), new("sort", "seeders"));
        movie.Select(r => r.Url.AbsoluteUri).Should().Equal(
            "https://multi.invalid/latest?q=&empty=", "https://multi.invalid/all?page=1");
    }

    [Fact]
    public async Task An_http_request_carries_the_form_as_its_body()
    {
        var request = new CardigannRequest(HttpMethod.Post, new Uri("https://a.invalid/s"), [new("q", "a b")]);

        using var message = request.ToHttpRequest();

        message.Method.Should().Be(HttpMethod.Post);
        (await message.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be("q=a+b");
    }
}
