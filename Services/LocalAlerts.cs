using QuakeO.Configuration;
using QuakeO.Maps;

namespace QuakeO.Services;

internal static class LocalAlerts
{
    internal static EarthquakeSound? ForecastSound(LocalForecast? previous, LocalForecast? current)
        => current switch
        {
            { Strong: true } when previous is not { Strong: true } => EarthquakeSound.StrongShakeAlert,
            { Strong: false } when previous is null => EarthquakeSound.ShakeAlert,
            _ => null
        };

    internal static bool ShouldPopup(AppSettings settings, bool newWarning,
        LocalForecast? previous, LocalForecast? current)
        => (newWarning && settings.PopupOnEarthquakeWarning) || ForecastSound(previous, current) switch
        {
            EarthquakeSound.StrongShakeAlert => settings.PopupOnLocalStrong,
            EarthquakeSound.ShakeAlert => settings.PopupOnLocalFelt,
            _ => false
        };

    public static (LocalForecast? Forecast, EarthquakeSound? Sound) Advance(
        IReadOnlyList<EarthquakeLifecycle> events, DateTimeOffset now)
    {
        EarthquakeLifecycle? next = null;
        LocalForecast? latest = null;
        EarthquakeSound? sound = null;
        for (var i = 0; i < events.Count; i++)
        {
            var entry = events[i];
            if (entry.Local is not { } local)
                continue;
            if (local.Arrival > now)
            {
                if (next?.Local is not { } first || local.Arrival < first.Arrival ||
                    local.Arrival == first.Arrival && local.Band > first.Band)
                    next = entry;
                continue;
            }

            if (latest is not { } previous || local.Arrival > previous.Arrival ||
                local.Arrival == previous.Arrival && local.Band > previous.Band)
                latest = local;
            if (entry.LocalSound(now) is { } arrival &&
                (sound is null || arrival == EarthquakeSound.ArrivedStrong))
                sound = arrival;
        }

        // At a handoff, prioritize the arrival over a simultaneous countdown tick.
        var tick = next?.LocalSound(now);
        return (next?.Local ?? latest, sound ?? tick);
    }
}
