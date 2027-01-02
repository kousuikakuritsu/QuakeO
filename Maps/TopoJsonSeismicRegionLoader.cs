using System.Text.Json;
using QuakeO.Models;

namespace QuakeO.Maps;

public static class TopoJsonSeismicRegionLoader
{
    public static IReadOnlyList<SeismicRegion> Load(
        string filePath,
        double longitudeOffset = 0,
        double latitudeOffset = 0,
        bool excludeTaiwan = false)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(filePath));
        var root = document.RootElement;
        if (!root.TryGetProperty("type", out var type) ||
            type.GetString() != "Topology" ||
            !root.TryGetProperty("transform", out var transform) ||
            !root.TryGetProperty("arcs", out var arcsElement) ||
            arcsElement.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("objects", out var objects))
        {
            throw new InvalidDataException(string.Format(Strings.TopologyInvalid, filePath));
        }

        var scale = ReadPair(transform, "scale");
        var translate = ReadPair(transform, "translate");
        var arcs = arcsElement.EnumerateArray()
            .Select(arc => DecodeArc(arc, scale, translate, longitudeOffset, latitudeOffset))
            .ToArray();
        var geometryCollection = objects.EnumerateObject()
            .Select(property => property.Value)
            .FirstOrDefault(value =>
                value.TryGetProperty("type", out var objectType) &&
                objectType.GetString() == "GeometryCollection" &&
                value.TryGetProperty("geometries", out var geometries) &&
                geometries.ValueKind == JsonValueKind.Array);
        if (geometryCollection.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidDataException(string.Format(Strings.TopologyCollection, filePath));
        }

        var regions = new Dictionary<string, (string Name, List<MapPolygon> Polygons,
            List<IReadOnlyList<(double Longitude, double Latitude)>> CityEdges)>(StringComparer.Ordinal);
        var owners = new int[arcs.Length];
        foreach (var geometry in geometryCollection.GetProperty("geometries").EnumerateArray())
        {
            if (!geometry.TryGetProperty("properties", out var properties) ||
                !properties.TryGetProperty("QUHUADAIMA", out var codeElement) ||
                !TryGetCode(codeElement, properties, out var code) ||
                !geometry.TryGetProperty("type", out var geometryType) ||
                !geometry.TryGetProperty("arcs", out var geometryArcs))
            {
                continue;
            }

            // TryGetCode resolves both the main polygons and daodian/NAME=710000.
            // Kinmen and Matsu belong to separate 35xxxx features in this source.
            if (excludeTaiwan && code == "710000")
            {
                continue;
            }

            var name = properties.TryGetProperty("NAME", out var nameElement) &&
                       nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString() ?? code
                : code;

            // Offshore fragments may precede the named mainland polygon.
            if (!regions.TryGetValue(code, out var region))
            {
                region = (name, [], []);
                regions.Add(code, region);
            }
            else if (region.Name == code && name != code && !string.IsNullOrWhiteSpace(name))
            {
                region.Name = name;
                regions[code] = region;
            }

            var city = CityCode(code);
            foreach (var polygonArcs in EnumeratePolygonArcs(geometryType.GetString(), geometryArcs))
            {
                var rings = new List<IReadOnlyList<(double Longitude, double Latitude)>>();
                foreach (var ringArcs in polygonArcs.EnumerateArray())
                {
                    var ring = DecodeRing(ringArcs, arcs, owners, city, region.CityEdges);
                    if (ring.Count >= 3)
                    {
                        rings.Add(ring);
                    }
                }

                if (rings.Count > 0)
                {
                    region.Polygons.Add(new MapPolygon(rings));
                }
            }
        }

        var result = regions
            .Where(item => item.Value.Polygons.Count > 0)
            .Select(item => new SeismicRegion(item.Key, DisplayName(item.Key, item.Value.Name), item.Value.Polygons)
            { CityEdges = item.Value.CityEdges })
            .ToArray();
        if (result.Length == 0)
        {
            throw new InvalidDataException(string.Format(Strings.TopologyPolygons, filePath));
        }

        return result;

        // Keep the map keys intact for forecasts, station readings and aggregation.
        // In the bundled topology 460000 is one offshore feature at 111.27 E,
        // 19.98 N. Only the ticker's province aggregation should say 海南省.
        string DisplayName(string code, string name) => (code, name) switch
        {
            ("xisha_", "xisha_") => Strings.CountyXishaZhongsha,
            ("nansha", "nansha") => Strings.CountyNansha,
            ("460000", "460000") => Strings.CountyQizhou,
            ("460200", "三亚市") when regions.ContainsKey("460202") => Strings.CountySanyaWestIsland,
            ("460300", "三沙市") when regions.ContainsKey("xisha_") => Strings.CountyYongxing,
            ("710000", "710000") => Strings.CountyTaiwan,
            ("632899", "自治州直辖") => Strings.CountyHaixiDirect,
            // Both Kaifeng districts share a single feature in the aligned map.
            ("410204", "鼓楼区" or "顺河回族区") when !regions.ContainsKey("410203") => Strings.CountyKaifengCombined,
            _ => name
        };
    }

    private static (double X, double Y) ReadPair(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var values) ||
            values.ValueKind != JsonValueKind.Array ||
            values.GetArrayLength() < 2 ||
            !values[0].TryGetDouble(out var x) ||
            !values[1].TryGetDouble(out var y) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y))
        {
            throw new InvalidDataException(string.Format(Strings.TopologyTransform, propertyName));
        }

        return (x, y);
    }

    private static (double Longitude, double Latitude)[] DecodeArc(
        JsonElement arc,
        (double X, double Y) scale,
        (double X, double Y) translate,
        double longitudeOffset,
        double latitudeOffset)
    {
        var result = new List<(double Longitude, double Latitude)>();
        var x = 0d;
        var y = 0d;
        foreach (var point in arc.EnumerateArray())
        {
            if (point.ValueKind != JsonValueKind.Array ||
                point.GetArrayLength() < 2 ||
                !point[0].TryGetDouble(out var deltaX) ||
                !point[1].TryGetDouble(out var deltaY))
            {
                continue;
            }

            x += deltaX;
            y += deltaY;
            var longitude = x * scale.X + translate.X + longitudeOffset;
            var latitude = y * scale.Y + translate.Y + latitudeOffset;
            if (double.IsFinite(longitude) && double.IsFinite(latitude))
            {
                result.Add((longitude, Math.Clamp(latitude, -85, 85)));
            }
        }

        return result.ToArray();
    }

    private static IEnumerable<JsonElement> EnumeratePolygonArcs(string? type, JsonElement arcs)
    {
        if (type == "Polygon")
        {
            yield return arcs;
        }
        else if (type == "MultiPolygon")
        {
            foreach (var polygon in arcs.EnumerateArray())
            {
                yield return polygon;
            }
        }
    }

    private static int CityCode(string code)
    {
        // Municipalities have district boundaries only. The xx90xx counties
        // administered directly by a province have no common prefecture.
        if (code.Length != 6 || !int.TryParse(code, out var county) ||
            county / 10000 is < 13 or 31 or 50 or > 65 || county / 100 % 100 == 0)
            return 0;
        return county / 100 % 100 == 90 ? county : county / 100 * 100;
    }

    private static List<(double Longitude, double Latitude)> DecodeRing(
        JsonElement arcReferences,
        IReadOnlyList<(double Longitude, double Latitude)[]> arcs, int[] owners, int city,
        List<IReadOnlyList<(double Longitude, double Latitude)>> cityEdges)
    {
        var result = new List<(double Longitude, double Latitude)>();
        foreach (var reference in arcReferences.EnumerateArray())
        {
            if (!reference.TryGetInt32(out var encodedIndex))
            {
                continue;
            }

            var arcIndex = encodedIndex >= 0 ? encodedIndex : ~encodedIndex;
            if (arcIndex < 0 || arcIndex >= arcs.Count)
            {
                throw new InvalidDataException(string.Format(Strings.TopologyArc, encodedIndex));
            }

            var arc = arcs[arcIndex];
            if (city != 0 && arc.Length >= 2)
            {
                // Only a shared arc between different cities in the same province
                // is an internal city border. Never stroke coasts or province edges.
                var owner = owners[arcIndex];
                if (owner == 0)
                    owners[arcIndex] = city;
                else if (owner != city && owner / 10000 == city / 10000)
                {
                    cityEdges.Add(arc);
                    owners[arcIndex] = -1;
                }
            }
            var start = result.Count == 0 ? 0 : 1;
            if (encodedIndex >= 0)
            {
                for (var index = start; index < arc.Length; index++)
                {
                    result.Add(arc[index]);
                }
            }
            else
            {
                for (var index = arc.Length - 1 - start; index >= 0; index--)
                {
                    result.Add(arc[index]);
                }
            }
        }

        return result;
    }

    private static bool TryGetCode(JsonElement element, JsonElement properties, out string code)
    {
        code = element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Number => element.GetRawText(),
            _ => string.Empty
        };
        if (code.Length == 6 && code.All(char.IsAsciiDigit))
        {
            return true;
        }

        if (code == "daodian" &&
            properties.TryGetProperty("NAME", out var islandName) &&
            islandName.ValueKind == JsonValueKind.String)
        {
            code = islandName.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(code);
        }

        return false;
    }
}
