using QuakeO.Maps;
using QuakeO.Models;
using static QuakeO.Services.VirtualTsunamiModel;

namespace QuakeO.Services;

// The JMA bulletin and gauge network share an event ID, never a source solution.
// Each event is corrected independently before merging the national display.
internal sealed class VirtualTsunamis(Lazy<VirtualOcean>? ocean)
{
    private enum Stage { SeekingFirst, Initial, Final, Measured }

    private sealed class Scenario
    {
        internal Task<TideGauges>? Instruments;
        internal TideGauges? Gauges;
        internal Earthquake? Latest;
        internal Stage Stage;
        internal readonly Queue<Earthquake> Candidates = [];
        internal bool RequiresEew;
        internal bool Finished;
        internal bool Failed;
        internal DateTimeOffset Due = DateTimeOffset.MaxValue;
        internal Task<Prediction[]>? Calculation;
        internal Earthquake? Computing;
        internal Prediction[] Forecasts = [];
        internal readonly Dictionary<string, Measurement> Readings = [];
        internal readonly List<Coast> Coasts = [];
        internal DateTimeOffset NextSample = DateTimeOffset.MaxValue;
    }

    private readonly record struct Coast(string Code, string Name, DateTimeOffset Arrival, double Height,
        Measurement? Reading);

    private readonly Dictionary<string, Scenario> _events = [];
    private readonly HashSet<string> _unresolved = [];
    private CancellationTokenSource? _stop;
    private TsunamiReport? _last;

    internal event Action<TsunamiReport?>? Updated;
    internal event Action<VirtualTsunamiFront[]>? FrontsChanged;
    internal event Action<Exception>? Failed;

    private void RefreshFronts() => FrontsChanged?.Invoke(
        _events.Values.Select(s => s.Gauges?.Front).OfType<VirtualTsunamiFront>().ToArray());

    internal void Begin(string eventId, Earthquake hidden)
    {
        // Register even a small, deep or inland exercise. Its inferred parameters
        // can be quite different, and only those may qualify it for a forecast.
        var scenario = new Scenario();
        _events.Add(eventId, scenario);
        if (ocean is null || !InRange(hidden))
            return;
        var token = (_stop ??= new CancellationTokenSource()).Token;
        scenario.Instruments = Task.Run(() => new TideGauges(ocean.Value, hidden, token), token);
    }

    internal void RequireEewForForecast(string eventId)
    {
        if (_events.TryGetValue(eventId, out var state))
            state.RequiresEew = true;
    }

    internal void Accept(Earthquake report, bool measured = false)
    {
        if (report is not { IsVirtualReport: true, Source: EarthquakeSource.Jma, EventId: { } id } ||
            !_events.TryGetValue(id, out var state) || state.Finished)
            return;

        // A distant earthquake bulletin is not an EEW. Only an actual JMA
        // warning or forecast for this event can enable seismic predictions.
        if (state.RequiresEew)
        {
            if (measured)
                return;
            state.RequiresEew = false;
        }

        if (!measured && !report.IsFinal)
        {
            // A plausible magnitude and depth alone do not guarantee a route to
            // a coast. Keep report order while the first candidates are checked.
            if (state.Stage == Stage.SeekingFirst && InRange(report))
                state.Candidates.Enqueue(report);
            return;
        }

        if (!measured && state.Stage is Stage.Final or Stage.Measured)
            return;

        // The final EEW can also withdraw a forecast. A later hypocenter
        // bulletin takes precedence even if a delayed EEW is still in flight.
        state.Stage = measured ? Stage.Measured : Stage.Final;
        state.Candidates.Clear();
        if (SameSolution(state.Computing, report))
            return;
        state.Computing = null;
        if (!state.Failed && SameSolution(state.Latest, report))
            return;
        // Fast-forward can deliver a final or measured solution before the
        // prepared first forecast was displayed. Do not flash a stale first page.
        if (state.Due != DateTimeOffset.MaxValue)
        {
            state.Latest = null;
            state.Forecasts = [];
            state.Due = DateTimeOffset.MaxValue;
        }
        state.Candidates.Enqueue(report);
    }

    private static bool SameSolution(Earthquake? previous, Earthquake report) =>
        previous is not null && previous.Latitude == report.Latitude && previous.Longitude == report.Longitude &&
        previous.Magnitude == report.Magnitude && previous.DepthKm == report.DepthKm &&
        previous.OriginTimeUtc == report.OriginTimeUtc;

    internal void Finish(string eventId)
    {
        if (_events.TryGetValue(eventId, out var state))
            state.Finished = true;
    }

