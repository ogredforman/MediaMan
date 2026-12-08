using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaMan.Indexers.Cardigann;

/// <summary>Cardigann string filters, as used by <c>keywordsfilters</c> and result fields.</summary>
public static partial class CardigannFilters
{
    /// <param name="now">From <c>IClock</c>, for the relative-date filters; null where they can't be used (keyword filters).</param>
    public static string Apply(string value, IEnumerable<CardigannFilter> filters, DateTimeOffset? now = null) =>
        filters.Aggregate(value, (current, filter) => Apply(current, filter, now));

    /// <exception cref="CardigannDefinitionException">The filter isn't supported, or needs <paramref name="now"/> and has none.</exception>
    public static string Apply(string value, CardigannFilter filter, DateTimeOffset? now = null)
    {
        DateTimeOffset Now() => now ?? throw new CardigannDefinitionException(
            $"The definition uses the date filter '{filter.Name}' outside a result field, where MediaMan can't apply it.");
        var args = filter.ArgList();
        string Arg(int n) => n < args.Count ? args[n] : "";
        return filter.Name switch
        {
            "re_replace" => CardigannTemplate.RegexReplace(value, Arg(0), Arg(1)),
            "replace" when Arg(0).Length > 0 => value.Replace(Arg(0), Arg(1), StringComparison.Ordinal),
            "replace" => value,
            "append" => value + Arg(0),
            "prepend" => Arg(0) + value,
            "trim" => args.Count > 0 && Arg(0).Length > 0 ? value.Trim(Arg(0).ToCharArray()) : value.Trim(),
            "tolower" => value.ToLowerInvariant(),
            "toupper" => value.ToUpperInvariant(),
            "urlencode" => WebUtility.UrlEncode(value),
            "urldecode" => WebUtility.UrlDecode(value),
            "diacritics" => RemoveDiacritics(value),
            "regexp" => CardigannTemplate.RegexFirstGroup(value, Arg(0)),
            "split" => Split(value, Arg(0), Arg(1)),
            "querystring" => QueryString(value, Arg(0)),
            "dateparse" => DateParse(value, Arg(0)),
            "timeago" or "reltime" => Iso(TimeAgo(value, Now())) ?? value,
            "fuzzytime" => Iso(FuzzyTime(value, Now())) ?? value,
            _ => throw new CardigannDefinitionException(
                $"The definition uses the filter '{filter.Name}', which MediaMan doesn't support yet."),
        };
    }

    private static string? Iso(DateTimeOffset? date) => date?.ToString("o", CultureInfo.InvariantCulture);

    /// <summary>"2 hours ago", "1 week, 3 days", "an hour ago", "just now" (Jackett's units; a month is 30 days, a year 365).</summary>
    private static DateTimeOffset? TimeAgo(string text, DateTimeOffset now)
    {
        var lower = text.ToLowerInvariant();
        if (NowWord().IsMatch(lower))
        {
            return now;
        }

        var matches = TimeAgoPart().Matches(OneWord().Replace(lower, "1"));
        if (matches.Count == 0)
        {
            return null;
        }

        var ago = TimeSpan.Zero;
        foreach (Match match in matches)
        {
            if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var count)
                || UnitOf(match.Groups[2].Value) is not { } unit)
            {
                return null;
            }

