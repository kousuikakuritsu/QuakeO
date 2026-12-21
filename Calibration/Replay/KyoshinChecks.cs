using System.Globalization;
using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Media.Imaging;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;
using QuakeO.Services;
using SkiaSharp;

internal static class KyoshinChecks
{
    public static async Task RunAsync(bool live)
    {
        var reference = KyoshinMonitor.LoadReference();
        if (reference.Length < 1700)
            throw new InvalidDataException("Missing NIED coordinates.");
        if (live)
        {
            using var http = KyoshinMonitor.CreateClient();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var monitor = new KyoshinMonitor(http, reference);
            var frames = 0;
            await monitor.RunAsync(frame =>
            {
                var matched = frame.Stations.Count(s => s.Latitude != Math.Round(s.Latitude, 1) ||
                    s.Longitude != Math.Round(s.Longitude, 1));
                Console.WriteLine($"{frame.Time:O} {frame.Stations.Length} stations, {matched} sub-grid, " +
                                  $"{frame.Levels.Count(x => x is > 0 and < KyoshinFrame.Missing)} visible, {(DateTimeOffset.UtcNow - frame.Time).TotalSeconds:F2}s old");
                if (++frames == 3)
                    stop.Cancel();
            }, Console.WriteLine, stop.Token);
            if (frames != 3)
                throw new InvalidDataException("Did not receive three fresh frames.");
            return;
        }

        CheckSettings();
        using var handler = new FakeFeed();
        using var client = new HttpClient(handler);
        var feed = new KyoshinMonitor(client, reference);
        var start = new DateTimeOffset(2026, 1, 1, 15, 0, 0, TimeSpan.Zero);
        Task<KyoshinFrame> Read(int seconds) => feed.FetchAsync(start.AddSeconds(seconds), default);
        var first = await Read(0);
        if (handler.LastPath != "/RealTimeData/20260102/20260102000000.json" ||
            first.Stations[0] != new KyoshinStation(35.2974, 136.7505) ||
            first.Stations[1] != new KyoshinStation(33, 133) ||
            first.Levels[0] != 20 || first.Levels[1] != 0 || !first.IsStale(start.AddSeconds(11)))
            throw new InvalidDataException("Wrong date, coordinates, levels or expiry.");
        handler.Levels = "ct";
        var next = await Read(4);
        if (next.Levels[0] != 20 || next.Levels[1] != 16 || (await Read(5)).Levels[0] != KyoshinFrame.Missing ||
            !ReferenceEquals(first.Stations, next.Stations) || first.Levels[1] != 0 || handler.Lists != 1)
            throw new InvalidDataException("Wrong missing-data hold or cached site index.");
        handler.Config = "B";
        handler.Levels = "cc";
        if ((await Read(6)).Levels[1] != KyoshinFrame.Missing || handler.Lists != 2)
            throw new InvalidDataException("Site change reused old station values.");
        await MustReject(6);
        handler.Levels = "abc";
        await MustReject(7);
        handler.Levels = "ttt";
        await MustReject(8);
        handler.Levels = "st";
        handler.Skew = 1;
        await MustReject(9);
        handler.Skew = 0;
        handler.FailOnce = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var recovered = false;
        await feed.RunAsync(_ =>
        {
            recovered = true;
            timeout.Cancel();
        }, _ => { }, timeout.Token);
        if (!recovered || handler.FailedHost == handler.LastHost)
            throw new InvalidDataException("Backup station node not used.");
        CheckRendering();
        CheckCamera(reference);
        Console.WriteLine("Verified Kyoshin settings, rollover, site revisions, codes, stale data, failover and rendering.");

        async Task MustReject(int second)
        {
            try { await Read(second); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException($"Accepted bad station frame at {second}.");
        }
    }

    private static void CheckSettings()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "config.toml");
        try
        {
            if (!AppSettings.Load(folder.FullName).KyoshinMonitorEnabled)
                throw new InvalidDataException("Station layer not on by default.");
            foreach (var (name, style) in new[] { ("mix", StationStyle.Mix), ("NIED", StationStyle.Nied),
                         ("srev", StationStyle.Srev), ("unknown", StationStyle.Mix) })
            {
                File.WriteAllText(path, $"[kyoshin_monitor]\nstyle = '{name}'");
                if (AppSettings.Load(folder.FullName).KyoshinStyle != style)
                    throw new InvalidDataException($"Incorrect station style for {name}.");
            }
            foreach (var enabled in new[] { "true", "false" })
            {
                foreach (var replay in new[] { "true", "false" })
                {
                    File.WriteAllText(path, $"[kyoshin_monitor]\nenabled = {enabled}\n[wolfx]\nreplay = {replay}");
                    if (AppSettings.Load(folder.FullName).KyoshinMonitorEnabled != (enabled == "true" && replay == "false"))
                        throw new InvalidDataException("Incorrect station switch or replay override.");
                }
            }
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
    }

