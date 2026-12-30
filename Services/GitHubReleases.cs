using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace QuakeO.Services;

internal sealed record ReleaseInfo(Version Version, UpdatePackage? Package);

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

    internal static HttpClient Http => Client.Value;

    // GitHub's latest endpoint excludes drafts and prereleases. Also reject
    // non-release tags instead of turning e.g. v2.0.0-rc1 into a stable build.
    internal static async Task<ReleaseInfo?> GetLatestAsync(CancellationToken token, HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd($"QuakeO/{Current.ToString(3)}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await (client ?? Http).SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
            return null;

        var text = tag.GetString()!.Trim();
        var number = text.StartsWith('v') || text.StartsWith('V') ? text[1..] : text;
        if (!Version.TryParse(number, out var version) || version.ToString() != number)
            return null;

        var name = PackageName(version, OperatingSystem.IsWindows(), OperatingSystem.IsLinux(),
            RuntimeInformation.ProcessArchitecture);
        return new ReleaseInfo(version, name is null ? null : FindPackage(root, version, text, name));
    }

    internal static string? PackageName(Version version, bool windows, bool linux, Architecture architecture) =>
        (windows, linux, architecture) switch
        {
            (true, _, Architecture.X64) => $"QuakeO-{version}-win-x64.zip",
            (true, _, Architecture.Arm64) => $"QuakeO-{version}-win-arm64.zip",
            (_, true, Architecture.X64) => $"quakeo_{version}_amd64.deb",
            (_, true, Architecture.Arm64) => $"quakeo_{version}_arm64.deb",
            _ => null
        };

    private static UpdatePackage? FindPackage(JsonElement root, Version version, string tag, string name)
    {
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;
        var url = new Uri($"{ProjectPage}/releases/download/{tag}/{name}");
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || Text(asset, "name") != name ||
                Text(asset, "state") != "uploaded" || Text(asset, "browser_download_url") != url.AbsoluteUri ||
                !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var bytes) || bytes is <= 0 or > 512 * 1024 * 1024 ||
                Text(asset, "digest") is not { Length: 71 } digest ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit))
                continue;
            return new UpdatePackage(version, name, url, bytes, digest[7..]);
        }
        return null;

        static string? Text(JsonElement asset, string key) =>
            asset.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
    }
}
