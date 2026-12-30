using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Maps;

internal readonly record struct LocalForecast(
    IntensityRegionScale Scale, int Band, bool Strong, DateTimeOffset Arrival, double TravelSeconds,
    bool Simulation = false)
{
    public int SecondsLeft(DateTimeOffset now) => (int)Math.Ceiling(Math.Max(0, (Arrival - now).TotalSeconds));
}

internal sealed class LocalSite(LocationSettings location, IntensityRegionLayer layer, int regionIndex)
{
    public LocationSettings Location => location;
    public IntensityRegionScale Scale => layer.Scale;

    internal bool MatchesCoast(double latitude, double longitude) =>
        Scale == IntensityRegionScale.JapanShindo && layer.BordersCoast(regionIndex, latitude, longitude);

    public static LocalSite? Resolve(AppSettings settings, IEnumerable<IntensityRegionLayer> layers)
    {
        if (settings.Location is not { } point)
            return null;

        IntensityRegionLayer? china = null;
        foreach (var candidate in layers)
        {
            if (candidate.Scale == IntensityRegionScale.ChinaMacroseismic)
            {
                china = candidate;
                continue;
            }
            var index = candidate.FindContainingRegion(point.Latitude, point.Longitude);
            if (index >= 0)
                return new LocalSite(point, candidate, index);
        }

        // China uses no region-specific coefficient. Use the same model outside
        // mapped areas, including when no county geometry could be loaded.
        china ??= new IntensityRegionLayer([], settings, IntensityRegionScale.ChinaMacroseismic);
        return new LocalSite(point, china, -1);
    }

    public LocalForecast? Estimate(Earthquake quake)
    {
        var distance = MapCanvas.DistanceKm(quake.Latitude, quake.Longitude, location.Latitude, location.Longitude);
        var band = layer.EstimateAtPoint(quake, distance, regionIndex);
        var china = Scale == IntensityRegionScale.ChinaMacroseismic;
        if (band == 0 || band < (china ? location.FeltIntensity : location.FeltShindo))
            return null;

        var strong = band >= (china ? location.StrongIntensity : location.StrongShindo);
        var seconds = WaveTravel.For(quake, false).Arrival(distance);
        return new LocalForecast(Scale, band, strong, quake.OriginTimeUtc.AddSeconds(seconds), seconds,
            quake.IsSimulation);
    }
}
