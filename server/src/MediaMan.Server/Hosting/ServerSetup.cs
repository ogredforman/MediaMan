using System.Security.Cryptography;
using System.Text.Json.Serialization;
using MediaMan.Auth;
using MediaMan.Core;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Indexers.Definitions;
using MediaMan.Indexers.Http;
using MediaMan.Indexers.Quality;
using MediaMan.Library.Housekeeping;
using MediaMan.Library.Images;
using MediaMan.Library.Importing;
using MediaMan.Library.Matching;
using MediaMan.Library.Scanning;
using MediaMan.Library.Watching;
using MediaMan.Metadata.Images;
using MediaMan.Metadata.Tmdb;
using MediaMan.Playback.Probing;
#if MEDIAMAN_DEV
using MediaMan.Server.Dev;
#endif
using MediaMan.Server.Downloads;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Events;
using MediaMan.Server.Releases;
using MediaMan.Server.Indexers;
using MediaMan.Server.LibraryApi;
using MediaMan.Server.PlaybackApi;
using MediaMan.Server.Scanning;
using MediaMan.Server.Settings;
using MediaMan.Server.Setup;
using MediaMan.Server.Torrents;
using MediaMan.Torrents;
using MediaMan.Torrents.Network;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Extensions.Logging;

namespace MediaMan.Server.Hosting;

/// <summary>DI and pipeline wiring for the server host.</summary>
public static class ServerSetup
{
    /// <summary>The ASP.NET Core Data Protection key ring, under the data directory.</summary>
    public const string DataProtectionKeysFolder = "data-protection-keys";

    public const string LogFileName = "mediaman.log";

