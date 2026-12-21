namespace QuakeO.Models;

internal static class JapanTime
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(9);

    public static DateTimeOffset ToJapanTime(this DateTimeOffset instant) => instant.ToOffset(Offset);
}
