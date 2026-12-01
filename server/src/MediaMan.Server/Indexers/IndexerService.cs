using System.Security.Cryptography;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Indexers.Cardigann;
using MediaMan.Server.LibraryApi;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.Indexers;

public sealed record IndexerHealthDto(
    string Status, string? Message, DateTimeOffset CheckedAt, DateTimeOffset? LastSuccessAt, string? LastError, DateTimeOffset? LastErrorAt);

public sealed record IndexerDto(
    Guid Id,
    string Name,
    string Type,
    Guid? DefinitionId,
    string? DefinitionKey,
    bool Enabled,
    bool UseFlareSolverr,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<string> SecretsSet,
    IndexerHealthDto? Health);

/// <summary>The contract's <c>IndexerCreateRequest</c>.</summary>
public sealed record IndexerCreateRequest(string? Name, Guid? DefinitionId, Dictionary<string, string>? Settings = null, bool? Enabled = null, bool? UseFlareSolverr = null);

/// <summary>The contract's <c>IndexerUpdateRequest</c>: fields left out stay as they are.</summary>
public sealed record IndexerUpdateRequest(string? Name = null, Dictionary<string, string>? Settings = null, bool? Enabled = null, bool? UseFlareSolverr = null);

/// <summary>An indexer, or field-keyed errors; neither means the indexer wasn't found.</summary>
public sealed record IndexerOutcome(IndexerDto? Indexer, Dictionary<string, string[]>? Errors = null);

/// <summary>
/// Adds, configures, enables, disables and removes indexers (SPEC §8 indexers [M]). Secret setting values (<c>password</c> type, or a credential
/// name such as <c>apikey</c> or <c>cookie</c>) are stored encrypted through <see cref="ISecretProtector"/> and never leave the server (SPEC §9).
/// </summary>
public sealed class IndexerService(MediaManDbContext db, ISecretProtector protector, IndexerDefinitionCache cache, IIndexerHttp http, IClock clock)
{
    public const int MaxNameLength = 100;
    // Community definitions declare most credentials as `text` (apikey, cookie, passkey, pin), so the name counts too.
    private static readonly HashSet<string> _secretNamesAsText = new(["apikey", "api_key", "cookie", "passkey", "pin", "token", "sid"], StringComparer.OrdinalIgnoreCase);

    private static bool IsSecret(CardigannSetting s) => s.Type == "password" || _secretNamesAsText.Contains(s.Name);

    public async Task<IReadOnlyList<IndexerDto>> ListAsync(CancellationToken ct)
    {
        var rows = await db.Indexers.AsNoTracking().ToListAsync(ct);
        var definitions = await db.IndexerDefinitions.AsNoTracking().ToDictionaryAsync(d => d.Id, ct);
        return [.. rows.Select(r => ToDto(r, DefinitionOf(r, definitions))).OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public async Task<IndexerDto?> GetAsync(Guid id, CancellationToken ct)
    {
        var row = await db.Indexers.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
        return row is null ? null : ToDto(row, await LoadDefinitionAsync(row.DefinitionId, ct));
    }

    public async Task<IndexerOutcome> CreateAsync(IndexerCreateRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var name = CheckName(request.Name, errors);
        var definition = request.DefinitionId is { } definitionId ? await LoadDefinitionAsync(definitionId, ct) : null;
        if (definition is null)
        {
            errors["definitionId"] = [request.DefinitionId is null
                ? "Choose the site's definition."
                : "That definition isn't imported. Import definitions, then choose it again."];
        }

        var row = new Indexer
        {
            Id = Ids.New(clock),
            Name = name ?? "",
            Type = IndexerType.Cardigann,
            DefinitionId = definition?.Row.Id,
            Enabled = request.Enabled ?? true,
            UseFlareSolverr = request.UseFlareSolverr ?? false,
        };
        if (definition is not null)
        {
            ApplySettings(row, definition.Value.Parsed, request.Settings ?? [], errors);
        }

        if (errors.Count > 0)
        {
            return new IndexerOutcome(null, errors);
        }

        db.Indexers.Add(row);
        await db.SaveChangesAsync(ct);
        return new IndexerOutcome(ToDto(row, definition));
    }

    public async Task<IndexerOutcome> UpdateAsync(Guid id, IndexerUpdateRequest request, CancellationToken ct)
    {
        var row = await db.Indexers.SingleOrDefaultAsync(i => i.Id == id, ct);
        if (row is null)
        {
            return new IndexerOutcome(null);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var definition = await LoadDefinitionAsync(row.DefinitionId, ct);
        if (request.Name is not null && CheckName(request.Name, errors) is { } name)
        {
            row.Name = name;
        }

        if (request.Settings is { } settings)
        {
            if (definition is null)
            {
                errors["settings"] = ["The indexer's definition was removed. Import definitions again, then save."];
            }
            else
            {
                ApplySettings(row, definition.Value.Parsed, settings, errors);
            }
        }

        if (errors.Count > 0)
        {
            return new IndexerOutcome(null, errors);
        }

        row.Enabled = request.Enabled ?? row.Enabled;
        row.UseFlareSolverr = request.UseFlareSolverr ?? row.UseFlareSolverr;
        await db.SaveChangesAsync(ct);
        return new IndexerOutcome(ToDto(row, definition));
    }

    /// <summary>
    /// Signs in and runs an empty search, then records the outcome on top of the saved health (SPEC §8 indexers [M]). Runs whether or not
    /// the indexer is enabled; null when it isn't found. Site and definition problems come back as failing health, not exceptions.
    /// </summary>
    public async Task<IndexerDto?> TestAsync(Guid id, CancellationToken ct)
    {
        var row = await db.Indexers.SingleOrDefaultAsync(i => i.Id == id, ct);
        if (row is null)
        {
            return null;
        }

        var definition = await LoadDefinitionAsync(row.DefinitionId, ct);
        var health = definition is null
            ? Failing("The indexer's definition was removed. Import definitions again, then test the indexer.")
            : await RunTestAsync(row, definition.Value.Parsed, ct);
        row.Health = health.After(row.Health);
        await db.SaveChangesAsync(ct);
        return ToDto(row, definition);
    }

    private async Task<IndexerHealth> RunTestAsync(Indexer row, CardigannDefinition definition, CancellationToken ct)
    {
        var secrets = SecretNames(definition);
        Dictionary<string, string> settings;
        try
        {
            settings = row.Settings.ToDictionary(
                s => s.Key, s => secrets.Contains(s.Key) ? protector.Unprotect(s.Value) : s.Value, StringComparer.Ordinal);
        }
        catch (CryptographicException)
        {
            return Failing("A saved password or key for this indexer can't be read. Enter it again in the indexer's settings, then test the indexer.");
        }

        var indexer = new CardigannIndexer(row.Id.ToString("D"), definition, settings, http, new IndexerHttpOptions(row.UseFlareSolverr), clock);
        return await indexer.TestAsync(ct);
    }

    private IndexerHealth Failing(string message) => new(IndexerHealthStatus.Failing, message, clock.UtcNow);

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct) =>
        await db.Indexers.Where(i => i.Id == id).ExecuteDeleteAsync(ct) > 0;

    private static string? CheckName(string? name, Dictionary<string, string[]> errors)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNameLength)
        {
            errors["name"] = [$"Give the indexer a name of 1 to {MaxNameLength} characters."];
            return null;
        }

        return trimmed;
    }

