using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;
using QuakeO.Services;
using QuakeO.Views;
using SkiaSharp;

internal static class JmaAreaChecks
{
    private const string Id = "20261221155403";
    private const string Body = """
        {"Intensity":{"Observation":{"Pref":[
          {"Area":[{"Code":"340","MaxInt":"5-"},{"Code":"341","MaxInt":"5+"},{"Code":"342","MaxInt":"6-"}]},
          {"Area":{"Code":"330","MaxInt":"6+"}},
          {"Area":[{"Code":"331","MaxInt":"7"},{"Code":"332","MaxInt":"不明"},{"Code":"340","MaxInt":"1"}]}
        ]}}}
        """;

    public static async Task RunAsync(string? liveId, bool liveFlash)
    {
        await CheckFlashFeed();
        if (liveFlash)
        {
            var live = await new JmaFlashFeed(JmaObservations.Http).PollAsync(TimeProvider.System, default);
            Console.WriteLine($"JMA live index checked. Active flash: {live?.EventId ?? "none"}");
        }
        var info = new EarthquakeInformation("JMA:INFO:" + (liveId ?? Id), "震源・震度情報", "千葉県東方沖",
            "4.3", "20km", "3", null, 35.8, 140.9, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            EarthquakeSource.Jma);
        using var http = new HttpClient(new FakeJma());
        var flash = ParseFlash(liveId ?? Id);
        var bands = await JmaObservations.LoadAsync(liveFlash ? flash : info, default, liveId is null ? http : null)
            ?? throw new InvalidDataException("No JMA areas found.");
        var folder = Directory.CreateTempSubdirectory();
        var config = Path.Combine(folder.FullName, "config.toml");
        AppSettings settings;
        try
        {
            File.WriteAllText(config, $"""
                [map]
                geojson_directory = '{Path.Combine(AppContext.BaseDirectory, "Data")}'
                tile_cache_directory = '{Path.Combine(AppContext.BaseDirectory, "KyoshinTestTiles")}'
                earthquake_zoom = 30.0
                """);
            settings = AppSettings.Load(folder.FullName);
            if (!settings.JmaFlashEnabled)
                throw new InvalidDataException("Direct JMA feed not enabled by default.");
            File.WriteAllText(config, "[wolfx]\nreplay = true\n[jma_flash]\nenabled = true");
            if (AppSettings.Load(folder.FullName).JmaFlashEnabled)
                throw new InvalidDataException("Live JMA feed was enabled during replay.");
        }
        finally
        {
            File.Delete(config);
            folder.Delete();
        }
        var regions = GeoJsonLoader.LoadSeismicRegions(settings.IntensityRegionsGeoJsonPath);
        var joined = regions.Where(r => bands.ContainsKey(r.Code)).ToArray();
        Console.WriteLine($"Matched {joined.Length}/{bands.Count} areas: " +
            string.Join(", ", joined.Take(10).Select(r => $"{r.Name}={bands[r.Code]}")));
        if (joined.Length != bands.Count)
            throw new InvalidDataException("Unmatched seismic areas.");
        if (liveId is not null)
            return;

        var flashBands = await JmaObservations.LoadAsync(flash, default, http);
        if (flashBands is not { Count: 1 } || flashBands["340"] != 3)
            throw new InvalidDataException("Flash used detail areas or included a low intensity.");

        using var mismatched = new HttpClient(new FakeJma("20261221155404"));
        if (bands.Count != 5 || bands["340"] != 5 || bands["341"] != 6 || bands["342"] != 7 ||
            bands["330"] != 8 || bands["331"] != 9 ||
            await JmaObservations.LoadAsync(info with { Title = "震源に関する情報" }, default, http) is not null ||
            await JmaObservations.LoadAsync(info, default, mismatched) is not null)
            throw new InvalidDataException("Incorrect title, event ID or observed shindo.");

        using var snapshot = JsonDocument.Parse($$$"""
            {"No1":{"EventID":"{{{Id}}}","Title":"震源・震度情報","time":"2026/12/21 15:54:00",
            "latitude":"35.8","longitude":"140.9","Body":{{{Body}}} }}
            """);
        EarthquakeInformation? replay = null;
        var wolfx = new WolfxEewClient("ws://localhost", false, 300, false, new ReplayClock(true),
            _ => { }, item => replay = item, _ => { }, _ => { });
        wolfx.ProcessEarthquakeInformation(snapshot.RootElement, false);
        if (replay?.Observations?["341"] != 6)
            throw new InvalidDataException("Lost embedded observation during replay.");

        var layer = new IntensityRegionLayer(regions, settings);
        var quake = new Earthquake("test", 7, 20, 35.6, 139.7, DateTimeOffset.UtcNow, "");
        layer.SetEarthquakes([quake]);
        var prediction = layer.MergedBands.ToArray();
        layer.SetEarthquakes([quake], bands);
        if (!layer.MergedBands.SequenceEqual(regions.Select(r => bands.GetValueOrDefault(r.Code)).ToArray()))
            throw new InvalidDataException("Forecast contaminated observations.");
        layer.SetEarthquakes([quake]);
        if (!layer.MergedBands.SequenceEqual(prediction))
            throw new InvalidDataException("Forecast not restored.");

        CheckMap(settings, info, bands, flash, flashBands);
        Console.WriteLine("Verified JMA flash focus, detail handoff, upper/lower bands, replay and forecast restoration.");
    }

