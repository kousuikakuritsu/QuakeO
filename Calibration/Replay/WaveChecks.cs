using System.Diagnostics;
using QuakeO.Maps;
using QuakeO.Models;
using QuakeO.Services;

internal static class WaveChecks
{
    public static void Run()
    {
        var cn = new Earthquake("test", 7, 33, 30, 104, DateTimeOffset.UnixEpoch, "");
        var jp = cn with { Latitude = 35, Longitude = 139, DepthKm = 10 };
        CheckShakingEnd(cn);
        CheckShakingEnd(jp);
        CheckFinalReportWait(jp with { Source = EarthquakeSource.Jma, IsFinal = false });
        // USGS IASP91, 33 km depth at four degrees, and JMA2001 at 100 km.
        Check(WaveTravel.For(cn, true).Arrival(444.78), 58.9, 0.1);
        Check(WaveTravel.For(cn, false).Arrival(444.78), 105.3, 0.1);
        Check(WaveTravel.For(jp, true).Arrival(100), 17.037, 0.001);
        Check(WaveTravel.For(jp, false).Arrival(100), 29.054, 0.001);
        foreach (var origin in new[] { cn, jp })
            foreach (var depth in new[] { 0, 10, 33.5, 300, 699.9, 700, 750 })
                foreach (var p in new[] { true, false })
                {
                    var quake = origin with { DepthKm = depth };
                    var curve = WaveTravel.For(quake, p);
                    var surface = curve.Arrival(0);
                    if (surface > 0 && curve.Radius(surface / 2) != null)
                        throw new InvalidDataException("Premature surface arrival");
                    Check(curve.Progress(surface), 1, 0);
                    foreach (var km in new[] { 0, 10, 100, 444.78, 1999, 2000, 2001, 4000 })
                        Check(curve.Radius(curve.Arrival(km)) ?? -1, km, 0.001);
                    if (WaveTravel.HasExpired(quake, 100, surface, 30) ||
                        !WaveTravel.HasExpired(quake, 100, WaveTravel.For(quake, false).Arrival(100) + 30, 30))
                        throw new InvalidDataException("Incorrect expiry");
                }
        double sum = 0;
        var start = Stopwatch.GetTimestamp();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000000; i++)
            sum += WaveTravel.For((i & 2) == 0 ? jp : cn, (i & 1) == 0).Radius(i % 500) ?? 0;
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        Console.WriteLine($"1M lookups {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms, {bytes} bytes, checksum {sum:F2}");
    }

    private static void CheckShakingEnd(Earthquake origin)
    {
        foreach (var magnitude in new[] { 0, 5.2, 6, 7.4, 8, 9 })
            foreach (var depth in new[] { 0, 10, 300, 700 })
            {
                var quake = origin with { Magnitude = magnitude, DepthKm = depth };
                var duration = new ShakingDuration(quake);
                var s = WaveTravel.For(quake, false);
                var half = s.ShakingEnd(s.Arrival(0) + duration.SecondsAt(0) / 2, duration);
                Check(half.RadiusKm, 0, 0);
                Check(half.CenterOpacity, 0.5, 1e-8);
                var last = 0d;
                for (var age = s.Arrival(0); age < 700; age += 0.5)
                {
                    var (inner, opacity) = s.ShakingEnd(age, duration);
                    if (!double.IsFinite(inner) || inner < last || inner > s.Radius(age) ||
                        opacity is < 0 or > 1 || inner > 0 && opacity != 0)
                        throw new InvalidDataException("S-wave fade escaped the front or moved backwards.");
                    last = inner;
                }
                foreach (var km in new[] { 10, 50, 100, 200, 1000 })
                    Check(s.ShakingEnd(s.Arrival(km) + duration.SecondsAt(km), duration).RadiusKm, km, 0.1);
            }
        Console.WriteLine("Verified estimated shaking-end radius and center fade across magnitudes and depths.");
    }

    private static void CheckFinalReportWait(Earthquake quake)
    {
        var now = quake.OriginTimeUtc.AddMinutes(10);
        var final = quake with { IsFinal = true };
        var wait = new EarthquakeLifecycle(100);
        wait.Accept(quake, now, 120);
        if (wait.HasExpired(quake, now.AddSeconds(119), 0))
            throw new InvalidDataException("JMA expired before final timeout.");
        wait.Accept(quake with { Serial = 2 }, now.AddSeconds(60), 120);
        if (wait.HasExpired(quake, now.AddSeconds(179), 0) ||
            wait.HasExpired(quake, now.AddSeconds(209), 30) ||
            !wait.HasExpired(quake, now.AddSeconds(210), 30))
            throw new InvalidDataException("JMA timeout overlapped the destruction delay.");
        wait.Accept(final, now.AddSeconds(195), 120);
        if (!wait.HasExpired(final, now.AddSeconds(210), 30))
            throw new InvalidDataException("Late final reset destruction delay.");

        var early = new EarthquakeLifecycle(100);
        early.Accept(quake, now, 120);
        early.Accept(final, now.AddSeconds(10), 120);
        if (early.HasExpired(final, now.AddSeconds(39), 30) ||
            !early.HasExpired(final, now.AddSeconds(40), 30) ||
            !early.HasExpired(quake with { Source = EarthquakeSource.Cenc }, now, 30))
            throw new InvalidDataException("Final receipt or non-JMA expiry incorrect.");
        var firstFinal = new EarthquakeLifecycle(100);
        firstFinal.Accept(final, quake.OriginTimeUtc, 120);
        if (firstFinal.HasExpired(final, quake.OriginTimeUtc.AddSeconds(30), 30) ||
            !firstFinal.HasExpired(final, quake.OriginTimeUtc.AddSeconds(60), 30))
            throw new InvalidDataException("Final must still respect S-wave coverage.");
        Console.WriteLine("Verified JMA final wait, updates, timeout, destruction delay and S-wave coverage.");
    }

    private static void Check(double value, double expected, double tolerance)
    {
        if (!double.IsFinite(value) || Math.Abs(value - expected) > tolerance)
            throw new InvalidDataException($"{value} vs {expected}");
    }
}
