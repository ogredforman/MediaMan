using System.Net;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Fakes;

namespace MediaMan.Core.Tests.Fakes;

public sealed class FakeTorrentAndNetworkTests : IDisposable
{
    private const string Hex = "0123456789abcdef0123456789abcdef01234567";
    private static readonly MagnetLink _magnet = new($"magnet:?xt=urn:btih:{Hex.ToUpperInvariant()}&dn=Show.S01");
    private static readonly TorrentNetworkConfig _vpn = new(VpnMode.Interface, IPAddress.Parse("10.8.0.2"), null);

    private readonly string _root = Directory.CreateTempSubdirectory("mediaman-fakes-").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void GetAll_throws_the_set_failure()
    {
        var engine = new FakeTorrentEngine { GetAllFailure = new InvalidOperationException("down") };
        engine.Invoking(e => e.GetAll()).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Torrent_advances_then_completes_writing_only_wanted_files()
    {
        var engine = await StartedEngine();
        var hash = engine.Declare(_magnet, "Show.S01", [new("Show.S01/E01.mkv", 1000), new("Show.S01/setup.exe", 10)]);
        var events = new List<TorrentEvent>();
        engine.Changed += (_, e) => events.Add(e);

        var handle = await engine.AddAsync(_magnet, new AddOptions { SavePath = _root }, Ct);
        await engine.SetFilePriorityAsync(hash, 1, FilePriority.Skip, Ct);
        engine.Advance(hash, 40);

        handle.Should().Be(new TorrentHandle(InfoHash.Parse(Hex), "Show.S01"));
        var status = engine.GetAll().Single();
        status.State.Should().Be(DownloadState.Downloading);
        status.Progress.Should().BeApproximately(0.4, 1e-9);
        status.TotalBytes.Should().Be(1000);

        for (var i = 0; i < 6; i++)
        {
            engine.Advance(hash, 10);
        }

        engine.GetAll().Single().State.Should().Be(DownloadState.Seeding);
        events.Select(e => e.Kind).Should().HaveCount(7).And.EndWith(TorrentEventKind.Completed);
        new FileInfo(Path.Combine(_root, "Show.S01", "E01.mkv")).Length.Should().Be(1000);
        File.Exists(Path.Combine(_root, "Show.S01", "setup.exe")).Should().BeFalse();
        FluentActions.Invoking(() => engine.Advance(hash, 1)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task A_magnet_declared_with_metadata_later_reports_its_files_when_it_arrives()
    {
        var engine = await StartedEngine();
        var hash = engine.Declare(_magnet, "Show.S01", [new("Show.S01/E01.mkv", 1000)], metadataLater: true);
        var events = new List<TorrentEvent>();
        engine.Changed += (_, e) => events.Add(e);
        await engine.AddAsync(_magnet, new AddOptions { SavePath = _root }, Ct);
        var before = engine.GetAll().Single();
        before.State.Should().Be(DownloadState.FetchingMetadata);
        before.Files.Should().BeEmpty();

        engine.ArriveMetadata(hash);

        events.Should().ContainSingle().Which.Status.Files.Should().ContainSingle();
        engine.GetAll().Single().State.Should().Be(DownloadState.Downloading);
    }

    [Fact]
    public async Task Pause_and_resume_are_recorded_and_block_progress()
    {
        var engine = await StartedEngine();
        var hash = engine.Declare(_magnet, "Show.S01", [new("a.mkv", 1)]);
        await engine.AddAsync(_magnet, new AddOptions { SavePath = _root, StartPaused = true }, Ct);

        engine.GetAll().Single().State.Should().Be(DownloadState.Paused);
        FluentActions.Invoking(() => engine.Advance(hash, 10)).Should().Throw<InvalidOperationException>();

        await engine.ResumeAsync(hash, Ct);
        await engine.PauseAllAsync(Ct);
        await engine.ResumeAllAsync(Ct);
        await engine.PauseAsync(hash, Ct);

        engine.Calls.Should().Equal($"Resume {Hex}", "PauseAll", "ResumeAll", $"Pause {Hex}");
        engine.Started.Should().Equal(_vpn);
    }

    [Fact]
    public async Task Resume_all_keeps_a_torrent_the_user_paused_paused()
    {
        var engine = await StartedEngine();
        var user = engine.Declare(_magnet, "Show.S01", [new("a.mkv", 1)]);
        var other = new TorrentFile(new byte[] { 9 });
        var running = engine.Declare(other, "Movie", [new("Movie.mkv", 1)]);
        await engine.AddAsync(_magnet, new AddOptions { SavePath = _root }, Ct);
        await engine.AddAsync(other, new AddOptions { SavePath = _root }, Ct);
        await engine.PauseAsync(user, Ct);

        await engine.PauseAllAsync(Ct);
        engine.GetAll().Should().OnlyContain(s => s.State == DownloadState.Paused);
        await engine.ResumeAllAsync(Ct);

        engine.GetAll().Single(s => s.InfoHash == user).State.Should().Be(DownloadState.Paused);
        engine.GetAll().Single(s => s.InfoHash == running).State.Should().Be(DownloadState.Downloading);
    }

    [Fact]
    public async Task Speed_limits_are_recorded_globally_and_per_torrent()
    {
        var engine = await StartedEngine();
        var hash = engine.Declare(_magnet, "Show.S01", [new("a.mkv", 1)]);
        await engine.AddAsync(_magnet, new AddOptions { SavePath = _root }, Ct);

        await engine.SetSpeedLimitsAsync(null, new SpeedLimits(1000, null), Ct);
        await engine.SetSpeedLimitsAsync(hash, new SpeedLimits(null, 500), Ct);

        engine.GlobalLimits.Should().Be(new SpeedLimits(1000, null));
        engine.LimitsOf(hash).Should().Be(new SpeedLimits(null, 500));
        engine.GetAll().Single().Limits.Should().Be(new SpeedLimits(null, 500));
        await FluentActions.Awaiting(() => engine.SetSpeedLimitsAsync(InfoHash.Parse(new string('f', 40)), SpeedLimits.Unlimited, Ct))
            .Should().ThrowAsync<KeyNotFoundException>();
        FluentActions.Invoking(() => new SpeedLimits(0, null)).Should().Throw<ArgumentOutOfRangeException>("0 would mean unlimited to MonoTorrent");
    }

    [Fact]
    public async Task Seeding_limits_come_from_the_add_and_can_be_replaced()
    {
        var engine = await StartedEngine();
        var hash = engine.Declare(_magnet, "Show.S01", [new("a.mkv", 1)]);
        await engine.AddAsync(_magnet, new AddOptions { SavePath = _root, SeedRatioLimit = 2.0, SeedTimeLimit = TimeSpan.FromHours(1) }, Ct);
        engine.SeedingLimitsOf(hash).Should().Be((2.0, TimeSpan.FromHours(1)));

        await engine.SetSeedingLimitsAsync(hash, null, TimeSpan.FromHours(3), Ct);

        engine.SeedingLimitsOf(hash).Should().Be(((double?)null, TimeSpan.FromHours(3)));
        await FluentActions.Awaiting(() => engine.SetSeedingLimitsAsync(InfoHash.Parse(new string('f', 40)), null, null, Ct))
            .Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task Remove_with_data_deletes_the_written_files()
    {
        var engine = await StartedEngine();
        var source = new TorrentFile(new byte[] { 1, 2, 3 });
        var hash = engine.Declare(source, "Movie", [new("Movie.mkv", 5)]);
        await engine.AddAsync(source, new AddOptions { SavePath = _root }, Ct);
        engine.Complete(hash);

        await engine.RemoveAsync(hash, deleteData: true, Ct);

        engine.GetAll().Should().BeEmpty();
        File.Exists(Path.Combine(_root, "Movie.mkv")).Should().BeFalse();

        var unfinished = engine.Declare(_magnet, "Show.S01", [new("Show.S01/E01.mkv", 5)]);
        await engine.AddAsync(_magnet, new AddOptions { SavePath = _root }, Ct);
        engine.Advance(unfinished, 50);
        await engine.RemoveAsync(unfinished, deleteData: true, Ct);
        engine.GetAll().Should().BeEmpty();
    }

    [Fact]
    public async Task Engine_refuses_work_before_start_and_undeclared_sources()
    {
        var engine = new FakeTorrentEngine();
        await FluentActions.Awaiting(() => engine.AddAsync(_magnet, new AddOptions { SavePath = _root }, Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        await engine.StartAsync(_vpn, Ct);
        await FluentActions.Awaiting(() => engine.AddAsync(_magnet, new AddOptions { SavePath = _root }, Ct))
            .Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public void Adapters_can_be_added_changed_taken_down_and_removed()
    {
        var adapters = new FakeNetworkInterfaces().Set("wg0", "WireGuard", "10.8.0.2").Set("eth0", "Ethernet", "192.168.1.5");

        adapters.SetAddresses("wg0", IPAddress.Parse("10.8.0.3"));
        adapters.Get("wg0")!.Addresses.Should().Equal(IPAddress.Parse("10.8.0.3"));

        adapters.SetUp("wg0", false);
        adapters.Get("wg0").Should().BeNull();
        adapters.List().Should().HaveCount(2);

        adapters.Remove("wg0");
        adapters.List().Select(a => a.Id).Should().Equal("eth0");
    }

    [Fact]
    public async Task Probe_returns_settable_ips_per_route_and_failures()
    {
        var probe = new FakePublicIpProbe();
        (await probe.GetViaTorrentPathAsync(_vpn, Ct)).Should().NotBe(await probe.GetViaDefaultRouteAsync(Ct));

        probe.TorrentPathIp = probe.DefaultRouteIp;
        (await probe.GetViaTorrentPathAsync(_vpn, Ct)).Should().Be(await probe.GetViaDefaultRouteAsync(Ct));

        probe.TorrentPathFailure = new HttpRequestException("unreachable");
        await FluentActions.Awaiting(() => probe.GetViaTorrentPathAsync(_vpn, Ct)).Should().ThrowAsync<HttpRequestException>();
        probe.TorrentPathConfigs.Should().HaveCount(3);
    }

    private static async Task<FakeTorrentEngine> StartedEngine()
    {
        var engine = new FakeTorrentEngine();
        await engine.StartAsync(_vpn, Ct);
        return engine;
    }
}
