namespace QuakeO.Models;

public sealed record MapFeature(
    IReadOnlyList<IReadOnlyList<(double Longitude, double Latitude)>> Rings,
    bool IsArea);
