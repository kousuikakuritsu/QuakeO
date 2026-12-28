using System.Globalization;
using QuakeO.Models;

namespace QuakeO.Services;

internal static class ReportSpeech
{
    private static readonly Lazy<Dictionary<string, string>> Places = new(() =>
    {
        using var stream = typeof(ReportSpeech).Assembly.GetManifestResourceStream("QuakeO.JapanPlaces.en.json")!;
        var names = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        return names.ToDictionary(k => k.Key.Normalize(System.Text.NormalizationForm.FormKC), k => k.Value);
    });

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

    private static readonly string[] EnglishBands =
        ["zero", "one", "two", "three", "four", "five lower", "five upper", "six lower", "six upper", "seven"];

    internal static string? Source(EarthquakeInformation info, string language)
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
            _ => $"震源地は、{place}です。"
        });
        if (Valid(magnitude))
            parts.Add(language switch
            {
                "zh" => $"震级{magnitude}级。",
                "en" => $"Magnitude {magnitude}.",
                _ => $"マグニチュードは、{magnitude}。"
            });
        if (Valid(depth))
            parts.Add(language switch
            {
                "zh" => $"震源深度{depth}千米。",
                "en" => $"Depth {depth} kilometers.",
                _ => $"震源の深さは、{depth}キロです。"
            });
        return string.Join(" ", parts);
    }

    internal static IEnumerable<string> Areas(IReadOnlyDictionary<string, byte> bands,
        IReadOnlyDictionary<string, string> mapNames, string language)
    {
        var areas = bands.Where(p => p.Value is >= 3 and <= 9)
            .Select(p => (Band: p.Value, Name: JmaObservations.AreaName(bands, p.Key) ?? mapNames.GetValueOrDefault(p.Key)))
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .OrderByDescending(p => p.Band).DistinctBy(p => p.Name);
        foreach (var group in areas.GroupBy(p => p.Band))
        {
            var level = Shindo.Labels[group.Key].Replace("-", "弱").Replace("+", language == "zh" ? "强" : "強");
            foreach (var batch in group.Chunk(12))
            {
                var names = string.Join(language == "en" ? ", " : "、", batch.Select(p => language == "en" ? EnglishPlace(p.Name!) : p.Name));
                yield return language == "en" ? $"Seismic intensity {EnglishBands[group.Key]}. {names}."
                    : $"震度{level}、{names}。";
            }
        }
    }
}
