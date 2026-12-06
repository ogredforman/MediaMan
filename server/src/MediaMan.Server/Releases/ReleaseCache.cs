using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MediaMan.Core;
using MediaMan.Core.Domain;

namespace MediaMan.Server.Releases;

/// <summary>A release found by a "Get" search, with what it was searched for, so a download can start from its id; a raw search has no title.</summary>
public sealed record CachedRelease(ReleaseResult Release, ExternalId? TitleRef, int? Season, IReadOnlyList<int> Episodes);

/// <summary>
/// "Get" results by id for <see cref="Lifetime"/> (SPEC §6.1: transient, cached briefly), so a client picks a result by id
/// and never sends a magnet or URL back. In memory: a restart forgets them and the user searches again.
/// </summary>
public sealed class ReleaseCache(IClock clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>Past this, expired then oldest entries go, down to <see cref="TrimTo"/>, so a flood of searches can't grow memory without bound.</summary>
    public const int Capacity = 5000;

    /// <summary>A trim leaves room, so the next adds don't each trigger one.</summary>
    public const int TrimTo = Capacity * 9 / 10;

    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, CachedRelease Release)> _entries = new(StringComparer.Ordinal);
    private readonly Lock _trim = new();

    public int Count => _entries.Count;

    /// <summary>
    /// Stores the release and returns its id. The id is derived from the indexer, the release and what was searched for,
    /// so searching again overwrites (and renews) the same entry and an id already on screen stays valid.
    /// </summary>
    public string Add(CachedRelease release)
    {
        var now = clock.UtcNow;
        var id = IdOf(release);
        _entries[id] = (now + Lifetime, release);
        if (_entries.Count > Capacity)
        {
            Trim(now);
        }

        return id;
    }

    public CachedRelease? Get(string id) =>
        _entries.TryGetValue(id, out var entry) && entry.Expires > clock.UtcNow ? entry.Release : null;

    // Hashed, so the id never carries the magnet or the indexer's link (which may hold its key).
    private static string IdOf(CachedRelease cached)
    {
        var r = cached.Release;
        var key = string.Join('\n', r.IndexerId, r.MagnetUri ?? r.TorrentUrl ?? r.Title, cached.TitleRef?.ToString() ?? "",
            cached.Season?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", string.Join(',', cached.Episodes));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    private void Trim(DateTimeOffset now)
    {
        lock (_trim)
        {
            if (_entries.Count <= Capacity)
            {
                return; // another add trimmed meanwhile
            }

            var excess = _entries.Count - TrimTo;
            foreach (var (key, value) in _entries.OrderBy(e => e.Value.Expires))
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
}
