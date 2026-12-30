using System.Globalization;
using QuakeO.Models;

namespace QuakeO.Services;

// Dynamic details follow the short nationwide announcement. All times match the JST panel.
internal sealed class TsunamiSpeech(string language, bool simulated, DateTimeOffset now, int? intro = null, bool kana = false)
{
    private string Say(string zh, string ja, string en) => language switch
    {
        "zh" => zh,
        "en" => en,
        _ => ja
    };

    private bool _started;

    private string Name(string name) => ReportSpeech.Place(name, language, kana);

    private string Sentence(List<string> parts)
    {
        var text = string.Join(Say("，", "、", ". "), parts) + (language == "en" ? "." : "。");
        if (simulated && !_started)
            text = ReportSpeech.Simulation(text, language, kana);
        _started = true;
        return text;
    }

    private static string JapaneseDay(int day) => day switch
    {
        1 => "ついたち", 2 => "ふつか", 3 => "みっか", 4 => "よっか", 5 => "いつか",
        6 => "むいか", 7 => "なのか", 8 => "ようか", 9 => "ここのか", 10 => "とおか",
        14 => "じゅうよっか", 20 => "はつか", 24 => "にじゅうよっか", _ => $"{day}にち"
    };

    private string Time(DateTimeOffset instant)
    {
        var local = instant.ToJapanTime();
        if (language == "ja")
            return JapaneseTime(instant);
        var clock = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        var day = local.Date == now.ToJapanTime().Date ? "" : language == "zh"
            ? $"{local.Day}日" : local.ToString("MMMM d, ", CultureInfo.InvariantCulture);
        return language == "zh" ? $"日本时间{day}{clock}" : $"{day}{clock} Japan time";
    }

    private string Level(TsunamiLevel level) => level switch
    {
        TsunamiLevel.MajorWarning => Say("大海啸警报", "おおつなみけいほう", "Major tsunami warning"),
        TsunamiLevel.Warning => Say("海啸警报", (kana ? "つなみけいほう" : "津波警報"), "Tsunami warning"),
        TsunamiLevel.Advisory => Say("海啸注意报", (kana ? "つなみちゅういほう" : "津波注意報"), "Tsunami advisory"),
        _ => Say("海啸预报", (kana ? "つなみよほう" : "津波予報"), "Tsunami forecast")
    };

    private string Height(decimal? centimeters, string qualifier)
    {
        if (centimeters is not { } cm)
            return qualifier switch
            {
                "巨大" => Say("巨大", (kana ? "きょだい" : "巨大"), "huge"),
                "高い" => Say("很高", (kana ? "たかい" : "高い"), "high"),
                _ => ""
            };
        var number = (cm >= 100 ? cm / 100 : cm).ToString("0.############################", CultureInfo.InvariantCulture);
        var amount = number + (cm >= 100
            ? Say("米", "メートル", cm == 100 ? " meter" : " meters")
            : Say("厘米", "センチメートル", cm == 1 ? " centimeter" : " centimeters"));
        if (qualifier.Contains("以上"))
            amount = Say($"至少{amount}", (kana ? $"{amount}いじょう" : $"{amount}以上"), $"at least {amount}");
        else if (qualifier.Contains("未満"))
            amount = Say($"不足{amount}", (kana ? $"{amount}みまん" : $"{amount}未満"), $"less than {amount}");
        else if (qualifier.Contains('超'))
            amount = Say($"超过{amount}", (kana ? $"{amount}ちょう" : $"{amount}超"), $"over {amount}");
        if (qualifier.Contains("上昇中"))
            amount += Say("，仍在上升", (kana ? "、じょうしょうちゅう" : "、上昇中"), ", still rising");
        return amount;
    }

