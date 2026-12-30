using QuakeO.Models;

namespace QuakeO.Services;

internal sealed class TsunamiSoundState
{
    // Accessed under VoicePlayer's queue lock. A new event gets a fresh history.
    internal Dictionary<TsunamiSpeech.ObservationKey, decimal> SpokenPeaks { get; set; } = [];

    internal Dictionary<string, TsunamiArea> SpokenForecasts { get; } = [];
    internal DateTimeOffset ForecastScriptTime { get; set; }

    private TsunamiReport? _lastActive;

    private TsunamiReport? _lastForecast;
    internal TsunamiReport? Previous => _lastActive ?? _lastForecast;

    public EarthquakeSound? Accept(TsunamiReport report, DateTimeOffset now)
        => Accept(report, now, out _);

    internal EarthquakeSound? Accept(TsunamiReport report, DateTimeOffset now, out int? voice)
    {
        voice = null;
        var status = report.StatusAt(now);
        if (status is TsunamiStatus.Cleared or TsunamiStatus.ForecastOnly or TsunamiStatus.NoneReported)
        {
            var wasActive = _lastActive is not null;
            if (_lastActive is not null)
                voice = VoiceLines.Clear(_lastActive);
            else if (status == TsunamiStatus.ForecastOnly && _lastForecast?.SameBulletin(report) != true)
                voice = VoiceLines.Forecast;
            _lastForecast = status == TsunamiStatus.ForecastOnly ? report : null;
            _lastActive = null;
            return wasActive ? EarthquakeSound.TsunamiClear : null;
        }

        // An interruption or trust timeout cannot confirm a downgrade or all-clear.
        if (status != TsunamiStatus.Active || _lastActive?.SameBulletin(report) == true)
            return null;

        // The parser orders the nationwide snapshot from highest to lowest level.
        var previous = _lastActive?.Areas[0].Level ?? TsunamiLevel.Forecast;
        voice = VoiceLines.Tsunami(_lastActive, report);
        _lastForecast = null;
        _lastActive = report;
        var highest = report.Areas[0].Level;
        return highest >= TsunamiLevel.Warning && highest > previous
            ? EarthquakeSound.TsunamiAlert
            : EarthquakeSound.TsunamiUpdate;
    }
}
