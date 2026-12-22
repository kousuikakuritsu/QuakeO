using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using QuakeO.Models;

namespace QuakeO.Services;

internal sealed class JmaFlashHistory
{
    private readonly HashSet<string> _events = [];
    private readonly Queue<string> _order = new();

    internal bool Accept(EarthquakeInformation info)
    {
        if (info.Source != EarthquakeSource.Jma)
            return true;
        if (!_events.Add(info.EventId))
            return !info.IsJmaFlash;
        _order.Enqueue(info.EventId);
        if (_order.Count > 100)
            _events.Remove(_order.Dequeue());
        return true;
    }
}

internal sealed class JmaFlashFeed(HttpClient http)
{
    private EntityTagHeaderValue? _etag;
    private DateTimeOffset? _modified;
    private string? _lastFile;

    internal async Task RunAsync(Action<EarthquakeInformation> publish, Action<bool> setOffline, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var interval = 15;
                try
                {
                    var flash = await PollAsync(TimeProvider.System, token);
                    setOffline(false);
                    if (flash is not null)
                        publish(flash);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                    or OperationCanceledException or NotSupportedException)
                {
                    token.ThrowIfCancellationRequested();
                    setOffline(true);
                    interval = ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } ? 120 : 30;
                }
                await Task.Delay(TimeSpan.FromSeconds(interval), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task<EarthquakeInformation?> PollAsync(TimeProvider clock, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, JmaObservations.DirectoryUrl + "list.json");
        if (_etag is not null)
            request.Headers.IfNoneMatch.Add(_etag);
        request.Headers.IfModifiedSince = _modified;
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotModified)
            return null;
        response.EnsureSuccessStatusCode();
        using var index = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        if (index.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException(Strings.JmaInvalidCatalog);
        var candidate = SelectFlash(index.RootElement, clock.GetUtcNow());
        EarthquakeInformation? result = null;
        if (candidate is { } current && current.File != _lastFile)
        {
            var bands = await JmaObservations.LoadAsync(current.Info, token, http, current.File);
            // Keep the previous validators on transient failures so the next poll can retry.
            if (bands is null)
                return null;
            _lastFile = current.File;
            result = current.Info with { Observations = bands };
        }
        _etag = response.Headers.ETag;
        _modified = response.Content.Headers.LastModified;
        return result;
    }

    // JMA lists newest first. An intervening source report or cancellation
    // supersedes a flash even if Wolfx was disconnected at the time.
    internal static (EarthquakeInformation Info, string File)? SelectFlash(JsonElement index, DateTimeOffset now)
    {
        if (index.ValueKind != JsonValueKind.Array)
            return null;
        var seen = new HashSet<string>();
        foreach (var row in index.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                continue;
            string? Read(string key) => row.TryGetProperty(key, out var field) ? field.ToString() : null;
            var title = Read("ttl");
            if (title is not (EarthquakeInformation.FlashTitle or "震源に関する情報" or "震源・震度情報") ||
                Read("eid") is not { Length: 14 } id || !seen.Add(id) || title != EarthquakeInformation.FlashTitle ||
                Read("ift") == "取消" || Read("json") is not { } file ||
                !DateTimeOffset.TryParseExact(Read("ctt") + "+09:00", "yyyyMMddHHmmsszzz",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var issued) ||
                (now - issued).TotalSeconds is < 0 or > 120 ||
                !DateTimeOffset.TryParse(Read("at"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var detected))
                continue;
            return (new EarthquakeInformation($"JMA:INFO:{id}", title, "", "", "", Read("maxi"), null,
                double.NaN, double.NaN, detected.ToUniversalTime(), issued.ToUniversalTime(), EarthquakeSource.Jma,
                issued.ToUniversalTime()), file);
        }
        return null;
    }
}