    private string Arrival(TsunamiArea area) =>
        TsunamiArea.ArrivalAt(area.FirstWave, area.FirstWaveAt, now) switch
        {
            TsunamiArea.Confirmed => Say("海啸已抵达", kana ? "つなみはすでにとうたつしました" : "津波はすでに到達しました", "The tsunami has arrived"),
            TsunamiArea.Possible => Say("海啸可能已抵达", kana ? "つなみはとうたつとみられます" : "津波は到達と見られます", "The tsunami may have arrived"),
            TsunamiArea.Imminent => Say("海啸即将抵达", kana ? "すぐにつなみがきます" : "すぐに津波が来ます", "The tsunami is imminent"),
            _ when area.FirstWaveAt is { } eta => Time(eta),
            _ => Say("抵达时间不明", kana ? "とうたつじこくはふめいです" : "到達時刻は不明です", "Arrival time unknown")
        };

    private string JapaneseTime(DateTimeOffset eta)
    {
        var t = eta.ToJapanTime();
        var date = t.Date == now.ToJapanTime().Date ? "" : kana ? JapaneseDay(t.Day) : $"{t.Day}日";
        var period = t.Hour < 12 ? (kana ? "ごぜん" : "午前") : (kana ? "ごご" : "午後");
        var hour = t.Hour % 12;
        return date + period + (kana ? $"{hour}じ{t.Minute}ふん" : $"{hour}時{t.Minute}分");
    }

    internal readonly record struct WarningLine(string Text, TsunamiArea? Area = null, bool Shared = false)
    {
        public static implicit operator WarningLine(string text) => new(text);
    }

    internal string ForecastRow(TsunamiArea area, bool shared)
    {
        var row = Name(area.Name) + Say("，", "、", ", ") + Arrival(area);
        if (shared)
            return row + (language == "en" ? "." : "。");
        var (cm, condition) = TsunamiHeight.Read(area.MaxWave);
        var height = Height(cm, condition);
        if (height.Length > 0)
            row += Say($"，预计最大波高{height}", (kana ? "、よそうたかさは" : "、予想高さは") + height + "です",
                $", expected height {height}");
        return row + (language == "en" ? "." : "。");
    }

    private IEnumerable<WarningLine> Rows(IGrouping<TsunamiLevel, TsunamiArea> group)
    {
        var meters = group.Key switch { TsunamiLevel.Warning => 3, TsunamiLevel.Advisory => 1, _ => 0 };
        var shared = meters > 0 && group.All(a => TsunamiHeight.Read(a.MaxWave) == (meters * 100m, ""));
        foreach (var area in group)
            yield return new WarningLine(ForecastRow(area, shared), area, shared);
        if (shared)
        {
            var number = meters == 1 ? "いち" : "さん";
            yield return Say($"以上地区预计最大波高均为{meters}米。",
                kana ? $"いずれもよそうたかさは{number}メートルです。" : $"いずれも予想高さは{meters}メートルです。",
                $"The expected height in all these areas is {Height(meters * 100m, "")}.");
        }
    }

