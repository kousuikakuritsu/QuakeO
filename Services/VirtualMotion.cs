using QuakeO.Maps;

namespace QuakeO.Services;

// Fictional stations only. Derived from JMA strong-motion records (気象庁),
// https://www.data.jma.go.jp/eqev/data/kyoshin/jishin/index.html
// 306 three-component records from 24 events, 2008-2025. Robust fits in
// natural log space using JMA2001 phase times and integrated velocity (cm/s).
internal readonly record struct VirtualMotion(double PShare, double Rise, double Tail, double LongRupture)
{
    private RegionalMotionFit? Fit { get; init; }
    private double Weight { get; init; }
    private double Power { get; init; }

    internal static VirtualMotion Create(double magnitude, double distance, Random random, IntensityRegionScale scale)
    {
        // Only the envelope is bounded. Never limit the source or the inverse solution.
        var m = Math.Clamp(magnitude, 5.1, 9) - 6.5;
        var r = Math.Log(Math.Clamp(distance, 10, 300) / 50);
        var large = Math.Max(0, m - 1);
        var fit = RegionalMotionFit.For(scale);
        var weight = (fit?.RangeWeight(distance) ?? 0) *
                     Math.Clamp(Math.Min((7.6 - magnitude) / 1.4, (magnitude - 3.6) / 0.6), 0, 1);
        var regionalRange = RegionalMotionFit.LogRange(distance);

        // Draw once per instrument, in the same order for all three networks.
        double Sample(double baseline, double scatter, MotionRegression? model, double influence)
        {
            var draw = random.NextDouble() + random.NextDouble() - 1;
            if (influence > 0 && model is { } local)
            {
                baseline += influence * (local.Predict(magnitude - 5.5, regionalRange) - baseline);
                var scaleFactor = draw < 0 ? local.LowerScatter : local.UpperScatter;
                scatter += influence * (scaleFactor - scatter);
            }
            return Math.Exp(baseline + scatter * draw);
        }

        var share = Sample(-2.0507 - 0.1771 * m + 0.4307 * r - 1.0951 * large, 0.63, fit?.Share, weight);
        var rise = Sample(1.5141 + 0.6375 * m + 0.2040 * r + 0.5044 * large, 0.78, fit?.Rise, weight);
        var tail = Sample(2.7931 + 0.1153 * m + 0.3531 * r + 0.3443 * large, 0.84, fit?.Tail,
            weight * (fit?.TailWeight ?? 0));
        return new VirtualMotion(Math.Min(0.6, share), rise, tail, large / 1.5)
        {
            Fit = fit, Weight = weight, Power = 2 + weight * ((fit?.RisePower ?? 2) - 2)
        };
    }

    private static ReadOnlySpan<double> PTimes => [0, .05, .10, .20, .30, .50, .75, 1];

    // Median running peak before S, relative to the P-phase maximum.
    internal static double PEnvelope(double fraction, RegionalMotionFit? fit = null, double weight = 0)
    {
        var baseline = Interpolate(fraction, PTimes, [.002, .011, .049, .180, .304, .544, .833, 1]);
        if (weight == 0 || fit is null)
            return baseline;
        return baseline + weight * (Interpolate(fraction, PTimes, fit.PLevels) - baseline);
    }

    // The only M9 event in the archive is Tohoku. Blend its slower
    // observed buildup progressively, without making a separate M9 class.
    internal double PAmplitude(double fraction)
    {
        var normal = PEnvelope(fraction, Fit, Weight);
        if (LongRupture == 0)
            return PShare * normal;
        var slow = Interpolate(fraction, PTimes,
            [.0019, .0033, .011, .0228, .0634, .2277, .4449, 1]);
        return PShare * (normal + LongRupture * (slow - normal));
    }

    // Power-law approximation to the median running peak after S. The inverse
    // schedules exact band crossings without stepping through waveform samples.
    internal double Running(double age)
    {
        var fraction = Math.Clamp(age / Rise, 0, 1);
        if (Power == 2)
            return PShare + (1 - PShare) * fraction * fraction;
        return PShare + (1 - PShare) * Math.Pow(fraction, Power);
    }

    internal long Crossing(double amplitude)
    {
        var ratio = Math.Max(0, amplitude - PShare) / (1 - PShare);
        var fraction = Power == 2 ? Math.Sqrt(ratio) : Math.Pow(ratio, 1 / Power);
        return (long)Math.Ceiling(TimeSpan.TicksPerSecond * Rise * fraction);
    }

    // Median one-second peaks after PGV. Tail is the fitted time scale
    // based on the last crossing of 25% PGV. Fade out after the measured knots.
    private static ReadOnlySpan<double> Times => [0, .05, .10, .20, .30, .50, .75, 1, 1.5, 2, 3, 4, 5];
    private static ReadOnlySpan<double> Levels => [1, .679, .605, .468, .406, .305, .238, .181, .118, .074, .042, .028, 0];

    private double DecayLevel(int i) => Fit is null ? Levels[i] :
        Levels[i] + Weight * Fit.TailWeight * (Fit.DecayLevels[i] - Levels[i]);

    internal double Decay(double age)
    {
        var t = (age - Rise) / Tail;
        var i = 1;
        while (i < Times.Length - 1 && Times[i] < t)
            i++;
        var a = DecayLevel(i - 1);
        return a + (DecayLevel(i) - a) * Math.Clamp((t - Times[i - 1]) / (Times[i] - Times[i - 1]), 0, 1);
    }

    // A weak distant trace drops below its first visible band long before
    // the end of the fitted coda. Don't keep invisible scenarios alive.
    internal double QuietAt(double threshold)
    {
        var i = 1;
        while (i < Levels.Length - 1 && DecayLevel(i) > threshold)
            i++;
        var a = DecayLevel(i - 1);
        var fraction = (a - threshold) / (a - DecayLevel(i));
        return Rise + Tail * (Times[i - 1] + fraction * (Times[i] - Times[i - 1]));
    }

    private static double Interpolate(double x, ReadOnlySpan<double> times, ReadOnlySpan<double> values)
    {
        for (var i = 1; i < times.Length; i++)
            if (x < times[i])
                return values[i - 1] + (values[i] - values[i - 1]) * ((x - times[i - 1]) / (times[i] - times[i - 1]));
        return values[^1];
    }
}
