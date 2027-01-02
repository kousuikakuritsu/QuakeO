using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

// Training model only. The same ocean grid is used for two independent runs:
// the seismic solution predicts coastlines, the hidden source drives instruments.
internal static class VirtualTsunamiModel
{
    internal readonly record struct Prediction(string Code, string Name, DateTimeOffset Arrival, double Height,
        DateTimeOffset Expires);
    internal readonly record struct Measurement(string Code, string Name, DateTimeOffset First,
        DateTimeOffset MaximumAt, decimal Height);

    internal static bool InRange(Earthquake q) =>
        double.IsFinite(q.Magnitude) && q.Magnitude >= 6.5 && q.DepthKm is >= 0 and < 100 &&
        q.Latitude is >= -85 and <= 85 && q.Longitude is >= -180 and <= 180;

    private static double SourceAmplitude(Earthquake q) =>
        0.6 * Math.Pow(10, (Math.Min(9.5, q.Magnitude) - 7) * 0.85) * Math.Pow(1 - Math.Max(0, q.DepthKm) / 100, 2);

    private static IEnumerable<(VirtualOcean.Route Route, double Height)> Propagate(
        VirtualOcean sea, Earthquake q, CancellationToken token, VirtualTsunamiFront? front = null)
    {
        // Synthetic attenuation. The map contains neither measured bathymetry nor a fault plane.
        if (!InRange(q))
            yield break;
        var m = Math.Min(9.5, q.Magnitude);
        var amplitude = SourceAmplitude(q);
        if (amplitude < 0.05)
            yield break;
        // Exercise footprint and search budget. Keep the near-field spreading
        // law, then transition to slower spreading across the open ocean.
        var radius = Math.Min(80, IntensityRegionLayer.GetEquivalentInterfaceSourceRadiusKm(m));
        var hours = Math.Min(36, Math.Pow(6, m - 6.5));
        var routes = sea.Routes(q.Latitude, q.Longitude, 3600 * hours, token, radius, front);
        foreach (var route in routes)
        {
            var height = VirtualOcean.HeightAt(amplitude * route.WaterFraction, route.Km, route.DetourKm);
            if (height >= 0.05)
                yield return (route, height);
        }
    }

    internal static Prediction[] Forecast(VirtualOcean sea, Earthquake solution, CancellationToken token)
    {
        var duration = 60 + 30 * (Math.Min(9.5, solution.Magnitude) - 6.5);
        return Propagate(sea, solution, token).Select(wave =>
        {
            var eta = solution.OriginTimeUtc.AddSeconds(wave.Route.Seconds + 60);
            return new Prediction(wave.Route.Code, wave.Route.Name, eta, wave.Height, eta.AddMinutes(duration));
        }).ToArray();
    }

    // Future gauge peaks and arrival times never leave this class. Fast-forward
    // samples the running maximum as of the simulated clock, not the final crest.
    internal sealed class TideGauges
    {
        private readonly record struct Gauge(string Code, string Name, DateTimeOffset First,
            DateTimeOffset Crest, double Peak);
        private readonly List<Gauge> _gauges = [];
        private DateTimeOffset _nextReading = DateTimeOffset.MaxValue;
        internal VirtualTsunamiFront? Front { get; }

        internal bool HasPendingReadings => _nextReading != DateTimeOffset.MaxValue;
        internal bool HasNewReadings(DateTimeOffset now) => now >= _nextReading;

        internal TideGauges(VirtualOcean sea, Earthquake hidden, CancellationToken token)
        {
            // Only the hidden exercise drives the Space overlay. Forecast
            // revisions must never move or restart the simulated wave.
            var front = new VirtualTsunamiFront(hidden.OriginTimeUtc, hidden.Longitude, SourceAmplitude(hidden));
            foreach (var (route, height) in Propagate(sea, hidden, token, front))
            {
                var phase = route.Km * 0.29 + route.Seconds * 0.017 + hidden.Longitude;
                var first = hidden.OriginTimeUtc.AddSeconds((route.Seconds + 60) * (1 + 0.08 * Math.Sin(phase)) + 50);
                var crest = first.AddMinutes(12 + 6 * Math.Cos(phase));
                _gauges.Add(new Gauge(route.Code, route.Name, first, crest, height * (0.85 + 0.32 * Math.Sin(phase * 2))));
                if (first < _nextReading)
                    _nextReading = first;
            }
            if (_gauges.Count != 0)
                Front = front;
        }

        internal bool Sample(DateTimeOffset now, Dictionary<string, Measurement> readings)
        {
            var active = false;
            _nextReading = DateTimeOffset.MaxValue;
            foreach (var gauge in _gauges)
            {
                var middle = gauge.First + (gauge.Crest - gauge.First) / 2;
                var next = now < gauge.First ? gauge.First : now < middle ? middle : gauge.Crest;
                if (next > now && next < _nextReading)
                    _nextReading = next;
                if (now < gauge.First)
                {
                    active = true;
                    continue;
                }
                var at = now >= gauge.Crest ? gauge.Crest : now >= middle ? middle : gauge.First;
                var fraction = at == gauge.Crest ? 1 : at == middle ? 0.68 : 0.32;
                active |= now < at.AddHours(1);
                var meters = Math.Max(0.01m, Math.Round((decimal)(gauge.Peak * fraction), 2));
                readings.Add(gauge.Code, new Measurement(gauge.Code, gauge.Name, gauge.First, at, meters));
            }
            return active;
        }
    }
}
