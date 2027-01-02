namespace QuakeO.Models;

public sealed record Earthquake(
    string Title,
    double Magnitude,
    double DepthKm,
    double Latitude,
    double Longitude,
    DateTimeOffset OriginTimeUtc,
    string Status,
    double? EstimatedMaximumIntensity = null,
    IntensityScale? IntensityScale = null,
    string? EventId = null,
    int? Serial = null,
    bool IsWarning = true,
    bool IsFinal = false,
    bool DepthKnown = true,
    EarthquakeSource Source = EarthquakeSource.Unknown,
    DateTimeOffset? PublishedAtUtc = null)
{
    internal bool IsRegionalAlert => Source is EarthquakeSource.Sichuan or EarthquakeSource.Chongqing or EarthquakeSource.Fujian;
    internal bool IsVirtualReport { get; init; }
    internal bool IsSimulation => Source == EarthquakeSource.Simulation || IsVirtualReport;
}

public enum IntensityScale
{
    Intensity,
    Shindo
}

public enum EarthquakeSource
{
    Jma,
    Cenc,
    Simulation,
    Unknown,
    Cwa,
    Sichuan,
    Chongqing,
    Fujian
}

internal static class EarthquakeSourceLabels
{
    internal static string Label(this EarthquakeSource source) => source switch
    {
        EarthquakeSource.Sichuan => Strings.SichuanSource,
        EarthquakeSource.Chongqing => Strings.ChongqingSource,
        EarthquakeSource.Fujian => Strings.FujianSource,
        EarthquakeSource.Cenc => Strings.CencSource,
        EarthquakeSource.Cwa => Strings.CwaSource,
        EarthquakeSource.Jma => Strings.JmaSource,
        EarthquakeSource.Simulation => Strings.SimulationBadge,
        _ => Strings.UnknownSource
    };
}
