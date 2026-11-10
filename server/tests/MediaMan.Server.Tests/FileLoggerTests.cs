using MediaMan.Fakes;
using MediaMan.Server.Hosting;
using Microsoft.Extensions.Logging;

namespace MediaMan.Server.Tests;

/// <summary>The server's rolling log in its data directory (SPEC §9).</summary>
public sealed class FileLoggerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"), "logs");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void An_entry_is_written_with_time_level_category_and_exception()
    {
        using (var provider = new FileLoggerProvider(_directory, new FakeClock(), 1024 * 1024, 5))
        {
            Write(provider.CreateLogger("MediaMan.Test"), LogLevel.Error, "Import of Dune failed", new InvalidOperationException("boom"));
        }

        var text = File.ReadAllText(Path.Combine(_directory, FileLoggerProvider.FileName));
        text.Should().StartWith("2026-01-01T00:00:00.000Z [Error] MediaMan.Test: Import of Dune failed");
        text.Should().Contain("System.InvalidOperationException: boom");
    }

    [Fact]
    public void The_log_can_be_read_while_the_server_has_it_open()
    {
        using var provider = new FileLoggerProvider(_directory, new FakeClock(), 1024 * 1024, 5);
        var logger = provider.CreateLogger("MediaMan.Test");
        Write(logger, LogLevel.Information, "first");

        using var reader = new StreamReader(new FileStream(
            Path.Combine(_directory, FileLoggerProvider.FileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        Write(logger, LogLevel.Information, "second");

        reader.ReadToEnd().Should().Contain("first").And.Contain("second");
    }

    [Fact]
    public void A_full_log_rolls_over_and_only_the_newest_files_are_kept()
    {
        using (var provider = new FileLoggerProvider(_directory, new FakeClock(), maxBytes: 10, maxFiles: 3))
        {
            var logger = provider.CreateLogger("C");
            for (var i = 1; i <= 5; i++)
            {
                Write(logger, LogLevel.Warning, $"entry {i}");
            }
        }

        Directory.GetFiles(_directory).Select(Path.GetFileName).Should()
            .BeEquivalentTo("mediaman.log", "mediaman.1.log", "mediaman.2.log");
        File.ReadAllText(Path.Combine(_directory, "mediaman.log")).Should().Contain("entry 5");
        File.ReadAllText(Path.Combine(_directory, "mediaman.1.log")).Should().Contain("entry 4");
        File.ReadAllText(Path.Combine(_directory, "mediaman.2.log")).Should().Contain("entry 3");
    }

    [Fact]
    public async Task The_server_logs_to_its_data_directory_without_signed_url_tokens()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new MediaManFactory(settings: new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Information" });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health?sid=1&exp=2&sig=secret-signature", UriKind.Relative), ct);

        var path = Path.Combine(factory.DataDirectory, "logs", FileLoggerProvider.FileName);
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        var text = await reader.ReadToEndAsync(ct);
        text.Should().Contain("[Information]");
        text.Should().NotContain("secret-signature");
    }

    private static void Write(ILogger logger, LogLevel level, string message, Exception? exception = null) =>
        logger.Log(level, default, message, exception, (m, _) => m);
}
