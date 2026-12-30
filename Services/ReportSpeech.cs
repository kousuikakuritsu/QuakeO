using System.Globalization;
using QuakeO.Models;

namespace QuakeO.Services;

internal static class ReportSpeech
{
    // Offline pinyin readings generated from xian_quanguo names with pypinyin 0.56.0.
    private static readonly Lazy<Dictionary<string, string>> CountyReadings = new(() =>
    {
        using var stream = typeof(ReportSpeech).Assembly.GetManifestResourceStream("QuakeO.ChinaCounties.en.json")!;
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    });

    private static readonly Lazy<Dictionary<string, string>> Places = new(() =>
    {
        using var stream = typeof(ReportSpeech).Assembly.GetManifestResourceStream("QuakeO.JapanPlaces.en.json")!;
        var names = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        return names.ToDictionary(k => k.Key.Normalize(System.Text.NormalizationForm.FormKC), k => k.Value);
    });

    // namekana from the local JMA area maps, plus common epicenters and tide gauges.
    private static readonly Lazy<Dictionary<string, string>> Kana = new(() =>
    {
        using var stream = typeof(ReportSpeech).Assembly.GetManifestResourceStream("QuakeO.JapanPlaces.ja.json")!;
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    });

    private static readonly (string Suffix, string Kana)[] Suffixes =
    [
        ("東方沖", "とうほうおき"), ("西方沖", "せいほうおき"), ("南方沖", "なんぽうおき"), ("北方沖", "ほっぽうおき"),
        ("近海", "きんかい"), ("沖", "おき"), ("付近", "ふきん"), ("地方", "ちほう"),
        ("北部", "ほくぶ"), ("南部", "なんぶ"), ("東部", "とうぶ"), ("西部", "せいぶ"), ("中部", "ちゅうぶ")
    ];

    internal static string Place(string name, string language, bool kana = false)
    {
        if (language != "ja" || !kana)
            return language == "en" ? EnglishPlace(name) : name;
        var key = name.Trim().Normalize(System.Text.NormalizationForm.FormKC).Replace(" ", "");
        if (Kana.Value.TryGetValue(key, out var reading))
            return reading;
        foreach (var (suffix, suffixReading) in Suffixes)
            if (key.EndsWith(suffix, StringComparison.Ordinal) &&
                Kana.Value.TryGetValue(key[..^suffix.Length], out reading))
                return reading + suffixReading;
        return name;
    }

    internal static string EnglishPlace(string name)
    {
        var key = name.Trim().Normalize(System.Text.NormalizationForm.FormKC).Replace(" ", "");
        var places = Places.Value;
        if (places.TryGetValue(key, out var place))
            return place;
        if (key.EndsWith('沖') && places.TryGetValue(key[..^1], out place))
            return "off the coast of " + place;
        if (key.EndsWith("近海", StringComparison.Ordinal) && places.TryGetValue(key[..^2], out place))
            return "near " + place;
        return name;
    }

    private static readonly string[] JapaneseBands =
        ["ぜろ", "いち", "に", "さん", "よん", "ごじゃく", "ごきょう", "ろくじゃく", "ろくきょう", "なな"];

    private static readonly string[] EnglishBands =
        ["zero", "one", "two", "three", "four", "five lower", "five upper", "six lower", "six upper", "seven"];

    internal static IEnumerable<string> Counties(IReadOnlyDictionary<string, byte> bands,
        IReadOnlyDictionary<string, string> names, int minimum, string language, bool simulated, bool kana = false)
    {
        var areas = bands.Where(p => p.Value >= minimum && p.Value <= 12 && names.ContainsKey(p.Key))
            .OrderByDescending(p => p.Value).DistinctBy(p => (p.Value, names[p.Key]));
        foreach (var group in areas.GroupBy(p => p.Value))
        {
            foreach (var batch in group.Chunk(12))
            {
                var places = string.Join(language == "en" ? ", " : "、", batch.Select(p =>
                    language == "en" ? CountyReadings.Value.GetValueOrDefault(names[p.Key], names[p.Key]) : names[p.Key]));
                var text = language switch
                {
                    "en" => $"Estimated intensity {group.Key}. {places}.",
                    "zh" => $"预测烈度{group.Key}度，{places}。",
                    _ when kana => $"ちゅうごくのよそくれつど{group.Key}、{places}。",
                    _ => $"中国の予測烈度{group.Key}、{places}。"
                };
                yield return simulated ? Simulation(text, language, kana) : text;
            }
        }
    }

    internal static string Simulation(string text, string language, bool kana) => language switch
    {
        "en" => "Simulation. " + text,
        "zh" => "模拟。" + text,
        _ => (kana ? "くんれんです。" : "訓練です。") + text
    };

    internal static string? Source(EarthquakeInformation info, string language, bool kana = false)
    {
        if (info.IsJmaFlash || string.IsNullOrWhiteSpace(info.Location))
            return null;
        static bool Valid(string text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture,
            out var number) && double.IsFinite(number) && number >= 0;
        var magnitude = info.Magnitude.Trim().TrimStart('M', 'Ｍ').Trim();
        var depth = info.Depth.Trim();
        if (depth.EndsWith("km", StringComparison.OrdinalIgnoreCase))
            depth = depth[..^2].Trim();
        var parts = new List<string>(3);
        var place = info.Location.Trim();
        if (place.Length > 160)
            return null;
        parts.Add(language switch
        {
            "zh" => $"震中位于{place}。",
            "en" => $"Epicenter: {EnglishPlace(place)}.",
            _ when kana => $"しんげんちは{Place(place, language, kana)}です。",
            _ => $"震源地は{place}です。"
        });
        if (Valid(magnitude))
            parts.Add(language switch
            {
                "zh" => $"震级{magnitude}级。",
                "en" => $"Magnitude {magnitude}.",
                _ => $"マグニチュードは{magnitude}。"
            });
        if (Valid(depth))
            parts.Add(language switch
            {
                "zh" => $"震源深度{depth}千米。",
                "en" => $"Depth {depth} kilometers.",
                _ when kana => $"しんげんのふかさは{depth}キロです。",
                _ => $"震源の深さは{depth}キロです。"
            });
        return string.Join(" ", parts);
    }

    internal static IEnumerable<string> Areas(IReadOnlyDictionary<string, byte> bands,
        IReadOnlyDictionary<string, string> mapNames, string language, int minimum = 3, bool kana = false)
    {
        var areas = bands.Where(p => p.Value >= minimum && p.Value <= 9)
            .Select(p => (Band: p.Value, Name: JmaObservations.AreaName(bands, p.Key) ?? mapNames.GetValueOrDefault(p.Key)))
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .OrderByDescending(p => p.Band).DistinctBy(p => p.Name);
        foreach (var group in areas.GroupBy(p => p.Band))
        {
            var level = Shindo.Labels[group.Key].Replace("-", "弱").Replace("+", language == "zh" ? "强" : "強");
            foreach (var batch in group.Chunk(12))
            {
                var names = string.Join(language == "en" ? ", " : "、", batch.Select(p => Place(p.Name!, language, kana)));
                yield return language == "en" ? $"Seismic intensity {EnglishBands[group.Key]}. {names}."
                    : language == "ja" && kana ? $"しんど{JapaneseBands[group.Key]}、{names}。"
                    : $"震度{level}、{names}。";
            }
        }
    }
}
