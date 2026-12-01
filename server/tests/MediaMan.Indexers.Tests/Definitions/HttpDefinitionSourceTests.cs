using System.IO.Compression;
using System.Net;
using System.Text;
using MediaMan.Indexers.Definitions;

namespace MediaMan.Indexers.Tests.Definitions;

/// <summary>The real definition download, over a stub HTTP handler (no network).</summary>
public class HttpDefinitionSourceTests
{
    private static readonly Uri _package = new("https://defs.test/master/11/package.zip");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_zip_yields_its_top_level_yml_files_keyed_by_name()
    {
        var zip = Zip(("alpha.yml", "id: alpha"), ("beta.YML", "id: beta"), ("README.md", "skip"), ("nested/gamma.yml", "id: gamma"));

        var files = await Source(zip).FetchAsync(_package, Ct);

        files.Select(f => (f.Key, f.Yaml)).Should().BeEquivalentTo([("alpha", "id: alpha"), ("beta", "id: beta")]);
        files.Should().AllSatisfy(f => f.SourceUrl.Should().Be(_package));
    }

    [Fact]
    public async Task A_single_yaml_file_is_one_definition()
    {
        var url = new Uri("https://defs.test/one/sitename.yml");

        var files = await Source(Encoding.UTF8.GetBytes("id: sitename")).FetchAsync(url, Ct);

        files.Should().ContainSingle().Which.Should().Be(new Core.Modules.DefinitionFile("sitename", null, "id: sitename", url));
    }

    [Fact]
    public async Task A_single_yaml_file_drops_a_leading_byte_order_mark()
    {
        var body = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("id: sitename")).ToArray();

        var files = await Source(body).FetchAsync(new Uri("https://defs.test/one/sitename.yml"), Ct);

        files.Single().Yaml.Should().Be("id: sitename");
    }

    [Fact]
    public async Task An_archive_that_unpacks_too_large_or_a_failed_download_throws()
    {
        // Compresses to a few KB but unpacks past the cap.
        var bomb = Zip(("huge.yml", new string('a', (int)HttpDefinitionSource.MaxUnpackedBytes + 1)));
        await FluentActions.Awaiting(() => Source(bomb).FetchAsync(_package, Ct)).Should().ThrowAsync<HttpRequestException>();

        await FluentActions.Awaiting(() => Source([], HttpStatusCode.NotFound).FetchAsync(_package, Ct)).Should().ThrowAsync<HttpRequestException>();
        await FluentActions.Awaiting(() => Source([]).FetchAsync(new Uri("file:///defs.zip"), Ct)).Should().ThrowAsync<ArgumentException>();
    }

    private static HttpDefinitionSource Source(byte[] body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(new HttpClient(new Stub(body, status)));

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        return buffer.ToArray();
    }

    private sealed class Stub(byte[] body, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
    }
}
