using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaMan.Indexers.Cardigann;

/// <summary>Cardigann string filters, as used by <c>keywordsfilters</c>. The field filters join with the response parser (PLAN 4.3).</summary>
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
            "re_replace" => Regex.Replace(value, Arg(0), Arg(1), RegexOptions.None, CardigannTemplate.RegexTimeout),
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
            _ => throw new CardigannDefinitionException(
                $"The definition uses the filter '{filter.Name}', which MediaMan doesn't support yet."),
        };
    }

    private static string RemoveDiacritics(string value)
    {
        var kept = value.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark);
        return new string([.. kept]).Normalize(NormalizationForm.FormC);
    }
}
