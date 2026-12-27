using System.Net;
using System.Text.Json;

namespace QuakeO.Services;

internal static class GitHubReleases
{
    private const string Repository = "kousuikakuritsu/QuakeO";
    public static readonly Uri ProjectPage = new($"https://github.com/{Repository}");
    public static readonly Uri LatestPage = new($"{ProjectPage}/releases/latest");
    public static readonly Version Current = typeof(GitHubReleases).Assembly.GetName().Version!;
    public static string CurrentLabel => $"v{Current.ToString(3)}";

    private static readonly Lazy<HttpClient> Client = new(() => new HttpClient(new SocketsHttpHandler
    {
        Proxy = StationProxy.SystemProxy(),
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 1024 * 1024
    });

    // GitHub's latest endpoint excludes drafts and prereleases. Also reject
    // non-release tags instead of turning e.g. v2.0.0-rc1 into a stable build.
    internal static async Task<Version?> GetLatestAsync(CancellationToken token, HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd($"QuakeO/{Current.ToString(3)}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await (client ?? Client.Value).SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
            return null;

        var text = tag.GetString()!.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
            text = text[1..];
        return Version.TryParse(text, out var version) ? version : null;
    }
}
