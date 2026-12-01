using System.IO.Compression;
using MediaMan.Core.Modules;

namespace MediaMan.Indexers.Definitions;

/// <summary>
/// Fetches Cardigann definitions over HTTP (SPEC §10.3 <see cref="IDefinitionSource"/>): a zip of <c>*.yml</c> files (the
/// community package) or a single YAML file. Downloads and archives are untrusted, so size and entry count are capped.
/// </summary>
public sealed class HttpDefinitionSource(HttpClient http) : IDefinitionSource
{
    /// <summary>The community package Prowlarr publishes (Cardigann v11 definitions, one flat zip); closes SPEC §13.</summary>
    public static readonly Uri DefaultUrl = new("https://indexers.prowlarr.com/master/11/package.zip");

    public const long MaxDownloadBytes = 20 * 1024 * 1024;
    public const long MaxUnpackedBytes = 50 * 1024 * 1024;
    public const int MaxEntries = 2000;

    public async Task<IReadOnlyList<DefinitionFile>> FetchAsync(Uri source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsAbsoluteUri || (source.Scheme != Uri.UriSchemeHttps && source.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("Definitions are fetched only over http or https.", nameof(source));
        }

        var body = await DownloadAsync(source, ct);
        if (body.Length >= 4 && body[0] == 'P' && body[1] == 'K')
        {
            return Unzip(source, body);
        }

        var key = Path.GetFileNameWithoutExtension(source.AbsolutePath);
        // Through a StreamReader, as the zip path, so a leading UTF-8 BOM is dropped.
        using var reader = new StreamReader(new MemoryStream(body));
        return [new DefinitionFile(key, null, await reader.ReadToEndAsync(ct), source)];
    }

    private async Task<byte[]> DownloadAsync(Uri source, CancellationToken ct)
    {
        using var response = await http.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxDownloadBytes)
        {
            throw TooLarge();
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxDownloadBytes)
            {
                throw TooLarge();
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static List<DefinitionFile> Unzip(Uri source, byte[] body)
    {
        using var zip = new ZipArchive(new MemoryStream(body), ZipArchiveMode.Read);
        if (zip.Entries.Count > MaxEntries)
        {
            throw new HttpRequestException($"The definitions archive has more than {MaxEntries} files.");
        }

        var files = new List<DefinitionFile>();
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            // Only top-level YAML files: the package is flat, and a nested path could carry a misleading key.
            if (entry.FullName.Contains('/') || entry.FullName.Contains('\\')
                || !entry.Name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var reader = new StreamReader(entry.Open());
            // Count what is actually read, not the header's claimed length, so a lying header can't get past the cap.
            var text = ReadCapped(reader, MaxUnpackedBytes - total);
            total += text.Length;
            // The package URL, not a per-file one: that's what an update fetches again.
            files.Add(new DefinitionFile(Path.GetFileNameWithoutExtension(entry.Name), null, text, source));
        }

        return files;
    }

    private static string ReadCapped(StreamReader reader, long remaining)
    {
        var buffer = new char[8192];
        var text = new System.Text.StringBuilder();
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (text.Length + read > remaining)
            {
                throw new HttpRequestException($"The definitions archive unpacks to more than {MaxUnpackedBytes / (1024 * 1024)} MB.");
            }

            text.Append(buffer, 0, read);
        }

        return text.ToString();
    }

    private static HttpRequestException TooLarge() =>
        new($"The definitions download is larger than {MaxDownloadBytes / (1024 * 1024)} MB.");
}
