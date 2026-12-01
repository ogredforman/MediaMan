using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Indexers.Cardigann;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.Indexers;

public sealed record IndexerDefinitionSettingDto(string Name, string Type, string? Label, string? Default, IReadOnlyDictionary<string, string>? Options);

public sealed record IndexerDefinitionDto(Guid Id, string Key, string Name, string Version, string SourceUrl, IReadOnlyList<IndexerDefinitionSettingDto> Settings);

public sealed record SkippedDefinition(string Key, string Reason);

public sealed record DefinitionImportResult(string SourceUrl, int Added, int Updated, int Unchanged, IReadOnlyList<SkippedDefinition> Skipped);

/// <summary>The parsed definition per id at its current version, so listing hundreds of them doesn't re-read every YAML each time.</summary>
public sealed class IndexerDefinitionCache
{
    private readonly ConcurrentDictionary<Guid, (string Version, CardigannDefinition Parsed)> _parsed = new();

    /// <exception cref="CardigannDefinitionException">The stored YAML can't be loaded (it loaded when imported).</exception>
    public CardigannDefinition Get(IndexerDefinition row)
    {
        if (_parsed.TryGetValue(row.Id, out var cached) && cached.Version == row.Version)
        {
            return cached.Parsed;
        }

        // An updated definition replaces the old parse rather than sitting next to it.
        var parsed = CardigannDefinitionLoader.Load(row.Yaml);
        _parsed[row.Id] = (row.Version, parsed);
        return parsed;
    }
}

/// <summary>Imports and updates Cardigann definitions from a URL (SPEC §8 indexers [M]).</summary>
public sealed class IndexerDefinitionService(MediaManDbContext db, IDefinitionSource source, IndexerDefinitionCache cache, IClock clock)
{
    public async Task<IReadOnlyList<IndexerDefinitionDto>> ListAsync(CancellationToken ct)
    {
        var rows = await db.IndexerDefinitions.AsNoTracking().ToListAsync(ct);
        return [.. rows.Select(ToDto).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>Adds new definitions and replaces changed ones by key; unusable ones are skipped with the reason.</summary>
    /// <exception cref="HttpRequestException">The definitions couldn't be downloaded; nothing changed.</exception>
    public async Task<DefinitionImportResult> ImportAsync(Uri url, CancellationToken ct)
    {
        var files = await source.FetchAsync(url, ct);
        var existing = await db.IndexerDefinitions.ToDictionaryAsync(d => d.Key, StringComparer.Ordinal, ct);
        int added = 0, updated = 0, unchanged = 0;
        var skipped = new List<SkippedDefinition>();
        foreach (var file in files)
        {
            try
            {
                CardigannDefinitionLoader.Load(file.Yaml);
            }
            catch (CardigannDefinitionException e)
            {
                skipped.Add(new SkippedDefinition(file.Key, e.Message));
                continue;
            }

            var version = file.Version ?? VersionOf(file.Yaml);
            if (existing.TryGetValue(file.Key, out var row))
            {
                if (row.Version == version)
                {
                    unchanged++;
                    continue;
                }

                (row.Version, row.Yaml, row.SourceUrl) = (version, file.Yaml, url.ToString());
                updated++;
            }
            else
            {
                row = new IndexerDefinition { Id = Ids.New(clock), Key = file.Key, Version = version, Yaml = file.Yaml, SourceUrl = url.ToString() };
                db.IndexerDefinitions.Add(row);
                existing[file.Key] = row;
                added++;
            }
        }

        await db.SaveChangesAsync(ct);
        return new DefinitionImportResult(url.ToString(), added, updated, unchanged, skipped);
    }

    private IndexerDefinitionDto ToDto(IndexerDefinition row)
    {
        var definition = cache.Get(row);
        return new IndexerDefinitionDto(row.Id, row.Key, string.IsNullOrWhiteSpace(definition.Name) ? row.Key : definition.Name,
            row.Version, row.SourceUrl,
            [.. definition.Settings.Select(s => new IndexerDefinitionSettingDto(s.Name, s.Type, s.Label, s.Default, s.Options))]);
    }

    private static string VersionOf(string yaml) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(yaml)))[..16];
}
