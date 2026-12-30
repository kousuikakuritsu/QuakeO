using System.Globalization;
using System.Text;
using QuakeO.Models;

namespace QuakeO.Views;

internal readonly record struct TsunamiRow(
    TsunamiLevel? Level, string Name, string First, string Maximum, bool IsHeader = false,
    DateTimeOffset? ExpectedAt = null, TsunamiObservation? Observation = null)
{
    public string DayPeriod { get; init; } = "";

    public string FirstAt(DateTimeOffset now) => TsunamiArea.ArrivalAt(First, ExpectedAt, now);
}

internal static class TsunamiTable
{
    public static TsunamiObservation? PriorityObservation(TsunamiArea[] previous, TsunamiArea[] current,
        TsunamiObservation[] oldObservations, TsunamiObservation[] observations)
    {
        if (previous.Length == 0 || previous.Length != current.Length || !observations.Any(o => o.HasMeasuredHeight))
            return null;

        // Ignore revisions to arrival times and predicted heights, but not a change
        // in any individual warning area, even if the nationwide maximum is unchanged.
        if (!TsunamiOrder.SameLevels(previous, current))
        {
            var levels = previous.ToDictionary(a => a.Code, a => a.Level);
            if (current.Any(a => !levels.TryGetValue(a.Code, out var level) || level != a.Level))
                return null;
        }

        // Most updates retain station order. Only index the old bulletin if a
        // changed row was actually moved from elsewhere in it.
        TsunamiObservation? first = null;
        HashSet<TsunamiObservation>? existing = null;
        for (var i = 0; i < observations.Length; i++)
        {
            var item = observations[i];
            if (!item.HasMeasuredHeight)
                continue;
            first ??= item;
            if (i < oldObservations.Length && item == oldObservations[i])
                continue;
            if (existing is null)
            {
                if (!oldObservations.Contains(item))
                    return item;
                existing = oldObservations.ToHashSet();
            }
            else if (!existing.Contains(item))
                return item;
        }
        return first;
    }

    public static List<List<TsunamiRow>> Paginate(TsunamiReport report, TsunamiArea[] areas, int maxRows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 2);
        var pages = new List<List<TsunamiRow>>();
        if (areas.Length == 0)
            return pages;

        foreach (var group in TsunamiOrder.Warnings(areas))
        {
            var title = group.Key switch
            {
                TsunamiLevel.MajorWarning => Strings.JapanMajorWarning,
                TsunamiLevel.Warning => Strings.JapanTsunamiWarning,
                TsunamiLevel.Advisory => Strings.JapanTsunamiAdvisory,
                _ => Strings.JapanTsunamiForecast
            };
            var header = new TsunamiRow(group.Key, title, Strings.FirstWave, Strings.MaximumWave, true);
            var rows = group.Select(area => new TsunamiRow(group.Key, area.Name, Value(area.FirstWave),
                Height(area.MaxWave), ExpectedAt: area.FirstWaveAt));
            AddGroup(header, rows);
        }

        // Keep observations off forecast pages, including when the last forecast page has room.
        foreach (var group in report.Observations.GroupBy(o => o.Source))
        {
            var title = group.Key.StartsWith("沿岸推定", StringComparison.Ordinal) ? Strings.CoastalEstimate
                : group.Key.StartsWith("近海", StringComparison.Ordinal) ? Strings.OffshoreObservation : Strings.ObservedTsunami;
            var header = new TsunamiRow(null, title, "", "", true);
            AddGroup(header, TsunamiOrder.Observations(group).Select(x => ObservationRow(x.Item, x.Height)));
        }
        return pages;

        void AddGroup(TsunamiRow header, IEnumerable<TsunamiRow> rows)
        {
            var page = pages.LastOrDefault();
            if (page is null || page.Count + 2 > maxRows || page[0].Level.HasValue != header.Level.HasValue)
                pages.Add(page = new List<TsunamiRow>(Math.Min(maxRows, 64)));
            page.Add(header);
            foreach (var row in rows)
            {
                if (page.Count == maxRows)
                    pages.Add(page = new List<TsunamiRow>(Math.Min(maxRows, 64)) { header });
                page.Add(row);
            }
        }
    }

    private static TsunamiRow ObservationRow(TsunamiObservation observation, (decimal? Centimeters, string Qualifier) height)
    {
        var first = Value(observation.FirstWave);
        var dayPeriod = "";
        if (observation.FirstWaveAt?.ToJapanTime() is { } at)
        {
            first = string.Create(CultureInfo.InvariantCulture, $"{at.Hour % 12}:{at.Minute:00}");
            dayPeriod = string.Format(System.Globalization.CultureInfo.InvariantCulture, Strings.DayPeriod, at.Day, at.Hour < 12 ? Strings.Morning : Strings.Afternoon);
        }
        var (cm, qualifier) = height;
        var maximum = cm.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{cm.Value:0.############################}cm{qualifier}")
            : qualifier;
        return new TsunamiRow(null, observation.Name, first, Value(maximum), Observation: observation)
        { DayPeriod = dayPeriod };
    }

    private static string Height(string value)
    {
        var height = Value(value).Normalize(NormalizationForm.FormKC);
        var unit = height.IndexOf('m');
        return unit > 0 && char.IsAsciiDigit(height[unit - 1]) ? height.Insert(unit, " ") : height;
    }

    private static string Value(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
}
