using MediaMan.Server.Hosting;

namespace MediaMan.Server.Tests;

/// <summary>The server's rolling log in its data directory (SPEC §9). Rolling itself is Serilog's file sink.</summary>
public sealed class FileLoggerTests
{
    [Fact]
    public async Task The_server_logs_to_its_data_directory_without_signed_url_tokens()
    {
        var text = await LogAfterHealthCheck("Information");

        text.Should().Contain("[INF]");
        text.Should().NotContain("secret-signature");
    }

    [Fact]
    public async Task Debug_entries_never_reach_the_file_even_when_the_config_lowers_the_level()
    {
        var text = await LogAfterHealthCheck("Debug");

        text.Should().Contain("[INF]");
        text.Should().NotContain("[DBG]");
    }

    private static async Task<string> LogAfterHealthCheck(string defaultLevel)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new MediaManFactory(settings: new Dictionary<string, string> { ["Logging:LogLevel:Default"] = defaultLevel });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health?sid=1&exp=2&sig=secret-signature", UriKind.Relative), ct);

        var path = Path.Combine(factory.DataDirectory, "logs", ServerSetup.LogFileName);
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return await reader.ReadToEndAsync(ct);
    }
}