    /// <summary>
    /// Every log entry at Information or above to <c>&lt;DataDirectory&gt;/logs/mediaman.log</c>, rolling at 10 MB and keeping
    /// 5 files, so an installed server has a log to report problems with (SPEC §9). Never logging secrets is up to the callers.
    /// </summary>
    private static SerilogLoggerProvider CreateFileLogger(string directory) =>
        new(new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(directory, LogFileName),
                formatProvider: System.Globalization.CultureInfo.InvariantCulture,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}",
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 5)
            .CreateLogger(), dispose: true);

    public static IServiceCollection AddMediaManServer(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var section = configuration.GetSection(MediaManOptions.SectionName);
        services.AddOptions<MediaManOptions>().Bind(section);
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<ILoggerProvider>(sp => CreateFileLogger(sp.GetRequiredService<IOptions<MediaManOptions>>().Value.LogDirectory));
        // Request logs carry the query string, and a signed URL's sig= stands in for a session token (SPEC §9: never log tokens).
        services.AddLogging(b => b.AddFilter<SerilogLoggerProvider>("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning));
#if !DEBUG
        // Every SQL statement at Information drowns the log of an installed server; failures still show.
        services.AddLogging(b => b.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning));
#endif
        services.AddSingleton<EventBroadcaster>();
        services.AddMediaManBinding();
        AddAccounts(services);

        services.AddDbContext<MediaManDbContext>((sp, builder) =>
        {
            var options = sp.GetRequiredService<IOptions<MediaManOptions>>().Value;
            Directory.CreateDirectory(options.DataDirectory);
            MediaManDb.Configure((DbContextOptionsBuilder<MediaManDbContext>)builder, options.DatabasePath);
        });

        services.ConfigureHttpJsonOptions(o => o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
        services.AddProblemDetails(o => o.CustomizeProblemDetails = Problems.Customize);
        services.AddCors();
        services.AddSingleton<SetupState>();
        services.AddScoped<SetupService>();
        services.AddScoped<LibraryQueries>();
        services.AddScoped<HomeQueries>();
        services.AddScoped<LibraryService>();
        services.AddScoped<VersionPreferenceService>();
        services.AddScoped<DownloadService>();
        services.AddScoped<DownloadImporter>();
        services.AddSingleton<DownloadImporter.Gate>();
        services.AddSingleton<DownloadPlayables>();
        services.AddSingleton<FileLinker>(HardLink.TryCreate);
        services.AddScoped<PlaybackService>();
        services.AddScoped<ProgressService>();
        services.AddScoped<WatchedService>();
        services.AddScoped<TrackChoiceService>();
        services.AddScoped<MetadataSettingsService>();
        services.AddScoped<VpnSettingsService>();
        services.AddScoped<IndexerDefinitionService>();
        services.AddScoped<IndexerService>();
        services.AddScoped<QualitySettings>();
        services.AddSingleton<ReleaseCache>();
        services.AddSingleton(IndexerCallOptions.Default);
        services.AddScoped<GetSearchService>();
        services.AddScoped<ReleaseDownloads>();
        services.AddSingleton<IndexerDefinitionCache>();
        services.AddSingleton<IDefinitionSource>(_ => new HttpDefinitionSource(new HttpClient { Timeout = TimeSpan.FromSeconds(60) }));
        services.AddSingleton<IIndexerHttp>(sp => new HttpIndexerHttp(flareSolverrUrl: async ct =>
        {
            await using var scope = sp.CreateAsyncScope();
            var value = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Settings.AsNoTracking()
                .Where(s => s.Key == IndexerService.FlareSolverrUrlKey).Select(s => s.Value).SingleOrDefaultAsync(ct);
            return Uri.TryCreate(value, UriKind.Absolute, out var url) ? url : null;
        }));
        AddMetadata(services);
        AddScanning(services);
        AddTorrents(services);

        // Hosted services start in registration order: the schema exists before anything seeds it.
        services.AddHostedService<DatabaseMigrator>();
        services.AddHostedService<MetadataSettingsLoader>();
        services.AddHostedService<VpnSettingsLoader>();
        AddDevConfiguration(services, section.Get<MediaManOptions>()?.Dev ?? new DevOptions(), environment);
        services.AddHostedService<ScanWorker>();
        services.AddHostedService<ScanScheduler>();
        services.AddHostedService<VpnGateWorker>();
        services.AddHostedService<DownloadEventRelay>();
        if (section.Get<MediaManOptions>()?.Server.StopWhenStdinCloses == true)
        {
            services.AddHostedService(sp => new StopOnStdinClose(
                Console.OpenStandardInput(),
                sp.GetRequiredService<IHostApplicationLifetime>(),
                sp.GetRequiredService<ILogger<StopOnStdinClose>>()));
        }

        return services;
    }

    /// <summary>
    /// The per-install key is created on first run, when the first context needs the secret protector (ADR 0008).
    /// One protector per process: the EF model is cached per protector instance.
    /// </summary>
    private static void AddAccounts(IServiceCollection services)
    {
        services.AddSingleton(sp => InstallKey.LoadOrCreate(sp.GetRequiredService<IOptions<MediaManOptions>>().Value.KeyPath));
        services.AddSingleton<ISecretProtector>(sp =>
        {
            var key = sp.GetRequiredService<InstallKey>().Derive(InstallKey.SecretsAtRest);
            try
            {
                return new AesGcmSecretProtector(key);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        });
        services.AddSingleton(sp =>
        {
            var key = sp.GetRequiredService<InstallKey>().Derive(InstallKey.AccessTokens);
            try
            {
                return new AccessTokens(key, sp.GetRequiredService<IClock>());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        });
        services.AddSingleton(sp =>
        {
            var key = sp.GetRequiredService<InstallKey>().Derive(InstallKey.ArtworkUrls);
            try
            {
                return new UrlSigner(key, sp.GetRequiredService<IClock>());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        });
        services.AddSingleton(PasswordHasher.Default);
        services.AddScoped<AccountService>();
        services.AddScoped<SessionService>();
        services.AddScoped<ProfileService>();

        // Bearer tokens are validated exactly as AccessTokens validates them, times included (IClock). No authority is
        // set, so nothing is fetched. PermissionEnforcement turns the result into 401s and 403s.
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        // AddAuthentication registers Data Protection, whose startup service writes a key ring even though MediaMan never
        // protects anything with it; keep that ring in the data directory, not the account-wide profile (SPEC §9 portability).
        services.AddOptions<KeyManagementOptions>().Configure<IOptions<MediaManOptions>, ILoggerFactory>((o, mm, logs) =>
            o.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(Path.Combine(mm.Value.DataDirectory, DataProtectionKeysFolder)), logs));
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<AccessTokens>((o, tokens) =>
        {
            o.TokenValidationParameters = tokens.ValidationParameters;
            o.MapInboundClaims = false;
        });
    }

    /// <summary>
    /// TMDB is the metadata provider (SPEC §8 metadata [M]), and its artwork is cached locally. Each owns one long-lived
    /// HttpClient that recycles pooled connections, and logs nothing, so neither the token nor the requests reach the
    /// logs (SPEC §9).
    /// </summary>
    private static void AddMetadata(IServiceCollection services)
    {
        services.AddSingleton<TmdbTokenOverride>();
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<MediaManOptions>>().Value;
            var tokenOverride = sp.GetRequiredService<TmdbTokenOverride>();
            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) })
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
            return new TmdbMetadataProvider(
                http,
                new TmdbOptions
                {
                    AccessToken = options.Metadata.Tmdb.AccessToken,
                    AccessTokenOverride = () => tokenOverride.Token,
                    Language = options.Metadata.Tmdb.Language,
                    CacheDirectory = Path.Combine(options.DataDirectory, "cache", "tmdb"),
                },
                sp.GetRequiredService<IClock>());
        });
        services.AddSingleton<IMetadataProvider>(sp => sp.GetRequiredService<TmdbMetadataProvider>());

        // Artwork comes from the URLs the provider gave; the cache lives next to the database (SPEC §9 data portability).
        services.AddSingleton(_ => new HttpImageDownloader(
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) }) { Timeout = TimeSpan.FromSeconds(30) }));
        services.AddSingleton<IImageDownloader>(sp => sp.GetRequiredService<HttpImageDownloader>());
        services.AddSingleton(sp => new ArtworkCacheOptions
        {
            Directory = Path.Combine(sp.GetRequiredService<IOptions<MediaManOptions>>().Value.DataDirectory, "cache", "artwork"),
        });
        services.AddScoped<ArtworkCache>();
    }

    /// <summary>The torrent engine runs only on the VPN path the gate allows (SPEC §7.8, ADR 0012).</summary>
    private static void AddTorrents(IServiceCollection services)
    {
        services.AddSingleton<ITorrentEngine>(sp => new MonoTorrentEngine(
            new MonoTorrentEngineOptions { StateDirectory = Path.Combine(sp.GetRequiredService<IOptions<MediaManOptions>>().Value.DataDirectory, "torrents") },
            sp.GetRequiredService<IClock>()));
        services.AddSingleton<INetworkInterfaces, SystemNetworkInterfaces>();

        services.AddSingleton<LeakCheckEndpoint>();
        services.AddSingleton<IPublicIpProbe>(sp => new HttpPublicIpProbe(() => sp.GetRequiredService<LeakCheckEndpoint>().Url));
        services.AddSingleton<VpnGate>();
    }

    /// <summary>
    /// The scan pipeline. The media probe runs ffprobe as a separate process from <c>MediaMan:Tools:FfprobePath</c>, else
    /// the bundled copy beside the server (SPEC §9 bundled tools, §10.1). The pipeline is built through factories, which DI's build-time validation skips, so a host without a
    /// probe or metadata provider still starts; <see cref="ScanCoordinator.IsAvailable"/> gates use.
    /// </summary>
    private static void AddScanning(IServiceCollection services)
    {
        services.AddSingleton(sp => new FfprobeMediaProbe(new FfprobeOptions
        {
            ExecutablePath = BundledTools.ResolveFfprobe(
                sp.GetRequiredService<IOptions<MediaManOptions>>().Value.Tools.FfprobePath,
                AppContext.BaseDirectory,
                File.Exists,
                OperatingSystem.IsWindows()),
        }));
        services.AddSingleton<IMediaProbe>(sp => sp.GetRequiredService<FfprobeMediaProbe>());
        services.AddSingleton(new MatcherOptions());
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<LibraryScanner>(sp));
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<LibraryMatcher>(sp));
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<MetadataImporter>(sp));
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<MatchFixer>(sp));
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<LibraryHousekeeper>(sp));
        services.AddSingleton<ScanCoordinator>();
        services.AddSingleton<IFileWatcher, FileSystemFileWatcher>();
    }

    /// <summary>
    /// The dev configuration (SPEC §8 setup [P]) is on in the Development environment when a dev media path is set.
    /// Release builds don't contain the fakes, so they refuse to start with it rather than silently ignore it.
    /// </summary>
    private static void AddDevConfiguration(IServiceCollection services, DevOptions dev, IHostEnvironment environment)
    {
        if (!environment.IsDevelopment() || string.IsNullOrWhiteSpace(dev.MediaPath))
        {
            return;
        }

#if MEDIAMAN_DEV
        services.AddMediaManDev(dev);
#else
        throw new InvalidOperationException(
            "The dev configuration needs a Debug build of the server. " +
            $"Build with -c Debug, or clear {MediaManOptions.SectionName}:Dev:MediaPath.");
#endif
    }

    /// <summary>Turns unhandled exceptions and bare error status codes into <c>Problem</c> responses.</summary>
    public static WebApplication UseMediaManErrors(this WebApplication app)
    {
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        return app;
    }

    /// <summary>
    /// Lets the configured UI origins (<see cref="MediaManOptions.AllowedOrigins"/>) call the API; runs before the
    /// setup gate and auth so preflights are answered and their <c>401</c>/<c>423</c> responses stay readable.
    /// </summary>
    public static WebApplication UseMediaManCors(this WebApplication app)
    {
        var origins = app.Services.GetRequiredService<IOptions<MediaManOptions>>().Value.AllowedOrigins
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Select(o => o.Trim().TrimEnd('/'))
            .ToArray();
        if (origins.Length == 0)
        {
            return app;
        }

        app.UseCors(policy => policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod());
        return app;
    }

    /// <summary>Reads the bearer token, then enforces each route's declared permission (SPEC §5, §9).</summary>
    public static WebApplication UseMediaManAuth(this WebApplication app)
    {
        app.UseAuthentication();
        app.UseMiddleware<PermissionEnforcement>();
        return app;
    }

    public static WebApplication MapMediaManEndpoints(this WebApplication app)
    {
        app.MapHealthEndpoints();
        app.MapSetupEndpoints();
        app.MapSettingsEndpoints();
        app.MapTorrentSettingsEndpoints();
        app.MapDownloadsEndpoints();
        app.MapIndexerEndpoints();
        app.MapAuthEndpoints();
        app.MapAccountEndpoints();
        app.MapProfileEndpoints();
        app.MapEventEndpoints();
        app.MapLibraryEndpoints();
        app.MapFolderEndpoints();
        app.MapHomeEndpoints();
        app.MapMatchEndpoints();
        app.MapCatalogEndpoints();
        app.MapGetEndpoints();
        app.MapQualityEndpoints();
        app.MapVersionPreferenceEndpoints();
        app.MapArtworkEndpoints();
        app.MapPlaybackEndpoints();
        app.MapWatchedEndpoints();
        return app;
    }
}
