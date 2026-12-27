using QuakeO.Models;
using QuakeO.Services;

namespace QuakeO.Views;

internal static class TickerTsunami
{
    // JMA earthquake/volcano code table 62. A ForecastComment can also contain
    // unrelated codes (e.g. an EEW notice), so match whole codes independently.
    internal static string? FromBulletin(EarthquakeInformation info, IReadOnlyDictionary<string, byte> bands)
    {
        var codes = JmaObservations.ForecastCodes(bands)?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (codes.Contains("0211"))
            return Strings.TickerTsunamiActive;
        if (codes.Contains("0229"))
            return null;
        if (codes.Contains("0213") || codes.Contains("0214"))
            return Strings.TickerTideCaution;
        if (codes.Contains("0216"))
            return Strings.TickerTsunamiCaution;
        if (codes.Contains("0212"))
            return Strings.TickerMinorTide;
        if (codes.Contains("0230"))
            return Strings.TickerNoJapanImpact;
        if (codes.Contains("0215"))
            return Strings.TickerNoTsunami;

        // Some Wolfx snapshots carry only the Japanese text. Never infer an
        // all-clear from missing fields, an unrelated comment or the magnitude.
        var comment = JmaObservations.ForecastComment(bands);
        return ReadComment(comment) ?? (IsUnconfirmed(comment) ? null : ReadComment(info.AdditionalInformation));
    }

    internal static bool IsUnconfirmed(string? text) => text?.Contains("津波") == true &&
        (text.Contains("調査中") || text.Contains("未確認"));

    private static string? ReadComment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.ReplaceLineEndings("").Replace("　", "").Replace(" ", "");
        if ((text.Contains("津波警報等") || text.Contains("津波警報・注意報")) && text.Contains("発表中"))
            return Strings.TickerTsunamiActive;
        if (text.Contains("大津波警報を発表中"))
            return Strings.TickerMajorWarning;
        if (text.Contains("津波警報を発表中"))
            return Strings.TickerWarning;
        if (text.Contains("津波注意報を発表中"))
            return Strings.TickerAdvisory;
        if (IsUnconfirmed(text))
            return null;
        if (text.Contains("しばらく海面変動"))
            return Strings.TickerTideCaution;
        if ((text.Contains("海面変動") || text.Contains("潮位変化")) &&
            (text.Contains("被害の心配はありません") || text.Contains("被害の心配なし")))
            return Strings.TickerMinorTide;
        if (text.Contains("日本への津波の影響はありません"))
            return Strings.TickerNoJapanImpact;
        if (text.Contains("この地震による津波の心配はありません") || text.Contains("この地震による津波の心配なし") ||
            text is "津波の心配はありません。" or "津波の心配はありません" or "津波の心配なし")
            return Strings.TickerNoTsunami;
        if (text.Contains("津波に注意") || text.Contains("津波が発生するおそれ"))
            return Strings.TickerTsunamiCaution;
        return null;
    }

    internal static string? FromLevel(TsunamiLevel level) => level switch
    {
        TsunamiLevel.MajorWarning => Strings.TickerMajorWarning,
        TsunamiLevel.Warning => Strings.TickerWarning,
        TsunamiLevel.Advisory => Strings.TickerAdvisory,
        TsunamiLevel.Forecast => Strings.TickerMinorTide,
        _ => null
    };

    internal static string? FromReport(EarthquakeInformation info, TsunamiReport? report, DateTimeOffset now)
    {
        const string prefix = "JMA:INFO:";
        if (report is null || info.IsVirtual || report.IsVirtual || !info.EventId.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        foreach (var id in report.EventIds)
        {
            if (!info.EventId.AsSpan(prefix.Length).SequenceEqual(id))
                continue;
            // A national snapshot can cover multiple earthquakes. It does not
            // identify which one caused the highest warning.
            var status = report.StatusAt(now);
            if (status == TsunamiStatus.Active)
                return report.EventIds.Length == 1 && report.Areas.Length > 0
                    ? FromLevel(report.Areas[0].Level) : Strings.TickerTsunamiActive;
            if (report.IssuedAt is null || report.IssuedAt < info.ReportTimeUtc)
                return null;
            return status switch
            {
                TsunamiStatus.ForecastOnly => Strings.TickerMinorTide,
                TsunamiStatus.Cleared => Strings.TickerTsunamiCleared,
                TsunamiStatus.NoneReported => Strings.TickerNoTsunami,
                _ => null
            };
        }
        return null;
    }
}
