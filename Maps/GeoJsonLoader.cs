using System.Text.Json;
using QuakeO.Models;
using GeoPoint = (double Longitude, double Latitude);

namespace QuakeO.Maps;

public static class GeoJsonLoader
{
    internal const string TsunamiFile = "japan_tsunami_info_area_0.01.geojson";
    public static IReadOnlyList<MapFeature> LoadDirectory(string directoryPath, string? excludedFilePath = null)
        => LoadBaseMap(GetBaseMapFiles(directoryPath, excludedFilePath, null), []);

    internal static string[] GetBaseMapFiles(string directoryPath, string? japanRegions, string? taiwanRegions)
    {
        if (!Directory.Exists(directoryPath))
        {
            throw new DirectoryNotFoundException($"GeoJSON directory does not exist: {directoryPath}");
        }

        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var japanPath = japanRegions is null ? null : Path.GetFullPath(japanRegions);
        var taiwanPath = taiwanRegions is null ? null : Path.GetFullPath(taiwanRegions);
        var files = Directory.GetFiles(directoryPath, "*.geojson", SearchOption.TopDirectoryOnly)
            .Where(path =>
                !Path.GetFileName(path).StartsWith("eew_", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(path).StartsWith("japan_tsunami_info_area_", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFullPath(path).Equals(japanPath, pathComparison) &&
                !Path.GetFullPath(path).Equals(taiwanPath, pathComparison))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Length == 0)
        {
            throw new InvalidDataException($"No GeoJSON files found in: {directoryPath}");
        }

        return files;
    }

    internal static Dictionary<string, List<IReadOnlyList<(double Longitude, double Latitude)>>> LoadTsunamiLines(
        string path, Dictionary<string, string>? names = null)
    {
        // GIS editors can keep the source open for writing on Windows.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var document = JsonDocument.Parse(stream);
        var result = new Dictionary<string, List<IReadOnlyList<(double Longitude, double Latitude)>>>();
        foreach (var feature in document.RootElement.GetProperty("features").EnumerateArray())
        {
            var code = feature.GetProperty("properties").GetProperty("code").ToString();
            var geometry = feature.GetProperty("geometry");
            if (code.Length == 0 || geometry.GetProperty("type").GetString() != "MultiLineString")
                continue;
            if (names is not null)
                names[code] = feature.GetProperty("properties").TryGetProperty("name", out var name) ? name.ToString() : code;
            if (!result.TryGetValue(code, out var lines))
                result.Add(code, lines = []);
            foreach (var line in geometry.GetProperty("coordinates").EnumerateArray())
                AddLine(line, lines);
        }
        if (result.Count == 0 || result.Values.Any(lines => lines.Count == 0))
            throw new InvalidDataException("海啸区划缺少有效海岸线");
        return result;
    }

    internal static IReadOnlyList<SeismicRegion> LoadTaiwanRegions(string path)
    {
        var regions = LoadSeismicRegions(path);
        // A partial or unrelated GeoJSON must not displace the old island layer.
        string[] expectedCodes =
        [
            "711000", "711100", "711200", "711300", "711400", "711500", "711600", "711700",
            "711800", "711900", "712000", "712200", "712300", "712400", "712500", "712600",
            "712900", "713000", "713100", "713200"
        ];
        if (regions.Count != expectedCodes.Length ||
            !regions.Select(region => region.Code).ToHashSet().SetEquals(expectedCodes))
        {
            throw new InvalidDataException("台湾区划应包含本岛及澎湖的 20 个县市。");
        }

        return regions;
    }

    internal static IReadOnlyList<MapFeature> LoadBaseMap(
        IEnumerable<string> files, IReadOnlyList<SeismicRegion> taiwanRegions,
        List<MapFeature>? provinces = null, List<MapFeature>? prefectures = null)
    {
        var detailed = taiwanRegions.SelectMany(region => region.Polygons)
            .Select(polygon => new MapFeature(polygon.Rings, IsArea: true))
            .ToArray();
        var features = new List<MapFeature>();
        var west = double.PositiveInfinity;
        var east = double.NegativeInfinity;
        var south = double.PositiveInfinity;
        var north = double.NegativeInfinity;
        foreach (var (longitude, latitude) in detailed.SelectMany(feature => feature.Rings[0]))
        {
            west = Math.Min(west, longitude);
            east = Math.Max(east, longitude);
            south = Math.Min(south, latitude);
            north = Math.Max(north, latitude);
        }

        // Only replace polygons of the coarse Taiwan province feature within the
        // supplied extent. Keep other provinces and outlying base-map islands intact.
        foreach (var file in files)
        {
            var start = features.Count;
            LoadFile(file, features, polygon => polygon.Rings[0].Any(p =>
                p.Longitude >= west && p.Longitude <= east && p.Latitude >= south && p.Latitude <= north));
            var name = Path.GetFileName(file);
            var outlines = name.Equals("china_provinces.geojson", StringComparison.OrdinalIgnoreCase)
                ? provinces
                : name.StartsWith("japan_prefectures_", StringComparison.OrdinalIgnoreCase) ? prefectures : null;
            outlines?.AddRange(features.Skip(start).Where(feature => feature.IsArea));
        }
        if (detailed.Length > 0)
            features.AddRange(MergeTaiwanCoastline(detailed));
        return features;
    }

    private static MapFeature[] MergeTaiwanCoastline(MapFeature[] districts)
    {
        // Adjacent districts traverse their shared edges in opposite directions.
        // Keep only coastlines in the tiles. The intensity layer owns the district strokes.
        var edges = new HashSet<(GeoPoint From, GeoPoint To)>();
        foreach (var ring in districts.SelectMany(d => d.Rings))
        {
            var from = ring[^1];
            foreach (var to in ring)
            {
                if (from != to && !edges.Remove((to, from)))
                    edges.Add((from, to));
                from = to;
            }
        }

        // Fall back to the original polygons if a replacement file lacks shared topology.
        var next = new Dictionary<GeoPoint, GeoPoint>();
        foreach (var (from, to) in edges)
        {
            if (!next.TryAdd(from, to))
                return districts;
        }

        // EvenOdd filling preserves detached islands and interior holes.
        var rings = new List<IReadOnlyList<GeoPoint>>();
        foreach (var start in next.Keys.ToArray())
        {
            if (!next.ContainsKey(start))
                continue;
            var ring = new List<GeoPoint> { start };
            var point = start;
            do
            {
                if (!next.Remove(point, out point))
                    return districts;
                ring.Add(point);
            } while (point != start);
            rings.Add(ring);
        }
        return rings.Count == 0 ? districts : [new MapFeature(rings, IsArea: true)];
    }

    public static IReadOnlyList<SeismicRegion> LoadSeismicRegions(string filePath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(filePath));
        var root = document.RootElement;
        if (!root.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"GeoJSON must be a FeatureCollection with a features array: {filePath}");
        }

