using QuakeO.Maps;

namespace QuakeO.Services;

// Fictional networks only. Three-component EarthScope waveforms and USGS
// event metadata. Each regression predicts a natural-log value from M - 5.5
// and log(hypocentral distance / 100 km). No per-station data at runtime.
internal sealed record RegionalMotionFit(
    MotionRegression Share, MotionRegression Rise, MotionRegression Tail,
    double RisePower, double RangeLimit, double TailWeight, double[] PLevels, double[] DecayLevels)
{
    // Mainland: 163 traces, 80 events (M4.2–6.6). The regional tail alone
    // did not improve station-wise validation. Shrink it toward the baseline.
    private static readonly RegionalMotionFit Mainland = new(
        new(-1.23061, 0.04093, 0.20276, 1.135, 1.293),
        new(1.37805, 0.12824, 0.46865, 2.253, 1.435),
        new(2.91202, 0.21337, 0.32719, 1.098, 1.204),
        2.30, 300, 1.0 / 3,
        [0.0083, 0.1768, 0.3579, 0.6370, 0.8195, 0.9830, 1, 1],
        [1, 0.7163, 0.6122, 0.5351, 0.4472, 0.3491, 0.2614, 0.1966, 0.1396, 0.1049, 0.0600, 0.0393, 0]);

    // Taiwan: 165 traces, 78 events (M4.6–7.4), BATS and IU.TATO.
    private static readonly RegionalMotionFit Taiwan = new(
        new(-1.07033, -0.15194, -0.15826, 0.897, 1.038),
        new(1.65559, 0.53314, 0.30112, 2.511, 1.491),
        new(3.36939, 0.36058, 0.31653, 1.415, 0.909),
        1.45, 220, 1,
        [0.0078, 0.0990, 0.2175, 0.3664, 0.4941, 0.7295, 0.9367, 1],
        [1, 0.6535, 0.5949, 0.5125, 0.4503, 0.3315, 0.2505, 0.1891, 0.1132, 0.0928, 0.0428, 0.0237, 0]);

    internal static RegionalMotionFit? For(IntensityRegionScale scale) => scale switch
    {
        IntensityRegionScale.ChinaMacroseismic => Mainland,
        IntensityRegionScale.TaiwanCwa => Taiwan,
        _ => null
    };

    // Taper outside well-sampled ranges, including the very near field.
    internal double RangeWeight(double km) =>
        Math.Clamp(Math.Min((km - 10) / 25, (RangeLimit - km) / 60), 0, 1);

    internal static double LogRange(double km) => Math.Log(Math.Clamp(km, 30, 240) / 100);
}

// Scale the two sides of U(0,1) + U(0,1) - 1 separately. Its 10th and
// 90th percentiles are ±(1 - sqrt(0.2)). Match the corresponding observed
// log residuals without shifting the median or introducing unbounded tails.
internal readonly record struct MotionRegression(
    double Intercept, double Magnitude, double Range, double LowerScatter, double UpperScatter)
{
    internal double Predict(double m, double r) => Intercept + Magnitude * m + Range * r;
}
