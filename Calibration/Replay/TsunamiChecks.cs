using System.Text.Json;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;
using QuakeO.Services;
using QuakeO.Views;

internal static class TsunamiChecks
{
    public static void Run(string? examples)
    {
        var flash = new TsunamiFlash();
        if (flash.Sample(0) != (0, 0) || flash.Sample(50) != (0.5, 0) ||
            flash.Sample(100) != (1, 3000) || flash.Sample(3100) != (1, 0) ||
            flash.Sample(3350) != (0.5, 0) || flash.Sample(3600) != (0, 400) ||
            flash.Sample(4050) != flash.Sample(50) ||
            new TsunamiFlash(0, 0, 0, 0).Sample(100).Opacity != 1)
            throw new InvalidDataException("Unexpected tsunami flash timing.");

        var lines = GeoJsonLoader.LoadTsunamiLines(Path.Combine("Data", GeoJsonLoader.TsunamiFile));
        if (lines.Count != 66 || GeoJsonLoader.GetBaseMapFiles("Data", null, null)
            .Any(file => file.EndsWith(GeoJsonLoader.TsunamiFile, StringComparison.Ordinal)))
            throw new InvalidDataException("Tsunami lines must be a separate 66-area overlay.");

        const string active = """
            {
              "type":"jma_tsunami","status":"active","trusted":true,"validUntil":"2026-01-01T01:00:00Z",
              "report":{"product":"VTSE41","time":"2026-01-01T00:00:00Z","status":"issued"},
              "areas":[{"code":"210","level":"major_warning","maxWave":{"text":"巨大"}},
                       {"code":"220","level":"warning","firstWave":{"time":"2026-01-01T00:30:00Z"}},
                       {"code":"391","level":"advisory"},{"code":"800","level":"forecast"},
                       {"code":"580","level":"cleared"}],
              "observations":[{"product":"VTSE51","status":"issued","areas":[{"code":"580","level":"warning"}]},
                              {"product":"VTSE52","status":"cancelled","estimated":[{"name":"test"}]}],
              "lastKnown":{"areas":[{"code":"580","level":"major_warning"}]}
            }
            """;
        var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var bulletin = Parse(active);
        CheckNotifications(bulletin, now);
        CheckReplay(bulletin, now);
        CheckTable();
        CheckObservationPriority();
        CheckSimulation();
        CheckArrivalTimes();
        if (bulletin.StatusAt(now) != TsunamiStatus.Active || bulletin.StatusAt(now.AddHours(1)) != TsunamiStatus.Stale ||
            bulletin.Areas.Length != 4 || bulletin.Observations.Length != 0 ||
            bulletin.Areas[0].MaxWave != "巨大" ||
            bulletin.Areas[1].FirstWave != "09:30" ||
            bulletin.Areas.Any(a => !lines.ContainsKey(a.Code)) ||
            Parse(active.Replace("true", "false")).StatusAt(now) != TsunamiStatus.Stale ||
            Parse(active.Replace("2026-01-01T01:00:00Z", "bad")).StatusAt(now) != TsunamiStatus.Stale ||
            Parse(active.Replace("issued", "cancelled")).StatusAt(now) != TsunamiStatus.Cancelled)
            throw new InvalidDataException("Tsunami classification, source isolation or expiry failed.");

        Console.WriteLine($"Verified {lines.Count} coastlines, all four levels, cancellation and trust expiry.");
        if (examples is null)
            return;

        (string Name, TsunamiStatus Status, int Count)[] cases =
        [
            ("forecast_only", TsunamiStatus.ForecastOnly, 66),
            ("advisory", TsunamiStatus.Active, 10),
            ("warning", TsunamiStatus.Active, 21),
            ("major_warning", TsunamiStatus.Active, 43),
            ("with_observations", TsunamiStatus.Active, 51),
            ("expired", TsunamiStatus.Expired, 0),
            ("cancelled", TsunamiStatus.Cancelled, 0),
            ("cleared", TsunamiStatus.Cleared, 0)
        ];
        foreach (var (name, expected, count) in cases)
        {
            var report = Parse(File.ReadAllText(Path.Combine(examples, name + ".json")));
            var at = report.TrustedUntil?.AddSeconds(-1) ?? now;
            if (report.StatusAt(at) != expected || report.Areas.Length != count ||
                report.Areas.Any(a => !lines.ContainsKey(a.Code)) ||
                name == "warning" && !report.Areas.Any(a => a.FirstWaveAt.HasValue && a.FirstWave == "すぐ来る") ||
                name == "major_warning" && !report.Areas.Any(a => a.FirstWave == "到達か") ||
                name == "with_observations" && (!report.Observations.Any(o => o.MaxWave.Contains("１０ｍ超")) ||
                    !report.Areas.Any(a => a.FirstWave == "すでに到達")) ||
                name == "forecast_only" && (report with { TrustedUntil = DateTimeOffset.MaxValue })
                    .StatusAt(report.ReportUntil!.Value) != TsunamiStatus.Expired)
                throw new InvalidDataException($"Unexpected Wolfx example result for {name}.");
            Console.WriteLine($"{name}: {expected}, {count} areas, {report.Observations.Length} observations");
        }
    }

