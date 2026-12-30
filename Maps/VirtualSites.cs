using QuakeO.Models;
using QuakeO.Services;

namespace QuakeO.Maps;

public sealed partial class IntensityRegionLayer
{
    internal int SimulatedPeak(Earthquake estimate)
    {
        if (_scale != IntensityRegionScale.ChinaMacroseismic)
            return GetForecast(estimate).Peak.Band;
        var source = PrepareAttenuation(estimate);
        var distances = GetEpicenterDistances(estimate);
        var peak = 0;
        for (var i = 0; i < distances.Length; i++)
        {
            if (!Mainland(_regions[i]))
                continue;
            var km = distances[i];
            var intensity = IntensityCalibration.China(source.LogPgv(km), _settings.ChinaIntensityBias, source.China, km, false);
            if (intensity >= 11.5)
                return 12;
            peak = Math.Max(peak, (int)(intensity + 0.5));
        }
        return peak;
    }

    // Synthetic land grid (~11 km). Include a site on smaller inhabited islands
    // and in compact districts that may fall between grid points.
    internal IEnumerable<KyoshinStation> TaiwanSites()
    {
        if (_scale != IntensityRegionScale.TaiwanCwa)
            yield break;
        foreach (var region in _regions)
        {
            var largest = region.Polygons.MaxBy(p => p.Area);
            foreach (var polygon in region.Polygons)
                if (polygon == largest || polygon.Area >= 5_000_000)
                    yield return InteriorSite(polygon);
        }
        for (var lat = 218; lat <= 256; lat++)
            for (var lon = 1190; lon <= 1222; lon++)
                if (FindContainingRegion(lat / 10d, lon / 10d) >= 0)
                    yield return new KyoshinStation(lat / 10d, lon / 10d);
    }

    private static bool Mainland(ProjectedRegion region) =>
        region.Province is >= 11 and <= 65 && region.Code != "350527";

    // Called once on the simulation worker. Use the mapped coastline rather
    // than the closest triggered instrument, without touching UI caches.
    internal bool IsDistantFromRegions(Earthquake source, double thresholdKm, CancellationToken token)
    {
        var x = source.Longitude * Math.PI / 180 * EarthRadiusMeters;
        var scale = Math.Max(0.01, Math.Cos(source.Latitude * Math.PI / 180));
        foreach (var region in _regions)
        {
            token.ThrowIfCancellationRequested();
            if (GetDistanceToRegionKm(source.Latitude, x, scale, region) < thresholdKm)
                return false;
        }
        return true;
    }

    // Both local maps are simplified independently at 0.01 degrees.
    internal bool BordersCoast(int index, double latitude, double longitude)
    {
        if ((uint)index >= (uint)_regions.Length)
            return false;
        var x = longitude * Math.PI / 180 * EarthRadiusMeters;
        foreach (var polygon in _regions[index].Polygons)
        {
            if (x < polygon.MinX - 1600 || x > polygon.MaxX + 1600)
                continue;
            foreach (var point in polygon.Rings[0].Points)
            {
                var dy = (point.Latitude - latitude) * 111_200;
                var dx = (point.X - x) * point.CosLatitude;
                if (dx * dx + dy * dy <= 1120 * 1120)
                    return true;
            }
        }
        return false;
    }

    internal string? AreaAt(double latitude, double longitude)
    {
        var index = FindContainingRegion(latitude, longitude);
        return index < 0 ? null : _regions[index].Name;
    }

    internal int StationRegion(KyoshinStation site, out string? code)
    {
        var index = FindContainingRegion(site.Latitude, site.Longitude);
        if (index < 0)
        {
            // A simplified coastline may leave a coastal station just outside
            // the polygon. Do not assign an unmapped island to a distant area.
            var x = site.Longitude * Math.PI / 180 * EarthRadiusMeters;
            var scale = Math.Cos(site.Latitude * Math.PI / 180);
            var nearest = 3d;
            for (var i = 0; i < _regions.Length; i++)
            {
                var km = GetDistanceToRegionKm(site.Latitude, x, scale, _regions[i]);
                if (km < nearest)
                {
                    nearest = km;
                    index = i;
                }
            }
        }
        code = index < 0 ? null : _regions[index].Code;
        return index;
    }

    // Read only immutable geometry here. Background simulations must not mutate
    // the UI forecast caches or let the hidden source influence camera focus.
    internal IEnumerable<(KyoshinStation Site, string Code, double DistanceKm, int Band)> MainlandSites(
        Earthquake quake, CancellationToken token, Attenuation? attenuation = null)
    {
        if (_scale != IntensityRegionScale.ChinaMacroseismic || !IsEstimable(quake))
            yield break;
        var source = attenuation ?? PrepareAttenuation(quake, virtualSource: true);
        var x = quake.Longitude * Math.PI / 180 * EarthRadiusMeters;
        var scale = Math.Max(0.01, Math.Cos(quake.Latitude * Math.PI / 180));
        foreach (var region in _regions)
        {
            token.ThrowIfCancellationRequested();
            if (!Mainland(region))
                continue;
            var km = GetDistanceToRegionKm(quake.Latitude, x, scale, region);
            var pgv = source.LogPgv(km);
            // Round like the map, but always include band I regardless of map visibility.
            var raw = IntensityCalibration.China(pgv, _settings.ChinaIntensityBias, source.China, km, false);
            if (raw >= 0.5)
                yield return (InteriorSite(region.Polygons.MaxBy(p => p.Area)!), region.Code, km,
                    (int)Math.Min(12, raw + 0.5));
        }
    }

    // A polygon centroid can fall in the sea or in a hole. Use the midpoint of
    // the widest interior interval across the largest land component instead.
    private static KyoshinStation InteriorSite(ProjectedPolygon polygon)
    {
        var y = (polygon.MinY + polygon.MaxY) / 2;
        var crossings = new List<double>();
        foreach (var ring in polygon.Rings)
        {
            var last = ring.Points[^1];
            foreach (var p in ring.Points)
            {
                if ((p.Y > y) != (last.Y > y))
                    crossings.Add(p.X + (last.X - p.X) * (y - p.Y) / (last.Y - p.Y));
                last = p;
            }
        }
        crossings.Sort();
        var width = 0d;
        var x = polygon.Center.X;
        for (var i = 1; i < crossings.Count; i += 2)
        {
            if (crossings[i] - crossings[i - 1] <= width)
                continue;
            width = crossings[i] - crossings[i - 1];
            x = (crossings[i] + crossings[i - 1]) / 2;
        }
        return new KyoshinStation(Math.Atan(Math.Sinh(y / EarthRadiusMeters)) * 180 / Math.PI,
            x / EarthRadiusMeters * 180 / Math.PI);
    }
}