    private sealed class FlashTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-21T06:55:50Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task CheckFlashFeed()
    {
        using var http = new HttpClient(new FakeJma(direct: true));
        var feed = new JmaFlashFeed(http);
        var clock = new FlashTime();
        var info = await feed.PollAsync(clock, default);
        if (info is not { IsJmaFlash: true, Observations.Count: 1 } || info.Observations["340"] != 3 ||
            info.PublishedAtUtc != clock.GetUtcNow().AddSeconds(-3) ||
            info.OriginTimeUtc != clock.GetUtcNow().AddSeconds(-110) ||
            await feed.PollAsync(clock, default) is not null)
            throw new InvalidDataException("Direct flash time, area or deduplication failed.");
        var gate = new JmaFlashHistory();
        var wolfx = ParseFlash(Id);
        if (!gate.Accept(info) || gate.Accept(wolfx) || !gate.Accept(wolfx with { Title = "震源・震度情報" }) ||
            gate.Accept(info))
            throw new InvalidDataException("Duplicate flash or missing detail.");
        using var old = JsonDocument.Parse(FakeJma.FlashList);
        using var superseded = JsonDocument.Parse(FakeJma.FlashList.Insert(1,
            """{"eid":"20261221155403","ttl":"震源・震度情報"},"""));
        if (JmaFlashFeed.SelectFlash(old.RootElement, clock.GetUtcNow().AddMinutes(4)) is not null ||
            JmaFlashFeed.SelectFlash(superseded.RootElement, clock.GetUtcNow()) is not null)
            throw new InvalidDataException("Stale flash accepted.");
        Console.WriteLine("Verified direct JMA polling, JST, deduplication and superseded flashes.");
    }

    private static EarthquakeInformation ParseFlash(string id)
    {
        using var snapshot = JsonDocument.Parse($$"""
            {"No1":{"EventID":"{{id}}","Title":"震度速報","time":"2026/12/21 15:54",
                    "ReportTime":"2026/12/21 15:55","shindo":"3","latitude":"","longitude":""} }
            """);
        EarthquakeInformation? flash = null;
        var client = new WolfxEewClient("ws://localhost", false, 300, false, new ReplayClock(true),
            _ => { }, value => flash = value, _ => { }, _ => { });
        client.ProcessEarthquakeInformation(snapshot.RootElement, false);
        if (flash is not { IsJmaFlash: true } || double.IsFinite(flash.Latitude))
            throw new InvalidDataException("Coordinate-free flash rejected or given a false epicenter.");
        var first = flash;
        using var update = JsonDocument.Parse($$"""
            {"No1":{"EventID":"{{id}}","Title":"震源・震度情報","time":"2026/12/21 15:54",
                    "latitude":"35.8","longitude":"140.9"},
             "No2":{{snapshot.RootElement.GetProperty("No1").GetRawText()}} }
            """);
        client.ProcessEarthquakeInformation(update.RootElement, false);
        if (flash.IsJmaFlash || flash.EventId != first.EventId)
            throw new InvalidDataException("Detail did not replace the flash.");
        flash = null;
        client.ProcessEarthquakeInformation(update.RootElement, false);
        if (flash is not null)
            throw new InvalidDataException("Repeated the bulletin when both stages remained in the list.");
        return first;
    }