    /// <summary>Replaces the saved values; a secret left out keeps its saved value and an empty one is cleared.</summary>
    private void ApplySettings(Indexer row, CardigannDefinition definition, Dictionary<string, string> values, Dictionary<string, string[]> errors)
    {
        // `info`, `info_cookie`, `info_key`…: notes to show, not values.
        var declared = definition.Settings.Where(s => !s.Type.StartsWith("info", StringComparison.Ordinal))
            .ToDictionary(s => s.Name, IsSecret, StringComparer.Ordinal);
        foreach (var unknown in values.Keys.Where(k => !declared.ContainsKey(k)))
        {
            errors[$"settings.{unknown}"] = ["This site's definition has no such setting. Remove it, then save."];
        }

        if (errors.Count > 0)
        {
            return;
        }

        var next = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, secret) in declared)
        {
            if (values.TryGetValue(key, out var value))
            {
                if (!secret)
                {
                    next[key] = value;
                }
                else if (value.Length > 0)
                {
                    next[key] = protector.Protect(value);
                }
            }
            else if (secret && row.Settings.TryGetValue(key, out var saved))
            {
                next[key] = saved;
            }
        }

        row.Settings = next;
    }

    private static HashSet<string> SecretNames(CardigannDefinition? definition) =>
        definition is null ? [] : [.. definition.Settings.Where(IsSecret).Select(s => s.Name)];

    private (IndexerDefinition Row, CardigannDefinition Parsed)? DefinitionOf(Indexer row, Dictionary<Guid, IndexerDefinition> definitions) =>
        row.DefinitionId is { } id && definitions.TryGetValue(id, out var definition) ? (definition, cache.Get(definition)) : null;

    private async Task<(IndexerDefinition Row, CardigannDefinition Parsed)?> LoadDefinitionAsync(Guid? id, CancellationToken ct)
    {
        var definition = id is null ? null : await db.IndexerDefinitions.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        return definition is null ? null : (definition, cache.Get(definition));
    }

    private static IndexerDto ToDto(Indexer row, (IndexerDefinition Row, CardigannDefinition Parsed)? definition)
    {
        var secrets = SecretNames(definition?.Parsed);
        // Without its definition nothing says which values are secret, so none are shown; values a replaced definition
        // no longer declares stay saved (a later version may bring them back) but aren't shown.
        HashSet<string> declared = definition is null ? [] : definition.Value.Parsed.Settings.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var shown = row.Settings.Where(s => declared.Contains(s.Key)).ToList();
        return new IndexerDto(
            row.Id,
            row.Name,
            Wire.Name(row.Type),
            definition?.Row.Id,
            definition?.Row.Key,
            row.Enabled,
            row.UseFlareSolverr,
            shown.Where(s => !secrets.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal),
            [.. shown.Select(s => s.Key).Where(secrets.Contains).Order(StringComparer.Ordinal)],
            row.Health is { } h ? new IndexerHealthDto(Wire.Name(h.Status), h.Message, h.CheckedAt, h.LastSuccessAt, h.LastError, h.LastErrorAt) : null);
    }
}
