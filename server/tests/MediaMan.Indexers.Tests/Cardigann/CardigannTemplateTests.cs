using MediaMan.Indexers.Cardigann;

namespace MediaMan.Indexers.Tests.Cardigann;

public class CardigannTemplateTests
{
    private static readonly Dictionary<string, object?> _vars = new()
    {
        [".Keywords"] = "the matrix",
        [".Query.IMDBID"] = "tt0133093",
        [".Query.Season"] = null,
        [".Config.username"] = "alice",
        [".Config.freeleech"] = "True",
        [".Config.sort"] = "seeders",
        [".Config.empty"] = "",
        [".Categories"] = new List<string> { "1", "2" },
        [".NoCategories"] = new List<string>(),
        [".True"] = "True",
        [".False"] = null,
    };

    [Theory]
    [InlineData("browse.php", "browse.php")]
    [InlineData("{{ .Config.username }}", "alice")]
    [InlineData("{{.Keywords}}", "the matrix")]
    [InlineData("{{ .Missing }}", "")]
    [InlineData("{{ if .Query.IMDBID }}{{ .Query.IMDBID }}{{ else }}{{ .Keywords }}{{ end }}", "tt0133093")]
    [InlineData("{{ if .Query.Season }}s{{ else }}none{{ end }}", "none")]
    [InlineData("{{ if .Config.empty }}a{{ else if .Config.freeleech }}b{{ else }}c{{ end }}", "b")]
    [InlineData("{{ if and .Config.freeleech .Config.empty }}y{{ else }}n{{ end }}", "n")]
    [InlineData("{{ if or .Config.empty .Config.freeleech }}y{{ else }}n{{ end }}", "y")]
    [InlineData("{{ if not .Config.empty }}y{{ end }}", "y")]
    [InlineData("{{ if eq .Config.sort \"added\" \"seeders\" }}y{{ else }}n{{ end }}", "y")]
    [InlineData("{{ if ne .Config.sort \"seeders\" }}y{{ else }}n{{ end }}", "n")]
    [InlineData("{{ if and (eq .Config.sort \"seeders\") (not .False) }}y{{ end }}", "y")]
    [InlineData("{{ range .Categories }}c{{.}}=1&{{end}}", "c1=1&c2=1&")]
    [InlineData("{{ range .NoCategories }}c{{.}}{{ else }}all{{ end }}", "all")]
    [InlineData("{{ join .Categories \",\" }}", "1,2")]
    [InlineData("{{ re_replace .Keywords \"\\\\s+\" \".\" }}", "the.matrix")]
    [InlineData("{{ re_replace .Keywords `\\s+` \"+\" }}", "the+matrix")]
    [InlineData("a {{- .Config.username -}} b", "aaliceb")]
    [InlineData("{{/* a comment */}}x", "x")]
    [InlineData("{{ if .True }}{{ .Config.freeleech }}{{ end }}", "True")]
    public void Renders_the_supported_subset(string template, string expected)
    {
        CardigannTemplate.Render(template, _vars).Should().Be(expected);
    }

    [Theory]
    [InlineData("{{ .Keywords", "no closing")]
    [InlineData("{{ if .Keywords }}x", "no {{ end }}")]
    [InlineData("{{ range .Categories }}x", "no {{ end }}")]
    [InlineData("x{{ end }}", "unexpected")]
    [InlineData("{{ \"unclosed }}", "unclosed string")]
    [InlineData("{{ .Keywords | urlquery }}", "can't read")]
    [InlineData("{{ printf \"%s\" .Keywords }}", "'printf'")]
    public void Rejects_templates_outside_the_subset(string template, string message)
    {
        var render = () => CardigannTemplate.Render(template, _vars);

        render.Should().Throw<CardigannDefinitionException>().WithMessage($"*{message}*");
    }

    [Theory]
    [InlineData("re_replace", "(?i)\\bS0*(\\d+)E0*(\\d+)\\b|S$1E$2", "show s01e002", "show S1E2")]
    [InlineData("replace", "-| ", "a-b", "a b")]
    [InlineData("append", "!", "a", "a!")]
    [InlineData("prepend", ">", "a", ">a")]
    [InlineData("trim", "", "  a  ", "a")]
    [InlineData("trim", "*", "**a**", "a")]
    [InlineData("tolower", "", "AbC", "abc")]
    [InlineData("toupper", "", "AbC", "ABC")]
    [InlineData("urlencode", "", "a b&c", "a+b%26c")]
    [InlineData("diacritics", "replace", "Amélie Poulain", "Amelie Poulain")]
    [InlineData("regexp", "id=(\\d+)", "details.php?id=101", "101")]
    [InlineData("regexp", "id=(\\d+)", "nothing", "")]
    [InlineData("split", "/|1", "a/b/c", "b")]
    [InlineData("split", "/|-1", "a/b/c", "c")]
    [InlineData("split", "/|5", "a/b/c", "")]
    [InlineData("querystring", "cat", "browse.php?x=1&cat=2#top", "2")]
    [InlineData("querystring", "cat", "browse.php", "")]
    [InlineData("dateparse", "2006-01-02 15:04", "2026-10-01 18:30", "2026-10-01T18:30:00.0000000+00:00")]
    [InlineData("dateparse", "02 Jan 2006, 3:04 PM", "05 Nov 2026, 9:07 PM", "2026-11-05T21:07:00.0000000+00:00")]
    [InlineData("dateparse", "2006-01-02T15:04:05-07:00", "2026-03-04T05:06:07+02:00", "2026-03-04T05:06:07.0000000+02:00")]
    [InlineData("dateparse", "2006-01-02 15:04:05.000", "2026-10-01 18:30:12.345", "2026-10-01T18:30:12.3450000+00:00")]
    [InlineData("dateparse", "2006-01-02 15:04:05.999", "2026-10-01 18:30:12.5", "2026-10-01T18:30:12.5000000+00:00")]
    [InlineData("dateparse", "2006-01-02 15:04:05.999", "2026-10-01 18:30:12", "2026-10-01T18:30:12.0000000+00:00")]
    [InlineData("dateparse", "2006-01-02T15:04:05Z07:00", "2026-03-04T05:06:07Z", "2026-03-04T05:06:07.0000000+00:00")]
    [InlineData("dateparse", "2006-01-02T15:04:05Z07:00", "2026-03-04T05:06:07-05:00", "2026-03-04T05:06:07.0000000-05:00")]
    [InlineData("dateparse", "2006-01-02", "yesterday", "yesterday")]
    public void Applies_keyword_filters(string name, string args, string input, string expected)
    {
        var filter = new CardigannFilter { Name = name, Args = args.Contains('|') ? args.Split('|').ToList<object>() : args };

        CardigannFilters.Apply(input, [filter]).Should().Be(expected);
    }

