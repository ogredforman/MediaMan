using System.Collections.Concurrent;
using MediaMan.Core;
using MediaMan.Core.Domain;

namespace MediaMan.Server.Releases;

/// <summary>A release found by a "Get" search, with what it was searched for, so a download can start from its id.</summary>
public sealed record CachedRelease(ReleaseResult Release, ExternalId TitleRef, int? Season, IReadOnlyList<int> Episodes);

/// <summary>
/// "Get" results by id for <see cref="Lifetime"/> (SPEC §6.1: transient, cached briefly), so a client picks a result by id
/// and never sends a magnet or URL back. In memory: a restart forgets them and the user searches again.
/// </summary>
public sealed class ReleaseCache(IClock clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>Past this, the oldest entries go first, so a flood of searches can't grow memory without bound.</summary>
    public const int Capacity = 5000;

    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, CachedRelease Release)> _entries = new(StringComparer.Ordinal);

    /// <summary>Stores the release and returns its new id.</summary>
    public string Add(CachedRelease release)
    {
        var now = clock.UtcNow;
        var id = Guid.NewGuid().ToString("N");
        _entries[id] = (now + Lifetime, release);
        if (_entries.Count > Capacity)
        {
            Prune(now);
        }

        return id;
    }

    public CachedRelease? Get(string id) =>
        _entries.TryGetValue(id, out var entry) && entry.Expires > clock.UtcNow ? entry.Release : null;

    private void Prune(DateTimeOffset now)
    {
        var byAge = _entries.OrderBy(e => e.Value.Expires).ToList();
        var excess = byAge.Count - Capacity;
        foreach (var (key, value) in byAge)
        {
            if (value.Expires > now && excess <= 0)
            {
                break;
            }

            if (_entries.TryRemove(key, out _))
            {
                excess--;
            }
        }
    }
}