    internal bool IsUnresolved(string eventId) =>
        _unresolved.Contains(eventId) ||
        (_events.TryGetValue(eventId, out var state) && state.Coasts.Count == 0 &&
         (state.Failed || state.Latest is null || state.Due != DateTimeOffset.MaxValue ||
          state.Candidates.Count != 0 || state.Calculation is not null));

    internal TsunamiLevel? LevelFor(string eventId)
    {
        if (!_events.TryGetValue(eventId, out var state) || state.Coasts.Count == 0)
            return null;
        return Classify(state.Coasts.Max(c => c.Height)).Level;
    }

    internal static (TsunamiLevel Level, string Height) Classify(double meters) => meters switch
    {
        > 10 => (TsunamiLevel.MajorWarning, Strings.TsunamiAboveTen),
        > 5 => (TsunamiLevel.MajorWarning, "10 m"),
        > 3 => (TsunamiLevel.MajorWarning, "5 m"),
        > 1 => (TsunamiLevel.Warning, "3 m"),
        >= 0.2 => (TsunamiLevel.Advisory, "1 m"),
        _ => (TsunamiLevel.Forecast, Strings.TsunamiBelowAdvisory)
    };

    internal void Advance(DateTimeOffset now)
    {
        var changed = false;
        foreach (var (id, state) in _events)
        {
            Poll(state, now);
            // An offshore event may have no EEW and still have an active
            // station network. Listen independently of its reporting lifetime.
            var gaugesOnly = (state.RequiresEew || state.Finished) && state.Latest is null &&
                             state.Calculation is null && state.Candidates.Count == 0;
            if (gaugesOnly && state.Gauges is { HasPendingReadings: true } gauges)
            {
                if (gauges.HasNewReadings(now))
                    state.NextSample = now;
                else if (state.NextSample == DateTimeOffset.MaxValue)
                    continue;
            }
            if (now >= state.Due || (state.Due == DateTimeOffset.MaxValue && now >= state.NextSample))
            {
                state.Due = DateTimeOffset.MaxValue;
                var hadCoasts = state.Coasts.Count > 0;
                Correct(state, now);
                changed |= hadCoasts || state.Coasts.Count > 0;
            }
            if (state.Finished && state.Instruments is null && state.Calculation is null &&
                state.Candidates.Count == 0 && state.Due == DateTimeOffset.MaxValue && state.NextSample == DateTimeOffset.MaxValue)
            {
                // A failed route calculation must not turn into a no-risk
                // ticker message when the seismic network retires.
                if (state.Failed)
                    _unresolved.Add(id);
                _events.Remove(id);
                if (state.Gauges?.Front is not null)
                    RefreshFronts();
            }
        }
        if (changed)
            Publish(now);
    }

    private void Poll(Scenario state, DateTimeOffset now)
    {
        if (state.Instruments is { IsCompleted: true } instruments)
        {
            state.Instruments = null;
            if (instruments.IsCompletedSuccessfully)
            {
                state.Gauges = instruments.Result;
                if (state.Gauges.Front is not null)
                    RefreshFronts();
                if (state.Latest is not null && state.Due == DateTimeOffset.MaxValue && state.Calculation is null)
                    state.NextSample = now;
            }
            else if (instruments.Exception is { } error)
                Failed?.Invoke(error.GetBaseException());
        }

        if (state.Calculation is { IsCompleted: true } task)
        {
            state.Calculation = null;
            if (task.IsCompletedSuccessfully && state.Computing is { } computed)
            {
                if (state.Stage != Stage.SeekingFirst || task.Result.Length > 0)
                    SelectForecast(state, computed, task.Result);
            }
            else if (task.Exception is { } error)
            {
                state.Failed = true;
                Failed?.Invoke(error.GetBaseException());
            }
            state.Computing = null;
        }
        if (state.Calculation is not null || !state.Candidates.TryDequeue(out var solution))
            return;
        if (!InRange(solution))
        {
            SelectForecast(state, solution, []);
            return;
        }
        if (ocean is null)
        {
            state.Failed = true;
            return;
        }
        var token = (_stop ??= new CancellationTokenSource()).Token;
        state.Computing = solution;
        state.Calculation = Task.Run(() => Forecast(ocean.Value, solution, token), token);
    }

    private static void SelectForecast(Scenario state, Earthquake solution, Prediction[] forecasts)
    {
        if (state.Stage == Stage.SeekingFirst)
        {
            state.Stage = Stage.Initial;
            state.Candidates.Clear();
        }
        state.Latest = solution;
        state.Forecasts = forecasts;
        state.Failed = false;
        // Compute ahead of time but release the first forecast only two minutes
        // after the selected report's inferred origin. Revisions cannot move it.
        state.Due = state.Stage == Stage.Measured || state.Coasts.Count > 0
            ? DateTimeOffset.MinValue : solution.OriginTimeUtc.AddMinutes(2);
    }

