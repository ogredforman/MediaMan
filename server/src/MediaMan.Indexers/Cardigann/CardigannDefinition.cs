using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MediaMan.Indexers.Cardigann;

// The Cardigann YAML format (Jackett/Prowlarr). Property names map to the lower-case YAML keys; keys not modelled here
// are ignored so community definitions load.

/// <summary>A loaded Cardigann definition.</summary>
public sealed class CardigannDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Language { get; set; }
    public string? Type { get; set; }

    // shortcut: requests are always UTF-8 encoded whatever this says, upgrade when a definition in use needs another encoding.
    public string? Encoding { get; set; }
    public List<string> Links { get; set; } = [];
    public CardigannCaps Caps { get; set; } = new();
    public List<CardigannSetting> Settings { get; set; } = [];
    public CardigannLoginBlock? Login { get; set; }
    public CardigannSearchBlock? Search { get; set; }

    /// <summary>How a result's details page gives the magnet or .torrent link; absent when the search rows carry it.</summary>
    public CardigannDownloadBlock? Download { get; set; }
}

public sealed class CardigannCaps
{
    public List<CardigannCategoryMapping> CategoryMappings { get; set; } = [];

    /// <summary>Search modes (<c>search</c>, <c>tv-search</c>, <c>movie-search</c>) and the parameters each supports.</summary>
    public Dictionary<string, List<string>> Modes { get; set; } = [];
}

public sealed class CardigannCategoryMapping
{
    /// <summary>The site's own category id.</summary>
    public string Id { get; set; } = "";

    /// <summary>The Newznab category name, e.g. <c>Movies/HD</c>.</summary>
    public string Cat { get; set; } = "";
    public string? Desc { get; set; }
}

public sealed class CardigannSetting
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "text";
    public string? Label { get; set; }
    public string? Default { get; set; }
    public Dictionary<string, string>? Options { get; set; }
}

public sealed class CardigannLoginBlock
{
    public string? Path { get; set; }
    public string? SubmitPath { get; set; }

    /// <summary><c>form</c>, <c>post</c>, <c>get</c> or <c>cookie</c>; <c>post</c> when absent.</summary>
    public string? Method { get; set; }

    /// <summary>The login form's selector for <c>form</c> logins; <c>form</c> when absent.</summary>
    public string? Form { get; set; }
    public Dictionary<string, string> Inputs { get; set; } = [];
    public List<CardigannErrorBlock> Error { get; set; } = [];
    public CardigannPageTest? Test { get; set; }
}

public sealed class CardigannErrorBlock
{
    public string Selector { get; set; } = "";
    public CardigannSelectorBlock? Message { get; set; }
}

public sealed class CardigannSelectorBlock
{
    public string? Selector { get; set; }
    public string? Text { get; set; }
}

public sealed class CardigannPageTest
{
    public string? Path { get; set; }
    public string? Selector { get; set; }
}

public sealed class CardigannSearchBlock
{
    /// <summary>The older single-path form; <see cref="Paths"/> wins when both are set.</summary>
    public string? Path { get; set; }
    public List<CardigannSearchPath> Paths { get; set; } = [];
    public Dictionary<string, string> Inputs { get; set; } = [];
    public bool AllowEmptyInputs { get; set; }
    public List<CardigannFilter> KeywordsFilters { get; set; } = [];
    public CardigannRows? Rows { get; set; }

    /// <summary>Result fields in definition order; a field's <c>text</c> can read earlier ones as <c>.Result.&lt;name&gt;</c>.</summary>
    // Order relies on Dictionary keeping insertion order: YamlDotNet adds in document order and nothing is ever removed.
    public Dictionary<string, CardigannField> Fields { get; set; } = [];

    public IEnumerable<CardigannSearchPath> AllPaths() =>
        Paths.Count > 0 ? Paths : [new CardigannSearchPath { Path = Path ?? "" }];
}

public sealed class CardigannSearchPath
{
    public string Path { get; set; } = "";

    /// <summary><c>get</c> or <c>post</c>; <c>get</c> when absent.</summary>
    public string? Method { get; set; }

