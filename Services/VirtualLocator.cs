using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

// Only measurements available at issue time cross this boundary. In particular
// the locator has no access to the source coordinates, depth, time or magnitude.
internal readonly record struct VirtualPick(KyoshinStation Site, DateTimeOffset P, DateTimeOffset? S, double LogPgv);

internal static class VirtualLocator
{
    private readonly record struct Fit(double Lat, double Lon, double Depth, double Origin, double Error);

    internal static Earthquake? Locate(VirtualPick[] picks, IntensityRegionLayer layer, Earthquake? previous,
        CancellationToken token)
    {
        if (picks.Length < 4 && (picks.Length < 3 || picks.Count(p => p.S.HasValue) < 3))
            return null;

        var first = picks[0];
        // Bound work for very large events, retaining both early and distant observations.
        if (picks.Length > 48)
        {
            var all = picks;
            picks = [.. all.Take(12), .. Enumerable.Range(1, 36).Select(i => all[11 + i * (all.Length - 12) / 36])];
        }
        var measurements = picks.Select(p => (p.Site, P: (p.P - first.P).TotalSeconds,
            S: (p.S - first.P)?.TotalSeconds)).ToArray();
        var sCount = picks.Count(p => p.S.HasValue);
        var hasS = sCount > 0;
        var previousOrigin = (previous?.OriginTimeUtc - first.P)?.TotalSeconds;
        Fit Evaluate(double lat, double lon, double depth)
        {
            var pCurve = WaveTravel.For(lat, lon, depth, true);
            var sCurve = WaveTravel.For(lat, lon, depth, false);
            double sum = 0, squares = 0;
            var count = 0;
            foreach (var m in measurements)
            {
                var km = MapCanvas.DistanceKm(lat, lon, m.Site.Latitude, m.Site.Longitude);
                var t = m.P - pCurve.Arrival(km);
                sum += t;
                squares += t * t;
                count++;
                if (m.S is not double observed)
                    continue;
                t = observed - sCurve.Arrival(km);
                sum += t;
                squares += t * t;
                count++;
            }
            // Eliminate origin time analytically. A weak shallow prior stabilizes
            // the first P-only solution until S-P times constrain depth.
            var origin = sum / count;
            var penalty = hasS ? 0 : Math.Pow((depth - 15) / 650, 2);
            // Nearly collinear coastal P picks can fit sources hundreds of km
            // apart. Prefer a consistent origin until an S observation breaks the tie.
            if (!hasS && previousOrigin is double prior)
                penalty += Math.Pow((origin - prior) / 100, 2);
            return new Fit(lat, lon, depth, origin, squares / count - origin * origin + penalty);
        }

        var best = previous is null ? Evaluate(first.Site.Latitude, first.Site.Longitude, 15)
            : Evaluate(previous.Latitude, previous.Longitude, previous.DepthKm);
        // Multi-start pattern search, in kilometres. Use the same interpolated
        // travel tables as the map, including the regional/global boundary.
        ReadOnlySpan<double> seeds = [15, 5, 40, 120, 300, 550, 700];
        foreach (var seed in seeds)
        {
            // A horizontal-only candidate avoids trading an offshore epicenter
            // against a very deep focus when the first stations lie on one coast.
            var zRange = seed == 15 ? 0 : 1;
            var fit = Evaluate(first.Site.Latitude, first.Site.Longitude, seed);
            for (double step = 256; step >= 0.25; step /= 2)
            {
                token.ThrowIfCancellationRequested();
                for (var move = 0; move < 4; move++)
                {
                    var start = fit;
                    var dx = step / (111.2 * Math.Cos(start.Lat * Math.PI / 180));
                    for (var y = -1; y <= 1; y++)
                        for (var x = -1; x <= 1; x++)
                            for (var z = -zRange; z <= zRange; z++)
                            {
                                if (x == 0 && y == 0 && z == 0)
                                    continue;
                                var lat = start.Lat + y * step / 111.2;
                                var lon = start.Lon + x * dx;
                                var depth = start.Depth + z * step;
                                if (lat is < -85 or > 85 || lon is < -180 or > 180 || depth is < 0 or > 700)
                                    continue;
                                var candidate = Evaluate(lat, lon, depth);
                                if (candidate.Error < fit.Error)
                                    fit = candidate;
                            }
                    if (start == fit)
                        break;
                }
            }
            if (fit.Error < best.Error)
                best = fit;
        }

        if (best.Error > 4 || !double.IsFinite(best.Error))
            return null;
        var japan = layer.Scale == IntensityRegionScale.JapanShindo;
        // Sparse phase coverage does not support kilometre-scale precision.
        // Use a coarse reporting grid until independent S-P constraints arrive.
        var sparse = sCount < 3;
        var lat0 = Math.Round(best.Lat, sparse ? 1 : 2);
        var lon0 = Math.Round(best.Lon, sparse ? 1 : 2);
        var depthStep = sparse ? 10 : sCount < 8 ? 5 : 1;
        var estimate = new Earthquake(layer.AreaAt(lat0, lon0) ?? FormattableString.Invariant($"{lat0:F2}°, {lon0:F2}°"),
            0, Math.Round(best.Depth / depthStep) * depthStep, lat0, lon0, first.P.AddSeconds(best.Origin), Strings.SimulationForecast,
            IntensityScale: japan ? IntensityScale.Shindo : IntensityScale.Intensity, IsWarning: false,
            Source: japan ? EarthquakeSource.Jma : EarthquakeSource.Cenc);

        // Invert the forward PGV relation by bisection against the median station
        // residual. It includes finite-source and site corrections from settings.
        var distances = picks.Select(p => MapCanvas.DistanceKm(lat0, lon0, p.Site.Latitude, p.Site.Longitude)).ToArray();
        var residuals = new double[picks.Length];
        double low = 0, high = 10;
        for (var i = 0; i < 12; i++)
        {
            var magnitude = (low + high) / 2;
            var model = layer.PrepareAttenuation(estimate with { Magnitude = magnitude });
            for (var j = 0; j < picks.Length; j++)
                residuals[j] = model.LogPgv(distances[j]) - picks[j].LogPgv;
            Array.Sort(residuals);
            if (residuals[picks.Length / 2] < 0)
                low = magnitude;
            else
                high = magnitude;
        }
        // An unconstrained offshore P-only fit can put the source so far
        // away that the magnitude inversion saturates. Wait for more picks.
        if (!hasS && high >= 10)
            return null;
        return estimate with { Magnitude = Math.Round((low + high) / 2, 1) };
    }
}