    private static void Correct(Scenario state, DateTimeOffset now)
    {
        state.Coasts.Clear();
        state.Readings.Clear();
        var monitoring = state.Gauges?.Sample(now, state.Readings) == true;

        // Estimate common travel-time and amplitude errors from this earthquake
        // only. Do not extrapolate a single instrument's local amplification.
        var delays = new List<double>();
        var ratios = new List<double>();
        foreach (var f in state.Forecasts)
        {
            if (now >= f.Expires || !state.Readings.TryGetValue(f.Code, out var reading))
                continue;
            delays.Add((reading.First - f.Arrival).TotalSeconds);
            var ratio = (double)reading.Height / f.Height;
            if (ratio > 1 || now >= reading.First.AddMinutes(20))
                ratios.Add(ratio);
        }
        var shift = delays.Count >= 2 ? Math.Clamp(Median(delays), -300, 300) : 0;
        var factor = ratios.Count >= 2 ? Math.Sqrt(Math.Clamp(Median(ratios), 0.25, 4)) : 1;

        foreach (var f in state.Forecasts)
        {
            if (now >= f.Expires)
                continue;
            if (state.Readings.Remove(f.Code, out var reading))
            {
                // A small first wave is not a peak. Allow a downward revision
                // only after the exercise's 20-minute observation window.
                var measured = (double)reading.Height;
                var height = now < reading.First.AddMinutes(20) ? f.Height : (f.Height + measured) / 2;
                state.Coasts.Add(new Coast(f.Code, f.Name, reading.First, Math.Max(measured, height), reading));
            }
            else
            {
                state.Coasts.Add(new Coast(f.Code, f.Name, f.Arrival.AddSeconds(shift), f.Height * factor, null));
            }
        }
        // The seismic solution can miss a coastline altogether. A gauge can
        // add it, and a later relocation cannot erase a measured maximum.
        foreach (var reading in state.Readings.Values)
            if (now < reading.MaximumAt.AddHours(1))
                state.Coasts.Add(new Coast(reading.Code, reading.Name, reading.First, (double)reading.Height, reading));

        state.NextSample = monitoring || state.Coasts.Count > 0 ? now.AddMinutes(1) : DateTimeOffset.MaxValue;
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return (values[(values.Count - 1) / 2] + values[mid]) / 2;
    }

    private void Publish(DateTimeOffset now)
    {
        var areas = new List<TsunamiArea>();
        var observations = new List<TsunamiObservation>();
        foreach (var zone in _events.Values.SelectMany(s => s.Coasts).GroupBy(c => c.Code))
        {
            var eta = zone.Min(c => c.Arrival);
            var meters = zone.Max(c => c.Height);
            var (level, height) = Classify(meters);
            var name = zone.First().Name;
            Measurement? highest = null;
            DateTimeOffset? first = null;
            foreach (var coast in zone)
            {
                if (coast.Reading is not { } reading)
                    continue;
                if (first is null || reading.First < first)
                    first = reading.First;
                if (highest is null || reading.Height > highest.Value.Height)
                    highest = reading;
            }
            if (highest is { } peak)
                observations.Add(new TsunamiObservation(Strings.FictionalJma, name, "", "", true,
                    first, peak.MaximumAt, peak.Height));
            var arrival = first.HasValue ? TsunamiArea.Confirmed : TsunamiArea.FormatArrival(eta, now.ToJapanTime().Date);
            areas.Add(new TsunamiArea(zone.Key, name, level, arrival, height)
            {
                FirstWaveAt = first ?? eta,
                VirtualHeightMeters = meters
            });
        }
        if (areas.Count == 0)
        {
            if (_last is null)
                return;
            _last = null;
            Updated?.Invoke(null);
            return;
        }
        var snapshot = TsunamiSimulation.CreateReport(areas, now) with
        {
            IsVirtual = true,
            EventIds = _events.Where(p => p.Value.Coasts.Count > 0).Select(p => p.Key).ToArray(),
            Observations = observations.ToArray()
        };
        if (_last is not null && _last.Areas.SequenceEqual(snapshot.Areas) &&
            _last.Observations.SequenceEqual(snapshot.Observations) && _last.EventIds.SequenceEqual(snapshot.EventIds))
            return;
        _last = snapshot;
        Updated?.Invoke(snapshot);
    }

    internal void Clear()
    {
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
        _events.Clear();
        FrontsChanged?.Invoke([]);
        _unresolved.Clear();
        _last = null;
    }
}
