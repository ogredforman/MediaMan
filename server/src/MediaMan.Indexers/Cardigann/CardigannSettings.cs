namespace MediaMan.Indexers.Cardigann;

/// <summary>Resolves an indexer's configuration (<c>.Config</c>) from the definition's settings and the user's values.</summary>
public static class CardigannSettings
{
    /// <summary>The key holding the site URL: the user's when it's an http(s) URL, else the definition's first link; always ends in '/'.</summary>
    public const string SiteLink = "sitelink";

    /// <summary>
    /// Each setting's user value, else its default, else empty. A checkbox is <c>True</c> when ticked and empty otherwise (so templates
    /// test it with <c>if</c>); a select outside its options falls back to the default; <c>info</c> settings have no value.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Resolve(CardigannDefinition definition, IReadOnlyDictionary<string, string> user)
    {
        var config = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var setting in definition.Settings)
        {
            if (setting.Type.StartsWith("info", StringComparison.Ordinal))
            {
                continue;
            }

            var value = user.TryGetValue(setting.Name, out var given) ? given : setting.Default ?? "";
            config[setting.Name] = setting.Type switch
            {
                "checkbox" => value.Trim().ToLowerInvariant() is "true" or "on" or "1" or "yes" ? "True" : "",
                "select" when setting.Options is { } options && !options.ContainsKey(value) => setting.Default ?? "",
                _ => value,
            };
        }

        var link = user.TryGetValue(SiteLink, out var site)
            && Uri.TryCreate(site, UriKind.Absolute, out var siteUri) && siteUri.Scheme is "http" or "https"
                ? site
                : definition.Links[0];
        config[SiteLink] = link.EndsWith('/') ? link : link + "/";
        return config;
    }

    /// <summary>The template variables for a configuration: <c>.Config.*</c>, <c>.True</c> and <c>.False</c>.</summary>
    public static Dictionary<string, object?> Variables(IReadOnlyDictionary<string, string> config)
    {
        var variables = new Dictionary<string, object?>(StringComparer.Ordinal) { [".True"] = "True", [".False"] = null };
        foreach (var (key, value) in config)
        {
            variables[".Config." + key] = value;
        }

        return variables;
    }

    public static Uri SiteOf(IReadOnlyDictionary<string, string> config) => new(config[SiteLink]);
}
