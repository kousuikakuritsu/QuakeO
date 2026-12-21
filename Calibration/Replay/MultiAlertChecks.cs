using System.Diagnostics;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;

internal static class MultiAlertChecks
{
    public static void Run()
    {
        var settings = AppSettings.Load(AppContext.BaseDirectory);
        var jp = GeoJsonLoader.LoadSeismicRegions(settings.IntensityRegionsGeoJsonPath);
        var tw = GeoJsonLoader.LoadTaiwanRegions(settings.TaiwanRegionsGeoJsonPath);
        var cn = TopoJsonSeismicRegionLoader.Load(settings.ChinaCountiesTopoJsonPath,
            settings.ChinaCountyOffsetLongitude, settings.ChinaCountyOffsetLatitude, excludeTaiwan: true);
        var layers = new[]
        {
            new IntensityRegionLayer(jp, settings),
            new IntensityRegionLayer(cn, settings, IntensityRegionScale.ChinaMacroseismic),
            new IntensityRegionLayer(tw, settings, IntensityRegionScale.TaiwanCwa)
        };
        var events = new[] { (31.0, 103.4), (38.2, 142.1), (23.9, 121.6), (35.6, 139.7), (30.4, 114.2), (39.9, 116.4) }
            .Select((p, i) => new Earthquake("Test", 6.5, 12, p.Item1, p.Item2, DateTimeOffset.UnixEpoch,
                "", EventId: i.ToString())).ToArray();
        foreach (var layer in layers)
            layer.SetEarthquakes(events);

        // Change one event per bulletin, keeping all epicenters warm. Includes distance
        // for the expiration countdown, combined forecasts and render grouping, not drawing.
        var times = new double[160];
        long bytes = 0;
        double checksum = 0;
        for (var i = -32; i < times.Length; i++)
        {
            events[0] = events[0] with { Magnitude = 6.0 + (i + 32) * 0.005 };
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            foreach (var layer in layers)
            {
                checksum += layer.GetMaximumAffectedRegionDistanceKm(events[0]) ?? 0;
                layer.SetEarthquakes(events);
                checksum += layer.BandCount + layer.GetEventPeak(0).Band;
            }
            if (i < 0)
                continue;
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
        }
        Array.Sort(times);
        Console.WriteLine($"6 alerts, 1 update: median {times[80]:F3} ms, p95 {times[151]:F3} ms, " +
                          $"{bytes / times.Length} B/update, checksum {checksum:F6}");
        foreach (var layer in layers)
            Verify(layer, events);
        Console.WriteLine("Verified merged regions, individual peaks, render reuse, updates and removals on all three scales.");
    }

    private static void Verify(IntensityRegionLayer layer, Earthquake[] events)
    {
        void Check(Earthquake[] active)
        {
            var previous = layer.RenderIdentity;
            var before = layer.MergedBands.ToArray();
            layer.SetEarthquakes(active);
            var expected = new byte[before.Length];
            for (var i = 0; i < active.Length; i++)
            {
                var quake = active[i];
                var peak = 0;
                var nearest = double.PositiveInfinity;
                if (quake.Magnitude > 0)
                {
                    // Direct evaluation independent of the per-event band cache and SIMD merge.
                    var distances = layer.GetEpicenterDistances(quake);
                    var source = layer.PrepareAttenuation(quake);
                    for (var j = 0; j < distances.Length; j++)
                    {
                        var band = layer.EstimateIntensityBand(source, distances[j], j);
                        nearest = Math.Min(nearest, distances[j]);
                        peak = Math.Max(peak, band);
                        expected[j] = (byte)Math.Max(expected[j], band);
                    }
                }
                if (layer.GetEventPeak(i) != (nearest, peak))
                    throw new InvalidDataException($"Stale {layer.Scale} card for event {i}.");
            }
            if (!layer.MergedBands.SequenceEqual(expected) ||
                ReferenceEquals(previous, layer.RenderIdentity) != before.AsSpan().SequenceEqual(expected) ||
                (layer.BandCount == 0) != expected.All(b => b == 0))
                throw new InvalidDataException($"Incorrect {layer.Scale} merge or render invalidation.");
        }

        Check(events);
        Check([.. events.Reverse()]);
        var first = events[0];
        Check([.. events, first with { EventId = "duplicate", Serial = 2 }]);
        Check([first, first with { Magnitude = 0 }]);
        Check([first with { Magnitude = 5.2, DepthKm = 180 }, events[2]]);
        Check([first with { Latitude = 36.1, Longitude = 139.5 }]);
        Check([.. events, .. events.Select(e => e with { Latitude = e.Latitude + 0.1 })]);
        Check(events);
        Check([]);
        Check([first with { Magnitude = 0 }]);
        Check([]);
    }
}
