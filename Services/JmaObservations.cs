using System.Net;
using System.Text.Json;
using QuakeO.Models;

namespace QuakeO.Services;

// Wolfx supplies the event ID and peak. JMA's matching bulletin supplies the
// maximum observed shindo per seismic information area (not the hypocenter code).
internal static partial class JmaObservations
{
    // Keep the bulletin's area names even if the installed map predates a code change.
    private sealed class AreaBands : Dictionary<string, byte>
    {
        internal readonly Dictionary<string, string> Names = new(StringComparer.Ordinal);
        internal string? ForecastComment { get; init; }
        internal string? ForecastCodes { get; init; }
    }

    internal static string? AreaName(IReadOnlyDictionary<string, byte> bands, string code) =>
        (bands as AreaBands)?.Names.GetValueOrDefault(code);

    internal static string? ForecastComment(IReadOnlyDictionary<string, byte> bands) =>
        (bands as AreaBands)?.ForecastComment;

    internal static string? ForecastCodes(IReadOnlyDictionary<string, byte> bands) =>
        (bands as AreaBands)?.ForecastCodes;

    internal const string DirectoryUrl = "https://www.jma.go.jp/bosai/quake/data/";
    internal static HttpClient Http => Client.Value;
    private static readonly Lazy<HttpClient> Client = new(() => new HttpClient(new SocketsHttpHandler
    {
        Proxy = StationProxy.SystemProxy(),
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 8 * 1024 * 1024
    });

    internal static async Task<IReadOnlyDictionary<string, byte>?> LoadAsync(
        EarthquakeInformation info, CancellationToken token, HttpClient? client = null, string? indexedFile = null,
        bool liveDetail = false)
    {
        const string prefix = "JMA:INFO:";
        if (info.JmaObservationTitle is not { } title || !info.EventId.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var id = info.EventId[prefix.Length..];
        if (id.Length != 14 || !id.All(char.IsAsciiDigit))
            return null;

        client ??= Client.Value;
        if (!liveDetail || title != EarthquakeInformation.DetailTitle || indexedFile is not null)
            return await LoadJsonAsync(client, id, title, indexedFile, false, token).ConfigureAwait(false);

        // Give the normal two-request path a head start. The public XML feed
        // is independent of the website's index and can be ahead of it.
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(token);
        lookup.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var json = LoadJsonAsync(client, id, title, null, true, lookup.Token);
            var xml = LoadXmlAsync(client, id, info, lookup.Token);
            var first = await Task.WhenAny(json, xml).ConfigureAwait(false);
            if (first == xml && await xml.ConfigureAwait(false) is { } bands)
                return bands;
            return await json.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lookup.Cancel();
        }
    }

    private static async Task<IReadOnlyDictionary<string, byte>?> LoadJsonAsync(HttpClient client, string id,
        string title, string? indexedFile, bool live, CancellationToken token)
    {
        // The index, the actual report and its intensity block may become
        // available separately. Revalidate the index on live delivery.
        int[] delays = live ? [0, 1000, 2000, 3000, 5000, 8000, 13000, 20000, 30000, 30000] : [0, 1000, 3000];
        foreach (var delay in delays)
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            try
            {
                var file = indexedFile;
                if (file is null)
                {
                    using var index = await GetJsonAsync(client, "list.json", live, token).ConfigureAwait(false);
                    if (index.RootElement.ValueKind != JsonValueKind.Array)
                        continue;
                    // VXSE51 and the later detailed report share an ID, including during replay.
                    var item = index.RootElement.EnumerateArray().FirstOrDefault(entry =>
                        Text(entry, "eid") == id && MatchesTitle(Text(entry, "ttl"), title));
                    if (Text(item, "ift") == "取消")
                        return null;
                    file = Text(item, "json");
                    if (file is null)
                        continue;
                }
                if (!file.EndsWith(".json", StringComparison.Ordinal) ||
                    !file.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
                    return null;
                using var report = await GetJsonAsync(client, file, live, token).ConfigureAwait(false);
                var head = Field(report.RootElement, "Head");
                if (Text(head, "EventID") != id || Text(head, "InfoType") == "取消" ||
                    !MatchesTitle(Text(head, "Title"), title))
                    return null;
                var bands = ParseBody(Field(report.RootElement, "Body"), title == EarthquakeInformation.FlashTitle);
                if (bands is not null || !live)
                    return bands;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                if (indexedFile is not null)
                    throw;
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException
                or OperationCanceledException or NotSupportedException)
            {
                token.ThrowIfCancellationRequested();
                if (indexedFile is not null && delay == delays[^1])
                    throw;
            }
        }
        return null;
    }

    private static bool MatchesTitle(string? actual, string title) => actual == title ||
        (title == EarthquakeInformation.DetailTitle && actual == "震源・震度に関する情報");

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string file, bool live, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, DirectoryUrl + file);
        if (live)
            request.Headers.CacheControl = new() { NoCache = true };
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
    }

    internal static IReadOnlyDictionary<string, byte>? ParseBody(JsonElement body, bool flash)
    {
        var observation = Field(Field(body, "Intensity"), "Observation");
        var forecast = Field(Field(body, "Comments"), "ForecastComment");
        var forecastCodes = Field(forecast, "Code");
        var bands = new AreaBands
        {
            ForecastComment = Text(forecast, "Text"),
            ForecastCodes = forecastCodes.ValueKind == JsonValueKind.Array
                ? string.Join(" ", forecastCodes.EnumerateArray()) : Text(forecast, "Code")
        };
        foreach (var pref in Items(Field(observation, "Pref")))
        {
            foreach (var area in Items(Field(pref, "Area")))
            {
                var code = Text(area, "Code");
                AddBand(bands, code, Text(area, "Name"), Text(area, "MaxInt"), flash);
            }
        }
        return bands.Count > 0 ? bands : null;
    }

    private static void AddBand(AreaBands bands, string? code, string? name, string? intensity, bool flash)
    {
        var band = Shindo.GetBand(Shindo.Parse(intensity));
        if (code is not { Length: 3 } || !code.All(char.IsAsciiDigit) || band is not > 0 || (flash && band < 3))
            return;
        if (band > bands.GetValueOrDefault(code))
            bands[code] = (byte)band.Value;
        if (name?.Trim() is { Length: > 0 } label)
            bands.Names[code] = label;
    }

    private static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement element, string key)
    {
        var value = Field(element, key);
        return value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;
    }

    private static IEnumerable<JsonElement> Items(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
            yield return element;
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                yield return item;
    }
}
