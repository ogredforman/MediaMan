using MediaMan.Core.Domain;

namespace MediaMan.Metadata.Tmdb;

/// <summary>How <see cref="TmdbMetadataProvider"/> reaches TMDB (SPEC §8 metadata [M]).</summary>
public sealed class TmdbOptions
{
    /// <summary>
    /// The read-access token shipped with MediaMan. Anything in a distributed build can be extracted, so it is
    /// committed like Kodi's and Jellyfin's; it is still a secret for logging purposes (SPEC §9) and never goes in a URL.
    /// </summary>
    public const string ShippedAccessToken =
        "eyJhbGciOiJIUzI1NiJ9.eyJhdWQiOiJmMmJmYmRlYjY0MTQ5Y2JhYmUwMTg4ZDYxOTg4YzExMSIsIm5iZiI6MTc5MTM1ODczMi44NTYsInN1YiI6IjZhYzVmNzBjZDY5Yzk3YjllMzJmNTJjYyIsInNjb3BlcyI6WyJhcGlfcmVhZCJdLCJ2ZXJzaW9uIjoxfQ.zo_kuO9h2iEvKpJHkeLa_zSBsXf6-ZkKsPcnrs6duno";

    /// <summary>A TMDB v4 read-access token that overrides the shipped one; empty uses <see cref="ShippedAccessToken"/>.</summary>
    public string? AccessToken { get; init; }

    /// <summary>
    /// Read on every request: a token set at runtime (Settings → Metadata) that wins over <see cref="AccessToken"/>.
    /// Null or blank falls through.
    /// </summary>
    public Func<string?>? AccessTokenOverride { get; init; }

    public string EffectiveAccessToken =>
        AccessTokenOverride?.Invoke() is { } runtime && !string.IsNullOrWhiteSpace(runtime) ? runtime.Trim()
        : string.IsNullOrWhiteSpace(AccessToken) ? ShippedAccessToken
        : AccessToken.Trim();

    public Uri BaseUrl { get; init; } = new("https://api.themoviedb.org/3/");

    /// <summary>Prefix for TMDB image paths, before the size (SPEC §9 footprint).</summary>
    public const string ImageBaseUrl = "https://image.tmdb.org/t/p/";

    /// <summary>
    /// The TMDB size each artwork type is fetched at: big enough for a 4K screen's card or hero, a fraction of <c>original</c>.
    /// Logos stay <c>original</c>, since many are SVG and a sized one is a PNG.
    /// </summary>
    public static string ImageSize(ArtworkType type) => type switch
    {
        ArtworkType.Poster => "w780",
        ArtworkType.Backdrop => "w1280",
        ArtworkType.Still => "w300",
        _ => "original",
    };

    /// <summary>The URL prefix artwork cached before PLAN 3.5.18 has, fetched at <c>original</c>.</summary>
    public const string OriginalImageBaseUrl = ImageBaseUrl + "original/";

    /// <summary>The prefix each resized artwork type now has, for refetching artwork cached at <c>original</c>.</summary>
    public static IReadOnlyDictionary<ArtworkType, string> ResizedImageBaseUrls { get; } =
        new[] { ArtworkType.Poster, ArtworkType.Backdrop, ArtworkType.Still }
            .ToDictionary(t => t, t => ImageBaseUrl + ImageSize(t) + "/");

    /// <summary>Language for names, overviews and artwork, as a TMDB language tag.</summary>
    public string Language { get; init; } = "en-US";

    /// <summary>Where responses are cached, one file per request. Kept under the data directory.</summary>
    public required string CacheDirectory { get; init; }

    public TimeSpan CacheLifetime { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Waits between retries of a rate-limited (429) request when TMDB sends no <c>Retry-After</c>.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    /// <summary>Upper bound on a <c>Retry-After</c> wait, so a hostile or broken header can't stall a scan.</summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromSeconds(30);
}
