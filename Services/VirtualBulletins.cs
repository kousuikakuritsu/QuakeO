using System.Globalization;
using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

// Per event and agency. Only arrived S readings enter the area maxima.
// The exercise origin sets only the publication deadlines. Location and
// reported origin time still come from the instruments.
internal sealed class VirtualBulletins(IntensityRegionLayer layer, string eventId, VirtualNetwork.Signal[] signals,
    DateTimeOffset exerciseOrigin)
{
    // JMA: https://www.jma.go.jp/jma/kishou/know/faq/faq27.html
    private readonly DateTimeOffset _flashTarget = exerciseOrigin.AddSeconds(90);
    private readonly DateTimeOffset _detailTarget = exerciseOrigin.AddMinutes(5);
    // Exercise collection windows measured from the first S arrival.
    private readonly int _collectionSeconds = layer.Scale switch
    {
        IntensityRegionScale.JapanShindo => 30,
        IntensityRegionScale.TaiwanCwa => 120,
        _ => 150
    };
    private readonly bool _japan = layer.Scale == IntensityRegionScale.JapanShindo;
    private readonly bool _mainland = layer.Scale == IntensityRegionScale.ChinaMacroseismic;
    private readonly VirtualNetwork.Signal[] _arrivals = signals.OrderBy(s => s.S).ToArray();
    private readonly Dictionary<string, byte> _peaks = new(StringComparer.Ordinal);
    private readonly PriorityQueue<int, long> _rising = new();
    private int _received;
    private DateTimeOffset? _flashDue;
    private DateTimeOffset? _flashIssued;
    private DateTimeOffset _nextRevision;
    private Task<Earthquake?>? _location;
    private EarthquakeInformation? _detail;
    private int _attempted;
    private bool _changed;

    // An F9 event may start with all waves already past the stations. Keep it
    // until the pending flash and the last possible relocation are processed.
    internal bool AwaitingReport => _location is not null ||
        _changed && _detail is not null ||
        (_detail is null && _peaks.Count > 0 &&
         ((_flashDue.HasValue && !_flashIssued.HasValue) || (_received >= 3 && _received > _attempted)));

    private void Collect(int index, DateTimeOffset now)
    {
        ref readonly var sensor = ref _arrivals[index];
        if (sensor.AreaCode is not { } code)
            return;
        var band = (byte)sensor.Observed(now);
        if (_japan && band >= 3)
        {
            var due = sensor.Reached(3).AddSeconds(15);
            if (_flashDue is null || due < _flashDue)
                _flashDue = due;
        }
        if (band > _peaks.GetValueOrDefault(code))
        {
            _peaks[code] = band;
            _changed = true;
        }
        if (band < sensor.Peak)
            _rising.Enqueue(index, sensor.Reached(band + 1).UtcTicks);
    }

    internal EarthquakeInformation? Advance(DateTimeOffset now, Earthquake? previous, CancellationToken token)
    {
        // Wake each instrument only at a band crossing. On a clock jump,
        // read its running maximum once instead of replaying every step.
        while (_rising.TryPeek(out var index, out var ticks) && ticks <= now.UtcTicks)
        {
            _rising.Dequeue();
            Collect(index, now);
        }
        while (_received < _arrivals.Length && _arrivals[_received].S <= now)
            Collect(_received++, now);

        if (_peaks.Count == 0)
            return null;
        if (_flashIssued is null && _detail is null && _flashDue is { } due)
        {
            if (now < _flashTarget || now < due)
                return null;
            _flashIssued = now;
            var strong = _peaks.Where(p => p.Value >= 3).ToDictionary();
            return new EarthquakeInformation(eventId, EarthquakeInformation.FlashTitle, "", "", "",
                Shindo.Labels[strong.Values.Max()], null, double.NaN, double.NaN,
                signals[0].P, now, EarthquakeSource.Jma, now)
            {
                IsVirtual = true,
                Observations = strong
            };
        }

        if (_detail is null)
        {
            // Keep the station collection window even for late arrivals. When
            // F9 starts past both deadlines, leave the flash time to be read.
            if (now < _arrivals[0].S.AddSeconds(_collectionSeconds) ||
                (_japan && (now < _detailTarget || now < _flashIssued?.AddSeconds(30))))
                return null;
            if (_location is null && _received >= 3 && _received > _attempted)
            {
                // Relocate with the observations now available, even if there
                // was no successful early warning. No F9 source is passed in.
                _attempted = _received;
                var picks = VirtualNetwork.ReadPicks(signals, now, out _);
                _location = Task.Run(() => VirtualLocator.Locate(picks, layer, previous, token), token);
            }
            if (_location is not { IsCompleted: true } task)
                return null;
            _location = null;
            var quake = task.GetAwaiter().GetResult() ?? previous;
            if (quake is null)
                return null;
            var title = quake.Source switch
            {
                EarthquakeSource.Jma => EarthquakeInformation.DetailTitle,
                EarthquakeSource.Cwa => Strings.CwaReport,
                _ => Strings.CencEvent
            };
            _detail = new EarthquakeInformation(eventId, title, quake.Title,
                quake.Magnitude.ToString("F1", CultureInfo.InvariantCulture),
                FormattableString.Invariant($"{quake.DepthKm:0}km"),
                _mainland ? layer.EstimateAtPoint(quake, 0, -1).ToString(CultureInfo.InvariantCulture) : null,
                _mainland ? Strings.CencAutomatic : null, quake.Latitude, quake.Longitude,
                quake.OriginTimeUtc, now, quake.Source, now)
            { IsVirtual = true };
        }

        if (!_changed || (now < _nextRevision && (_received < _arrivals.Length || _rising.Count > 0)))
            return null;
        _changed = false;
        _nextRevision = now.AddSeconds(5);
        // CENC keeps the epicentral intensity. JMA and CWA report the highest
        // observed band across their own areas, including late arrivals.
        _detail = _detail with
        {
            PublishedAtUtc = now,
            ReportTimeUtc = now,
            MaximumIntensity = _mainland ? _detail.MaximumIntensity : Shindo.Labels[_peaks.Values.Max()],
            Observations = new Dictionary<string, byte>(_peaks)
        };
        return _detail;
    }
}