    private static void CheckSimulation()
    {
        var now = DateTimeOffset.Parse("2026-01-01T14:55:42Z"); // 23:55:42 JST
        var advisory = TsunamiSimulation.CreateArea("1", "A", TsunamiLevel.Advisory, "23:59", "1", now);
        var warning = TsunamiSimulation.CreateArea("2", "B", TsunamiLevel.Warning, "+15", "3.5", now);
        var major = TsunamiSimulation.CreateArea("3", "C", TsunamiLevel.MajorWarning, "即将到达", "10", now);
        var report = TsunamiSimulation.CreateReport([advisory, warning, major], now);
        var sounds = new TsunamiSoundState();
        if (report.Areas[0] != major || advisory.FirstWave != "23:59" || major.FirstWave != "すぐ来る" ||
            warning.FirstWave != "01/02 00:10" || warning.MaxWave != "3.5 m" ||
            advisory.FirstWaveAt != now.AddMinutes(4).AddSeconds(-42) ||
            TsunamiSimulation.ArrivalInput(warning, now) != "2026-01-02 00:10" ||
            sounds.Accept(report, now) != EarthquakeSound.TsunamiAlert)
            throw new InvalidDataException("Mixed simulation levels, time or height failed.");
        var later = now.AddMinutes(2);
        var edited = TsunamiSimulation.CreateArea("2", "B", TsunamiLevel.Warning,
            TsunamiSimulation.ArrivalInput(warning, later), "2.5", later);
        if (edited.FirstWaveAt != warning.FirstWaveAt || edited.MaxWave != "2.5 m" ||
            sounds.Accept(TsunamiSimulation.CreateReport([edited, major], later), later) != EarthquakeSound.TsunamiUpdate)
            throw new InvalidDataException("Editing a simulation moved its arrival or escalated the alert.");
        var forecast = TsunamiSimulation.CreateArea("4", "D", TsunamiLevel.Forecast, "", "", now);
        if (TsunamiSimulation.CreateReport([forecast], now).Status != TsunamiStatus.ForecastOnly)
            throw new InvalidDataException("Forecast-only simulation raised an alert.");
        foreach (var (time, height) in new[] { ("24:10", ""), ("+3", "-1"), ("", "NaN") })
        {
            try
            {
                TsunamiSimulation.CreateArea("1", "A", TsunamiLevel.Warning, time, height, now);
                throw new InvalidDataException("Invalid simulation accepted.");
            }
            catch (FormatException) { }
        }
        foreach (var (input, expected) in new[] { ("即将到达", "すぐ来る"), ("可能到达", "到達か"), ("已到达", "すでに到達") })
        {
            var area = TsunamiSimulation.CreateArea("1", "A", TsunamiLevel.Warning, input, "", now);
            if (area.FirstWave != expected || TsunamiSimulation.ArrivalInput(area, now) != input)
                throw new InvalidDataException("Simulation condition did not round-trip.");
        }
        Console.WriteLine("Verified per-area simulations, JST midnight, edits, validation and escalation.");
    }

