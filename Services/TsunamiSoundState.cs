using QuakeO.Models;

namespace QuakeO.Services;

internal sealed class TsunamiSoundState
{
    private TsunamiReport? _lastActive;

    public EarthquakeSound? Accept(TsunamiReport report, DateTimeOffset now)
    {
        var status = report.StatusAt(now);
        if (status is TsunamiStatus.Cleared or TsunamiStatus.ForecastOnly or TsunamiStatus.NoneReported)
        {
            var wasActive = _lastActive is not null;
            _lastActive = null;
            return wasActive ? EarthquakeSound.TsunamiClear : null;
        }

        // An interruption or trust timeout cannot confirm a downgrade or all-clear.
        if (status != TsunamiStatus.Active || _lastActive?.SameBulletin(report) == true)
            return null;

        // The parser orders the nationwide snapshot from highest to lowest level.
        var previous = _lastActive?.Areas[0].Level ?? TsunamiLevel.Forecast;
        _lastActive = report;
        var highest = report.Areas[0].Level;
        return highest >= TsunamiLevel.Warning && highest > previous
            ? EarthquakeSound.TsunamiAlert
            : EarthquakeSound.TsunamiUpdate;
    }
}
