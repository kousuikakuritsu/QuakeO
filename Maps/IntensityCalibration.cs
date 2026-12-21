namespace QuakeO.Maps;

// Empirical display corrections. See Calibration/fit.py and Calibration/strong.py.
internal static partial class IntensityCalibration
{
    internal readonly record struct JapanSource(
        double Weight, double TypicalOffset, double StrongOffset, double RegionalWeight,
        double LargeWeight, double LargeOffset, double DeepWeight, double PriorOffset, double PriorWeight);

    // The source grid is separate from the receiving region. Interpolate once per
    // earthquake so nearby epicenter revisions don't jump between grid cells.
    private static double SourceEffect(double latitude, double longitude)
    {
        var x = (longitude - 120) * 2;
        var y = (latitude - 20) * 2;
        if (x is not (>= 0 and < 80) || y is not (>= 0 and < 60))
            return 0;

        const int stride = 81;
        int ix = (int)x, iy = (int)y;
        var i = iy * stride + ix;
        var nodes = SourceNodes;
        var south = double.Lerp(nodes[i], nodes[i + 1], x - ix);
        var north = double.Lerp(nodes[i + stride], nodes[i + stride + 1], x - ix);
        return double.Lerp(south, north, y - iy) * 0.001;
    }

    internal static JapanSource PrepareJapan(double magnitude, double depthKm, double latitude, double longitude)
    {
        var source = SourceEffect(latitude, longitude);
        var shallow = Math.Clamp((12 - depthKm) / 10, 0, 1) *
                      (1 - 0.6 * Math.Clamp(magnitude - 5.5, 0, 1));
        var middle = Math.Clamp((depthKm - 20) / 40, 0, 1);
        var deep = Math.Clamp((depthKm - 75) / 50, 0, 1);
        var size = Math.Clamp(magnitude - 5, -2, 2);
        var large = Math.Clamp(magnitude - 6, 0, 1);
        var typical = -0.502138 - 0.512866 * shallow + 0.221734 * middle - 0.143498 * deep +
                      0.051737 * size + 0.028187 * large + source;
        var strong = -0.163634 - 0.480023 * shallow + 0.467951 * middle - 0.047519 * deep -
                     0.023972 * size + 0.065595 * large + 0.575748 * source;
        // Margin in intensity units for the 5-lower classifier.
        strong += 0.21 - 0.04 * large;
        var prior = -0.510094 + 0.057438 * Math.Clamp(magnitude - 6, -1.5, 1.5) +
                    0.589284 * Math.Clamp((depthKm - 10) / 50, 0, 1.6);
        return new JapanSource(
            JapanWeight(magnitude, depthKm), typical, strong,
            Math.Clamp((160 - depthKm) / 40, 0, 1),
            Math.Clamp((magnitude - 7.2) / 0.4, 0, 1),
            0.285373 * Math.Clamp((magnitude - 7.5) / 2.5, 0, 1),
            Math.Clamp((depthKm - 100) / 150, 0, 1) * Math.Clamp(magnitude - 4.5, 0, 1),
            prior, deep);
    }

