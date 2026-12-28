using System.Globalization;
using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

// Zero-based indices in Voices/QuakeO.txt. Shindo bands 5..9 include both split levels.
internal static class VoiceLines
{
    internal const int Forecast = 11;
    internal const int Observations = 12;
    internal const int NewAlert = 14;
    internal const int Cancelled = 39;

    internal static int? Local(EarthquakeSound sound) => sound switch
    {
        EarthquakeSound.ShakeAlert => 15,
        EarthquakeSound.StrongShakeAlert => 16,
        EarthquakeSound.Arrived => 37,
        EarthquakeSound.ArrivedStrong => 38,
        _ => null
    };

    internal static int? Countdown(int seconds) => seconds switch
    {
        >= 20 and <= 100 when seconds % 10 == 0 => 27 - seconds / 10,
        15 => 26,
        >= 1 and <= 10 => 37 - seconds,
        _ => null
    };

    internal static int? Information(EarthquakeInformation info)
    {
        if (info.Source != EarthquakeSource.Jma)
            return null;

        var band = Shindo.ConfiguredBand(info.MaximumIntensity);
        if (band is null && info.Observations is { Count: > 0 } areas)
            band = areas.Values.Max();
        if (band is >= 1 and <= 9)
            return 40 + band;

        if (band.HasValue || info.IsJmaFlash || !double.IsFinite(info.Latitude) || !double.IsFinite(info.Longitude))
            return null;
        var text = info.Magnitude.AsSpan().Trim().TrimStart('M').TrimStart('Ｍ');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var magnitude) ||
            !double.IsFinite(magnitude))
            return null;
        var overseas = info.Title.Contains("遠地") || info.Location.Contains("海外") ||
                       !WaveTravel.IsJapan(info.Latitude, info.Longitude);
        if (overseas)
            return magnitude >= 7 ? 50 : null;
        return magnitude >= 5 ? 40 : null;
    }

    internal static int Clear(TsunamiReport previous)
    {
        var highest = previous.Areas[0].Level;
        if (previous.Areas.Any(area => area.Level != TsunamiLevel.Forecast && area.Level != highest))
            return 13;
        return highest switch
        {
            TsunamiLevel.MajorWarning => 2,
            TsunamiLevel.Warning => 6,
            _ => 10
        };
    }

    internal static int Tsunami(TsunamiReport? previous, TsunamiReport report)
    {
        var level = report.Areas[0].Level;
        var before = previous?.Areas[0].Level ?? TsunamiLevel.Forecast;
        if (previous is not null && before == level &&
            report.Observations.Any(o => o.HasMeasuredHeight) &&
            !previous.Observations.SequenceEqual(report.Observations) &&
            previous.Areas.Length == report.Areas.Length &&
            previous.Areas.Zip(report.Areas).All(pair =>
                pair.First.Code == pair.Second.Code && pair.First.Level == pair.Second.Level))
            return Observations;
        return level switch
        {
            TsunamiLevel.MajorWarning => level == before ? 1 : 0,
            TsunamiLevel.Warning => level < before ? 5 : level == before ? 4 : 3,
            _ => level < before ? 9 : level == before ? 8 : 7
        };
    }
}