    /// <summary>Site category ids this path serves; empty for every category.</summary>
    public List<string> Categories { get; set; } = [];
    public Dictionary<string, string> Inputs { get; set; } = [];
    public bool InheritInputs { get; set; } = true;
    public CardigannResponse? Response { get; set; }
}

public sealed class CardigannResponse
{
    /// <summary><c>json</c> or <c>html</c>; <c>html</c> when absent.</summary>
    public string? Type { get; set; }
}

public sealed class CardigannRows
{
    /// <summary>A CSS selector for HTML; a dotted property path to an array for JSON (<c>$</c> for the root).</summary>
    public string Selector { get; set; } = "";
}

public sealed class CardigannField
{
    /// <summary>Relative to the row; the row itself when absent. A dotted property path for JSON.</summary>
    public string? Selector { get; set; }
    public string? Attribute { get; set; }

    /// <summary>A template used instead of a selector.</summary>
    public string? Text { get; set; }
    public bool Optional { get; set; }
    public string? Default { get; set; }

    /// <summary>A CSS selector for child elements dropped before the text is read.</summary>
    public string? Remove { get; set; }

    /// <summary>CSS selector → value template; the first selector the element matches or contains wins, <c>*</c> matches any.</summary>
    public Dictionary<string, string>? Case { get; set; }
    public List<CardigannFilter> Filters { get; set; } = [];
}

/// <summary>
/// Cardigann <c>download</c>: selectors tried in order on the details page, then <c>infohash</c>.
/// shortcut: <c>before</c>, <c>method: post</c> and <c>usebeforeresponse</c> are ignored, upgrade when a definition in use needs them.
/// </summary>
public sealed class CardigannDownloadBlock
{
    public List<CardigannField> Selectors { get; set; } = [];
    public CardigannInfohashBlock? Infohash { get; set; }
}

public sealed class CardigannInfohashBlock
{
    public CardigannField? Hash { get; set; }
    public CardigannField? Title { get; set; }
}

public sealed class CardigannFilter
{
    public string Name { get; set; } = "";

    /// <summary>A scalar or a list in the YAML.</summary>
    public object? Args { get; set; }

    public IReadOnlyList<string> ArgList() => Args switch
    {
        null => [],
        IEnumerable<object> list => [.. list.Select(a => a?.ToString() ?? "")],
        _ => [Args.ToString() ?? ""],
    };
}

/// <summary>A definition can't be loaded or used; the message says what's wrong.</summary>
public sealed class CardigannDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

public static class CardigannDefinitionLoader
{
    private static readonly IDeserializer _deserializer = new DeserializerBuilder()
        .WithNamingConvention(LowerCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    /// <summary>Loads a definition, checking it has an id, an http(s) site link and a search path.</summary>
    /// <exception cref="CardigannDefinitionException">The YAML is malformed or one of those is missing.</exception>
    public static CardigannDefinition Load(string yaml)
    {
        CardigannDefinition? definition;
        try
        {
            definition = _deserializer.Deserialize<CardigannDefinition>(yaml);
        }
        catch (YamlException e)
        {
            throw new CardigannDefinitionException(
                $"The definition isn't valid Cardigann YAML (line {e.Start.Line}: {e.InnerException?.Message ?? e.Message}).", e);
        }

        if (definition is null)
        {
            throw new CardigannDefinitionException("The definition is empty.");
        }

        if (string.IsNullOrWhiteSpace(definition.Id))
        {
            throw new CardigannDefinitionException("The definition has no id.");
        }

        if (definition.Links.Count == 0
            || !Uri.TryCreate(definition.Links[0], UriKind.Absolute, out var link)
            || link.Scheme is not ("http" or "https"))
        {
            throw new CardigannDefinitionException($"The definition '{definition.Id}' has no http or https site link.");
        }

        if (definition.Search is null || (definition.Search.Paths.Count == 0 && string.IsNullOrEmpty(definition.Search.Path)))
        {
            throw new CardigannDefinitionException($"The definition '{definition.Id}' has no search path.");
        }

        return definition;
    }
}