        var result = new List<SeismicRegion>();
        foreach (var feature in features.EnumerateArray())
        {
            if (feature.ValueKind != JsonValueKind.Object ||
                !feature.TryGetProperty("properties", out var properties) ||
                properties.ValueKind != JsonValueKind.Object ||
                !properties.TryGetProperty("code", out var codeElement) ||
                !feature.TryGetProperty("geometry", out var geometry) ||
                geometry.ValueKind != JsonValueKind.Object ||
                !geometry.TryGetProperty("type", out var typeElement) ||
                !geometry.TryGetProperty("coordinates", out var coordinates) ||
                coordinates.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var code = codeElement.ValueKind switch
            {
                JsonValueKind.String => codeElement.GetString(),
                JsonValueKind.Number => codeElement.GetRawText(),
                _ => null
            };
            if (string.IsNullOrWhiteSpace(code))
            {
                continue;
            }

            var name = (properties.TryGetProperty("fullname", out var nameElement) ||
                        properties.TryGetProperty("name", out nameElement)) &&
                       nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString() ?? code
                : code;
            var polygons = new List<MapPolygon>();
            switch (typeElement.GetString())
            {
                case "Polygon":
                    AddRegionPolygon(coordinates, polygons);
                    break;
                case "MultiPolygon":
                    foreach (var polygon in coordinates.EnumerateArray())
                    {
                        AddRegionPolygon(polygon, polygons);
                    }

                    break;
            }

            if (polygons.Count > 0)
            {
                result.Add(new SeismicRegion(code, name, polygons));
            }
        }

        return result;
    }

