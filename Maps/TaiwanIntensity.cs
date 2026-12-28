namespace QuakeO.Maps;

// Regional display estimate, not an observed station intensity.
internal static class TaiwanIntensity
{
    internal readonly record struct Source(double Acceleration, double Velocity);

    // Hsiao (2007) relations in CWA report MOTC-CWA-113-E-01, p.26, equations 1 & 2.
    // Use the reported magnitude as an ML proxy and neutral site factors (Si = 1).
    // Saturate overflowing fictional amplitudes so they aren't classified as missing.
    internal const double VelocityExponent = 1.425;
    private const double VelocityFactor = 0.003;
    private const double MagnitudeFactor = 1.970;

    // Stay in the log domain for the virtual network and its inverse solver.
    internal static double LogVelocity(double magnitude) =>
        Math.Log10(VelocityFactor) + (MagnitudeFactor / Math.Log(10)) * magnitude;

    internal static Source Prepare(double magnitude)
        => magnitude > 0 && double.IsFinite(magnitude)
            ? new Source(Math.Min(double.MaxValue, 12.44 * Math.Exp(1.31 * magnitude)),
                Math.Min(double.MaxValue, VelocityFactor * Math.Exp(MagnitudeFactor * magnitude)))
            : default;

    internal static int Estimate(in Source source, double hypocentralKm)
    {
        // A county containing the epicenter has zero horizontal distance. Limit
        // near-source extrapolation to 5 km, including reports with unknown depth.
        var distance = Math.Max(5, hypocentralKm);
        var pga = source.Acceleration * Math.Pow(distance, -1.837);
        var pgv = pga >= 80 ? source.Velocity * Math.Pow(distance, -VelocityExponent) : 0;
        return Classify(pga, pgv);
    }

    // CWA E-A0015-001, p.3. PGA in gal gates the PGV (cm/s) branch, which
    // cannot reduce the result below 4. Bands 5..9 denote 5-, 5+, 6-, 6+, 7.
    internal static int Classify(double pga, double pgv)
    {
        if (!double.IsFinite(pga) || pga < 0.8)
        {
            return 0;
        }

        return pga switch
        {
            < 2.5 => 1,
            < 8 => 2,
            < 25 => 3,
            < 80 => 4,
            _ => pgv switch
            {
                _ when !double.IsFinite(pgv) => 4,
                < 15 => 4,
                < 30 => 5,
                < 50 => 6,
                < 80 => 7,
                <= 140 => 8,
                _ => 9
            }
        };
    }
}