    private static void CheckRendering()
    {
        AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
        CheckPalette(StationStyle.Mix, 0x66006cdc, 0, 0);
        CheckPalette(StationStyle.Nied, 0xff006cdc, 0xff0003cf, 0xffcfcfcf);
        CheckPalette(StationStyle.Srev, 0x66ffffff, 0, 0);
    }

    private static void CheckPalette(StationStyle style, uint weak, uint zero, uint missing)
    {
        var layer = new KyoshinLayer(style);
        var site = new KyoshinStation(35, 139);
        layer.Update(new KyoshinFrame(DateTimeOffset.UnixEpoch,
            [site, site, new(35, 139.25), new(35, 138.75), new(35, 138.875)], [20, 3, 3, 0, KyoshinFrame.Missing]));
        using var target = new RenderTargetBitmap(new PixelSize(160, 100));
        using (var context = target.CreateDrawingContext())
            layer.Draw(context, target.Size, (139d + 180) / 360, MapCanvas.GetWorldPixelY(35, 1), 65536);
        using var output = new MemoryStream();
        target.Save(output, PngBitmapEncoderOptions.Default);
        using var image = SKBitmap.Decode(output.ToArray());
        var actual = image.GetPixel(125, 50);
        var expected = new SKColor(weak);
        // Premultiplied alpha round trips can shift a channel by one.
        if (image.GetPixel(80, 50) != new SKColor(189, 0, 0) ||
            actual.Alpha != expected.Alpha || Math.Abs(actual.Red - expected.Red) > 1 ||
            Math.Abs(actual.Green - expected.Green) > 1 || Math.Abs(actual.Blue - expected.Blue) > 1 ||
            image.GetPixel(34, 50) != new SKColor(zero) || image.GetPixel(57, 50) != new SKColor(missing))
            throw new InvalidDataException($"Wrong {style} palette or order: {actual}.");
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    private static void CheckCamera(double[][] reference)
    {
        var folder = Directory.CreateTempSubdirectory();
        var config = Path.Combine(folder.FullName, "config.toml");
        AppSettings settings;
        try
        {
            var data = Path.Combine(AppContext.BaseDirectory, "Data");
            var cache = Path.Combine(AppContext.BaseDirectory, "KyoshinTestTiles");
            File.WriteAllText(config, $"""
                [map]
                geojson_directory = '{data}'
                tile_cache_directory = '{cache}'
                center_latitude = 36
                center_longitude = 138
                zoom = 18
                """);
            settings = AppSettings.Load(folder.FullName);
        }
        finally
        {
            File.Delete(config);
            folder.Delete();
        }
        using var map = new MapCanvas(settings) { EventClock = new FixedClock() };
        var sites = reference.Select(p => new KyoshinStation(p[0], p[1])).ToArray();
        var levels = new byte[sites.Length];
        levels[0] = 20;
        map.SetKyoshinFrame(new KyoshinFrame(DateTimeOffset.UnixEpoch, sites, levels));
        using var target = new RenderTargetBitmap(new PixelSize(1000, 620));
        map.Measure(target.Size);
        map.Arrange(new Rect(target.Size));
        void Draw()
        {
            using var context = target.CreateDrawingContext();
            map.Render(context);
        }
        Point CheckPoint(bool visible)
        {
            Draw();
            using var stream = new MemoryStream();
            target.Save(stream, PngBitmapEncoderOptions.Default);
            using var image = SKBitmap.Decode(stream.ToArray());
            var point = map.WorldToScreen(sites[0].Longitude, sites[0].Latitude);
            if ((image.GetPixel((int)point.X, (int)point.Y) == new SKColor(189, 0, 0)) != visible)
                throw new InvalidDataException($"Station drifted at {point}.");
            return point;
        }
        var initial = CheckPoint(true);
        map.SetEarthquake(new Earthquake("test", 4, 30, 35.7, 139, DateTimeOffset.UnixEpoch, ""));
        if (CheckPoint(true) == initial)
            throw new InvalidDataException("Station camera test did not change viewpoint.");
        map.SetKyoshinFrame(null);
        CheckPoint(false);
    }

    private sealed class FakeFeed : HttpMessageHandler
    {
        public string Levels = "xd";
        public string Config = "A";
        public string? LastPath, LastHost, FailedHost;
        public int Lists, Skew;
        public bool FailOnce;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            LastHost = uri.Host;
            if (FailOnce)
            {
                FailOnce = false;
                FailedHost = LastHost;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            string json;
            if (uri.AbsolutePath == "/SiteList/sitelist.json")
            {
                Lists++;
                json = JsonSerializer.Serialize(new { siteConfigId = Config, items = new double[][] { [35.3, 136.8], [33, 133] } });
            }
            else
            {
                LastPath = uri.AbsolutePath;
                var stamp = DateTimeOffset.ParseExact(Path.GetFileNameWithoutExtension(LastPath) + "+09:00",
                    "yyyyMMddHHmmsszzz", CultureInfo.InvariantCulture);
                json = JsonSerializer.Serialize(new
                {
                    realTimeData = new { dataTime = stamp.AddSeconds(Skew), siteConfigId = Config, intensity = Levels }
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
