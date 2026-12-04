using System.Security.Cryptography;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Indexers.Cardigann;
using MediaMan.Indexers.Torznab;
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
public sealed record IndexerCreateRequest(
    string? Name, Guid? DefinitionId, Dictionary<string, string>? Settings = null, bool? Enabled = null, bool? UseFlareSolverr = null, string? Type = null);

/// <summary>The contract's <c>IndexerUpdateRequest</c>: fields left out stay as they are.</summary>
public sealed record IndexerUpdateRequest(string? Name = null, Dictionary<string, string>? Settings = null, bool? Enabled = null, bool? UseFlareSolverr = null);

/// <summary>An enabled indexer: <see cref="Indexer"/> to search with, or the <see cref="Problem"/> that keeps it from searching.</summary>
public sealed record IndexerSource(Guid Id, string Name, IIndexer? Indexer, string? Problem);

/// <summary>An indexer, or field-keyed errors; neither means the indexer wasn't found.</summary>
public sealed record IndexerOutcome(IndexerDto? Indexer, Dictionary<string, string[]>? Errors = null);

/// <summary>
/// Adds, configures, enables, disables and removes indexers (SPEC §8 indexers [M]). Secret setting values (<c>password</c> type, or a credential
/// name such as <c>apikey</c> or <c>cookie</c>) are stored encrypted through <see cref="ISecretProtector"/> and never leave the server (SPEC §9).
/// </summary>
public sealed class IndexerService(MediaManDbContext db, ISecretProtector protector, IndexerDefinitionCache cache, IIndexerHttp http, IClock clock)
{
    public const int MaxNameLength = 100;
    /// <summary>The server-wide FlareSolverr address (a <see cref="Setting"/> row) every indexer with <c>useFlareSolverr</c> goes through.</summary>
    public const string FlareSolverrUrlKey = "indexers.flareSolverrUrl";
    // Community definitions declare most credentials as `text` (apikey, cookie, passkey, pin), so the name counts too.
    private static readonly HashSet<string> _secretNamesAsText = new(["apikey", "api_key", "cookie", "passkey", "pin", "token", "sid"], StringComparer.OrdinalIgnoreCase);

    // A Torznab feed has no definition: its settings are fixed (name → secret).
    private static readonly Dictionary<string, bool> _torznabSettings = new(StringComparer.Ordinal) { ["url"] = false, ["apikey"] = true };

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
        IndexerType? type = request.Type switch
        {
            null or "cardigann" => IndexerType.Cardigann,
            "torznab" => IndexerType.Torznab,
            _ => null,
        };
        (IndexerDefinition Row, CardigannDefinition Parsed)? definition = null;
        if (type is null)
        {
            errors["type"] = ["Choose cardigann or torznab."];
        }
        else if (type == IndexerType.Torznab)
        {
            if (request.DefinitionId is not null)
            {
                errors["definitionId"] = ["A Torznab indexer has no definition. Leave it out, or choose the cardigann type."];
            }
        }
        else
        {
            definition = request.DefinitionId is { } definitionId ? await LoadDefinitionAsync(definitionId, ct) : null;
            if (definition is null)
            {
                errors["definitionId"] = [request.DefinitionId is null
                    ? "Choose the site's definition."
                    : "That definition isn't imported. Import definitions, then choose it again."];
            }
        }

