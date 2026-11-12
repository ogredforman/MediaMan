namespace MediaMan.Server.LibraryApi;

/// <summary>
/// Folder existence checks that may hang (a disconnected network drive), shared per path and capped in number,
/// so repeated requests can't pile up pool threads blocked on the same or many unreachable folders.
/// </summary>
internal sealed class FolderProbes(Func<string, bool> exists, int maxInFlight)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Task<bool>> _inFlight = new(StringComparer.FromComparison(LibraryRoots.Comparison));

    /// <summary>The check running for <paramref name="path"/>, a new one, or <c>null</c> when too many are already running.</summary>
    public Task<bool>? Start(string path)
    {
        Task<bool> probe;
        lock (_gate)
        {
            if (_inFlight.TryGetValue(path, out var running))
            {
                return running;
            }

            if (_inFlight.Count >= maxInFlight)
            {
                return null;
            }

            probe = Task.Run(() => exists(path), CancellationToken.None);
            _inFlight.Add(path, probe);
        }

        // Removed when the check ends, even if every waiter already timed out, so the next request checks again.
        _ = probe.ContinueWith(_ =>
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(path, out var current) && current == probe)
                {
                    _inFlight.Remove(path);
                }
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return probe;
    }
}
