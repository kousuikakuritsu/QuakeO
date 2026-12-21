using System.Globalization;
using QuakeO.Models;
using Tomlyn.Model;

namespace QuakeO.Configuration;

internal sealed record LocationSettings(double Latitude, double Longitude,
    int FeltIntensity = 2, int StrongIntensity = 5, int FeltShindo = 1, int StrongShindo = 4,
    bool FitStrongAlert = false)
{
    public static LocationSettings? Parse(TomlTable table)
    {
        // Older files enable local alerts by supplying both coordinates.
        if (table.TryGetValue("enabled", out var enabled) && enabled is false)
            return null;

        double Number(string key) => table.TryGetValue(key, out var value) && value is long or double
            ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : double.NaN;

        var latitude = Number("latitude");
        var longitude = Number("longitude");
        if (latitude is not (>= -90 and <= 90) || longitude is not (>= -180 and <= 180))
            return null;

        int Intensity(string key, int fallback)
        {
            var value = Number(key);
            return value is >= 0 and <= 12 && value == Math.Truncate(value) ? (int)value : fallback;
        }

        int ShindoBand(string key, int fallback)
        {
            var value = table.TryGetValue(key, out var raw) && raw is string text
                ? Shindo.Parse(text.Replace('−', '-')) : Number(key);
            return Shindo.GetBand(value) ?? fallback;
        }

        var felt = Intensity("felt_intensity", 2);
        var shindo = ShindoBand("felt_shindo", 1);
        return new LocationSettings(latitude, longitude,
            felt, Math.Max(felt, Intensity("strong_intensity", 5)),
            shindo, Math.Max(shindo, ShindoBand("strong_shindo", 4)),
            table.TryGetValue("fit_strong_alert", out var fit) && fit is true);
    }
}