    internal static double CorrectJapan(
        in IntensityRegionLayer.Attenuation source, JapanRegionOffsets site,
        double baseline, double epicentralKm, double distanceKm)
    {
        var model = source.Japan;
        var value = baseline;
        if (baseline > 0.5 && model.RegionalWeight > 0)
        {
            // Smooth the nearest-point peak over 8 km. A station need not sit
            // directly at the epicenter even inside the epicentral polygon.
            var d = Math.Sqrt(source.DepthKm * source.DepthKm + epicentralKm * epicentralKm + 64);
            var raw = 2.68 + 1.72 * (source.LogAmplitude - Math.Log10(d + source.SaturationKm) - 0.002 * d);
            var near = Math.Exp(-epicentralKm / 30);
            var local = Math.Exp(-epicentralKm / 3);
            var far = Math.Clamp((epicentralKm - 200) / 400, 0, 1);
            var typical = raw + model.TypicalOffset + site.Typical +
                          0.356472 * near + 0.262432 * local + 0.575666 * far -
                          0.183674 * Math.Clamp(raw - 1, 0, 1) + 0.275121 * Math.Clamp(raw - 2, 0, 1) +
                          0.178449 * Math.Clamp(raw - 3, 0, 1) + 0.130494 * Math.Clamp(raw - 4, 0, 1);
            var strong = raw + model.StrongOffset + 0.610089 * site.Strong + 0.403480 * site.Typical +
                         0.410751 * near + 0.311213 * local + 0.039231 * far;

            // Let the strong classifier raise the estimate only in the upper range.
            // Retain the finite-source floor and the calibrated onset of shindo 1.
            var fitted = Math.Min(strong, typical + 0.55 * Math.Max(0, typical - 2.8));
            if (model.PriorWeight > 0 || fitted > 4.5)
            {
                // Deep and very strong events are scarce. Limit downward revisions relative
                // to the earlier fit, which weighted individual stations more heavily.
                var prior = raw + 0.285373 * Math.Clamp(raw - 3.5, 0, 1) +
                            model.PriorOffset + 0.869224 * near + site.Strong;
                var weight = Math.Max(model.PriorWeight * Math.Clamp((prior - 3) / 1.5, 0, 1),
                    Math.Clamp(fitted - 4.5, 0, 1));
                fitted += weight * Math.Max(0, prior - fitted);
            }
            fitted += model.LargeWeight * Math.Max(0, baseline + site.Strong + model.LargeOffset - fitted);
            var limit = Math.Min(1.1, (baseline - 0.5) * 0.85);
            value += model.RegionalWeight * Math.Clamp(fitted - baseline, -limit, limit);
        }

        return value + model.DeepWeight * (0.002413714 * Math.Max(0, distanceKm - 200) + site.Deep);
    }

    private static double JapanWeight(double magnitude, double depthKm)
        => Math.Clamp(Math.Min(magnitude - 2, (10 - magnitude) / 2.5), 0, 1) *
           Math.Clamp((150 - depthKm) / 50, 0, 1);

    public static double Shindo(double logPgv, double weight)
    {
        var value = 2.68 + 1.72 * logPgv;
        // Piecewise linear JMA station residuals. Keep the onset of shindo 1 and 4 fixed.
        const double at15 = -0.578219;
        const double at25 = -0.697191;
        const double at45 = 0.285373;
        var correction = value switch
        {
            <= 0.5 => 0,
            < 1.5 => at15 * (value - 0.5),
            < 2.5 => at15 + (at25 - at15) * (value - 1.5),
            < 3.5 => at25 * (3.5 - value),
            < 4.5 => at45 * (value - 3.5),
            _ => at45
        };
        return value + weight * correction;
    }

    internal readonly record struct ChinaSource(double Weight, double StrongOffset, double ContourShift);

    public static ChinaSource PrepareChina(double magnitude, double depthKm, double peakLogPgv, double bias)
    {
        // Fade outside the shallow, moderate-to-large survey sample.
        var shallow = Math.Clamp((40 - depthKm) / 20, 0, 1);
        var support = Math.Clamp(magnitude - 4.5, 0, 1) *
                      Math.Exp(-0.55 * Math.Max(0, magnitude - 7)) * shallow;
        var peak = ChinaBaseline(peakLogPgv, bias);
        var weight = support * 0.777454 * Math.Min(depthKm / 10, 1.5) / Math.Max(1, peak - 5.5);
        var strongOffset = 0.948748 * Math.Clamp(magnitude - 7.1, 0, 0.9) * shallow;
        var shift = (0.197800 + 0.130495 * Math.Clamp((depthKm - 10) / 10, -0.5, 1.2)) *
                    Math.Clamp((40 - depthKm) / 18, 0, 1) * Math.Clamp((magnitude - 6.5) / 0.5, 0, 1) *
                    Math.Clamp(8.1 - magnitude, 0, 1);
        return new ChinaSource(weight, strongOffset, shift);
    }

    private static double ChinaBaseline(double logPgv, double bias)
        => 3.0 * (logPgv - 2) + 9.77 + bias;

    public static double China(double logPgv, double bias, ChinaSource source, double epicentralKm)
    {
        var value = ChinaBaseline(logPgv, bias);
        // Fit the equivalent VI radius independently of the epicentral peak.
        value -= source.ContourShift * Math.Clamp(epicentralKm / 15, 0, 1) *
                 Math.Clamp(value - 4.5, 0, 1) * Math.Clamp(7 - value, 0, 1);
        value += source.Weight * Math.Max(0, value - 5.5);
        // The large-event fit affects only the interior of the existing IX contour.
        return value + source.StrongOffset * Math.Clamp(value - 8.5, 0, 1);
    }
}
