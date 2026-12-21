namespace QuakeO.Models;

public sealed record SeismicRegion(
    string Code,
    string Name,
    IReadOnlyList<MapPolygon> Polygons);

public sealed record MapPolygon(
    IReadOnlyList<IReadOnlyList<(double Longitude, double Latitude)>> Rings);
