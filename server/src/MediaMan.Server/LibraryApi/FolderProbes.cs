using System.Collections.Concurrent;

namespace MediaMan.Server.LibraryApi;

/// <summary>
/// Folder existence checks that may hang (a disconnected network drive), shared per path and capped in number,
/// so repeated requests can't pile up pool threads blocked on the same or many unreachable folders.
/// </summary>
internal sealed class FolderProbes(Func<string, bool> exists, int maxInFlight)
{
    private readonly ConcurrentDictionary<string, Task<bool>> _inFlight = new(StringComparer.FromComparison(LibraryRoots.Comparison));

    /// <summary>The check running for <paramref name="path"/>, a new one, or <c>null</c> when too many are already running.</summary>
    public Task<bool>? Start(string path)
    {
        if (_inFlight.TryGetValue(path, out var running))
        {
            return running;
        }

        // Two first requests can both pass this check, so the cap is approximate; that is enough to bound the threads.
        if (_inFlight.Count >= maxInFlight)
        {
            return null;
        }

        var created = false;
        var probe = _inFlight.GetOrAdd(path, p =>
        {
            created = true;
            return Task.Run(() => exists(p), CancellationToken.None);
        });
        if (created)
        {
            _ = probe.ContinueWith(_ => _inFlight.TryRemove(new KeyValuePair<string, Task<bool>>(path, probe)),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        return probe;
    }
}
