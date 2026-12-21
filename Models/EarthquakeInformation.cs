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
    internal string? JmaObservationTitle => Source != EarthquakeSource.Jma ? null : Title.Trim() switch
    {
        FlashTitle => FlashTitle,
        "震源・震度情報" or "震源・震度に関する情報" => "震源・震度情報",
        _ => null
    };
    internal bool IsJmaFlash => JmaObservationTitle == FlashTitle;
    internal bool IsJmaIntensityReport => JmaObservationTitle is not null;

    internal IReadOnlyDictionary<string, byte>? Observations { get; init; }
}
