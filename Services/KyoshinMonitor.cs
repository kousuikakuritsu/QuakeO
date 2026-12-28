using System.Globalization;
using System.Net;
using System.Text.Json;

namespace QuakeO.Services;

internal readonly record struct KyoshinStation(double Latitude, double Longitude);

// Published arrays are immutable for the lifetime of the frame, including while
// Avalonia's compositor is still drawing the previous frame.
internal sealed record KyoshinFrame(DateTimeOffset Time, KyoshinStation[] Stations, byte[] Levels)
{
    internal const byte Missing = byte.MaxValue;
    // A quiet virtual station has a valid zero reading, not weak motion or missing data.
    internal const byte SimulatedQuiet = 0;
    internal bool IsStale(DateTimeOffset now) => (now - Time).TotalSeconds is > 10 or < 0;
}

// Yahoo! JAPAN weather / NIED 強震モニタ. Protocol reference:
// https://github.com/Lipomoea/kanameishi/blob/14422114c3f84f20b6118e75db3d1a1395a8c2f2/src/components/components/NiedNet.vue
internal sealed class KyoshinMonitor(HttpClient http, double[][] reference)
{
    private static readonly string[] Nodes =
    [
        "https://weather-kyoshin.east.edge.storage-yahoo.jp",
        "https://weather-kyoshin.west.edge.storage-yahoo.jp"
    ];
    private static readonly TimeSpan JapanOffset = TimeSpan.FromHours(9);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record SiteList(string SiteConfigId, double[][] Items);
    private sealed record Data(DateTimeOffset DataTime, string SiteConfigId, string Intensity);
    private sealed record Response(Data RealTimeData);
    private sealed record ReferenceList(double[][] Coordinates);
    private int _node = Random.Shared.Next(Nodes.Length);
    private string? _config;
    private KyoshinStation[] _stations = [];
    private long[] _lastSeen = [];
    private KyoshinFrame? _previous;

    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        UseProxy = true,
        Proxy = StationProxy.SystemProxy(),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        MaxResponseContentBufferSize = 512 * 1024,
        Timeout = TimeSpan.FromSeconds(5)
    };

    internal static double[][] LoadReference()
    {
        try
        {
            var file = Path.Combine(AppContext.BaseDirectory, "Data", "NiedSites.json");
            return JsonSerializer.Deserialize<ReferenceList>(File.ReadAllBytes(file), Json)?.Coordinates ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The network list remains usable at its original 0.1 degree precision.
            return [];
        }
    }

    private static bool Valid(double[]? p) => p is [>= -90 and <= 90, >= -180 and <= 180];

    private KyoshinStation[] Resolve(double[][] items)
    {
        // NIED's coordinates are ordered by network and site code. Yahoo skips
        // some sites, so only advance on a matching rounded coordinate pair.
        var stations = new KyoshinStation[items.Length];
        var next = 0;
        for (var i = 0; i < items.Length; i++)
        {
            var p = items[i];
            if (!Valid(p))
                throw new InvalidDataException(Strings.StationCoordinates);
            for (var j = next; j < Math.Min(next + 10, reference.Length); j++)
            {
                var candidate = reference[j];
                if (!Valid(candidate) ||
                    Math.Round(candidate[0], 1, MidpointRounding.AwayFromZero) != p[0] ||
                    Math.Round(candidate[1], 1, MidpointRounding.AwayFromZero) != p[1])
                    continue;
                p = candidate;
                next = j + 1;
                break;
            }
            stations[i] = new KyoshinStation(p[0], p[1]);
        }
        return stations;
    }

    internal async Task<KyoshinFrame> FetchAsync(DateTimeOffset target, CancellationToken token)
    {
        var node = Nodes[_node];
        var path = target.ToOffset(JapanOffset).ToString("yyyyMMdd/yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var bytes = await http.GetByteArrayAsync($"{node}/RealTimeData/{path}.json", token);
        var data = JsonSerializer.Deserialize<Response>(bytes, Json)?.RealTimeData;
        if (data is null || data.DataTime.Offset != JapanOffset || data.DataTime != target ||
            string.IsNullOrWhiteSpace(data.SiteConfigId) || string.IsNullOrEmpty(data.Intensity) ||
            data.Intensity.Length > 10000 || (_previous is not null && target <= _previous.Time))
            throw new InvalidDataException(Strings.StationTime);
        foreach (var code in data.Intensity)
            if (code is < 'c' or > 'x')
                throw new InvalidDataException(Strings.StationCode);

        if (_config != data.SiteConfigId || _stations.Length != data.Intensity.Length)
        {
            var listBytes = await http.GetByteArrayAsync(
                $"{node}/SiteList/sitelist.json?time={target.ToUnixTimeMilliseconds()}", token);
            var list = JsonSerializer.Deserialize<SiteList>(listBytes, Json);
            if (list?.SiteConfigId != data.SiteConfigId || list.Items?.Length != data.Intensity.Length)
                throw new InvalidDataException(Strings.StationMismatch);
            _stations = Resolve(list.Items);
            _config = list.SiteConfigId;
            _lastSeen = new long[_stations.Length];
            _previous = null;
        }

        var levels = new byte[_stations.Length];
        var second = target.ToUnixTimeSeconds();
        for (var i = 0; i < levels.Length; i++)
        {
            var code = data.Intensity[i];
            if (code != 'c')
            {
                levels[i] = (byte)(code - 'd');
                _lastSeen[i] = second;
            }
            else if (_previous is not null && second - _lastSeen[i] <= 4)
                levels[i] = _previous.Levels[i];
            else
                levels[i] = KyoshinFrame.Missing;
        }
        return _previous = new KyoshinFrame(data.DataTime, _stations, levels);
    }

    internal async Task RunAsync(Action<KyoshinFrame> publish, Action<string> error, CancellationToken token)
    {
        // Poll on whole JST seconds with one in-flight request. Skip missed frames
        // instead of replaying a backlog after a slow proxy or network outage.
        var lagMs = 1200;
        var failures = 0;
        long last = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var second = (now - lagMs) / 1000;
                if (second <= last)
                {
                    await Task.Delay((int)Math.Clamp((last + 1) * 1000 + lagMs - now, 1, 1000), token);
                    continue;
                }
                last = second;
                try
                {
                    var frame = await FetchAsync(DateTimeOffset.FromUnixTimeSeconds(second), token);
                    if (!frame.IsStale(DateTimeOffset.UtcNow))
                        publish(frame);
                    failures = 0;
                    lagMs = Math.Max(1200, lagMs - 5);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                    or JsonException or OperationCanceledException or NotSupportedException)
                {
                    token.ThrowIfCancellationRequested();
                    _node = 1 - _node;
                    lagMs = Math.Min(3000, lagMs + 200);
                    error(ex is HttpRequestException { StatusCode: { } status }
                        ? $"HTTP {(int)status}" : ex is OperationCanceledException ? Strings.ConnectionTimeout : ex.Message);
                    var retrySeconds = ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                        ? 60 : Math.Min(30, 1 << Math.Min(failures++, 5));
                    await Task.Delay(TimeSpan.FromSeconds(retrySeconds), token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