    private static void CheckMap(AppSettings settings, EarthquakeInformation info,
        IReadOnlyDictionary<string, byte> bands, EarthquakeInformation flash,
        IReadOnlyDictionary<string, byte> flashBands)
    {
        AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
        using var map = new MapCanvas(settings);
        using var target = new RenderTargetBitmap(new PixelSize(1366, 768));
        map.Measure(target.Size);
        map.Arrange(new Rect(target.Size));
        var card = new EarthquakeCard();
        var host = new Window { Content = card };
        map.TransitionToEarthquakeInformation(flash, 0);
        if (!map.ShowObservations(flash, flashBands) || map.FlashAreas != "千葉県北東部")
            throw new InvalidDataException("Missing flash focus.");
        card.ShowInformation(settings, flash, map.FlashAreas, flashBands.Values.Max());
        using (var context = target.CreateDrawingContext())
            map.Render(context);
        var point = map.WorldToScreen(140.6, 35.75);
        if (!new Rect(target.Size).Contains(point))
            throw new InvalidDataException("Flash area outside viewport.");
        if (card.FindControl<Grid>("SourceDetails")?.IsVisible != false ||
            card.FindControl<TextBlock>("FlashNote")?.IsVisible != true)
            throw new InvalidDataException("Flash showed magnitude or depth.");
        card.ShowInformation(settings, info);
        if (card.FindControl<Grid>("SourceDetails")?.IsVisible != true ||
            card.FindControl<TextBlock>("FlashNote")?.IsVisible != false)
            throw new InvalidDataException("Source details not restored.");
        host.Close();
        map.TransitionToEarthquakeInformation(info, 0);
        if (map.ShowObservations(flash, flashBands) || !map.ShowObservations(info, bands))
            throw new InvalidDataException("Missing observed layer.");
        using (var context = target.CreateDrawingContext())
            map.Render(context);
        map.TransitionToEarthquakeInformation(info with { Title = "震源に関する情報" }, 0);
        if (map.ShowObservations(info, bands))
            throw new InvalidDataException("Accepted observations after bulletin changed.");
        var clock = new FlashTime();
        map.EventClock = clock;
        void CheckRing(int milliseconds, int expectedEdges, int? chinaIntensity = null)
        {
            clock.Now = DateTimeOffset.UnixEpoch.AddMilliseconds(milliseconds);
            using (var context = target.CreateDrawingContext())
                map.Render(context);
            using var stream = new MemoryStream();
            target.Save(stream, PngBitmapEncoderOptions.Default);
            using var image = SKBitmap.Decode(stream.ToArray());
            var color = chinaIntensity is int level ? settings.GetChinaIntensityColor(level) : settings.GetIntensityColor(3);
            var ink = new SKColor(color.R, color.G, color.B);
            // Only the two outlines should have gaps, never the color between them.
            static bool IsOutline(SKColor pixel) => pixel is { Red: > 205, Green: > 220, Blue: > 230 };
            for (var i = 0; i < 16; i++)
            {
                var angle = Math.Tau * (i + 0.6) / 16;
                SKColor At(double radius) => image.GetPixel((int)(image.Width / 2 + radius * Math.Cos(angle)),
                    (int)(image.Height / 2 + radius * Math.Sin(angle)));
                var edge = expectedEdges == 16 || (expectedEdges == 8 && i % 2 == 0);
                if ((At(16.5) == ink) != (expectedEdges > 0) ||
                    IsOutline(At(13.5)) != edge || IsOutline(At(19.5)) != edge)
                    throw new InvalidDataException($"Epicenter at {milliseconds} ms, sample {i}: {At(13.5)}, {At(16.5)}, {At(19.5)}.");
            }
        }
        map.TransitionToEarthquakeInformation(info, 0, fromHistory: true);
        CheckRing(0, 8);
        CheckRing(500, 0);
        CheckRing(1000, 8);
        var epicenter = map.WorldToScreen(info.Longitude, info.Latitude);
        var offset = epicenter - new Rect(target.Size).Center;
        if (!map.ShowingInformationEstimate || Math.Abs(offset.X) > 1 || Math.Abs(offset.Y) > 1 ||
            map.GetWaveStatus() != "等待地震信息")
            throw new InvalidDataException("Historical estimate did not center on the epicenter without waves.");
        if (!map.ShowObservations(info, bands) || map.ShowingInformationEstimate)
            throw new InvalidDataException("JMA data did not replace the provisional estimate.");
        CheckRing(1500, 16);
        CheckRing(2000, 16);
        var cenc = info with { Source = EarthquakeSource.Cenc, Latitude = 32, Longitude = 102, Magnitude = "5.4" };
        foreach (var (value, level) in new[] { ("3", 3), ("6", 6), ("VIII", 8), ("9", 9), ("12", 12) })
        {
            map.TransitionToEarthquakeInformation(cenc with { MaximumIntensity = value }, 0, fromHistory: true);
            if (!map.ShowingInformationEstimate)
                throw new InvalidDataException("CENC regional estimates were disabled.");
            CheckRing(0, 16, level);
            CheckRing(500, 16, level);
        }
        map.TransitionToIdleView(0);
        if (map.ShowObservations(info, bands) || (info with { Depth = "待定" }).CreateIntensityEstimate() is not null)
            throw new InvalidDataException("Stale observations or unknown depth produced an overlay.");
    }

    private sealed class FakeJma(string detailId = Id, bool direct = false) : HttpMessageHandler
    {
        public const string FlashList = """
            [{"ctt":"20261221155547","eid":"20261221155403","ttl":"震度速報","ift":"発表",
              "at":"2026-12-21T15:54:00+09:00","maxi":"3","json":"flash.json"}]
            """;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var text = request.RequestUri!.Segments.Last() switch
            {
                "list.json" when direct => FlashList,
                "list.json" => """
                    [{"eid":"20261221155403","ttl":"震源に関する情報","json":"wrong.json"},
                     {"eid":"20261221155403","ttl":"震源・震度情報","json":"areas.json"},
                     {"eid":"20261221155403","ttl":"震度速報","json":"flash.json"}]
                    """,
                "flash.json" => """
                    {"Head":{"Title":"震度速報","EventID":"20261221155403"},
                     "Body":{"Intensity":{"Observation":{"Pref":{"Area":[
                     {"Code":"340","MaxInt":"3"},{"Code":"341","MaxInt":"2"}]}}}}}
                    """,
                "areas.json" => $$$"""
                    {"Head":{"Title":"震源・震度情報","EventID":"{{{detailId}}}"},"Body":{{{Body}}} }
                    """,
                _ => throw new InvalidDataException("Unexpected URL")
            };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(text) });
        }
    }
}
