using MediaMan.Server.LibraryApi;

namespace MediaMan.Server.Tests;

/// <summary>The folder browser's shared, capped existence checks (SPEC §7.1).</summary>
public sealed class FolderProbesTests : IDisposable
{
    private readonly ManualResetEventSlim _release = new();
    private int _calls;

    public void Dispose()
    {
        _release.Set();
        _release.Dispose();
    }

    private bool BlockingExists(string path)
    {
        Interlocked.Increment(ref _calls);
        _release.Wait(TimeSpan.FromSeconds(10));
        return true;
    }

    [Fact]
    public void Requests_for_a_hung_path_share_one_check()
    {
        var probes = new FolderProbes(BlockingExists, maxInFlight: 4);

        var first = probes.Start("/mnt/share");
        var second = probes.Start("/mnt/share");

        Assert.NotNull(first);
        Assert.Same(first, second);
        SpinWait.SpinUntil(() => Volatile.Read(ref _calls) > 0, TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref _calls));
    }

    [Fact]
    public void Past_the_cap_another_path_counts_as_unreachable_without_a_check()
    {
        var probes = new FolderProbes(BlockingExists, maxInFlight: 1);

        Assert.NotNull(probes.Start("/mnt/one"));
        Assert.Null(probes.Start("/mnt/two"));
    }

    [Fact]
    public void Concurrent_starts_on_distinct_paths_get_exactly_the_cap()
    {
        const int cap = 8;
        const int callers = 64;
        var probes = new FolderProbes(BlockingExists, maxInFlight: cap);
        var results = new Task<bool>?[callers];
        using var barrier = new Barrier(callers);

        var threads = Enumerable.Range(0, callers).Select(i => new Thread(() =>
        {
            barrier.SignalAndWait(TimeSpan.FromSeconds(10));
            results[i] = probes.Start($"/mnt/share{i}");
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => Assert.True(t.Join(TimeSpan.FromSeconds(10))));

        Assert.Equal(cap, results.Count(r => r is not null));
        SpinWait.SpinUntil(() => Volatile.Read(ref _calls) >= cap, TimeSpan.FromSeconds(5));
        Assert.Equal(cap, Volatile.Read(ref _calls));
    }

    [Fact]
    public async Task Finished_checks_free_their_slot_so_more_paths_than_the_cap_are_checked()
    {
        var probes = new FolderProbes(_ => true, maxInFlight: 2);

        for (var i = 0; i < 5; i++)
        {
            var path = $"/mnt/drive{i}";
            Task<bool>? probe = null;
            // The slot frees right after the previous check completes; wait for that rather than assume it.
            SpinWait.SpinUntil(() => (probe = probes.Start(path)) is not null, TimeSpan.FromSeconds(5));
            Assert.NotNull(probe);
            Assert.True(await probe!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task A_check_finishing_after_its_waiter_timed_out_is_dropped_so_the_next_request_checks_again()
    {
        var probes = new FolderProbes(BlockingExists, maxInFlight: 1);
        var first = probes.Start("/mnt/one")!;
        await Assert.ThrowsAsync<TimeoutException>(() =>
            first.WaitAsync(TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken));

        _release.Set();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        // The removal runs right after the check completes; wait for it rather than assume it already ran.
        Task<bool>? again = null;
        SpinWait.SpinUntil(() => (again = probes.Start("/mnt/one")) is not null && !ReferenceEquals(again, first), TimeSpan.FromSeconds(5));

        Assert.NotNull(again);
        Assert.NotSame(first, again);
        Assert.True(await again!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(2, Volatile.Read(ref _calls));
    }
}