    private static void LoadFile(string path, List<MapFeature> result, Predicate<MapFeature> replaced)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (!root.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"GeoJSON must be a FeatureCollection with a features array: {path}");
        }

        foreach (var feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("geometry", out var geometry) ||
                geometry.ValueKind != JsonValueKind.Object ||
                !geometry.TryGetProperty("type", out var typeElement) ||
                !geometry.TryGetProperty("coordinates", out var coordinates))
            {
                continue;
            }

            var first = result.Count;
            var type = typeElement.GetString();
            if (type == "Polygon")
            {
                AddPolygonFeature(coordinates, result);
            }
            else if (type == "MultiPolygon")
            {
                foreach (var polygon in coordinates.EnumerateArray())
                {
                    AddPolygonFeature(polygon, result);
                }
            }
            else if (type == "LineString")
            {
                AddLineFeature(coordinates, result);
            }
            else if (type == "MultiLineString")
            {
                foreach (var line in coordinates.EnumerateArray())
                {
                    AddLineFeature(line, result);
                }
            }
            if (feature.TryGetProperty("properties", out var properties) &&
                properties.ValueKind == JsonValueKind.Object &&
                properties.TryGetProperty("gb", out var gb) && gb.ToString() == "156710000")
            {
                for (var i = result.Count - 1; i >= first; i--)
                {
                    if (result[i].IsArea && replaced(result[i]))
                    {
                        result.RemoveAt(i);
                    }
                }
            }
        }
    }

    private static void AddPolygonFeature(JsonElement coordinates, List<MapFeature> features)
    {
        var rings = new List<IReadOnlyList<(double Longitude, double Latitude)>>();
        AddPolygon(coordinates, rings);
        if (rings.Count > 0)
        {
            features.Add(new MapFeature(rings, IsArea: true));
        }
    }

    private static void AddPolygon(JsonElement coordinates, List<IReadOnlyList<(double Longitude, double Latitude)>> rings)
    {
        foreach (var ringElement in coordinates.EnumerateArray())
        {
            var ring = new List<(double Longitude, double Latitude)>();
            foreach (var point in ringElement.EnumerateArray())
            {
                if (point.GetArrayLength() >= 2 &&
                    point[0].TryGetDouble(out var longitude) &&
                    point[1].TryGetDouble(out var latitude) &&
                    double.IsFinite(longitude) && double.IsFinite(latitude))
                {
                    ring.Add((longitude, Math.Clamp(latitude, -85, 85)));
                }
            }

            if (ring.Count >= 3)
            {
                rings.Add(ring);
            }
        }
    }

    private static void AddLineFeature(JsonElement coordinates, List<MapFeature> features)
    {
        var lines = new List<IReadOnlyList<(double Longitude, double Latitude)>>();
        AddLine(coordinates, lines);
        if (lines.Count > 0)
        {
            features.Add(new MapFeature(lines, IsArea: false));
        }
    }

    private static void AddLine(JsonElement coordinates, List<IReadOnlyList<(double Longitude, double Latitude)>> lines)
    {
        var line = new List<(double Longitude, double Latitude)>();
        foreach (var point in coordinates.EnumerateArray())
        {
            if (point.GetArrayLength() >= 2 &&
                point[0].TryGetDouble(out var longitude) &&
                point[1].TryGetDouble(out var latitude) &&
                double.IsFinite(longitude) && double.IsFinite(latitude))
            {
                line.Add((longitude, Math.Clamp(latitude, -85, 85)));
            }
        }

        if (line.Count >= 2)
        {
            lines.Add(line);
        }
    }

    private static void AddRegionPolygon(JsonElement coordinates, List<MapPolygon> polygons)
    {
        var rings = new List<IReadOnlyList<(double Longitude, double Latitude)>>();
        AddPolygon(coordinates, rings);
        if (rings.Count > 0)
        {
            polygons.Add(new MapPolygon(rings));
        }
    }
}
