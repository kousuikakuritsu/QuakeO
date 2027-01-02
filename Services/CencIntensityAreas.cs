using System.Globalization;
using System.Text.Json;

namespace QuakeO.Services;

internal static class CencIntensityAreas
{
    internal readonly record struct Area(byte Band, string Code, string Name, string? Parent = null)
    {
        internal string DisplayName => Parent + Name;
    }

    // Province names come from china_provinces.geojson. Prefecture names come from
    // https://github.com/modood/Administrative-divisions-of-China/blob/master/dist/cities.json
    // Omit placeholders such as 市辖区 and 省直辖县级行政区划.
    private static readonly Dictionary<int, string> DivisionNames = LoadNames();

    private static Dictionary<int, string> LoadNames()
    {
        using var stream = typeof(CencIntensityAreas).Assembly.GetManifestResourceStream("QuakeO.ChinaDivisions.zh.json")!;
        return JsonSerializer.Deserialize<Dictionary<int, string>>(stream)!;
    }

    private static int Prefecture(string code)
    {
        // The county map stores these island groups separately from the Sansha polygon.
        if (code is "xisha_" or "nansha")
            return 4603;
        return code.Length == 6 && int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var county)
            ? county / 100 : 0;
    }

    internal static IEnumerable<Area> Group(
        IReadOnlyDictionary<string, byte> bands, IReadOnlyDictionary<string, string> counties, int minimum)
    {
        // Forecasts omit zeroes. Check every mapped county before filtering for display or speech.
        var uniform = new Dictionary<int, byte>(DivisionNames.Count);
        var nameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (code, name) in counties)
        {
            var city = Prefecture(code);
            if (city == 0)
                continue;
            var band = bands.GetValueOrDefault(code);
            Include(city, band);
            Include(city / 100, band);
            if (band >= minimum && band <= 12)
                nameCounts[name] = nameCounts.GetValueOrDefault(name) + 1;
        }

        var emitted = new HashSet<int>();
        foreach (var (code, band) in bands)
        {
            if (band < minimum || band > 12 || !counties.TryGetValue(code, out var name))
                continue;

            var city = Prefecture(code);
            var province = city / 100;
            if (uniform.GetValueOrDefault(province) == band && DivisionNames.TryGetValue(province, out var provinceName))
            {
                if (emitted.Add(province))
                    yield return new Area(band, code, provinceName);
            }
            else if (uniform.GetValueOrDefault(city) == band && DivisionNames.TryGetValue(city, out var cityName))
            {
                if (emitted.Add(city))
                    yield return new Area(band, code, cityName);
            }
            else if (!string.IsNullOrWhiteSpace(name) && name != code && !name.All(char.IsAsciiDigit))
            {
                var parent = nameCounts.GetValueOrDefault(name) > 1
                    ? DivisionNames.GetValueOrDefault(city) ?? DivisionNames.GetValueOrDefault(province)
                    : null;
                yield return new Area(band, code, name, parent);
            }
        }

        void Include(int id, byte band)
        {
            if (!uniform.TryAdd(id, band) && uniform[id] != band)
                uniform[id] = 0;
        }
    }
}
