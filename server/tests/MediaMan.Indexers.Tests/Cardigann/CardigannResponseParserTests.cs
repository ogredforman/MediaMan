using System.Net;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Fakes;
using MediaMan.Indexers.Cardigann;
using MediaMan.Indexers.Http;

namespace MediaMan.Indexers.Tests.Cardigann;

public class CardigannResponseParserTests
{
    private const string IndexerId = "0191d2a4-0000-7000-8000-000000000001";
    private static readonly IndexerHttpOptions _direct = new(UseFlareSolverr: false);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Builds the definition's first search request, fetches it through <paramref name="http"/> and parses the page.</summary>
    private static async Task<IReadOnlyList<ReleaseResult>> SearchAsync(FakeIndexerHttp http, CardigannDefinition definition)
    {
        var config = CardigannSettings.Resolve(definition, new Dictionary<string, string>());
        var request = CardigannRequestBuilder.Build(definition, config, new SearchQuery { Term = "big buck bunny" })[0];
        var page = await new IndexerSession(http, _direct).FetchAsync(request.ToHttpRequest(), Ct);
        return CardigannResponseParser.Parse(definition, config, definition.Search!.AllPaths().First(), page, IndexerId, _now);
    }

    private static readonly DateTimeOffset _now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static CardigannDefinition Inline(string fields, string rows = "table#torrents > tbody > tr") => CardigannDefinitionLoader.Load($"""
        id: inline
        name: Inline
        links: [https://examplehtml.invalid/]
        search:
          path: browse.php
          rows:
            selector: {rows}
          fields:
        {fields}
        """);