    private static void CheckArrivalTimes()
    {
        const string json = """
            {"status":"active","report":{"product":"VTSE41","time":"2026-01-01T00:00:00Z","eventIds":["A"]},
             "areas":[
               {"code":"1","level":"warning","firstWave":{"time":"2026-01-01T09:10:00+09:00"}},
               {"code":"2","level":"warning","firstWave":{"time":"2026-01-01T00:10:00Z","condition":"ただちに津波来襲と予測"}},
               {"code":"3","level":"warning","firstWave":{"condition":"津波到達中と推測"}},
               {"code":"4","level":"warning","firstWave":{"condition":"第１波の到達を確認"}},
               {"code":"5","level":"warning","firstWave":{"text":"第1波の到達を確認","time":"2026-01-01T00:10:00Z"}},
               {"code":"6","level":"warning"}],
             "observations":[{"product":"VTSE51","status":"issued","eventIds":["A"],"time":"2026-01-01T00:03:00Z",
               "observed":[{"code":"6","stations":[{"name":"Station","firstWave":{"time":"2026-01-01T00:02:00Z","text":"01日09時02分"},
                 "maxWave":{"time":"2026-01-01T00:02:30Z","height":1}}]}]}]}
            """;
        var report = Parse(json);
        var eta = DateTimeOffset.Parse("2026-01-01T00:10:00Z");
        var rows = TsunamiTable.Paginate(report, report.Areas, 3)
            .SelectMany(page => page).Where(row => !row.IsHeader).ToDictionary(row => row.Name);
        var before = eta.AddMinutes(-5).AddTicks(-1);
        if (rows["1"].FirstAt(before) != "09:10" ||
            rows["1"].FirstAt(eta.AddMinutes(-5)) != "すぐ来る" || rows["1"].FirstAt(eta.AddTicks(-1)) != "すぐ来る" ||
            rows["1"].FirstAt(eta) != "到達か" || rows["1"].FirstAt(eta.AddDays(1)) != "到達か" ||
            rows["1"].FirstAt(before) != rows["1"].First ||
            rows["2"].FirstAt(before) != "すぐ来る" || rows["2"].FirstAt(eta) != "到達か" ||
            rows["3"].FirstAt(before) != "到達か" || rows["4"].FirstAt(before) != "すでに到達" ||
            rows["5"].FirstAt(eta) != "すでに到達" || rows["6"].FirstAt(eta) != "すでに到達")
            throw new InvalidDataException("First-wave ETA, replay rewind or JMA condition precedence failed.");
        var station = rows["Station"];
        if (station.FirstAt(eta) != "9:02" || station.DayPeriod != "1日\n午前" || station.Maximum != "100cm" ||
            report.Observations[0].Source != "沿岸实测 · 01/01 09:03")
            throw new InvalidDataException("Observation times must stay in JST and independent of forecasts.");
        foreach (var other in new[]
                 {
                     json.Replace("VTSE51", "VTSE52"), json.Replace("issued", "cancelled"),
                     json.Replace("\"eventIds\":[\"A\"],\"time\"", "\"eventIds\":[\"B\"],\"time\""),
                     json.Replace("00:02:00Z", "00:04:00Z")
                 })
            if (Parse(other).Areas.Single(a => a.Code == "6").FirstWave == "すでに到達")
                throw new InvalidDataException("Unrelated observation confirmed a coastal arrival.");
        Console.WriteLine($"Verified first-wave transitions, explicit confirmations and JST on {TimeZoneInfo.Local.Id}.");
    }

