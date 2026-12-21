using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;

internal static class TaiwanChecks
{
    public static void Run()
    {
        var regions = GeoJsonLoader.LoadTaiwanRegions("Data/taiwan.json");
        if (regions.Count != 20 || regions.Sum(region => region.Polygons.Count) != 100)
        {
            throw new InvalidDataException("Unexpected county or island coverage.");
        }

        var coast = GeoJsonLoader.LoadBaseMap([], regions).Single();
        if (!coast.IsArea || coast.Rings.Any(r => r.Count < 4 || r[0] != r[^1]) ||
            coast.Rings.Sum(r => r.Count - 1) != 3622)
            throw new InvalidDataException("Unexpected Taiwan coastline or internal district edges.");

        CheckCountyCoverage();
        var layer = new IntensityRegionLayer(regions, new AppSettings(), IntensityRegionScale.TaiwanCwa);
        var quake = new Earthquake("Test", 6, 10, 0, 0, DateTimeOffset.UnixEpoch, "");
        var simulation = quake with { Longitude = 121.6, Latitude = 23.98, Source = EarthquakeSource.Simulation };
        layer.SetEarthquake(simulation);
        if (layer.BandCount < 2)
            throw new InvalidDataException("Missing Taiwan intensity overlay.");
        layer.SetEarthquakes([simulation, simulation with { Magnitude = 7.2 }]);
        if (layer.GetEventPeak(0) != (0d, 5) || layer.GetEventPeak(1) != (0d, 9))
            throw new InvalidDataException("The card needs the individual event peak, not the merged map peak.");
        layer.SetEarthquakes([]);
        if (layer.BandCount != 0)
            throw new InvalidDataException("Taiwan outlines remain after clearing.");
        (string Code, double Lon, double Lat)[] points =
        [
            ("711000", 121.56355, 25.03737), // Taipei, inside the New Taipei hole
            ("711500", 121.46575, 25.01195),
            ("711800", 120.45358, 23.48151), // Chiayi City, inside the county hole
            ("713000", 121.60, 23.98),
            ("713200", 119.5707, 23.5673),   // Penghu
            ("713100", 121.49, 22.66),       // Green Island
            ("713100", 121.55, 22.05),       // Orchid Island
            ("712900", 120.37, 22.34)        // Xiaoliuqiu
        ];
        foreach (var (code, lon, lat) in points)
        {
            var distances = layer.GetEpicenterDistances(quake with { Longitude = lon, Latitude = lat });
            var matches = regions.Where((_, i) => distances[i] == 0).Select(region => region.Code);
            if (!matches.SequenceEqual([code]))
            {
                throw new InvalidDataException($"Wrong region at {lon}, {lat}, expected {code}.");
            }
        }

        (double Pga, double Pgv, int Band)[] thresholds =
        [
            (0.79, 200, 0), (0.8, 0, 1), (2.5, 0, 2), (8, 0, 3), (25, 0, 4),
            (79.99, 200, 4), (80, 0, 4), (80, 14.99, 4), (80, 15, 5), (80, 30, 6),
            (80, 50, 7), (80, 80, 8), (80, 140, 8), (80, 140.01, 9)
        ];
        foreach (var (pga, pgv, band) in thresholds)
        {
            if (TaiwanIntensity.Classify(pga, pgv) != band)
            {
                throw new InvalidDataException($"Wrong CWA band for PGA={pga}, PGV={pgv}.");
            }
        }

        (double Magnitude, double Depth, double Distance, int Band)[] estimates =
        [
            (0, 0, 0, 0), (1, 0, 0, 1), (5, 10, 0, 4), (6, 10, 0, 5),
            (6.5, 10, 0, 6), (7.2, 24, 32, 5), (7.2, 15.5, 0, 8),
            (7.2, 10, 0, 9), (7.2, 300, 0, 2), (7.2, 0, 900, 0)
        ];
        foreach (var (magnitude, depth, distance, band) in estimates)
        {
            var source = layer.PrepareAttenuation(quake with { Magnitude = magnitude, DepthKm = depth });
            if (layer.EstimateIntensityBand(source, distance, 0) != band)
            {
                throw new InvalidDataException($"Wrong estimate for M{magnitude}, H={depth}, R={distance}.");
            }
        }
        Console.WriteLine($"Verified {regions.Count} Taiwan regions, {points.Length} locations, " +
                          $"{thresholds.Length} thresholds and {estimates.Length} estimates.");
    }

    private static void CheckCountyCoverage()
    {
        var settings = AppSettings.Load(AppContext.BaseDirectory);
        var counties = TopoJsonSeismicRegionLoader.Load(settings.ChinaCountiesTopoJsonPath,
            settings.ChinaCountyOffsetLongitude, settings.ChinaCountyOffsetLatitude, excludeTaiwan: true);
        var original = TopoJsonSeismicRegionLoader.Load("Data/xian_quanguo.json", excludeTaiwan: true);
        if (counties.Any(r => r.Code == "710000") ||
            !counties.Select(r => r.Code).ToHashSet().SetEquals(original.Select(r => r.Code)))
        {
            throw new InvalidDataException("Unexpected county coverage after Taiwan replacement.");
        }

        var layer = new IntensityRegionLayer(counties, settings, IntensityRegionScale.ChinaMacroseismic);
        var quake = new Earthquake("Test", 6, 10, 0, 0, DateTimeOffset.UnixEpoch, "");
        (string Code, double Lon, double Lat)[] locations =
        [
            ("350527", 118.32, 24.44),       // Kinmen
            ("350122", 119.933, 26.153),     // Nangan
            ("350122", 119.9774, 26.2171),   // Beigan
            ("230404", 130.28, 47.28),       // Hegang and Shenzhen both have a Nanshan district
            ("440305", 113.935, 22.52),
            ("130824", 116.88693, 40.79009), // Opposite sides of the Hebei / Beijing boundary
            ("110118", 116.88518, 40.78912),
            ("610925", 108.75057, 32.07447), // Shaanxi / Chongqing
            ("500229", 108.74891, 32.07336),
            ("431026", 113.45805, 25.36808), // Hunan / Guangdong
            ("440281", 113.45917, 25.36642)
        ];
        foreach (var (code, lon, lat) in locations)
        {
            var distances = layer.GetEpicenterDistances(quake with { Longitude = lon, Latitude = lat });
            var matches = counties.Where((_, i) => distances[i] == 0).Select(r => r.Code);
            if (!matches.SequenceEqual([code]))
            {
                throw new InvalidDataException($"Wrong county at {lon}, {lat}, expected {code}.");
            }
        }
        Console.WriteLine($"Verified {counties.Count} county regions and {locations.Length} locations.");
    }
}