    [Fact]
    public async Task Parses_the_html_results_table()
    {
        var http = new FakeIndexerHttp().Serve("browse.php", "examplehtml-search.html");

        var results = await SearchAsync(http, CardigannDefinitionLoaderTests.Fixture("examplehtml"));

        results.Should().HaveCount(3);
        results[0].Should().BeEquivalentTo(new ReleaseResult
        {
            IndexerId = IndexerId,
            Title = "Big.Buck.Bunny.2008.1080p.BluRay.x264-FIXTURE",
            MagnetUri = "magnet:?xt=urn:btih:1111111111111111111111111111111111111111&dn=Big.Buck.Bunny.2008.1080p.BluRay.x264-FIXTURE",
            TorrentUrl = "https://examplehtml.invalid/download.php?id=101",
            SizeBytes = 1_471_026_299, // 1.37 GiB
            Seeders = 152,
            Leechers = 7,
            PublishDate = new DateTimeOffset(2026, 10, 1, 18, 30, 0, TimeSpan.Zero),
            Parsed = new ParsedRelease(),
        });
        results.Select(r => (r.SizeBytes, r.Seeders, r.Leechers, r.PublishDate)).Skip(1).Should().Equal(
            (851_968_000L, 41, 0, new DateTimeOffset(2026, 9, 14, 9, 5, 0, TimeSpan.Zero)),
            (5_583_457_485L, 12, 3, new DateTimeOffset(2026, 11, 20, 22, 47, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task Parses_the_json_api_and_builds_magnets_from_infohashes()
    {
        var http = new FakeIndexerHttp().Serve("api/v1/torrents", "examplejson-search.json");

        var results = await SearchAsync(http, CardigannDefinitionLoaderTests.Fixture("examplejson"));

        results.Select(r => (r.Title, r.SizeBytes, r.Seeders, r.Leechers)).Should().Equal(
            ("Sintel.2010.1080p.BluRay.x264-FIXTURE", 1_288_490_188L, 230, 14),
            ("Sintel.2010.2160p.UHD.BluRay.x265.10bit.HDR.DTS-HD.MA.5.1-FIXTURE", 16_106_127_360L, 9, 2),
            ("Fixture.Show.S01.1080p.WEB-DL.AAC2.0.H.264-FIXTURE", 9_663_676_416L, 0, 1));
        results[0].MagnetUri.Should().Be(
            "magnet:?xt=urn:btih:4444444444444444444444444444444444444444&dn=Sintel.2010.1080p.BluRay.x264-FIXTURE");
        results[0].TorrentUrl.Should().BeNull();
        results[0].PublishDate.Should().Be(new DateTimeOffset(2026, 8, 2, 12, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task Text_case_remove_default_and_filters_build_fields_from_earlier_ones()
    {
        var definition = Inline("""
                name:
                  selector: td:nth-child(2)
                  remove: span
                free:
                  case:
                    span.freeleech: "FL"
                    "*": ""
                category:
                  selector: a[href^="browse.php?cat="]
                  attribute: href
                  filters:
                    - name: querystring
                      args: cat
                title:
                  text: "{{ .Result.name }} [{{ .Result.free }}] c{{ .Result.category }}"
                download:
                  selector: a.missing
                  default: "download.php?id=fallback"
            """);
        var http = new FakeIndexerHttp().Serve("browse.php", "examplehtml-search.html");

        var results = await SearchAsync(http, definition);

        results.Select(r => r.Title).Should().Equal(
            "Big.Buck.Bunny.2008.1080p.BluRay.x264-FIXTURE [FL] c2",
            "Big.Buck.Bunny.2008.720p.WEB-DL.AAC2.0.H.264-FIXTURE [] c1",
            "Fixture.Show.S01E02.2160p.WEB-DL.DDP5.1.HDR.H.265-FIXTURE [] c6");
        results.Should().OnlyContain(r => r.TorrentUrl == "https://examplehtml.invalid/download.php?id=fallback");
    }

    [Fact]
    public async Task A_field_template_reads_earlier_results()
    {
        var definition = Inline("""
                name:
                  selector: a.title
                title:
                  text: "{{ .Result.name }}-cat{{ .Result.cat }}"
                cat:
                  selector: a[href^="browse.php?cat="]
                  attribute: href
                  optional: true
                magnet:
                  selector: a[href^="magnet:"]
                  attribute: href
            """, rows: "table#torrents > tbody > tr:first-child");
        var http = new FakeIndexerHttp().Serve("browse.php", "examplehtml-search.html");

        var results = await SearchAsync(http, definition);

        // cat comes after title, so it's still empty when title renders
        results.Single().Title.Should().Be("Big.Buck.Bunny.2008.1080p.BluRay.x264-FIXTURE-cat");
    }

    [Fact]
    public async Task Rows_missing_a_required_field_or_any_link_are_skipped()
    {
        var definition = Inline("""
                title:
                  selector: a.title
                magnet:
                  selector: a[href^="magnet:"]
                  attribute: href
                  optional: true
                freeleech:
                  selector: span.freeleech
            """);
        var noLinks = Inline("""
                title:
                  selector: a.title
            """);
        var http = new FakeIndexerHttp().Serve("browse.php", "examplehtml-search.html");

        (await SearchAsync(http, definition)).Select(r => r.Title).Should().Equal("Big.Buck.Bunny.2008.1080p.BluRay.x264-FIXTURE");
        (await SearchAsync(http, noLinks)).Should().BeEmpty();
    }

    [Fact]
    public async Task Links_other_than_magnets_and_http_urls_are_dropped()
    {
        var definition = Inline("""
                title:
                  selector: a.title
                download:
                  text: "file:///etc/passwd"
                magnet:
                  text: "javascript:alert(1)"
            """);
        var http = new FakeIndexerHttp().Serve("browse.php", "examplehtml-search.html");

        (await SearchAsync(http, definition)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"tr[\"", "    title:\n      selector: a.title")]
    [InlineData("tr", "    title:\n      selector: \"a..title\"")]
    [InlineData("tr", "    title:\n      selector: a.title\n      remove: \"span[\"")]
    [InlineData("tr", "    title:\n      selector: a.title\n      case:\n        \"a:bogus(\": x")]
    public async Task A_bad_css_selector_is_a_definition_error(string rows, string fields)
    {
        var definition = Inline(fields, rows);
        var http = new FakeIndexerHttp().Serve("browse.php", "examplehtml-search.html");

        var search = () => SearchAsync(http, definition);

        await search.Should().ThrowAsync<CardigannDefinitionException>().WithMessage("*'inline'*CSS selector*");
    }

    [Fact]
    public async Task An_unsupported_field_filter_is_a_definition_error()
    {
        var definition = Inline("""
                title:
                  selector: a.title
                  filters:
                    - name: nosuchfilter
            """);
        var http = new FakeIndexerHttp().Serve("browse.php", "examplehtml-search.html");

        var search = () => SearchAsync(http, definition);

        await search.Should().ThrowAsync<CardigannDefinitionException>().WithMessage("*'nosuchfilter'*");
    }

    [Fact]
    public async Task A_relative_date_field_is_read_against_the_clock()
    {
        var definition = Inline("""
                title:
                  selector: a.title
                download:
                  selector: a[href^="download.php"]
                  attribute: href
                date:
                  text: "3 hours ago"
                  filters:
                    - name: timeago
            """);
        var http = new FakeIndexerHttp().Serve("browse.php", "examplehtml-search.html");

        var results = await SearchAsync(http, definition);

        results.Should().NotBeEmpty().And.OnlyContain(r => r.PublishDate == _now.AddHours(-3));
    }

    [Fact]
    public async Task A_json_answer_that_isnt_json_or_an_error_status_is_a_response_error()
    {
        var definition = CardigannDefinitionLoaderTests.Fixture("examplejson");
        var html = new FakeIndexerHttp().ServeContent("api/v1/torrents", "<html>Maintenance</html>", "text/html");
        var down = new FakeIndexerHttp().ServeContent("api/v1/torrents", "{}", "application/json", HttpStatusCode.BadGateway);

        await ((Func<Task>)(() => SearchAsync(html, definition))).Should()
            .ThrowAsync<CardigannResponseException>().WithMessage("Example JSON didn't answer the search with valid JSON*");
        await ((Func<Task>)(() => SearchAsync(down, definition))).Should()
            .ThrowAsync<CardigannResponseException>().WithMessage("Example JSON answered the search with HTTP 502*");
    }

    [Theory]
    [InlineData("1.37 GB", 1_471_026_299L)]
    [InlineData("812.5 MiB", 851_968_000L)]
    [InlineData("1,024 KB", 1_048_576L)]
    [InlineData("4096", 4096L)]
    [InlineData("n/a", 0L)]
    public void Reads_sizes_in_binary_units(string text, long bytes) =>
        CardigannResponseParser.ParseSize(text).Should().Be(bytes);
}
