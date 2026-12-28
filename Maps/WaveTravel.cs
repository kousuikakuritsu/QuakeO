using QuakeO.Models;

namespace QuakeO.Maps;

internal static class WaveTravel
{
    private static readonly float[] Depths;
    private static readonly float[] Distances;
    private static readonly float[][] Times;
    // Trigger resource loading during map initialization, before the first alert.
    internal static void WarmUp() { }

    internal static bool HasExpired(Earthquake quake, double radiusKm, double elapsedSeconds, double delaySeconds)
        => elapsedSeconds >= For(quake, false).Arrival(radiusKm) + delaySeconds;

    static WaveTravel()
    {
        using var reader = new BinaryReader(typeof(WaveTravel).Assembly.GetManifestResourceStream("QuakeO.TravelTimes")!);
        var heights = reader.ReadInt32();
        var count = reader.ReadInt32();
        var join = reader.ReadInt32() - 1;
        float[] Read(int n)
        {
            var data = new float[n];
            for (var i = 0; i < n; i++)
                data[i] = reader.ReadSingle();
            return data;
        }
        Depths = Read(heights);
        Distances = Read(count);
        Times = new float[4 * heights][];
        for (var i = 0; i < heights; i++)
        {
            for (var phase = 0; phase < 2; phase++)
            {
                var global = Read(count);
                var offset = 4 * i + phase;
                Times[offset] = global;
                if (Depths[i] > 700)
                    continue;
                var regional = Read(join + 1);
                Array.Resize(ref regional, count);
                for (var j = join + 1; j < count; j++)
                    regional[j] = regional[join] + (global[j] - global[join]);
                Times[offset + 2] = regional;
            }
        }
    }

    // Approximate source corridors for the main islands, Ryukyu and Izu-Bonin arcs.
    internal static bool IsJapan(double lat, double lon) =>
        (lat is >= 30 and <= 46.5 && lon >= (lat < 34.5 ? 128 : 130 + (lat - 34.5) * 0.82) &&
            lon <= Math.Min(150, 144 + (lat - 33) * 0.65)) ||
        (lat is >= 23 and < 30 && Math.Abs(lon - (124 + (lat - 24) * 1.1)) <= 2 && lon >= 123) ||
        (lat is >= 24 and < 31 && lon is >= 138 and <= 144);

    internal static Curve For(Earthquake quake, bool p) =>
        For(quake.Latitude, quake.Longitude, quake.DepthKm, p, quake.IsSimulation);

    // Only the fictional network extrapolates beyond the global table. Continue
    // each phase's vertical travel time at the slope of the last two depths.
    private static double VerticalSlope(int phase)
        => (Times[Times.Length - 4 + phase][0] - Times[Times.Length - 8 + phase][0]) /
           (double)(Depths[^1] - Depths[^2]);

    internal static double ExtrapolatedDepthSeed(double spSeconds)
    {
        var lastGap = Times[^3][0] - Times[^4][0];
        return spSeconds > lastGap
            ? Depths[^1] + (spSeconds - lastGap) / (VerticalSlope(1) - VerticalSlope(0))
            : 0;
    }

    internal static Curve For(double latitude, double longitude, double depthKm, bool p, bool extrapolate = false)
    {
        var phase = p ? 0 : 1;
        if (extrapolate && depthKm > Depths[^1])
        {
            var last = Times[Times.Length - 4 + phase];
            var delay = (depthKm - Depths[^1]) * VerticalSlope(phase);
            // Preserve the horizontal contribution to squared time at the
            // join. The curve stays increasing with distance and invertible.
            var extra = Math.Sqrt(delay) * Math.Sqrt(delay + 2 * last[0]);
            return new Curve(last, last, 0, extra);
        }
        var depth = Math.Clamp(depthKm, 0, Depths[^1]);
        var i = Lower(Depths, depth);
        if (depth <= 700 && IsJapan(latitude, longitude))
        {
            phase += 2;
            if (Depths[i] == 700)
                i--;
        }
        return new Curve(Times[4 * i + phase], Times[4 * (i + 1) + phase],
            (depth - Depths[i]) / (Depths[i + 1] - Depths[i]));
    }

    private static int Lower(float[] axis, double value)
    {
        int lo = 0, hi = axis.Length - 1;
        while (hi - lo > 1)
        {
            var mid = (lo + hi) / 2;
            if (axis[mid] <= value) lo = mid;
            else hi = mid;
        }
        return lo;
    }

    internal readonly struct Curve(float[] shallow, float[] deep, double fraction, double extra = 0)
    {
        private double Time(int i) => extra > 0
            ? double.Hypot(shallow[i], extra)
            : shallow[i] + fraction * ((double)deep[i] - shallow[i]);

        public double Arrival(double km)
        {
            km = Math.Clamp(km, 0, Distances[^1]);
            var i = Lower(Distances, km);
            return Time(i) + (Time(i + 1) - Time(i)) * (km - Distances[i]) / (Distances[i + 1] - Distances[i]);
        }

        public double Progress(double seconds) => Time(0) <= 0 ? 1 : Math.Clamp(seconds / Time(0), 0, 1);

        public double? Radius(double seconds) => Radius(seconds, null);

        // Invert the same S travel-time table with a distance-dependent delay.
        // Before shaking ends at the epicenter the disk still has a tinted center.
        internal (double RadiusKm, double CenterOpacity) ShakingEnd(double seconds, ShakingDuration duration)
        {
            var elapsed = seconds - Time(0);
            if (elapsed <= 0) return (0, 0);
            var atCenter = duration.SecondsAt(0);
            if (elapsed < atCenter) return (0, 1 - elapsed / atCenter);
            return (Radius(seconds, duration) ?? 0, 0);
        }

        private double BoundaryTime(int i, ShakingDuration? duration)
            => Time(i) + (duration?.SecondsAt(Distances[i]) ?? 0);

        private double? Radius(double seconds, ShakingDuration? duration)
        {
            var first = BoundaryTime(0, duration);
            if (seconds < first) return null;
            if (seconds == first) return 0;
            int lo = 0, hi = Distances.Length - 1;
            if (seconds >= BoundaryTime(hi, duration)) return Distances[hi];
            while (hi - lo > 1)
            {
                var mid = (lo + hi) / 2;
                if (BoundaryTime(mid, duration) <= seconds) lo = mid;
                else hi = mid;
            }
            var start = BoundaryTime(lo, duration);
            return Distances[lo] + (Distances[hi] - Distances[lo]) * (seconds - start) /
                (BoundaryTime(hi, duration) - start);
        }
    }
}
