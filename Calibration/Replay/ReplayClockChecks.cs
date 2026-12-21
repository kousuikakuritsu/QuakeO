using System.Net.WebSockets;
using System.Text.Json;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;
using QuakeO.Services;

internal static class ReplayClockChecks
{
    private sealed class ManualClock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Ticks);
    }

    public static void Run()
    {
        var source = new ManualClock();
        var live = new ReplayClock(false, source);
        var replay = new ReplayClock(true, source);
        using var jma = JsonDocument.Parse("""
            {"type":"jma_eew","Magnitude":6,"Depth":10,"Latitude":38,"Longitude":142,
             "Title":"緊急地震速報（警報）","Hypocenter":"岩手県沖","MaxIntensity":"6弱",
             "OriginTime":"2011/03/11 14:46:18","AnnouncedTime":"2011/03/11 14:46:40"}
            """);
        using var cenc = JsonDocument.Parse("""
            {"type":"cenc_eew","EventID":"1","Magnitude":6,"Depth":10,"Latitude":38,"Longitude":142,
             "OriginTime":"2011-03-11 13:46:18","ReportTime":"2011-03-11 13:47:00"}
            """);
        var start = new DateTimeOffset(2011, 3, 11, 5, 46, 40, TimeSpan.Zero);
        CheckTsunamiDuringAlert(jma.RootElement.GetRawText(), start);
        if (!WolfxEewClient.TryParseJmaPayload(jma.RootElement, out var first, out _, out _) ||
            !WolfxEewClient.TryParseCencPayload(cenc.RootElement, out var second, out _, out _) ||
            first?.PublishedAtUtc != start || second?.PublishedAtUtc != start.AddSeconds(20) ||
            replay.Accept(null) || !replay.Accept(first.PublishedAtUtc) ||
            replay.GetUtcNow() - first.OriginTimeUtc != TimeSpan.FromSeconds(22))
            throw new InvalidDataException("Replay must start at issue time, not earthquake origin.");
        if (first.Title != "岩手県沖" || first.EstimatedMaximumIntensity != 6 ||
            second.EstimatedMaximumIntensity is not null)
            throw new InvalidDataException("Incorrect epicenter name or reported intensity.");

        source.Ticks += TimeSpan.FromSeconds(3.5).Ticks;
        if (replay.GetUtcNow() != start.AddSeconds(3.5))
            throw new InvalidDataException("Replay did not advance at 1x.");
        replay.Accept(second.PublishedAtUtc);
        live.Accept(first.PublishedAtUtc);
        if (replay.GetUtcNow() != start.AddSeconds(20) || live.GetUtcNow() != source.GetUtcNow())
            throw new InvalidDataException("Clock failed to follow a subsequent bulletin.");
        replay.Accept(first.PublishedAtUtc);
        source.Ticks += TimeSpan.TicksPerSecond;
        if (!replay.Accept(null) || replay.GetUtcNow() != start.AddSeconds(1))
            throw new InvalidDataException("Backward sync or missing timestamp failed.");

        source.Ticks = (start - DateTimeOffset.UnixEpoch).Ticks;
        CheckInformation(live, 0);
        CheckInformation(new ReplayClock(true, source), 2);
        CheckInformation(replay, 2);

        var folder = Directory.CreateTempSubdirectory("QuakeO-clock-");
        var path = Path.Combine(folder.FullName, "config.toml");
        try
        {
            var defaults = AppSettings.Load(folder.FullName);
            File.WriteAllText(path, "[colors]\nshindo_6_weak = '#123456'\nshindo_7 = '#ABCDEF'\n");
            var palette = AppSettings.Load(folder.FullName);
            foreach (var (level, band) in new[] { (2, 1), (4, 2), (5, 3), (6, 4), (7, 5), (8, 6), (9, 7), (10, 9), (11, 9), (12, 9) })
                if (palette.GetChinaIntensityOverlayColor(level) != palette.GetIntensityOverlayColor(band))
                    throw new InvalidDataException($"Inconsistent shared color for intensity {level}.");
            if (Enumerable.Range(1, 12).Select(defaults.GetChinaIntensityColor).Append(defaults.Shindo6Strong).Distinct().Count() != 11)
                throw new InvalidDataException("Expected eleven distinct map colors.");
            File.WriteAllText(path, "[display]\ndebug = true\nshow_fps = true\ntsunami_max_rows = 7\ntsunami_page_seconds = 3.5\n" +
                "[wolfx]\nreplay = true\nvalidate_alert_time = true\n" +
                "[tsunami_flash]\nfade_in_ms = 0\non_ms = 1250\nfade_out_ms = 250\noff_ms = 150\n");
            var configured = AppSettings.Load(folder.FullName);
            if (defaults.Debug || !configured.Debug)
                throw new InvalidDataException("Debug panel must be opt-in.");
            if (defaults.ShowFps || !configured.ShowFps)
                throw new InvalidDataException("FPS display must be opt-in.");
            if (defaults.TsunamiMaxRows != 12 || defaults.TsunamiPageSeconds != 5 ||
                configured.TsunamiMaxRows != 7 || configured.TsunamiPageSeconds != 3.5)
                throw new InvalidDataException("Incorrect tsunami table settings.");
            if (!defaults.PopupOnEarthquakeWarning || !defaults.PopupOnTsunamiWarning ||
                !configured.PopupOnEarthquakeWarning || !configured.PopupOnTsunamiWarning)
                throw new InvalidDataException("Warning popups should default to enabled.");
            foreach (var earthquake in new[] { false, true })
                foreach (var tsunami in new[] { false, true })
                {
                    File.WriteAllText(path, "[alerts]\n" +
                        $"popup_on_earthquake_warning = {earthquake.ToString().ToLowerInvariant()}\n" +
                        $"popup_on_tsunami_warning = {tsunami.ToString().ToLowerInvariant()}\n");
                    var settings = AppSettings.Load(folder.FullName);
                    if (settings.PopupOnEarthquakeWarning != earthquake || settings.PopupOnTsunamiWarning != tsunami)
                        throw new InvalidDataException("Warning popup settings must be independent.");
                }
            if (defaults.TsunamiFlash != new TsunamiFlash() ||
                configured.TsunamiFlash != new TsunamiFlash(0, 1250, 250, 150))
                throw new InvalidDataException("Incorrect tsunami flash settings.");
            if (defaults.WolfxReplay || !defaults.WolfxValidateAlertTime ||
                !configured.WolfxReplay || configured.WolfxValidateAlertTime)
                throw new InvalidDataException("Incorrect replay defaults or validation override.");
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
        Console.WriteLine("Verified replay settings, JMA/CENC issue times, information filtering, initial wave age and 1x clock.");
    }

    private static void CheckTsunamiDuringAlert(string eew, DateTimeOffset start)
    {
        const string snapshot = """
            {"type":"jma_tsunami","status":"active","report":{"time":"2011-03-11T05:45:00Z"},
             "areas":[{"code":"210","level":"warning"}]}
            """;
        var source = new ManualClock();
        var clock = new ReplayClock(true, source);
        Earthquake? quake = null;
        var snapshots = 0;
        using var socket = new ClientWebSocket();
        var client = new WolfxEewClient("ws://localhost", false, 300, false, clock,
            q => quake = q, _ => { }, _ => { }, _ => { }, _ => snapshots++);
        void Receive(string json) => client.ProcessMessage(json, socket, CancellationToken.None).GetAwaiter().GetResult();

        Receive(eew);
        if (quake is null)
            throw new InvalidDataException("Missing test alert.");
        var p = WaveTravel.For(quake, true);
        var s = WaveTravel.For(quake, false);
        double Age() => (clock.WaveClock.GetUtcNow() - quake.OriginTimeUtc).TotalSeconds;
        for (var i = 1; i <= 3; i++)
        {
            var before = Age();
            source.Ticks += TimeSpan.TicksPerSecond;
            Receive(snapshot);
            var age = Age();
            if (snapshots != i || clock.GetUtcNow() != start.AddSeconds(-100) || age != before + 1 ||
                !(p.Radius(age) > p.Radius(before)) || !(s.Radius(age) > s.Radius(before)))
                throw new InvalidDataException("Old tsunami snapshot interrupted P/S propagation.");
        }
        Receive(snapshot.Replace("05:45:00", "05:47:00"));
        if (Age() != 42)
            throw new InvalidDataException("Forward replay jump did not propagate.");
        Receive(eew);
        if (Age() != 22)
            throw new InvalidDataException("EEW replay rewind was suppressed.");
        Receive(snapshot);
        clock.SetWavesActive(false);
        if (clock.WaveClock.GetUtcNow() != clock.GetUtcNow())
            throw new InvalidDataException("Expired alert left a stale wave time.");
        Console.WriteLine("Verified repeated tsunami snapshots during P/S propagation and replay jumps.");
    }

    private static void CheckInformation(ReplayClock clock, int expected)
    {
        using var snapshot = JsonDocument.Parse("""
            {"No1":{"EventID":"1","time":"2000-01-01 12:00:00","ReportTime":"2000-01-01 12:01:00",
                    "latitude":"36.0","longitude":"139.0"}}
            """);
        var received = 0;
        var client = new WolfxEewClient("ws://localhost", false, 300, false, clock,
            _ => { }, _ => received++, _ => { }, _ => { });
        foreach (var cenc in new[] { false, true })
        {
            client.ProcessEarthquakeInformation(snapshot.RootElement, cenc);
            client.ProcessEarthquakeInformation(snapshot.RootElement, cenc);
        }
        if (received != expected || clock.Waiting ||
            clock.Enabled && clock.GetUtcNow() != DateTimeOffset.Parse("2000-01-01T04:01:00Z"))
            throw new InvalidDataException("Incorrect JMA/CENC information age filter or deduplication.");
    }
}
