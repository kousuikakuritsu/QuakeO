using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

// Only measurements available at issue time cross this boundary. In particular
// the locator has no access to the source coordinates, depth, time or magnitude.
internal readonly record struct VirtualPick(KyoshinStation Site, DateTimeOffset P, DateTimeOffset? S, double LogPgv,
    double? PhaseAge = null, double LogP = 0)
{
    // Translate a partial record into the velocity proxy used by the inverse
    // model. No future phase, final magnitude or peak time enters this estimate.
    internal double EstimatePgv(double range, RegionalMotionFit? fit)
    {
        if (PhaseAge is not { } age)
            return LogPgv;
        var share = 0.129 * Math.Pow(Math.Clamp(range, 10, 300) / 50, 0.43);
        // Only the inferred range is known here. Use the regional reference
        // at M5.5, never the hidden event's magnitude or final waveform.
        var weight = fit?.RangeWeight(range) ?? 0;
        var prior = share;
        if (weight > 0 && fit is not null)
            share = Math.Exp((1 - weight) * Math.Log(prior) +
                             weight * fit.Share.Predict(0, RegionalMotionFit.LogRange(range)));
        if (S is null)
        {
            var gap = Math.Max(1, 1.6 + 0.12 * range);
            var fraction = age / gap;
            var gain = Math.Min(180, 0.48 / (prior * VirtualMotion.PEnvelope(fraction)));
            if (weight > 0)
            {
                // Partial P windows are particularly sensitive to pick errors.
                // Blend in log space to avoid overcorrecting the first samples.
                var local = Math.Min(180, 0.48 / (share * VirtualMotion.PEnvelope(fraction, fit, weight)));
                gain = Math.Sqrt(gain * local);
            }
            // Limit amplification of the trigger sample and poorly located offshore picks.
            return LogPgv + Math.Log10(gain / Math.Max(1, range / 100));
        }
        // Carry the P estimate through S onset, yielding to the accumulating
        // velocity peak. Limit extrapolation as more S motion is measured.
        var proxy = LogP + Math.Log10(0.82 / share) - age / 40;
        return Math.Max(LogPgv, proxy);
    }
}

internal static class VirtualLocator
{
    private readonly record struct Fit(double Lat, double Lon, double Depth, double Origin, double Error);

    internal static Earthquake? Locate(VirtualPick[] picks, IntensityRegionLayer layer, Earthquake? previous,
        CancellationToken token)
    {
        if (picks.Length < 4 && (picks.Length < 3 || picks.Count(p => p.S.HasValue) < 3))
            return null;

        var first = picks[0];
        var measurements = picks.Select(p => (p.Site, P: (p.P - first.P).TotalSeconds,
            S: (p.S - first.P)?.TotalSeconds)).ToArray();
        var sCount = picks.Count(p => p.S.HasValue);
        var hasS = sCount > 0;
        var previousOrigin = (previous?.OriginTimeUtc - first.P)?.TotalSeconds;
        Fit Evaluate(double lat, double lon, double depth)
        {
            var pCurve = WaveTravel.For(lat, lon, depth, true, extrapolate: true);
            var sCurve = WaveTravel.For(lat, lon, depth, false, extrapolate: true);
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
            var penalty = hasS ? 0 : Math.Min(1, Math.Pow((depth - 15) / 650, 2));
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
        // The shortest observed S-P interval gives a starting depth even
        // beyond the reach of the fixed search steps. Never use the F9 source.
        var shortestGap = measurements.Min(m => m.S - m.P);
        var deepSeed = shortestGap is double gap ? WaveTravel.ExtrapolatedDepthSeed(gap) : 0;
        ReadOnlySpan<double> seeds = [15, 5, 40, 120, 300, 550, 700, deepSeed];
        foreach (var seed in seeds)
        {
            if (seed == 0)
                continue;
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
                                var lon = Math.IEEERemainder(start.Lon + x * dx, 360);
                                var depth = start.Depth + z * step;
                                if (lat is < -85 or > 85 || depth < 0)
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
        var agency = layer.Scale switch
        {
            IntensityRegionScale.JapanShindo => EarthquakeSource.Jma,
            IntensityRegionScale.TaiwanCwa => EarthquakeSource.Cwa,
            _ => EarthquakeSource.Cenc
        };
        // Sparse phase coverage does not support kilometre-scale precision.
        // Use a coarse reporting grid until independent S-P constraints arrive.
        var sparse = sCount < 3;
        var lat0 = Math.Round(best.Lat, sparse ? 1 : 2);
        var lon0 = Math.Round(best.Lon, sparse ? 1 : 2);
        var depthStep = sparse ? 10 : sCount < 8 ? 5 : 1;
        var estimate = new Earthquake(layer.AreaAt(lat0, lon0) ?? FormattableString.Invariant($"{lat0:F2}°, {lon0:F2}°"),
            0, Math.Round(best.Depth / depthStep) * depthStep, lat0, lon0, first.P.AddSeconds(best.Origin), Strings.SimulationForecast,
            IntensityScale: agency == EarthquakeSource.Cenc ? IntensityScale.Intensity : IntensityScale.Shindo, IsWarning: false,
            Source: agency)
        {
            IsVirtualReport = true
        };

        // Invert the forward PGV relation by bisection against the median station
        // residual. It includes finite-source and site corrections from settings.
        // Use P timings for location, but once several S traces are available,
        // newly triggered P proxies should not dilute the measured amplitudes.
        if (sCount >= 4)
            picks = picks.Where(p => p.S.HasValue).ToArray();
        var distances = picks.Select(p => MapCanvas.DistanceKm(lat0, lon0, p.Site.Latitude, p.Site.Longitude)).ToArray();
        var regionalFit = RegionalMotionFit.For(layer.Scale);
        var velocities = new double[picks.Length];
        for (var i = 0; i < picks.Length; i++)
            velocities[i] = picks[i].EstimatePgv(Math.Sqrt(distances[i] * distances[i] + estimate.DepthKm * estimate.DepthKm), regionalFit);
        var residuals = new double[picks.Length];
        double MedianResidual(double magnitude)
        {
            var model = layer.PrepareAttenuation(estimate with { Magnitude = magnitude });
            for (var j = 0; j < picks.Length; j++)
                residuals[j] = model.LogPgv(distances[j]) - velocities[j];
            Array.Sort(residuals);
            return residuals[picks.Length / 2];
        }

        // Start with the ordinary reporting range. Expand it from the measured
        // amplitudes alone, never from the hidden F9 magnitude.
        double low = 0, high = 10;
        while (MedianResidual(high) < 0)
        {
            token.ThrowIfCancellationRequested();
            if (!hasS && low == 0)
            {
                // A misplaced offshore P-only solution can exaggerate distance.
                // Wait for S unless the amplitudes alone support extrapolation.
                var nearby = layer.PrepareAttenuation(estimate with { Magnitude = high, DepthKm = 0 });
                var threshold = nearby.LogPgv(0);
                if (picks.Count(p => p.LogPgv > threshold) <= picks.Length / 2)
                    return null;
            }
            low = high;
            high = Math.Min(double.MaxValue, high * 2);
            if (low == high)
                break;
        }
        while (high - low > 0.0025)
        {
            var magnitude = low + (high - low) / 2;
            if (magnitude == low || magnitude == high)
                break;
            if (MedianResidual(magnitude) < 0)
                low = magnitude;
            else
                high = magnitude;
        }
        return estimate with { Magnitude = Math.Round(low + (high - low) / 2, 1) };
    }
}
