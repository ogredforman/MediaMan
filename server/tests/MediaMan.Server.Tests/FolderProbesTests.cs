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
    public async Task A_finished_check_is_dropped_so_the_next_request_checks_again()
    {
        var probes = new FolderProbes(BlockingExists, maxInFlight: 1);
        var first = probes.Start("/mnt/one")!;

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
