using System.Net;

namespace MediaMan.Indexers.Http;

/// <summary>Recognises a Cloudflare challenge page, so a blocked search says so instead of "answered with HTTP 403".</summary>
public static class CloudflareChallenge
{
    private static readonly string[] _markers = ["Just a moment...", "challenge-form", "cf-chl", "Attention Required! | Cloudflare"];

    public static bool IsChallenge(HttpStatusCode status, string body) =>
        status is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests
        && _markers.Any(m => body.Contains(m, StringComparison.OrdinalIgnoreCase));

    public static string Message(string name) =>
        $"{name} is behind a Cloudflare challenge. Turn on FlareSolverr for this indexer (or, if it's on, check that FlareSolverr is running), then test again.";
}
