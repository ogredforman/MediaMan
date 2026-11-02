using MediaMan.Fakes;

namespace MediaMan.Torrents.Tests;

/// <summary>The DHT lookup cadence and metadata watchdog rules (ADR 0012 fix 5), driven by a fake clock.</summary>
public sealed class MetadataWatchTests
{
    private readonly FakeClock _clock = new();
    private readonly MetadataWatch _watch = new();

    private MetadataAction Tick(bool dhtReady = true, bool hasMetadata = false, int connections = 0, bool running = true) =>
        _watch.Next(_clock.UtcNow, running, dhtReady, hasMetadata, connections);

    [Fact]
    public void Looks_up_as_soon_as_dht_is_ready_then_every_15_s_while_metadata_is_missing()
    {
        Tick(dhtReady: false).Should().Be(MetadataAction.None);
        _clock.Advance(TimeSpan.FromSeconds(30));
        Tick().Should().Be(MetadataAction.DhtLookup);
        _clock.Advance(TimeSpan.FromSeconds(14));
        Tick().Should().Be(MetadataAction.None);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Tick().Should().Be(MetadataAction.DhtLookup);
    }

    [Fact]
    public void A_torrent_with_metadata_gets_one_lookup_and_no_repeats()
    {
        Tick(hasMetadata: true).Should().Be(MetadataAction.DhtLookup);
        _clock.Advance(TimeSpan.FromMinutes(5));
        Tick(hasMetadata: true).Should().Be(MetadataAction.None);
    }

    [Fact]
    public void A_stopped_torrent_gets_no_lookup_and_a_fresh_one_when_it_runs_again()
    {
        Tick(hasMetadata: true).Should().Be(MetadataAction.DhtLookup);
        Tick(hasMetadata: true, running: false).Should().Be(MetadataAction.None);
        Tick(hasMetadata: true).Should().Be(MetadataAction.DhtLookup);
    }

    [Fact]
    public void Restarts_after_20_s_holding_5_connections_without_metadata()
    {
        Tick(connections: 5).Should().Be(MetadataAction.DhtLookup);
        _clock.Advance(TimeSpan.FromSeconds(19));
        Tick(connections: 5).Should().NotBe(MetadataAction.Restart);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Tick(connections: 5).Should().Be(MetadataAction.Restart);
        Tick(connections: 5).Should().Be(MetadataAction.DhtLookup); // the restarted torrent looks up again at once
    }

    [Fact]
    public void Dropping_below_5_connections_resets_the_watchdog()
    {
        Tick(connections: 6);
        _clock.Advance(TimeSpan.FromSeconds(15));
        Tick(connections: 4);
        _clock.Advance(TimeSpan.FromSeconds(10));
        Tick(connections: 6).Should().NotBe(MetadataAction.Restart);
        _clock.Advance(TimeSpan.FromSeconds(19));
        Tick(connections: 6).Should().NotBe(MetadataAction.Restart);
    }

    [Fact]
    public void Never_restarts_a_torrent_that_has_metadata()
    {
        Tick(hasMetadata: true, connections: 50);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Tick(hasMetadata: true, connections: 50).Should().Be(MetadataAction.None);
    }
}