        var row = new Indexer
        {
            Id = Ids.New(clock),
            Name = name ?? "",
            Type = type ?? IndexerType.Cardigann,
            DefinitionId = definition?.Row.Id,
            Enabled = request.Enabled ?? true,
            UseFlareSolverr = request.UseFlareSolverr ?? false,
        };
        if (type is not null && Declared(row, definition?.Parsed) is { } declared)
        {
            ApplySettings(row, declared, request.Settings ?? [], errors);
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
            if (Declared(row, definition?.Parsed) is { } declared)
            {
                ApplySettings(row, declared, settings, errors);
            }
            else
            {
                errors["settings"] = ["The indexer's definition was removed. Import definitions again, then save."];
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
        var (indexer, problem) = Build(row, definition?.Parsed);
        var health = indexer is null ? Failing(problem!) : await indexer.TestAsync(ct);
        row.Health = health.After(row.Health);
        await db.SaveChangesAsync(ct);
        return ToDto(row, definition);
    }

    /// <summary>
    /// The enabled indexers, each ready to search or with the reason it can't be (SPEC §7.6 step 6). Secrets are decrypted
    /// into the returned indexers only.
    /// </summary>
    public async Task<IReadOnlyList<IndexerSource>> OpenEnabledAsync(CancellationToken ct)
    {
        var rows = await db.Indexers.AsNoTracking().Where(i => i.Enabled).ToListAsync(ct);
        var ids = rows.Select(r => r.DefinitionId).OfType<Guid>().Distinct().ToList();
        var definitions = await db.IndexerDefinitions.AsNoTracking().Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        return [.. rows.Select(r =>
        {
            var (indexer, problem) = Build(r, DefinitionOf(r, definitions)?.Parsed);
            return new IndexerSource(r.Id, r.Name, indexer, problem);
        })];
    }

    private (IIndexer? Indexer, string? Problem) Build(Indexer row, CardigannDefinition? definition)
    {
        if (Declared(row, definition) is not { } declared)
        {
            return (null, "The indexer's definition was removed. Import definitions again, then test the indexer.");
        }

        Dictionary<string, string> settings;
        try
        {
            settings = row.Settings.ToDictionary(
                s => s.Key, s => declared.GetValueOrDefault(s.Key) ? protector.Unprotect(s.Value) : s.Value, StringComparer.Ordinal);
        }
        catch (CryptographicException)
        {
            return (null, "A saved password or key for this indexer can't be read. Enter it again in the indexer's settings, then test the indexer.");
        }

        var options = new IndexerHttpOptions(row.UseFlareSolverr);
        if (definition is not null)
        {
            return (new CardigannIndexer(row.Id.ToString("D"), definition, settings, http, options, clock), null);
        }

        return FeedUrl(settings) is { } url
            ? (new TorznabIndexer(row.Id.ToString("D"), row.Name, url, settings.GetValueOrDefault("apikey"), http, options, clock), null)
            : (null, "The indexer has no Torznab feed URL. Enter it in the indexer's settings, then test the indexer.");
    }

    private static Uri? FeedUrl(Dictionary<string, string> settings) =>
        settings.TryGetValue("url", out var value) && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps) ? url : null;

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
    private void ApplySettings(Indexer row, Dictionary<string, bool> declared, Dictionary<string, string> values, Dictionary<string, string[]> errors)
    {
        foreach (var unknown in values.Keys.Where(k => !declared.ContainsKey(k)))
        {
            errors[$"settings.{unknown}"] = [row.Type == IndexerType.Torznab
                ? "A Torznab indexer takes only url and apikey. Remove this setting, then save."
                : "This site's definition has no such setting. Remove it, then save."];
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
            // A Torznab url left out stays too: a key-only PATCH must not drop the feed.
            else if ((secret || row.Type == IndexerType.Torznab) && row.Settings.TryGetValue(key, out var saved))
            {
                next[key] = saved;
            }
        }

        if (row.Type == IndexerType.Torznab && FeedUrl(next) is null)
        {
            errors["settings.url"] = ["Enter the Torznab feed URL as Jackett or Prowlarr shows it, starting with http:// or https://. Put the API key in apikey, not in the URL."];
            return;
        }

        row.Settings = next;
    }

    /// <summary>The settings an indexer takes (name → secret); null for a Cardigann indexer whose definition was removed.</summary>
    private static Dictionary<string, bool>? Declared(Indexer row, CardigannDefinition? definition) =>
        row.Type == IndexerType.Torznab
            ? _torznabSettings
            // `info`, `info_cookie`, `info_key`…: notes to show, not values.
            : definition?.Settings.Where(s => !s.Type.StartsWith("info", StringComparison.Ordinal))
                .ToDictionary(s => s.Name, IsSecret, StringComparer.Ordinal);

    private (IndexerDefinition Row, CardigannDefinition Parsed)? DefinitionOf(Indexer row, Dictionary<Guid, IndexerDefinition> definitions) =>
        row.DefinitionId is { } id && definitions.TryGetValue(id, out var definition) ? (definition, cache.Get(definition)) : null;

    private async Task<(IndexerDefinition Row, CardigannDefinition Parsed)?> LoadDefinitionAsync(Guid? id, CancellationToken ct)
    {
        var definition = id is null ? null : await db.IndexerDefinitions.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        return definition is null ? null : (definition, cache.Get(definition));
    }

    private static IndexerDto ToDto(Indexer row, (IndexerDefinition Row, CardigannDefinition Parsed)? definition)
    {
        // Without its definition nothing says which values are secret, so none are shown; values a replaced definition
        // no longer declares stay saved (a later version may bring them back) but aren't shown.
        var declared = Declared(row, definition?.Parsed) ?? [];
        HashSet<string> secrets = [.. declared.Where(d => d.Value).Select(d => d.Key)];
        var shown = row.Settings.Where(s => declared.ContainsKey(s.Key)).ToList();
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