    private IEnumerable<WarningLine> Bulletin(TsunamiArea[] areas, bool evacuate)
    {
        var urgent = Say("海啸即将来袭，请立即撤离！", kana ? "つなみがきます、いそいでにげてください！" : "津波が来ます、急いで逃げてください！",
            "A tsunami is coming. Evacuate immediately!");
        if (evacuate)
            yield return urgent;
        var groups = TsunamiOrder.Warnings(areas).ToArray();
        var warnings = groups.Where(g => g.Key >= TsunamiLevel.Warning).ToArray();
        if (warnings.Length > 0)
        {
            yield return Say("下面播报海啸首波预计抵达时间和预计波高。",
                kana ? "だいいっぱのとうたつよそうじこくとよそうのたかさ、あわせておつたえします。" : "第一波の到達予想時刻と予想の高さ、合わせてお伝えします。",
                "Here are the expected first wave arrival times and tsunami heights.");
            foreach (var group in warnings)
            {
                var names = group.Select(a => Name(a.Name)).ToArray();
                var level = Level(group.Key);
                for (var i = 0; i < names.Length; i += 10)
                {
                    var part = string.Join(language == "en" ? ", " : "、", names.Skip(i).Take(10));
                    var prefix = i == 0 ? Say($"以下地区已发布{level}，", level + "が", $"A {level} is in effect for ") : "";
                    var end = i + 10 < names.Length ? Say("、", "、", ",") :
                        Say("。", kana ? "にはっぴょうされています。" : "に発表されています。", ".");
                    yield return prefix + part + end;
                }
                foreach (var row in Rows(group))
                    yield return row;
            }
            if (evacuate)
            {
                yield return Say("请立即前往尽可能高的地方。附近没有高地时，请前往高楼上层或远离海岸。", kana
                    ? "いますぐかのうなかぎりたかいところへにげてください、ちかくにたかだいがなければ、たかいビルのうえか、かいがんからとおくはなれたところへにげてください。"
                    : "今すぐ可能な限り高い所へ逃げてください、近くに高台がなければ、高いビルの上か、海岸から遠く離れた所へ逃げてください。",
                    "Move to the highest ground you can reach now. If there is no high ground nearby, go to an upper floor of a tall building or move far inland.");
                yield return Say("不要停留或折返。撤离时，请同时提醒周围的人海啸来了，快往高处跑。", kana
                    ? "けっしてたちどまったりひきかえしたりしないでください。つなみがくるぞ、たかだいへにげろと、まわりにもよびかけながら、にげてください。"
                    : "決して立ち止まったり引き返したりしないでください。津波が来るぞ、高台へ逃げろと、周りにも呼びかけながら、逃げてください。",
                    "Do not stop or turn back. As you evacuate, warn others that a tsunami is coming and urge them to move to high ground.");
            }
        }
        if (groups.FirstOrDefault(g => g.Key == TsunamiLevel.Advisory) is { } advisory)
        {
            var particle = warnings.Length > 0 ? "も" : "を";
            yield return Say("下面播报海啸注意报地区的首波预计抵达时间。",
                kana ? $"つなみちゅういほうがでているちいき{particle}あわせておつたえします。" : $"津波注意報が出ている地域{particle}合わせてお伝えします。",
                "Here are the expected arrival times for areas under a tsunami advisory.");
            foreach (var row in Rows(advisory))
                yield return row;
        }
        if (evacuate)
            yield return urgent;
    }

    internal IEnumerable<string> Warnings(IEnumerable<TsunamiArea> areas, string? localCode = null) =>
        WarningLines(areas, localCode).Select(line => line.Text);

    internal IEnumerable<WarningLine> WarningLines(IEnumerable<TsunamiArea> areas, string? localCode)
    {
        var rows = areas.ToArray();
        var evacuate = localCode != null && rows.Any(a => a.Code == localCode && a.Level >= TsunamiLevel.Warning);
        foreach (var sentence in Bulletin(rows, evacuate))
        {
            yield return simulated && !_started
                ? sentence with { Text = ReportSpeech.Simulation(sentence.Text, language, kana) } : sentence;
            _started = true;
        }
        foreach (var group in TsunamiOrder.Warnings(rows.Where(a => a.Level == TsunamiLevel.Forecast)))
        {
            if (intro != VoiceLines.Forecast)
                yield return Sentence([Level(group.Key)]);
            foreach (var row in Rows(group))
                yield return row;
        }
    }

    // Compare what is spoken, ignoring bulletin timestamps, formatting and first-wave fields.
    private readonly record struct Reading(ObservationKey Key, decimal Height, string Qualifier, long? Minute);

    private static ObservationKey StationKey(TsunamiObservation item) =>
        new(item.Source.StartsWith("近海", StringComparison.Ordinal), item.Name.Trim());

    internal readonly record struct ObservationKey(bool Offshore, string? Station);
    internal readonly record struct ObservationLine(ObservationKey Key, string Text, decimal Centimeters = 0);