    private static void CheckObservationPriority()
    {
        var report = Parse("""
            {"status":"active","areas":[{"code":"1","level":"warning"},{"code":"2","level":"advisory"}],
             "observations":[
                {"product":"VTSE51","status":"issued","observed":[{"stations":[
                    {"name":"A","firstWave":{"time":"2026-01-01T10:30:00Z"},"maxWave":{"condition":"観測中"}},
                    {"name":"B","maxWave":{"height":0.5}}]}]},
                {"product":"VTSE52","status":"corrected","observed":[{"stations":[
                    {"name":"C","maxWave":{"text":"１０ｍ超"}}]}],"estimated":[{"name":"D","maxWave":{"height":1}}]}]}
            """);
        var areas = report.Areas;
        var obs = report.Observations;
        var revised = new[] { areas[1], areas[0] with { MaxWave = "5 m", FirstWave = "到達か" } };
        var target = TsunamiTable.PriorityObservation(areas, revised, obs[..2], obs);
        var pages = TsunamiTable.Paginate(report, areas, 2);
        if (pages[2][0].Name != "観測された津波" || pages[2][1].Maximum != "50cm" ||
            pages[3][1].Maximum != "観測中" || pages[4][1].Maximum != "1000cm超" ||
            target?.Name != "C" || !ReferenceEquals(pages[4][1].Observation, target) ||
            TsunamiTable.PriorityObservation(areas, revised, [], obs)?.Name != "B" ||
            TsunamiTable.PriorityObservation(areas, areas, [], [obs[0], obs[3]]) is not null ||
            TsunamiTable.PriorityObservation([], areas, [], obs) is not null ||
            TsunamiTable.PriorityObservation(areas, areas[..1], [], obs) is not null ||
            TsunamiTable.PriorityObservation(areas, [areas[0], areas[1] with { Code = "3" }], [], obs) is not null ||
            TsunamiTable.PriorityObservation(areas, [areas[0], areas[1] with { Level = TsunamiLevel.Warning }], [], obs) is not null)
            throw new InvalidDataException("Unexpected priority for a tsunami observation update.");
        Console.WriteLine("Verified numeric observation page priority and warning-area changes.");
        var updated = Parse("""
            {"status":"active","areas":[{"code":"1","level":"warning"}],
             "observations":[{"product":"VTSE51","status":"issued","observed":[{"stations":[
               {"name":"A","maxWave":{"text":"４０ｃｍ"}},
               {"name":"B","maxWave":{"time":"2026-01-01T15:21:00Z","height":1.2,"text":"１．２ｍ以上","heightCondition":"以上"}},
               {"name":"C","maxWave":{"height":0.4}},
               {"name":"D","maxWave":{"time":"2026-01-01T15:21:00Z"}}]}]}]}
            """);
        var rows = TsunamiTable.Paginate(updated, updated.Areas, 3).SelectMany(page => page)
            .Where(row => row.Observation != null).ToArray();
        if (!rows.Select(row => row.Name).SequenceEqual(["B", "A", "C", "D"]) ||
            !rows.Select(row => row.Maximum).SequenceEqual(["120cm以上", "40cm", "40cm", "—"]))
            throw new InvalidDataException("Observation sorting, height units or qualifiers changed.");
    }

    private static void CheckTable()
    {
        var report = Parse("""
            {
              "status":"active","report":{"issuedAt":"2026-01-01T16:00:00+09:00"},
              "areas":[
                {"code":"1","level":"advisory"},
                {"code":"2","level":"warning","firstWave":{"time":"2026-01-02T00:30:00+09:00"}},
                {"code":"3","level":"warning","firstWave":{"time":"2026-01-01T08:30:00Z"}},
                {"code":"4","level":"warning","firstWave":{"condition":"ただちに津波来襲と予測"}},
                {"code":"5","level":"major_warning","firstWave":{"condition":"津波到達中と推測"},
                 "maxWave":{"text":"１０ｍ","heightCondition":"超"}},
                {"code":"6","level":"forecast"}],
              "observations":[{"product":"VTSE51","status":"issued",
                "observed":[{"stations":[{"name":"A","firstWave":{"time":"2026-01-01T14:59:00Z"}},
                                        {"name":"B","firstWave":{"time":"2026-01-01T23:01:00+08:00"}}]}]}]
            }
            """);
        var areas = report.VisibleAreas(report.Status, false);
        for (var limit = 2; limit <= 12; limit++)
        {
            var pages = TsunamiTable.Paginate(report, areas, limit);
            foreach (var page in pages)
            {
                if (page.Count > limit || !page[0].IsHeader || page[^1].IsHeader ||
                    page.Any(row => row.Level.HasValue != page[0].Level.HasValue))
                    throw new InvalidDataException("Invalid tsunami page boundary or mixed observations.");
                for (var i = 1; i < page.Count; i++)
                    if (page[i].IsHeader ? page[i - 1].IsHeader : page[i - 1].Level != page[i].Level)
                        throw new InvalidDataException("Missing or orphaned tsunami group header.");
            }
            var rows = pages.SelectMany(page => page).Where(row => !row.IsHeader).ToArray();
            if (!rows.Select(row => row.Name).SequenceEqual(["5", "4", "3", "2", "1", "A", "B"]) ||
                rows[0].First != "到達か" || rows[0].Maximum != "10 m超" || rows[1].First != "すぐ来る" ||
                rows[2].First != "17:30" || rows[3].First != "01/02 00:30" || rows[4].Maximum != "—" ||
                rows[5].DayPeriod != "1日\n午後" || rows[5].First != "11:59" ||
                rows[6].DayPeriod != "2日\n午前" || rows[6].First != "0:01")
                throw new InvalidDataException("Tsunami table order, date or height qualifier changed.");
        }
        if (TsunamiTable.Paginate(report, [], 12).Count != 0 ||
            TsunamiTable.Paginate(report, report.Areas, 10).Count != 2)
            throw new InvalidDataException("Unexpected hidden or exact-fit tsunami pages.");
        Console.WriteLine("Verified tsunami table pagination, headers, ordering, dates and wave heights.");
    }

