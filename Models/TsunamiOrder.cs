namespace QuakeO.Models;

// Keep the same stable order on screen and in speech, including ties across page breaks.
internal static class TsunamiOrder
{
    internal static bool SameLevels(ReadOnlySpan<TsunamiArea> left, ReadOnlySpan<TsunamiArea> right)
    {
        if (left.Length != right.Length)
            return false;
        for (var i = 0; i < left.Length; i++)
            if (left[i].Code != right[i].Code || left[i].Level != right[i].Level)
                return false;
        return true;
    }

    internal static IEnumerable<IGrouping<TsunamiLevel, TsunamiArea>> Warnings(IEnumerable<TsunamiArea> areas) =>
        areas.OrderByDescending(a => a.Level)
            .ThenBy(a => a.FirstWave switch
            {
                TsunamiArea.Confirmed or TsunamiArea.Possible => 0,
                TsunamiArea.Imminent => 1,
                _ => 2
            })
            .ThenBy(a => a.FirstWaveAt ?? DateTimeOffset.MaxValue)
            .GroupBy(a => a.Level);

    internal static IEnumerable<(TsunamiObservation Item, (decimal? Centimeters, string Qualifier) Height)>
        Observations(IEnumerable<TsunamiObservation> group) =>
        group.Select(o => (Item: o, Height: TsunamiHeight.Read(o.MaxWave, o.HeightMeters)))
            .OrderByDescending(o => o.Height.Centimeters);
}
