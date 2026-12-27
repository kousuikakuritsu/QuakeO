namespace QuakeO.Models;

public sealed record SeismicRegion(
    string Code,
    string Name,
    IReadOnlyList<MapPolygon> Polygons)
{
    // Each shared arc is stored on just one of its two counties.
    internal IReadOnlyList<IReadOnlyList<(double Longitude, double Latitude)>> CityEdges { get; init; } = [];
}

public sealed record MapPolygon(
    IReadOnlyList<IReadOnlyList<(double Longitude, double Latitude)>> Rings);
