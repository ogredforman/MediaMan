using System.Net;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Fakes;
using MediaMan.Torrents.Network;

namespace MediaMan.Torrents.Tests;

/// <summary>
/// The real engine against a tracker and seeder on loopback (SPEC §8 torrents [M], §10.4, ADR 0012). The tracker and the
/// seeder record where every announce and peer connection came from, so a socket that bypassed the path shows up as 127.0.0.1.
/// </summary>
public sealed class MonoTorrentEngineTests : IDisposable
{
    private static readonly TorrentNetworkConfig _bound = new(VpnMode.Interface, Swarm.Leecher, null);

    private readonly string _root = Directory.CreateTempSubdirectory("mediaman-torrents-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // MonoTorrent can still hold a file handle for a moment after disposal; the OS temp cleanup gets it.
        }
    }

    [Fact]
    public async Task Bind_mode_downloads_a_torrent_file_with_every_connection_on_the_bound_address()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        await using var engine = swarm.NewEngine("leecher");
        var events = new List<TorrentEventKind>();
        engine.Changed += (_, e) =>
        {
            lock (events)
            {
                events.Add(e.Kind);
            }
        };
        await engine.StartAsync(_bound, Ct);

        var handle = await engine.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        var done = await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);

        handle.Should().Be(new TorrentHandle(swarm.Hash, swarm.Name));
        done.Progress.Should().Be(1);
        done.Files.Select(f => f.Path).Should().Equal($"{swarm.Name}/file0.bin", $"{swarm.Name}/file1.bin"); // relative to the save path, where the files are
        foreach (var (name, bytes) in swarm.Files)
        {
            (await File.ReadAllBytesAsync(Path.Combine(swarm.SavePath("leecher"), swarm.Name, name), Ct)).Should().Equal(bytes);
        }

        await Swarm.WaitForAsync(engine, handle.InfoHash, _ => Snapshot(events).Contains(TorrentEventKind.Completed), Ct);
        swarm.Announcers.Should().Contain(Swarm.Leecher).And.OnlyContain(a => a.Equals(Swarm.Leecher) || a.Equals(Swarm.Seeder));
        swarm.SeederPeers.Should().NotBeEmpty().And.OnlyContain(a => a.Equals(Swarm.Leecher));
        engine.Audit[ConnectionAudit.Http].Should().BePositive();
    }

    [Fact]
    public async Task A_magnet_link_fetches_the_metadata_from_the_seeder_and_downloads()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);

        var handle = await engine.AddAsync(new MagnetLink(swarm.Magnet), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        var done = await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);

        handle.InfoHash.Should().Be(swarm.Hash);
        done.Name.Should().Be(swarm.Name);
        done.TotalBytes.Should().Be(swarm.Files.Values.Sum(f => f.Length));
        swarm.SeederPeers.Should().OnlyContain(a => a.Equals(Swarm.Leecher));
    }

    [Fact]
    public async Task Socks5_mode_sends_every_peer_and_tracker_connection_through_the_proxy()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        using var relay = new Socks5Relay();
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(
            new TorrentNetworkConfig(VpnMode.Socks5, null, new Socks5Proxy("127.0.0.1", relay.Port, Socks5Relay.User, Socks5Relay.Password)), Ct);

        var handle = await engine.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);

        swarm.Announcers.Should().Contain(Swarm.ProxyOut).And.OnlyContain(a => a.Equals(Swarm.ProxyOut) || a.Equals(Swarm.Seeder));
        swarm.SeederPeers.Should().NotBeEmpty().And.OnlyContain(a => a.Equals(Swarm.ProxyOut));
        relay.Connections.Should().BeGreaterThanOrEqualTo(2, "the tracker announce and the peer connection both went through it");
        engine.Engine!.Settings.ListenEndPoints.Should().BeEmpty("nothing listens in SOCKS5 mode");
    }

    [Fact]
    public async Task The_udp_tracker_client_announces_from_the_bound_address()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct, udp: true);
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);

        var handle = await engine.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);

        swarm.Announcers.Should().Contain(Swarm.Leecher).And.OnlyContain(a => a.Equals(Swarm.Leecher) || a.Equals(Swarm.Seeder));
        engine.Audit[ConnectionAudit.UdpTracker].Should().BePositive();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tracker_named_by_host_is_looked_up_at_the_vpn_dns_server_from_the_bound_address(bool udp)
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct, udp: udp, trackerHost: "tracker.test");
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(swarm.PathFor(Swarm.Leecher), Ct);

        var handle = await engine.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);

        swarm.Announcers.Should().Contain(Swarm.Leecher);
        swarm.Dns!.Queries.Should().Contain((Swarm.Leecher, "tracker.test")).And.OnlyContain(q => q.From.Equals(Swarm.Leecher) || q.From.Equals(Swarm.Seeder));
        engine.Audit[ConnectionAudit.Dns].Should().BePositive();
    }

    [Fact]
    public async Task Without_a_vpn_dns_server_a_tracker_named_by_host_is_never_looked_up()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct, udp: true, trackerHost: "tracker.test");
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);

        var handle = await engine.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct); // a real socket has to fail to appear; nothing here waits on the clock

        swarm.Announcers.Should().NotContain(Swarm.Leecher);
        swarm.Dns!.Queries.Should().NotContain(q => q.From.Equals(Swarm.Leecher));
        engine.Audit[ConnectionAudit.Dns].Should().Be(0);
        engine.Audit[ConnectionAudit.UdpTracker].Should().Be(0, "the announce stops before any socket opens");
        engine.GetAll().Single(s => s.InfoHash == handle.InfoHash).Progress.Should().Be(0);
    }

    [Fact]
    public async Task A_paused_torrent_keeps_its_priorities_and_limits_across_a_restart_then_downloads_only_wanted_files()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        var save = swarm.SavePath("leecher");
        var first = swarm.NewEngine("leecher");
        await first.StartAsync(_bound, Ct);
        var handle = await first.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = save, StartPaused = true }, Ct);
        await first.SetFilePriorityAsync(handle.InfoHash, 1, FilePriority.Skip, Ct);
        await first.SetSpeedLimitsAsync(null, new SpeedLimits(50_000_000, 40_000_000), Ct);
        await first.SetSpeedLimitsAsync(handle.InfoHash, new SpeedLimits(30_000_000, null), Ct);
        await first.DisposeAsync();

        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);

        var restored = engine.GetAll().Single();
        restored.State.Should().Be(DownloadState.Paused);
        restored.Files.Select(f => f.Priority).Should().Equal(FilePriority.Normal, FilePriority.Skip);
        engine.Engine!.Settings.MaximumDownloadRate.Should().Be(50_000_000);
        engine.Engine.Settings.MaximumUploadRate.Should().Be(40_000_000);
        engine.Engine.Torrents.Single().Settings.MaximumDownloadRate.Should().Be(30_000_000);

        await engine.ResumeAsync(handle.InfoHash, Ct);
        var done = await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);

        done.TotalBytes.Should().Be(swarm.Files["file0.bin"].Length);
        (await File.ReadAllBytesAsync(Path.Combine(save, swarm.Name, "file0.bin"), Ct)).Should().Equal(swarm.Files["file0.bin"]);
        File.Exists(Path.Combine(save, swarm.Name, "file1.bin")).Should().BeFalse();
    }

    [Fact]
    public async Task Pausing_a_downloading_torrent_stops_it_and_drops_its_peers_then_resume_finishes_it()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct, fileSizes: [8 * 1024 * 1024, 8 * 1024 * 1024]);
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);
        // Throttle the seeder: its limiter is already ticking, while a fresh engine's download limit only applies after its first second.
        await swarm.SeederEngine.SetSpeedLimitsAsync(null, new SpeedLimits(null, 256 * 1024), Ct);
        var handle = await engine.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Downloading && s.Progress > 0, Ct);

        await engine.PauseAsync(handle.InfoHash, Ct);

        engine.GetAll().Single().State.Should().Be(DownloadState.Paused);
        var manager = engine.Engine!.Torrents.Single();
        manager.State.Should().Be(MonoTorrent.Client.TorrentState.Stopped);
        manager.OpenConnections.Should().Be(0);

        await swarm.SeederEngine.SetSpeedLimitsAsync(null, SpeedLimits.Unlimited, Ct);
        await engine.ResumeAsync(handle.InfoHash, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);
    }

    [Fact]
    public async Task Starting_again_rebinds_on_a_new_engine_and_keeps_the_torrents()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);
        var handle = await engine.AddAsync(
            new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher"), StartPaused = true }, Ct);
        var (oldAudit, oldEngine) = (engine.Audit, engine.Engine);

        await engine.StartAsync(_bound, Ct);

        engine.Audit.Should().NotBeSameAs(oldAudit);
        engine.Engine.Should().NotBeSameAs(oldEngine);
        engine.GetAll().Single().State.Should().Be(DownloadState.Paused);
        await engine.ResumeAsync(handle.InfoHash, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);
        swarm.SeederPeers.Should().OnlyContain(a => a.Equals(Swarm.Leecher));
        engine.Audit[ConnectionAudit.Http].Should().BePositive();
    }

    [Fact]
    public async Task Pause_all_survives_a_restart_and_resume_all_keeps_the_users_own_pause()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        var first = swarm.NewEngine("leecher");
        await first.StartAsync(_bound, Ct);
        var handle = await first.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        await first.PauseAllAsync(Ct);
        await first.DisposeAsync();

        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);
        engine.GetAll().Single().State.Should().Be(DownloadState.Paused);
        engine.Engine!.Torrents.Single().State.Should().Be(MonoTorrent.Client.TorrentState.Stopped);

        await engine.PauseAsync(handle.InfoHash, Ct);
        await engine.ResumeAllAsync(Ct);
        engine.GetAll().Single().State.Should().Be(DownloadState.Paused);
        engine.Engine.Torrents.Single().State.Should().Be(MonoTorrent.Client.TorrentState.Stopped);

        await engine.ResumeAsync(handle.InfoHash, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);
    }

    [Fact]
    public async Task A_damaged_saved_torrent_stops_the_start_with_a_message_naming_it()
    {
        var state = Path.Combine(_root, "state");
        Directory.CreateDirectory(state);
        var hex = new string('a', 40);
        await File.WriteAllTextAsync(
            Path.Combine(state, "torrents.json"), $$"""{"Torrents":[{"InfoHash":"{{hex}}","TorrentFile":"AQID","SavePath":"x"}]}""", Ct);
        await using var engine = new MonoTorrentEngine(new MonoTorrentEngineOptions { StateDirectory = state, EnableDht = false }, new FakeClock());

        (await FluentActions.Awaiting(() => engine.StartAsync(_bound, Ct)).Should().ThrowAsync<InvalidDataException>())
            .WithMessage($"*{hex}*");
        engine.Engine.Should().BeNull("a half-started engine would hide the torrents after the damaged one");
    }

    [Fact]
    public async Task Remove_deletes_the_data_only_when_asked()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);
        var handle = await engine.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);

        await swarm.SeederEngine.RemoveAsync(swarm.Hash, deleteData: false, Ct);
        await engine.RemoveAsync(handle.InfoHash, deleteData: true, Ct);

        swarm.SeederEngine.GetAll().Should().BeEmpty();
        engine.GetAll().Should().BeEmpty();
        File.Exists(Path.Combine(_root, "seeder", "downloads", swarm.Name, "file0.bin")).Should().BeTrue();
        File.Exists(Path.Combine(swarm.SavePath("leecher"), swarm.Name, "file0.bin")).Should().BeFalse();
    }

    [Fact]
    public async Task Seeding_stops_once_the_ratio_limit_is_met()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct, seedRatioLimit: 1.0);
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);

        var handle = await engine.AddAsync(new TorrentFile(swarm.Torrent), new AddOptions { SavePath = swarm.SavePath("leecher") }, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);
        var seeder = await Swarm.WaitForAsync(swarm.SeederEngine, swarm.Hash, s => s.State == DownloadState.Completed, Ct);

        seeder.Ratio.Should().BeGreaterThanOrEqualTo(1.0);
        swarm.SeederEngine.Engine!.Torrents.Single().State.Should().Be(MonoTorrent.Client.TorrentState.Stopped);
    }

    [Fact]
    public async Task Seeding_stops_once_the_time_limit_has_passed_on_the_clock()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        var clock = new FakeClock();
        await using var engine = swarm.NewEngine("seeder2", clock);
        await engine.StartAsync(new TorrentNetworkConfig(VpnMode.Interface, Swarm.Leecher, null), Ct);
        var seedRoot = Path.Combine(_root, "seeder", "downloads"); // already holds the data, so it seeds at once
        var handle = await engine.AddAsync(
            new TorrentFile(swarm.Torrent), new AddOptions { SavePath = seedRoot, SeedTimeLimit = TimeSpan.FromHours(2) }, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);
        await engine.TickAsync(Ct); // records the completion time

        clock.Advance(TimeSpan.FromHours(1));
        await engine.TickAsync(Ct);
        engine.GetAll().Single().State.Should().Be(DownloadState.Seeding);

        clock.Advance(TimeSpan.FromHours(1));
        await engine.TickAsync(Ct);
        engine.GetAll().Single().State.Should().Be(DownloadState.Completed);
        engine.Engine!.Torrents.Single().State.Should().Be(MonoTorrent.Client.TorrentState.Stopped);
    }

    [Fact]
    public async Task Raising_the_seeding_limits_after_they_were_met_seeds_again_until_the_new_ones_are_met()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        var clock = new FakeClock();
        await using var engine = swarm.NewEngine("seeder3", clock);
        await engine.StartAsync(new TorrentNetworkConfig(VpnMode.Interface, Swarm.Leecher, null), Ct);
        var seedRoot = Path.Combine(_root, "seeder", "downloads");
        var handle = await engine.AddAsync(
            new TorrentFile(swarm.Torrent), new AddOptions { SavePath = seedRoot, SeedTimeLimit = TimeSpan.FromHours(1) }, Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);
        await engine.TickAsync(Ct);
        clock.Advance(TimeSpan.FromHours(1));
        await engine.TickAsync(Ct);
        engine.GetAll().Single().State.Should().Be(DownloadState.Completed);

        await engine.SetSeedingLimitsAsync(handle.InfoHash, null, TimeSpan.FromHours(3), Ct);
        await Swarm.WaitForAsync(engine, handle.InfoHash, s => s.State == DownloadState.Seeding, Ct);

        clock.Advance(TimeSpan.FromHours(2));
        await engine.TickAsync(Ct);
        engine.GetAll().Single().State.Should().Be(DownloadState.Completed);
        engine.Engine!.Torrents.Single().State.Should().Be(MonoTorrent.Client.TorrentState.Stopped);
    }

    [Fact]
    public async Task Calls_before_start_and_bad_configs_are_refused()
    {
        await using var engine = new MonoTorrentEngine(new MonoTorrentEngineOptions { StateDirectory = _root }, new FakeClock());

        await FluentActions.Awaiting(() => engine.PauseAllAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => engine.StartAsync(new TorrentNetworkConfig(VpnMode.Interface, null, null), Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => engine.StartAsync(new TorrentNetworkConfig(VpnMode.Socks5, null, null), Ct))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_magnet_or_file_that_isnt_a_torrent_is_refused_as_invalid_data()
    {
        await using var swarm = await Swarm.StartAsync(_root, Ct);
        await using var engine = swarm.NewEngine("leecher");
        await engine.StartAsync(_bound, Ct);
        var opts = new AddOptions { SavePath = swarm.SavePath("leecher") };

        await FluentActions.Awaiting(() => engine.AddAsync(new MagnetLink("magnet:?dn=no-info-hash"), opts, Ct))
            .Should().ThrowAsync<InvalidDataException>();
        await FluentActions.Awaiting(() => engine.AddAsync(new TorrentFile("not bencoded"u8.ToArray()), opts, Ct))
            .Should().ThrowAsync<InvalidDataException>();
        engine.GetAll().Should().BeEmpty();
    }

    [Fact]
    public void The_windows_dht_listener_fix_reaches_the_socket()
    {
        var listener = new WindowsSafeDhtListener(new IPEndPoint(IPAddress.Loopback, 0));

#pragma warning disable xUnit1051 // the token overload is protected; the public Start takes none
        listener.Start();
#pragma warning restore xUnit1051

        listener.Patched.Should().BeTrue("MonoTorrent's private UdpListener.Client must still exist after an upgrade");
        listener.Stop();
    }

    private static List<TorrentEventKind> Snapshot(List<TorrentEventKind> events)
    {
        lock (events)
        {
            return [.. events];
        }
    }
}
