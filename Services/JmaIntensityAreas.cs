using System.Text.Json;

namespace QuakeO.Services;

internal static class JmaIntensityAreas
{
    // Complete membership from jp_eqinfo_0.01_simplified.geojson. Many Hokkaido
    // and Tokyo island names have no prefecture prefix.
    private static readonly Dictionary<string, string[]> Divisions = LoadDivisions();

    private static Dictionary<string, string[]> LoadDivisions()
    {
        using var stream = typeof(JmaIntensityAreas).Assembly.GetManifestResourceStream("QuakeO.JapanDivisions.ja.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream)!;
    }

    internal static IEnumerable<(byte Band, string Code, string Name)> Group(
        IReadOnlyDictionary<string, byte> bands, IReadOnlyDictionary<string, string> mapNames, int minimum)
    {
        // A flash can omit weaker areas. Require a reading from every area
        // before reducing the list, regardless of the caller's threshold.
        var merged = new Dictionary<string, (string Code, string Name)>(StringComparer.Ordinal);
        foreach (var (prefecture, codes) in Divisions)
        {
            if (!bands.TryGetValue(codes[0], out var band) || band < minimum || band > 9 ||
                !codes.All(code => bands.TryGetValue(code, out var value) && value == band))
                continue;

            foreach (var code in codes)
                merged.Add(code, (codes[0], prefecture));
        }

        // Preserve the bulletin order within a band. Use a stable representative
        // code for the regional headline even when an island is listed first.
        var emitted = new HashSet<(byte, string)>();
        foreach (var (code, band) in bands)
        {
            if (band < minimum || band > 9)
                continue;
            if (merged.TryGetValue(code, out var parent))
            {
                if (emitted.Add((band, parent.Name)))
                    yield return (band, parent.Code, parent.Name);
                continue;
            }
            var name = JmaObservations.AreaName(bands, code) ?? mapNames.GetValueOrDefault(code);
            if (!string.IsNullOrWhiteSpace(name) && emitted.Add((band, name)))
                yield return (band, code, name);
        }
    }
}
