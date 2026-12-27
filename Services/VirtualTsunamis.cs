using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

// Separate lifetime from the seismic waves: the last coastal reading can be
// hours after the EEW has ended. Nothing is sent to the live JMA/Wolfx clients.
internal sealed class VirtualTsunamis(Lazy<VirtualOcean>? ocean)
{
    private sealed record Wave(string? EventId, string Code, string Name, DateTimeOffset Issue, DateTimeOffset Estimated,
        double Forecast, DateTimeOffset First, DateTimeOffset Crest, double Peak, DateTimeOffset End);

    private readonly List<(string? EventId, Task<List<Wave>> Calculation)> _pending = [];
    private readonly HashSet<string> _failed = [];
    private readonly List<Wave> _waves = [];
    private CancellationTokenSource? _stop;
    private DateTimeOffset _next = DateTimeOffset.MaxValue;
    private TsunamiReport? _last;

    internal event Action<TsunamiReport?>? Updated;
    internal event Action<Exception>? Failed;

    internal void Add(Earthquake source)
    {
        if (source.Magnitude < 6.5 || source.DepthKm >= 100 ||
            source.Latitude is < 19 or > 50 || source.Longitude is < 117 or > 155)
            return;
        if (ocean is null)
        {
            if (source.EventId is not null)
                _failed.Add(source.EventId);
            return;
        }
        var token = (_stop ??= new CancellationTokenSource()).Token;
        _pending.Add((source.EventId, Task.Run(() => Generate(ocean.Value, source, token), token)));
    }

    private static List<Wave> Generate(VirtualOcean sea, Earthquake source, CancellationToken token)
    {
        // Synthetic attenuation for training only. No fault plane, seafloor
        // displacement, tide or measured bathymetry is available in the F9 input.
        var m = Math.Min(9.5, source.Magnitude);
        var amplitude = 0.6 * Math.Pow(10, (m - 7) * 0.85) * Math.Pow(1 - Math.Max(0, source.DepthKm) / 100, 2);
        var routes = sea.Routes(source.Latitude, source.Longitude, 3600 * Math.Clamp(m - 5.5, 1, 4), token);
        if (!routes.Any(r => r.Km <= 600))
            return [];

        var issue = source.OriginTimeUtc.AddMinutes(2);
        var waves = new List<Wave>();
        foreach (var route in routes)
        {
            // Indirect routes around headlands/islands lose additional energy.
            var path = Math.Pow(65 / (65 + route.Km), 0.85) * Math.Exp(-route.Km / 1100 - route.DetourKm / 105);
            var height = amplitude * path;
            if (height < 0.05)
                continue;

            // One virtual tide gauge per forecast area. Its first reading and
            // maximum need not match the forecast for the entire coastline.
            var phase = route.Km * 0.29 + route.Seconds * 0.017 + source.Longitude;
            var seconds = Math.Max(60, route.Seconds + 60);
            var eta = source.OriginTimeUtc.AddSeconds(seconds);
            var first = source.OriginTimeUtc.AddSeconds(seconds * (1 + 0.08 * Math.Sin(phase)) + 50);
            var crest = first.AddMinutes(12 + 6 * Math.Cos(phase));
            var peak = height * (0.85 + 0.32 * Math.Sin(phase * 2));
            var end = crest.AddMinutes(45 + 30 * (m - 6.5));
            waves.Add(new Wave(source.EventId, route.Code, route.Name, issue, eta, height, first, crest, peak, end));
        }
        return waves;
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

    // Do not turn a pending or failed simulation into an all-clear.
    internal bool IsUnresolved(string eventId)
    {
        foreach (var pending in _pending)
            if (pending.EventId == eventId)
                return true;
        return _failed.Contains(eventId);
    }

    // The coast panel combines all scenarios. A JMA detail page belongs to just one.
    internal TsunamiLevel? LevelFor(string eventId, DateTimeOffset now)
    {
        var peak = 0d;
        foreach (var wave in _waves)
            if (wave.EventId == eventId && wave.Issue <= now && now < wave.End)
                peak = Math.Max(peak, wave.Forecast);
        return peak > 0 ? Classify(peak).Level : null;
    }

    internal void Advance(DateTimeOffset now)
    {
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            var (eventId, task) = _pending[i];
            if (!task.IsCompleted)
                continue;
            _pending.RemoveAt(i);
            if (task.IsCompletedSuccessfully)
            {
                _waves.AddRange(task.Result);
                foreach (var wave in task.Result)
                    if (wave.Issue < _next)
                        _next = wave.Issue;
            }
            else if (task.Exception is { } error)
            {
                if (eventId is not null)
                    _failed.Add(eventId);
                Failed?.Invoke(error.GetBaseException());
            }
        }
        if (now < _next)
            return;

        // Batch new observations so a large wave train cannot restart the
        // pager or play an update sound on every frame. New events bypass it.
        _waves.RemoveAll(w => now >= w.End);
        _next = DateTimeOffset.MaxValue;
        foreach (var wave in _waves)
        {
            var due = now < wave.Issue ? wave.Issue : now.AddMinutes(1);
            if (due < _next)
                _next = due;
        }
        var areas = new List<TsunamiArea>();
        var observations = new List<TsunamiObservation>();
        foreach (var zone in _waves.Where(w => w.Issue <= now).GroupBy(w => w.Code))
        {
            var eta = zone.Min(w => w.Estimated);
            var first = zone.Min(w => w.First);
            var name = zone.First().Name;
            var meters = zone.Max(w => w.Forecast);
            var (level, height) = Classify(meters);
            var arrival = first <= now ? TsunamiArea.Confirmed : TsunamiArea.FormatArrival(eta, now.ToJapanTime().Date);
            areas.Add(new TsunamiArea(zone.Key, name, level, arrival, height)
            {
                FirstWaveAt = eta,
                VirtualHeightMeters = meters
            });
            if (now < first)
                continue;
            var highest = zone.Where(w => w.First <= now).Select(w => Reading(w, now)).MaxBy(r => r.Height);
            observations.Add(new TsunamiObservation(Strings.FictionalJma, name, "", "", true,
                first, highest.Time, highest.Height));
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
            Observations = observations.ToArray()
        };
        if (_last is not null && _last.Areas.SequenceEqual(snapshot.Areas) &&
            _last.Observations.SequenceEqual(snapshot.Observations))
            return;
        _last = snapshot;
        Updated?.Invoke(snapshot);
    }

    private static (DateTimeOffset Time, decimal Height) Reading(Wave wave, DateTimeOffset now)
    {
        var middle = wave.First + (wave.Crest - wave.First) / 2;
        var at = now >= wave.Crest ? wave.Crest : now >= middle ? middle : wave.First;
        var fraction = at == wave.Crest ? 1 : at == middle ? 0.68 : 0.32;
        return (at, Math.Max(0.01m, Math.Round((decimal)(wave.Peak * fraction), 2)));
    }

    internal void Clear()
    {
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
        _pending.Clear();
        _failed.Clear();
        _waves.Clear();
        _next = DateTimeOffset.MaxValue;
        _last = null;
    }
}
