using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MediaMan.Auth;
using MediaMan.Server.LibraryApi;
using MediaMan.Server.Tests.Conformance;
using Microsoft.Extensions.DependencyInjection;

namespace MediaMan.Server.Tests;

/// <summary><c>GET /folders</c>, the library folder picker's server-side browser (SPEC §7.1, §11).</summary>
public sealed class FolderApiTests : IDisposable
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"));

    public FolderApiTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "movies"));
        Directory.CreateDirectory(Path.Combine(_root, "Anime"));
        Directory.CreateDirectory(Path.Combine(_root, "Shows", "Season 01"));
        var hidden = Directory.CreateDirectory(Path.Combine(_root, ".hidden"));
        hidden.Attributes |= FileAttributes.Hidden;
        File.WriteAllText(Path.Combine(_root, "a file.mkv"), "placeholder");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Uri FoldersUri(string? path) =>
        new(path is null ? "/folders" : $"/folders?path={Uri.EscapeDataString(path)}", UriKind.Relative);

    [Fact]
    public async Task Lists_subfolders_sorted_by_name_without_files_or_hidden_folders()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);

        using var response = await client.GetAsync(FoldersUri(_root + Path.DirectorySeparatorChar), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        var listing = await response.Content.ReadFromJsonAsync<FolderListing>(_json, Ct);
        listing!.Path.Should().Be(_root);
        listing.Parent.Should().Be(Path.GetDirectoryName(_root));
        listing.Folders.Should().Equal(
            new FolderEntry("Anime", Path.Combine(_root, "Anime")),
            new FolderEntry("movies", Path.Combine(_root, "movies")),
            new FolderEntry("Shows", Path.Combine(_root, "Shows")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Without_a_path_lists_the_places_to_start_from(string? path)
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);

        using var response = await client.GetAsync(FoldersUri(path), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        var listing = await response.Content.ReadFromJsonAsync<FolderListing>(_json, Ct);
        listing!.Path.Should().BeNull();
        listing.Parent.Should().BeNull();
        listing.Folders.Should().Contain(f => f.Path == Path.GetPathRoot(_root) || f.Path == "/");
        listing.Folders.Should().OnlyContain(f => Path.IsPathFullyQualified(f.Path) && Directory.Exists(f.Path));
    }

    [Fact]
    public async Task A_root_has_no_parent()
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);

        var listing = await client.GetFromJsonAsync<FolderListing>(FoldersUri(Path.GetPathRoot(_root)), _json, Ct);

        listing!.Path.Should().Be(Path.GetPathRoot(_root));
        listing.Parent.Should().BeNull();
    }

    [Theory]
    [InlineData("relative/folder", HttpStatusCode.BadRequest, "folders.invalid")]
    [InlineData("missing", HttpStatusCode.NotFound, "folders.not_found")]
    public async Task Refuses_a_relative_or_missing_folder(string path, HttpStatusCode status, string code)
    {
        await using var factory = new MediaManFactory();
        using var client = await factory.CreateSignedInClientAsync(Ct);
        var requested = path == "missing" ? Path.Combine(_root, "missing") : path;

        using var response = await client.GetAsync(FoldersUri(requested), Ct);

        response.StatusCode.Should().Be(status);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        body.RootElement.GetProperty("code").GetString().Should().Be(code);
    }

    [Fact]
    public async Task Answers_without_a_token_before_setup_only()
    {
        await using var factory = new MediaManFactory { CompleteSetup = false };
        using var client = factory.CreateClient();

        using (var before = await client.GetAsync(FoldersUri(_root), Ct))
        {
            before.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AccountService>().CreateSuperadminAsync("owner", "a long owner password", Ct);
        }

        using var after = await client.GetAsync(FoldersUri(_root), Ct);
        after.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