    internal IEnumerable<string> Observations(TsunamiReport report, TsunamiReport? previous) =>
        ObservationLines(report, previous).Select(line => line.Text);

    // An updated issue time changes the source label even if all readings are unchanged.
    private static bool SameReadings(TsunamiObservation[] previous, TsunamiObservation[] current)
    {
        if (ReferenceEquals(previous, current))
            return true;
        if (previous.Length != current.Length)
            return false;
        for (var i = 0; i < current.Length; i++)
        {
            var a = previous[i];
            var b = current[i];
            if (a.Name != b.Name || a.MaxWaveAt != b.MaxWaveAt || a.HeightMeters != b.HeightMeters ||
                a.MaxWave != b.MaxWave || !Source(a.Source).SequenceEqual(Source(b.Source)))
                return false;
        }
        return true;

        static ReadOnlySpan<char> Source(string label)
        {
            var separator = label.IndexOf(" · ", StringComparison.Ordinal);
            return separator < 0 ? label : label.AsSpan(0, separator);
        }
    }

    internal IEnumerable<ObservationLine> ObservationLines(TsunamiReport report, TsunamiReport? previous,
        Dictionary<ObservationKey, int>? order = null)
    {
        if (report.Observations.Length == 0 || previous != null && SameReadings(previous.Observations, report.Observations))
            yield break;

        var known = new HashSet<Reading>(previous?.Observations.Length ?? 0);
        if (previous != null)
        {
            foreach (var item in previous.Observations)
            {
                if (item.Source.StartsWith("沿岸推定", StringComparison.Ordinal))
                    continue;
                var wave = TsunamiHeight.Read(item.MaxWave, item.HeightMeters);
                if (wave.Centimeters is { } height)
                    known.Add(new Reading(StationKey(item), height, wave.Qualifier, item.MaxWaveAt?.ToUnixTimeSeconds() / 60));
            }
        }

        var readings = report.Observations.GroupBy(o => o.Source).SelectMany(TsunamiOrder.Observations);
        var headers = new HashSet<bool>();
        order ??= new();
        order.EnsureCapacity(report.Observations.Length);
        foreach (var (item, wave) in readings)
        {
            if (item.Source.StartsWith("沿岸推定", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(item.Name) || wave.Centimeters is null)
                continue;

            var key = StationKey(item);
            if (!order.TryAdd(key, order.Count + 1) ||
                known.Contains(new Reading(key, wave.Centimeters.Value, wave.Qualifier, item.MaxWaveAt?.ToUnixTimeSeconds() / 60)))
                continue;
            var offshore = key.Offshore;
            if (headers.Add(offshore))
            {
                var title = offshore
                    ? Say("下面播报近海各站观测到的最大海啸波高和观测时间",
                        kana ? "おきあいでかんそくされたつなみのさいだいのたかさと、かんそくじこくをおつたえします" : "沖合で観測された津波の最大の高さと観測時刻をお伝えします",
                        "Here are the maximum tsunami heights and observation times at offshore stations")
                    : Say("下面播报沿岸各站观测到的最大海啸波高和观测时间",
                        kana ? "えんがんでかんそくされたつなみのさいだいのたかさと、かんそくじこくをおつたえします" : "沿岸で観測された津波の最大の高さと観測時刻をお伝えします",
                        "Here are the maximum tsunami heights and observation times at coastal stations");
                yield return new ObservationLine(new ObservationKey(offshore, null), Sentence([title]));
            }
            var parts = new List<string> { Name(item.Name), Height(wave.Centimeters, wave.Qualifier) };
            if (item.MaxWaveAt is { } at)
                parts.Add(Time(at));
            else
                parts.Add(Say("观测时间不明", kana ? "かんそくじこくふめい" : "観測時刻不明", "Observation time unknown"));
            yield return new ObservationLine(key, Sentence(parts), wave.Centimeters.Value);
        }
    }
}
