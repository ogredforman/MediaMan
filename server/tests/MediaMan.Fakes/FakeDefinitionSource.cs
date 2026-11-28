using MediaMan.Core.Modules;

namespace MediaMan.Fakes;

/// <summary>
/// Returns fixture Cardigann definitions with no network (SPEC §10.4): every <c>*.yml</c> in
/// <c>server/tests/fixtures/definitions</c> (key = file name), plus any a test adds. Each file's
/// <see cref="DefinitionFile.SourceUrl"/> is <c>&lt;key&gt;.yml</c> resolved against the requested source.
/// </summary>
public sealed class FakeDefinitionSource : IDefinitionSource
{
    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, string> _definitions = new(StringComparer.Ordinal);
    private readonly List<Uri> _requests = [];
    private int _failures;

    public FakeDefinitionSource(string? fixtureDirectory = null)
    {
        foreach (var file in Directory.EnumerateFiles(fixtureDirectory ?? DefaultFixtureDirectory, "*.yml"))
        {
            _definitions[Path.GetFileNameWithoutExtension(file)] = File.ReadAllText(file);
        }
    }

    /// <summary>The fixtures copied next to the test assembly from <c>server/tests/fixtures/definitions</c>.</summary>
    public static string DefaultFixtureDirectory => Path.Combine(AppContext.BaseDirectory, "fixtures", "definitions");

    public IReadOnlyList<Uri> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Adds a definition, or replaces the one with the same key (an updated definition upstream).</summary>
    public FakeDefinitionSource Add(string key, string yaml)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(yaml);
        lock (_gate)
        {
            _definitions[key] = yaml;
        }

        return this;
    }

    /// <summary>Makes the next <paramref name="calls"/> fetches throw <see cref="HttpRequestException"/>.</summary>
    public FakeDefinitionSource FailNext(int calls = 1)
    {
        lock (_gate)
        {
            _failures = calls;
        }

        return this;
    }

    public Task<IReadOnlyList<DefinitionFile>> FetchAsync(Uri source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _requests.Add(source);
            if (_failures > 0)
            {
                _failures--;
                return Task.FromException<IReadOnlyList<DefinitionFile>>(
                    new HttpRequestException($"Fake failure fetching definitions from {source}."));
            }

            IReadOnlyList<DefinitionFile> files =
                [.. _definitions.Select(d => new DefinitionFile(d.Key, null, d.Value, new Uri(source, d.Key + ".yml")))];
            return Task.FromResult(files);
        }
    }
}
