using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

internal sealed class EarthquakeLifecycle(double? maximumAffectedRegionDistanceKm)
{
    public double? MaximumAffectedRegionDistanceKm { get; set; } = maximumAffectedRegionDistanceKm;
    private DateTimeOffset? _finalOrTimeout;
    public LocalForecast? Local { get; private set; }
    private int _lastCountdown = 11;
    private int _lastVoiceSecond = 101;
    private bool _arrivalHandled;
    private bool _warningAnnounced;

    public bool ShouldAnnounceWarning(Earthquake report)
    {
        if (_warningAnnounced || (report.Source == EarthquakeSource.Jma && !report.IsWarning))
            return false;
        _warningAnnounced = true;
        return true;
    }

    public void UpdateLocal(LocalForecast? forecast)
    {
        // A revised hypocenter may move the predicted arrival further away.
        // Re-arm the countdown without replaying ticks on a serial-only update.
        if (Local is { } previous && forecast is { } revised &&
            (revised.Arrival - previous.Arrival).TotalSeconds >= 1)
        {
            _lastCountdown = 11;
            _lastVoiceSecond = 101;
        }
        Local = forecast;
    }

    internal int? CountdownLine(DateTimeOffset now)
    {
        if (_arrivalHandled || Local is not { } local)
            return null;
        var seconds = local.SecondsLeft(now);
        if (seconds >= _lastVoiceSecond)
            return null;
        _lastVoiceSecond = seconds;
        return VoiceLines.Countdown(seconds);
    }

    // Sound state belongs to the event, even when another report takes focus.
    public EarthquakeSound? LocalSound(DateTimeOffset now)
    {
        if (Local is not { } local || _arrivalHandled)
            return null;
        var seconds = local.SecondsLeft(now);
        if (seconds == 0)
        {
            _arrivalHandled = true;
            // Never play a stale arrival when opening a late report or seeking in replay.
            if ((now - local.Arrival).TotalSeconds >= 1)
                return null;
            return local.Strong ? EarthquakeSound.ArrivedStrong : EarthquakeSound.Arrived;
        }
        if (seconds >= _lastCountdown)
            return null;
        _lastCountdown = seconds;
        return EarthquakeSound.Countdown;
    }

    public void Accept(Earthquake report, DateTimeOffset received, double timeoutSeconds)
    {
        if (report.Source != EarthquakeSource.Jma)
            return;

        // A late final must not restart an already running destruction countdown.
        if (report.IsFinal)
        {
            if (_finalOrTimeout is null || received < _finalOrTimeout)
                _finalOrTimeout = received;
        }
        else
        {
            _finalOrTimeout = received.AddSeconds(timeoutSeconds);
        }
    }

    public bool HasExpired(Earthquake quake, DateTimeOffset now, double delaySeconds)
    {
        // A site outside the map polygons may be reached later than any visible band.
        if (Local is { } local && (now - local.Arrival).TotalSeconds < delaySeconds)
            return false;
        if (MaximumAffectedRegionDistanceKm is null && Local is null)
            return false;
        if (quake.Source == EarthquakeSource.Jma &&
            (_finalOrTimeout is not { } start || (now - start).TotalSeconds < delaySeconds))
            return false;
        return MaximumAffectedRegionDistanceKm is not double radius ||
               WaveTravel.HasExpired(quake, radius, (now - quake.OriginTimeUtc).TotalSeconds, delaySeconds);
    }
}
