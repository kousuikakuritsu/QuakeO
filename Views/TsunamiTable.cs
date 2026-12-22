using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using QuakeO.Models;

namespace QuakeO.Views;

internal readonly record struct TsunamiRow(
    TsunamiLevel? Level, string Name, string First, string Maximum, bool IsHeader = false,
    DateTimeOffset? ExpectedAt = null, TsunamiObservation? Observation = null)
{
    // Local display threshold only. Passing an ETA never confirms a measured arrival.
    private static readonly TimeSpan ImminentWindow = TimeSpan.FromMinutes(5);
    public string DayPeriod { get; init; } = "";

    public string FirstAt(DateTimeOffset now)
    {
        if (ExpectedAt is not { } eta || First is TsunamiArea.Confirmed or TsunamiArea.Possible)
            return First;
        if (now >= eta)
            return TsunamiArea.Possible;
        return eta - now <= ImminentWindow ? TsunamiArea.Imminent : First;
    }
}

internal static partial class TsunamiTable
{
    public static TsunamiObservation? PriorityObservation(TsunamiArea[] previous, TsunamiArea[] current,
        TsunamiObservation[] oldObservations, TsunamiObservation[] observations)
    {
        if (previous.Length == 0 || previous.Length != current.Length || !observations.Any(o => o.HasMeasuredHeight))
            return null;

        // Ignore revisions to arrival times and predicted heights, but not a change
        // in any individual warning area, even if the nationwide maximum is unchanged.
        var levels = previous.ToDictionary(a => a.Code, a => a.Level);
        if (current.Any(a => !levels.TryGetValue(a.Code, out var level) || level != a.Level))
            return null;

        var existing = oldObservations.ToHashSet();
        return observations.FirstOrDefault(o => o.HasMeasuredHeight && !existing.Contains(o))
            ?? observations.First(o => o.HasMeasuredHeight);
    }

    public static List<List<TsunamiRow>> Paginate(TsunamiReport report, TsunamiArea[] areas, int maxRows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 2);
        var pages = new List<List<TsunamiRow>>();
        if (areas.Length == 0)
            return pages;

        foreach (var group in areas.OrderByDescending(a => a.Level).GroupBy(a => a.Level))
        {
            var title = group.Key switch
            {
                TsunamiLevel.MajorWarning => Strings.JapanMajorWarning,
                TsunamiLevel.Warning => Strings.JapanTsunamiWarning,
                TsunamiLevel.Advisory => Strings.JapanTsunamiAdvisory,
                _ => Strings.JapanTsunamiForecast
            };
            var header = new TsunamiRow(group.Key, title, Strings.FirstWave, Strings.MaximumWave, true);
            var rows = group.OrderBy(area => area.FirstWave switch
                {
                    TsunamiArea.Confirmed or TsunamiArea.Possible => 0,
                    TsunamiArea.Imminent => 1,
                    _ => 2
                })
                .ThenBy(area => area.FirstWaveAt ?? DateTimeOffset.MaxValue)
                .Select(area => new TsunamiRow(group.Key, area.Name, Value(area.FirstWave),
                    Height(area.MaxWave), ExpectedAt: area.FirstWaveAt));
            AddGroup(header, rows);
        }

        // Keep observations off forecast pages, including when the last forecast page has room.
        foreach (var group in report.Observations.GroupBy(o => o.Source))
        {
            var title = group.Key.StartsWith("沿岸推定", StringComparison.Ordinal) ? Strings.CoastalEstimate
                : group.Key.StartsWith("近海", StringComparison.Ordinal) ? Strings.OffshoreObservation : Strings.ObservedTsunami;
            var header = new TsunamiRow(null, title, "", "", true);
            AddGroup(header, group.Select(ObservationRow).OrderByDescending(item => item.Height).Select(item => item.Row));
        }
        return pages;

        void AddGroup(TsunamiRow header, IEnumerable<TsunamiRow> rows)
        {
            var page = pages.LastOrDefault();
            if (page is null || page.Count + 2 > maxRows || page[0].Level.HasValue != header.Level.HasValue)
                pages.Add(page = []);
            page.Add(header);
            foreach (var row in rows)
            {
                if (page.Count == maxRows)
                    pages.Add(page = [header]);
                page.Add(row);
            }
        }
    }

    [GeneratedRegex(@"([0-9]+(?:\.[0-9]+)?)\s*(cm|センチメートル|m|メートル)")]
    private static partial Regex HeightPattern();

    private static (TsunamiRow Row, decimal? Height) ObservationRow(TsunamiObservation observation)
    {
        var first = Value(observation.FirstWave);
        var dayPeriod = "";
        if (observation.FirstWaveAt?.ToJapanTime() is { } at)
        {
            first = FormattableString.Invariant($"{at.Hour % 12}:{at.Minute:00}");
            dayPeriod = string.Format(System.Globalization.CultureInfo.InvariantCulture, Strings.DayPeriod, at.Day, at.Hour < 12 ? Strings.Morning : Strings.Afternoon);
        }
        var maximum = observation.MaxWave.Normalize(NormalizationForm.FormKC);
        var match = HeightPattern().Match(maximum);
        const decimal maxMeters = decimal.MaxValue / 100;
        var cm = observation.HeightMeters is >= 0 and <= maxMeters ? observation.HeightMeters * 100 : null;
        if (cm is null && match.Success && decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value) && value <= maxMeters)
            cm = match.Groups[2].Value is "cm" or "センチメートル" ? value : value * 100;
        if (cm.HasValue)
        {
            var qualifier = match.Success ? maximum[(match.Index + match.Length)..].Trim() : maximum;
            maximum = cm.Value.ToString("0.############################", CultureInfo.InvariantCulture) + "cm" + qualifier;
        }
        return (new TsunamiRow(null, observation.Name, first, Value(maximum), Observation: observation)
        { DayPeriod = dayPeriod }, cm);
    }

    private static string Height(string value)
    {
        var height = Value(value).Normalize(NormalizationForm.FormKC);
        var unit = height.IndexOf('m');
        return unit > 0 && char.IsAsciiDigit(height[unit - 1]) ? height.Insert(unit, " ") : height;
    }

    private static string Value(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
}
