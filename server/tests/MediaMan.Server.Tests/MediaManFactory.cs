using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using MediaMan.Auth;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Fakes;
using MediaMan.Library.Matching;
using MediaMan.Server.Hosting;
using MediaMan.Server.Scanning;
using MediaMan.Server.Torrents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MediaMan.Server.Tests;

/// <summary>A signed-in test user: an access token for a fresh session of a user holding exactly its role's permissions.</summary>
public sealed record TestUser(Guid UserId, Guid SessionId, string AccessToken);

/// <summary>Hosts the real server in-process with its data directory in a per-test temp folder.</summary>
public sealed class MediaManFactory(string environment = "Testing", IReadOnlyDictionary<string, string>? settings = null)
    : WebApplicationFactory<Program>
{
    public string DataDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"));

    /// <summary>Keeps the data directory on dispose, so a second factory can restart on the same database.</summary>
    public bool KeepDataDirectory { get; init; }

    /// <summary>Extra service registrations applied after the server's own, e.g. fakes for the scan pipeline.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }

    /// <summary>
    /// Creates the Superadmin (<see cref="SuperadminUsername"/>) when the host starts, so setup is complete and routes
    /// don't answer <c>423</c>. Off for tests of setup itself. The dev configuration seeds its own Superadmin.
    /// </summary>
    public bool CompleteSetup { get; init; } = true;

    public const string SuperadminUsername = "owner";
    public const string SuperadminPassword = "the owner's long password";

    /// <summary>Stands in for the real image downloader in every test, so no test fetches artwork over the network.</summary>
    public FakeImageDownloader Images { get; } = new();

    /// <summary>Stands in for the real file watcher, so tests raise changes instead of waiting for the OS.</summary>
    public FakeFileWatcher FileWatcher { get; } = new();

    /// <summary>Stand in for the torrent engine and its network, so no test opens a torrent socket or calls the leak-check service.</summary>
    public FakeTorrentEngine TorrentEngine { get; } = new();

    public FakeNetworkInterfaces NetworkInterfaces { get; } = new();

    public FakePublicIpProbe IpProbe { get; } = new();

    /// <summary>Stands in for the community definitions download, so imports read the fixture definitions.</summary>
    public FakeDefinitionSource Definitions { get; } = new();

    /// <summary>Stands in for every indexer site; serves nothing (404) until a test adds fixtures.</summary>
    public FakeIndexerHttp IndexerHttp { get; } = new();

    /// <summary>Runs <see cref="ScanScheduler"/> as a hosted service; off by default, so scans start only when a test asks.</summary>
    public bool RunScanScheduler { get; init; }

    /// <summary>
    /// Keeps the server's media probe (real ffprobe, or the dev configuration's choice). Off by default: the probe is
    /// removed, so scanning is unavailable unless a test registers a fake, and no test runs ffprobe or real TMDB by accident.
    /// </summary>
    public bool KeepMediaProbe { get; init; }

    /// <summary>
    /// A database with every migration applied, built once per test run. Each host whose data directory has no database
    /// starts from a copy, so the server's migrator finds nothing to do instead of migrating every test from scratch.
    /// Tests that bring their own database (upgrades, restarts) keep it and take the real migration path.
    /// </summary>
    private static readonly Lazy<byte[]> _migratedTemplate = new(() => Task.Run(async () =>
    {
        // Migrating with the hosts' protector builds the EF model they share now, once, instead of once more for the template.
        await using var db = TempDatabase.CreateEmpty();
        await using (var context = db.CreateContext(ProtectorFor(InstallKey.FromBytes(TempDatabase.TestKey).Derive(InstallKey.SecretsAtRest))))
        {
            await context.Database.MigrateAsync();
        }

        await using (var connection = db.OpenRawConnection())
        await using (var checkpoint = connection.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);"; // everything into the main file, so one file is the whole database
            await checkpoint.ExecuteNonQueryAsync();
        }

        TempDatabase.ClearPool(db.Path);
        return await File.ReadAllBytesAsync(db.Path);
    }).GetAwaiter().GetResult());

    private static readonly ConcurrentDictionary<string, ISecretProtector> _protectors = new();

    /// <summary>One protector per key: the EF model is built once per protector instance (seconds of CPU), so hosts on the same key share one.</summary>
    private static ISecretProtector ProtectorFor(byte[] key) => _protectors.GetOrAdd(Convert.ToHexString(key), _ => new AesGcmSecretProtector(key));

    /// <summary>
    /// Leaves the install key for the server to create, as on a real first run. Off by default: a fresh data directory
    /// gets the shared test key, so every host shares one secret protector and so one EF model.
    /// </summary>
    public bool CreateInstallKey { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var databasePath = Path.Combine(DataDirectory, MediaManOptions.DatabaseFileName);
        if (!File.Exists(databasePath))
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllBytes(databasePath, _migratedTemplate.Value);
            var keyPath = Path.Combine(DataDirectory, MediaManOptions.KeyFileName);
            if (!CreateInstallKey && !File.Exists(keyPath))
            {
                File.WriteAllBytes(keyPath, TempDatabase.TestKey);
            }
        }

        builder.UseEnvironment(environment);

        // Information logs every SQL command of every test to the console, which costs more than the tests; failures still log.
        builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        builder.UseSetting("MediaMan:DataDirectory", DataDirectory);
        builder.UseSetting("MediaMan:MediaDirectory", Path.Combine(DataDirectory, "media")); // "Create a folder for me" never reaches the real Videos folder
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<IStartupFilter, TestRemoteAddress>();
            s.AddSingleton<IImageDownloader>(Images);
            s.AddSingleton<IFileWatcher>(FileWatcher);
            s.AddSingleton<ITorrentEngine>(TorrentEngine);
            s.AddSingleton<INetworkInterfaces>(NetworkInterfaces);
            s.AddSingleton<IPublicIpProbe>(IpProbe);
            s.AddSingleton<IDefinitionSource>(Definitions);
            s.AddSingleton<IIndexerHttp>(IndexerHttp);

            // Tests drive the VPN gate with a FakeClock instead of the once-a-second worker.
            s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(VpnGateWorker)));
            if (!RunScanScheduler)
            {
                s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(ScanScheduler)));
            }

            if (!KeepMediaProbe)
            {
                s.RemoveAll<IMediaProbe>();
            }

            s.AddSingleton(sp => ProtectorFor(sp.GetRequiredService<InstallKey>().Derive(InstallKey.SecretsAtRest)));

            // Argon2id at its production cost makes every sign-in slow; tests only need it to work.
            s.AddSingleton(new PasswordHasher(new Argon2Parameters(MemoryKib: 1024, Iterations: 1, Parallelism: 1)));

            // Retry backoff is covered with zero delays in MediaMan.Library.Tests; here it would only make tests sleep.
            s.AddSingleton(new MatcherOptions { RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero] });
        });
        if (ConfigureServices is not null)
        {
            builder.ConfigureTestServices(ConfigureServices);
        }
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        if (CompleteSetup)
        {
            Task.Run(() => CreateSuperadminAsync(host.Services)).GetAwaiter().GetResult();
        }

        return host;
    }

    private static async Task CreateSuperadminAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
        if (!await db.Users.AnyAsync(u => u.IsSuperadmin))
        {
            await scope.ServiceProvider.GetRequiredService<AccountService>().CreateSuperadminAsync(SuperadminUsername, SuperadminPassword, CancellationToken.None);
        }
    }

    /// <summary>A client signed in as a user holding every permission (not the Superadmin).</summary>
    public async Task<HttpClient> CreateSignedInClientAsync(CancellationToken ct) =>
        CreateClient(await CreateUserAsync(ct, [.. Permissions.All]));

    /// <summary>A client sending <paramref name="user"/>'s access token.</summary>
    public HttpClient CreateClient(TestUser user)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", user.AccessToken);
        return client;
    }

    /// <summary>Creates a user (with its default profile) whose role holds exactly <paramref name="permissions"/>, and signs it in.</summary>
    public async Task<TestUser> CreateUserAsync(CancellationToken ct, params string[] permissions)
    {
        await using var scope = Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MediaManDbContext>();
        var clock = services.GetRequiredService<IClock>();
        var role = new Role { Id = Ids.New(clock), Name = "Role " + Guid.NewGuid().ToString("N"), Permissions = [.. permissions] };
        var username = "user-" + Guid.NewGuid().ToString("N");
        const string password = "a test user's password";
        var user = new User
        {
            Id = Ids.New(clock),
            Username = username,
            PasswordHash = services.GetRequiredService<PasswordHasher>().Hash(password),
            RoleId = role.Id,
            CreatedAt = clock.UtcNow,
        };
        db.Roles.Add(role);
        db.Users.Add(user);
        db.Profiles.Add(ProfileService.DefaultFor(user, clock));
        await db.SaveChangesAsync(ct);

        var tokens = (await services.GetRequiredService<SessionService>().SignInAsync(username, password, "Test", ct)).Tokens!;
        var claims = (await services.GetRequiredService<AccessTokens>().ValidateAsync(tokens.AccessToken))!;
        return new TestUser(claims.UserId, claims.SessionId, tokens.AccessToken);
    }

    /// <summary>
    /// The in-process server has no client address, so requests come from loopback unless they send
    /// <see cref="RemoteAddressHeader"/> (an IP, or <c>none</c> for no address). Exists only in tests.
    /// </summary>
    public const string RemoteAddressHeader = "X-Test-Remote-Address";

    private sealed class TestRemoteAddress : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                var value = http.Request.Headers[RemoteAddressHeader].ToString();
                http.Request.Headers.Remove(RemoteAddressHeader);
                http.Connection.RemoteIpAddress = value switch
                {
                    "" => IPAddress.Loopback,
                    "none" => null,
                    _ => IPAddress.Parse(value),
                };
                return nextMiddleware(http);
            });
            next(app);
        };
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        TempDatabase.ClearPool(Path.Combine(DataDirectory, MediaManOptions.DatabaseFileName)); // pooled connections keep the database file open
        if (!KeepDataDirectory && Directory.Exists(DataDirectory))
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
    }
}
