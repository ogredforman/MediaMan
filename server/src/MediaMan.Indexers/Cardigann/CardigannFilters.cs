using System.Globalization;
using System.Net;
using System.Text;

namespace MediaMan.Indexers.Cardigann;

/// <summary>Cardigann string filters, as used by <c>keywordsfilters</c> and result fields.</summary>
public static class CardigannFilters
{
    public static string Apply(string value, IEnumerable<CardigannFilter> filters) =>
        filters.Aggregate(value, Apply);

    /// <exception cref="CardigannDefinitionException">The filter isn't supported.</exception>
    public static string Apply(string value, CardigannFilter filter)
    {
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
            _ => throw new CardigannDefinitionException(
                $"The definition uses the filter '{filter.Name}', which MediaMan doesn't support yet."),
        };
    }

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
