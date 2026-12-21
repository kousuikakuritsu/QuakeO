using System.Net;
using System.Text.Json;
using QuakeO.Models;

namespace QuakeO.Services;

// Wolfx supplies the event ID and peak. JMA's matching bulletin supplies the
// maximum observed shindo per seismic information area (not the hypocenter code).
internal static class JmaObservations
{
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
        EarthquakeInformation info, CancellationToken token, HttpClient? client = null, string? indexedFile = null)
    {
        const string prefix = "JMA:INFO:";
        if (info.JmaObservationTitle is not { } title || !info.EventId.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var id = info.EventId[prefix.Length..];
        if (id.Length != 14 || !id.All(char.IsAsciiDigit))
            return null;

        // The index and the bulletin may reach different CDN nodes at different times.
        client ??= Client.Value;
        int[] delays = [0, 1000, 3000];
        foreach (var delay in delays)
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            try
            {
                var file = indexedFile;
                if (file is null)
                {
                    using var index = JsonDocument.Parse(await client.GetByteArrayAsync(
                        DirectoryUrl + "list.json", token).ConfigureAwait(false));
                    if (index.RootElement.ValueKind != JsonValueKind.Array)
                        return null;
                    // VXSE51 and the later detailed report share an ID, including during replay.
                    var item = index.RootElement.EnumerateArray().FirstOrDefault(entry =>
                        Text(entry, "eid") == id && Text(entry, "ttl") == title);
                    if (Text(item, "ift") == "取消")
                        return null;
                    file = Text(item, "json");
                    if (file is null)
                        continue;
                }
                if (!file.EndsWith(".json", StringComparison.Ordinal) ||
                    !file.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
                    return null;
                using var report = JsonDocument.Parse(await client.GetByteArrayAsync(
                    DirectoryUrl + file, token).ConfigureAwait(false));
                var head = Field(report.RootElement, "Head");
                if (Text(head, "EventID") != id || Text(head, "InfoType") == "取消" ||
                    Text(head, "Title") != title)
                    return null;
                return ParseBody(Field(report.RootElement, "Body"), info.IsJmaFlash);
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

    internal static IReadOnlyDictionary<string, byte>? ParseBody(JsonElement body, bool flash)
    {
        var observation = Field(Field(body, "Intensity"), "Observation");
        var bands = new Dictionary<string, byte>(StringComparer.Ordinal);
        foreach (var pref in Items(Field(observation, "Pref")))
        {
            foreach (var area in Items(Field(pref, "Area")))
            {
                var code = Text(area, "Code");
                var band = Shindo.GetBand(Shindo.Parse(Text(area, "MaxInt")));
                if (code is { Length: 3 } && band is > 0 && (!flash || band >= 3) &&
                    band > bands.GetValueOrDefault(code))
                    bands[code] = (byte)band.Value;
            }
        }
        return bands.Count > 0 ? bands : null;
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