            ago += unit * count;
        }

        return now - ago;
    }

    private static TimeSpan? UnitOf(string unit) => unit switch
    {
        "s" => TimeSpan.FromSeconds(1),
        "m" => TimeSpan.FromMinutes(1),
        _ when unit.StartsWith("sec", StringComparison.Ordinal) => TimeSpan.FromSeconds(1),
        _ when unit.StartsWith("min", StringComparison.Ordinal) => TimeSpan.FromMinutes(1),
        _ when unit.StartsWith("mo", StringComparison.Ordinal) => TimeSpan.FromDays(30),
        _ when unit.StartsWith('h') => TimeSpan.FromHours(1),
        _ when unit.StartsWith('d') => TimeSpan.FromDays(1),
        _ when unit.StartsWith('w') => TimeSpan.FromDays(7),
        _ when unit.StartsWith('y') => TimeSpan.FromDays(365),
        _ => null,
    };

    /// <summary>
    /// Relative text (<see cref="TimeAgo"/>), today/yesterday/tomorrow with an optional time, a time alone (today), or an
    /// absolute date (UTC without a zone). A Unix timestamp is left for the date field to read.
    /// </summary>
    // shortcut: no weekday names ("Monday 12:00") and times are UTC since the site's zone is unknown; add both if a definition needs them.
    private static DateTimeOffset? FuzzyTime(string text, DateTimeOffset now)
    {
        var trimmed = text.Trim();
        var lower = trimmed.ToLowerInvariant();
        if (AgoWord().IsMatch(lower) || NowWord().IsMatch(lower))
        {
            return TimeAgo(trimmed, now);
        }

        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        if (RelativeDay().Match(lower) is { Success: true } day)
        {
            var date = today.AddDays(day.Groups[1].Value switch { "today" => 0, "tomorrow" => 1, _ => -1 });
            var time = day.Groups[2].Value.Trim();
            return time.Length == 0 ? date
                : TimeOnly.TryParse(time, CultureInfo.InvariantCulture, out var at) ? date + at.ToTimeSpan() : null;
        }

        if (TimeOnly.TryParse(trimmed, CultureInfo.InvariantCulture, out var timeOfDay))
        {
            return today + timeOfDay.ToTimeSpan();
        }

        return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var absolute)
            ? absolute
            : null;
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*([a-z]+)")]
    private static partial Regex TimeAgoPart();

    // Only directly before a unit, so "a long while, 2 days" doesn't pair "1 long".
    [GeneratedRegex(@"\ban?(?=\s+(?:sec|min|mo|h|d|w|y)[a-z]*\b)")]
    private static partial Regex OneWord();

    [GeneratedRegex(@"\bnow\b")]
    private static partial Regex NowWord();

    [GeneratedRegex(@"\bago\b")]
    private static partial Regex AgoWord();

    [GeneratedRegex(@"^(today|yesterday|y-day|tomorrow)[\s,]*(?:at\s+)?(.*)$")]
    private static partial Regex RelativeDay();

    // Longest first, so "2006" wins over "2" and "15" over "1". Go's reference time is Mon Jan 2 15:04:05 MST 2006.
    private static readonly (string Go, string Net)[] _layoutTokens =
    [
        (".000000", ".ffffff"), (".999999", ".FFFFFF"), (".000", ".fff"), (".999", ".FFF"),
        ("January", "MMMM"), ("Monday", "dddd"), ("Z07:00", "zzz"), ("-07:00", "zzz"), ("2006", "yyyy"), ("Jan", "MMM"),
        ("Mon", "ddd"), ("_2", "%d"), ("01", "MM"), ("02", "dd"), ("03", "hh"), ("04", "mm"), ("05", "ss"), ("06", "yy"),
        ("15", "HH"), ("PM", "tt"), ("pm", "tt"), ("1", "%M"), ("2", "%d"), ("3", "%h"), ("4", "%m"), ("5", "%s"),
    ];

    private static string Split(string value, string separator, string index)
    {
        var parts = value.Split(separator);
        if (!int.TryParse(index, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i))
        {
            throw new CardigannDefinitionException($"The definition's split filter has the index '{index}', which isn't a number.");
        }

        i = i < 0 ? i + parts.Length : i; // a negative index counts from the end, as in Jackett
        return i >= 0 && i < parts.Length ? parts[i] : "";
    }

    /// <summary>The parameter <paramref name="name"/> from a URL or a relative link's query; empty when absent.</summary>
    private static string QueryString(string url, string name)
    {
        var query = url.IndexOf('?', StringComparison.Ordinal) is var at and >= 0 ? url[(at + 1)..] : "";
        foreach (var pair in query.Split('#')[0].Split('&'))
        {
            var (key, value) = pair.IndexOf('=', StringComparison.Ordinal) is var eq and >= 0 ? (pair[..eq], pair[(eq + 1)..]) : (pair, "");
            if (WebUtility.UrlDecode(key) == name)
            {
                return WebUtility.UrlDecode(value);
            }
        }

        return "";
    }

    /// <summary>Parses with a Go time layout into ISO 8601, UTC when the layout has no zone; unchanged when it doesn't parse.</summary>
    private static string DateParse(string value, string goLayout)
    {
        var format = NetFormat(goLayout);
        var text = value.Trim();
        // Go's Z07:00 accepts a literal Z for UTC; .NET's zzz doesn't.
        if (goLayout.Contains("Z07:00", StringComparison.Ordinal) && text.EndsWith('Z'))
        {
            text = text[..^1] + "+00:00";
        }

        return DateTimeOffset.TryParseExact(
                text, format, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var date)
            ? date.ToString("o", CultureInfo.InvariantCulture)
            : value;
    }

    /// <exception cref="CardigannDefinitionException">The layout uses a part MediaMan doesn't support (e.g. a zone name).</exception>
    internal static string NetFormat(string goLayout)
    {
        if (goLayout.Contains("MST", StringComparison.Ordinal) || goLayout.Contains("-0700", StringComparison.Ordinal))
        {
            throw new CardigannDefinitionException($"The definition's date layout '{goLayout}' uses a time zone form MediaMan doesn't support yet.");
        }

        var format = new StringBuilder();
        for (var i = 0; i < goLayout.Length;)
        {
            var token = _layoutTokens.FirstOrDefault(t => string.CompareOrdinal(goLayout, i, t.Go, 0, t.Go.Length) == 0);
            if (token.Go is not null)
            {
                // A lone one-letter specifier needs the % prefix only when it's the whole format.
                format.Append(token.Net.Length == 2 && token.Net[0] == '%' ? token.Net[1..] : token.Net);
                i += token.Go.Length;
            }
            else
            {
                format.Append(char.IsLetter(goLayout[i]) || goLayout[i] is '\\' or '\'' or '"' or '%' ? "\\" + goLayout[i] : goLayout[i]);
                i++;
            }
        }

        var result = format.ToString();
        return result.Length == 1 ? "%" + result : result;
    }

    private static string RemoveDiacritics(string value)
    {
        var kept = value.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark);
        return new string([.. kept]).Normalize(NormalizationForm.FormC);
    }
}
