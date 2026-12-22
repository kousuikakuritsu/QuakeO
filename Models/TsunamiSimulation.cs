using System.Globalization;

namespace QuakeO.Models;

internal static class TsunamiSimulation
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string ArrivalInput(TsunamiArea area, DateTimeOffset now)
    {
        if (area.FirstWaveAt is { } at)
        {
            var jst = at.ToJapanTime();
            return jst.ToString(jst.Date == now.ToJapanTime().Date ? "HH:mm" : "yyyy-MM-dd HH:mm", Invariant);
        }
        return area.FirstWave switch
        {
            TsunamiArea.Imminent => Strings.ArrivalSoon,
            TsunamiArea.Possible => Strings.ArrivalPossible,
            TsunamiArea.Confirmed => Strings.ArrivalConfirmed,
            _ => area.FirstWave
        };
    }

    public static TsunamiArea CreateArea(string code, string name, TsunamiLevel level, string arrival,
        string height, DateTimeOffset now)
    {
        var jst = now.ToJapanTime();
        DateTimeOffset? at = null;
        var first = arrival.Trim();
        switch (first)
        {
            case "": break;
            case var _ when first == Strings.ArrivalSoon:
            case "即将到达" or TsunamiArea.Imminent: first = TsunamiArea.Imminent; break;
            case var _ when first == Strings.ArrivalPossible:
            case "可能到达" or TsunamiArea.Possible: first = TsunamiArea.Possible; break;
            case var _ when first == Strings.ArrivalConfirmed:
            case "已到达" or TsunamiArea.Confirmed: first = TsunamiArea.Confirmed; break;
            default:
                if (first.StartsWith('+') && int.TryParse(first.AsSpan(1), NumberStyles.None, Invariant, out var minutes)
                    && minutes <= 1440)
                    at = jst.AddTicks(-(jst.Ticks % TimeSpan.TicksPerMinute)).AddMinutes(minutes);
                else if (TimeOnly.TryParseExact(first, "H:mm", Invariant, DateTimeStyles.None, out var time))
                    at = new DateTimeOffset(jst.Date + time.ToTimeSpan(), JapanTime.Offset);
                else if (DateTime.TryParseExact(first, "yyyy-MM-dd H:mm", Invariant, DateTimeStyles.None, out var date)
                    && date.Year > 1)
                    at = new DateTimeOffset(date, JapanTime.Offset);
                else
                    throw new FormatException(Strings.InvalidArrival);
                first = TsunamiArea.FormatArrival(at.Value, jst.Date);
                break;
        }

        var maximum = height.Trim();
        if (maximum.Length > 0)
        {
            if (!decimal.TryParse(maximum, NumberStyles.AllowDecimalPoint, Invariant, out var meters) || meters <= 0)
                throw new FormatException(Strings.InvalidWaveHeight);
            maximum = meters.ToString(Invariant) + " m";
        }
        return new TsunamiArea(code, name, level, first, maximum) { FirstWaveAt = at };
    }

    public static TsunamiReport CreateReport(List<TsunamiArea> areas, DateTimeOffset now)
    {
        if (areas.Count == 0)
            throw new ArgumentException(Strings.SelectArea, nameof(areas));
        // Sound and popup transitions read the nationwide maximum from the first area.
        var ordered = areas.OrderByDescending(a => a.Level).ThenBy(a => a.Code, StringComparer.Ordinal).ToArray();
        var status = ordered[0].Level == TsunamiLevel.Forecast ? TsunamiStatus.ForecastOnly : TsunamiStatus.Active;
        return new TsunamiReport(status, now, DateTimeOffset.MaxValue, null, ordered, [], Guid.NewGuid().ToString());
    }
}
