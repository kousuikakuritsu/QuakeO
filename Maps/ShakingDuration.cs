using QuakeO.Models;

namespace QuakeO.Maps;

// Visual proxy for the duration of strong motion after S arrival, not an all-clear.
// Afshari & Stewart (2016), D5–95, unknown fault style and reference site.
// https://doi.org/10.1193/063015EQS106M
internal readonly struct ShakingDuration(Earthquake quake)
{
    private readonly double _sourceSeconds = SourceSeconds(quake.Magnitude);
    private readonly double _depthSquared = quake.DepthKm > 0 ? quake.DepthKm * quake.DepthKm : 0;

    private static double SourceSeconds(double magnitude)
    {
        if (magnitude <= 5.2)
            return 2.182;

        // Avoid extrapolating the rapidly increasing crustal term to megathrusts.
        // Blend to JMA's approximate M8/M9 strong-shaking durations (60/180 s).
        // https://www.jma.go.jp/jma/kishou/know/faq/faq27.html
        if (magnitude >= 8)
            return 60 * Math.Pow(3, Math.Min(magnitude - 8, 1));

        var logStressDrop = 3.628 + 0.9443 * (Math.Min(magnitude, 7.4) - 6)
                            - 3.911 * Math.Max(magnitude - 7.4, 0);
        var moment = Math.Pow(10, 1.5 * magnitude + 16.05);
        return Math.Cbrt(moment / Math.Exp(logStressDrop)) / (4.9e6 * 3.2);
    }

    public double SecondsAt(double radiusKm)
    {
        // Use hypocentral distance as a point-source proxy for rupture distance.
        // Limit path broadening for deep and distant events outside the model.
        var distance = Math.Min(200, Math.Sqrt(_depthSquared + radiusKm * radiusKm));
        return _sourceSeconds + 0.3165 * Math.Min(distance, 10)
               + 0.2539 * Math.Clamp(distance - 10, 0, 40)
               + 0.0932 * Math.Max(0, distance - 50);
    }
}