    [Fact]
    public void A_date_layout_with_a_zone_name_is_reported()
    {
        var apply = () => CardigannFilters.Apply("a", [new CardigannFilter { Name = "dateparse", Args = "2006-01-02 MST" }]);

        apply.Should().Throw<CardigannDefinitionException>().WithMessage("*'2006-01-02 MST'*");
    }

    [Theory]
    [InlineData("timeago", "2 hours ago", "2026-12-08T10:00:00.0000000+00:00")]
    [InlineData("timeago", "1 week, 3 days ago", "2026-11-28T12:00:00.0000000+00:00")]
    [InlineData("timeago", "an hour ago", "2026-12-08T11:00:00.0000000+00:00")]
    [InlineData("timeago", "a week ago", "2026-12-01T12:00:00.0000000+00:00")]
    [InlineData("timeago", "posted a long while, 2 days ago", "2026-12-06T12:00:00.0000000+00:00")]
    [InlineData("timeago", "3 mins", "2026-12-08T11:57:00.0000000+00:00")]
    [InlineData("timeago", "1.5 hr ago", "2026-12-08T10:30:00.0000000+00:00")]
    [InlineData("timeago", "2 months and 1 year ago", "2025-10-09T12:00:00.0000000+00:00")]
    [InlineData("timeago", "just now", "2026-12-08T12:00:00.0000000+00:00")]
    [InlineData("timeago", "5 fortnights ago", "5 fortnights ago")]
    [InlineData("timeago", "unknown", "unknown")]
    [InlineData("reltime", "2 days ago", "2026-12-06T12:00:00.0000000+00:00")]
    [InlineData("fuzzytime", "4 hours ago", "2026-12-08T08:00:00.0000000+00:00")]
    [InlineData("fuzzytime", "Today 10:30", "2026-12-08T10:30:00.0000000+00:00")]
    [InlineData("fuzzytime", "Yesterday at 9:07 PM", "2026-12-07T21:07:00.0000000+00:00")]
    [InlineData("fuzzytime", "Y-day", "2026-12-07T00:00:00.0000000+00:00")]
    [InlineData("fuzzytime", "Tomorrow", "2026-12-09T00:00:00.0000000+00:00")]
    [InlineData("fuzzytime", "18:45", "2026-12-08T18:45:00.0000000+00:00")]
    [InlineData("fuzzytime", "2026-10-01 18:30", "2026-10-01T18:30:00.0000000+00:00")]
    [InlineData("fuzzytime", "Today at noonish", "Today at noonish")]
    [InlineData("fuzzytime", "someday", "someday")]
    public void Applies_relative_date_filters_against_now(string name, string input, string expected)
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        CardigannFilters.Apply(input, [new CardigannFilter { Name = name }], now).Should().Be(expected);
    }

    [Fact]
    public void A_relative_date_filter_without_a_time_is_a_definition_error()
    {
        var apply = () => CardigannFilters.Apply("2 hours ago", [new CardigannFilter { Name = "timeago" }]);

        apply.Should().Throw<CardigannDefinitionException>().WithMessage("*'timeago'*outside a result field*");
    }

    [Fact]
    public void An_unknown_filter_is_reported()
    {
        var apply = () => CardigannFilters.Apply("a", [new CardigannFilter { Name = "fuzzy" }]);

        apply.Should().Throw<CardigannDefinitionException>().WithMessage("*'fuzzy'*");
    }

    [Fact]
    public void A_bad_pattern_in_a_re_replace_filter_or_template_is_a_definition_error()
    {
        var filter = () => CardigannFilters.Apply("a", [new CardigannFilter { Name = "re_replace", Args = new List<object> { "(", "x" } }]);
        var template = () => CardigannTemplate.Render("{{ re_replace .Keywords \"[\" \"x\" }}", _vars);

        filter.Should().Throw<CardigannDefinitionException>().WithMessage("*\"(\"*valid regular expression*");
        template.Should().Throw<CardigannDefinitionException>().WithMessage("*\"[\"*valid regular expression*");
    }
}