    private static void CheckReplay(TsunamiReport bulletin, DateTimeOffset now)
    {
        var later = now.AddYears(1);
        var historical = bulletin with { ReportUntil = now.AddMinutes(-1) };
        var replay = historical with { IsReplay = true };
        var cleared = replay with { Status = TsunamiStatus.Cleared, Areas = [], TrustedUntil = null };
        var sounds = new TsunamiSoundState();
        if (historical.StatusAt(now) != TsunamiStatus.Expired ||
            historical.StatusAt(later) != TsunamiStatus.Stale ||
            replay.StatusAt(now) != TsunamiStatus.Active ||
            replay.VisibleAreas(replay.StatusAt(later), true).Length != 4 ||
            (replay with { TrustedUntil = null }).StatusAt(later) != TsunamiStatus.Active ||
            (replay with { Status = TsunamiStatus.Cancelled }).StatusAt(later) != TsunamiStatus.Cancelled ||
            (replay with { Status = TsunamiStatus.Expired }).StatusAt(later) != TsunamiStatus.Expired ||
            sounds.Accept(replay, later) != EarthquakeSound.TsunamiAlert ||
            sounds.Accept(replay, later) != null ||
            sounds.Accept(cleared, later) != EarthquakeSound.TsunamiClear)
            throw new InvalidDataException("Tsunami replay timing or sound transitions failed.");
        Console.WriteLine("Verified tsunami replay bypass and live expiry enforcement.");
    }

    private static void CheckNotifications(TsunamiReport major, DateTimeOffset now)
    {
        var sounds = new TsunamiSoundState();
        var warning = major with { Areas = major.Areas[1..] };
        var advisory = major with { Areas = major.Areas[2..] };
        var forecast = major with { Areas = major.Areas[3..], Status = TsunamiStatus.ForecastOnly };
        var cleared = major with { Areas = [], Status = TsunamiStatus.Cleared };
        if (major.VisibleAreas(major.Status, false).Length != 3 ||
            major.VisibleAreas(major.Status, true).Length != 4 ||
            forecast.VisibleAreas(forecast.Status, false).Length != 0 ||
            forecast.VisibleAreas(forecast.Status, true).Length != 1)
            throw new InvalidDataException("Unexpected tsunami forecast visibility.");

        void Expect(TsunamiReport report, EarthquakeSound? expected)
        {
            var actual = sounds.Accept(report, now);
            if (actual != expected)
                throw new InvalidDataException($"Tsunami sound expected {expected}, got {actual}.");
        }

        Expect(cleared, null);
        Expect(forecast, null);
        Expect(advisory, EarthquakeSound.TsunamiUpdate);
        Expect(warning, EarthquakeSound.TsunamiAlert);
        Expect(major, EarthquakeSound.TsunamiAlert);
        Expect(major with { TrustedUntil = now.AddHours(2) }, null);
        Expect(major with { TrustedUntil = now }, null);
        Expect(major, null);
        Expect(major with { ReportId = "revision" }, EarthquakeSound.TsunamiUpdate);
        Expect(warning, EarthquakeSound.TsunamiUpdate);
        Expect(advisory, EarthquakeSound.TsunamiUpdate);
        Expect(forecast, EarthquakeSound.TsunamiClear);
        Expect(cleared, null);
        Expect(warning, EarthquakeSound.TsunamiAlert);
        Expect(cleared, EarthquakeSound.TsunamiClear);
        Expect(major, EarthquakeSound.TsunamiAlert);
        Expect(major with { Status = TsunamiStatus.Expired }, null);
        Expect(major with { Status = TsunamiStatus.Cancelled }, null);
        Expect(cleared, EarthquakeSound.TsunamiClear);
        Console.WriteLine("Verified forecast visibility and tsunami sound transitions.");
    }

    private static TsunamiReport Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return TsunamiReport.Parse(document.RootElement);
    }
}
