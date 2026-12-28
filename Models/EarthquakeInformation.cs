using System.Globalization;

namespace QuakeO.Models;

public sealed record EarthquakeInformation(
    string EventId,
    string Title,
    string Location,
    string Magnitude,
    string Depth,
    string? MaximumIntensity,
    string? AdditionalInformation,
    double Latitude,
    double Longitude,
    DateTimeOffset OriginTimeUtc,
    DateTimeOffset PublishedAtUtc,
    EarthquakeSource Source,
    DateTimeOffset? ReportTimeUtc = null)
{
    internal const string FlashTitle = "震度速報";
    internal const string DetailTitle = "震源・震度情報";
    internal bool IsVirtual { get; init; }
    internal bool UsesShindo => Source is EarthquakeSource.Jma or EarthquakeSource.Cwa;
    internal string? JmaObservationTitle => Source != EarthquakeSource.Jma ? null : Title.Trim() switch
    {
        FlashTitle => FlashTitle,
        DetailTitle or "震源・震度に関する情報" => DetailTitle,
        _ => null
    };
    internal bool IsJmaFlash => JmaObservationTitle == FlashTitle;
    internal bool IsJmaIntensityReport => JmaObservationTitle is not null ||
                                          (Source == EarthquakeSource.Jma && Observations is { Count: > 0 });

    internal IReadOnlyDictionary<string, byte>? Observations { get; init; }

    internal Earthquake? CreateIntensityEstimate()
    {
        if (IsJmaFlash || !double.IsFinite(Latitude) || !double.IsFinite(Longitude))
            return null;

        var magnitude = Magnitude.AsSpan().Trim().TrimStart('M').TrimStart('Ｍ');
        var depth = Depth.AsSpan().Trim();
        if (depth.EndsWith("km", StringComparison.OrdinalIgnoreCase))
            depth = depth[..^2];
        if (!double.TryParse(magnitude, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ||
            !double.IsFinite(m) || m <= 0 ||
            !double.TryParse(depth, NumberStyles.Float, CultureInfo.InvariantCulture, out var km) ||
            !double.IsFinite(km) || km < 0)
            return null;

        return new Earthquake(Location, m, km, Latitude, Longitude, OriginTimeUtc, Title,
            EventId: EventId, IsWarning: false, Source: Source)
        {
            IsVirtualReport = IsVirtual
        };
    }
}
