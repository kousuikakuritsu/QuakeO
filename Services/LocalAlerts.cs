using QuakeO.Configuration;
using QuakeO.Maps;

namespace QuakeO.Services;

internal static class LocalAlerts
{
    internal static int? StrongFocusIndex(IReadOnlyList<EarthquakeLifecycle> events, DateTimeOffset now)
    {
        if (events.Count < 2)
            return null;

        int? index = null;
        LocalForecast? selected = null;
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Local is not { Strong: true } candidate || candidate.Arrival <= now)
                continue;

            if (selected is { } current && !TakesPriority(candidate, current, now))
                continue;
            selected = candidate;
            index = i;
        }
        return index;
    }

    private static bool TakesPriority(LocalForecast candidate, LocalForecast current, DateTimeOffset now)
    {
        if (candidate.Arrival == current.Arrival)
            return candidate.Band > current.Band;
        if (current.Arrival <= now)
            return candidate.Arrival > current.Arrival;
        return candidate.Arrival > now && candidate.Arrival < current.Arrival;
    }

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
        IReadOnlyList<EarthquakeLifecycle> events, DateTimeOffset now, VoicePlayer? voice = null)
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
                if (next?.Local is not { } first || TakesPriority(local, first, now))
                    next = entry;
                continue;
            }

            if (latest is not { } previous || TakesPriority(local, previous, now))
                latest = local;
            if (entry.LocalSound(now) is { } arrival &&
                (sound is null || arrival == EarthquakeSound.ArrivedStrong))
                sound = arrival;
        }

        // At a handoff, prioritize the arrival over a simultaneous countdown tick.
        var tick = next?.LocalSound(now);
        if (sound.HasValue)
            voice?.Speak(VoiceLines.Local(sound.Value));
        else if (next is not null)
            voice?.Speak(next.CountdownLine(now), next);
        return (next?.Local ?? latest, sound ?? tick);
    }
}
