using System.Globalization;
using System.Text.Json;

namespace QuakeO.Models;

internal enum TsunamiLevel { Forecast, Advisory, Warning, MajorWarning }

internal enum TsunamiStatus { Pending, Unknown, Cancelled, Stale, Active, ForecastOnly, Cleared, Expired, NoneReported }

internal sealed record TsunamiArea(string Code, string Name, TsunamiLevel Level, string FirstWave, string MaxWave)
{
    public const string Imminent = "すぐ来る";
    public const string Possible = "到達か";
    public const string Confirmed = "すでに到達";

    public DateTimeOffset? FirstWaveAt { get; init; }
    internal double? VirtualHeightMeters { get; init; }

    // Passing an ETA can indicate a possible arrival, never a confirmed observation.
    internal static string ArrivalAt(string first, DateTimeOffset? expectedAt, DateTimeOffset now)
    {
        if (expectedAt is not { } eta || first is Confirmed or Possible)
            return first;
        if (now >= eta)
            return Possible;
        return eta - now <= TimeSpan.FromMinutes(5) ? Imminent : first;
    }

    public static string FormatArrival(DateTimeOffset instant, DateTime? issueDayJst)
    {
        var jst = instant.ToJapanTime();
        return jst.ToString(jst.Date == issueDayJst ? "HH:mm" : "MM/dd HH:mm", CultureInfo.InvariantCulture);
    }
}
internal sealed record TsunamiObservation(string Source, string Name, string FirstWave, string MaxWave,
    bool HasMeasuredHeight, DateTimeOffset? FirstWaveAt, DateTimeOffset? MaxWaveAt, decimal? HeightMeters);

internal sealed record TsunamiReport(
    TsunamiStatus Status,
    DateTimeOffset? IssuedAt,
    DateTimeOffset? TrustedUntil,
    DateTimeOffset? ReportUntil,
    TsunamiArea[] Areas,
    TsunamiObservation[] Observations,
    string ReportId)
{
    public bool IsReplay { get; init; }
    public bool IsVirtual { get; init; }
    internal string[] EventIds { get; init; } = [];

    public bool SameBulletin(TsunamiReport other) =>
        ReportId == other.ReportId && IssuedAt == other.IssuedAt && Status == other.Status &&
        EventIds.SequenceEqual(other.EventIds) && Areas.SequenceEqual(other.Areas) && Observations.SequenceEqual(other.Observations);

    public TsunamiArea[] VisibleAreas(TsunamiStatus status, bool showForecast) =>
        status is not (TsunamiStatus.Active or TsunamiStatus.ForecastOnly) ? [] :
        showForecast || Array.TrueForAll(Areas, static a => a.Level != TsunamiLevel.Forecast)
            ? Areas : Areas.Where(a => a.Level != TsunamiLevel.Forecast).ToArray();

    internal TsunamiReport WithVisibleObservations(TsunamiArea[] areas)
    {
        if (!IsVirtual || areas.Length == Areas.Length)
            return this;
        var names = areas.Select(a => a.Name).ToHashSet();
        return this with { Observations = Observations.Where(o => names.Contains(o.Name)).ToArray() };
    }

    public TsunamiStatus StatusAt(DateTimeOffset now)
    {
        // Recorded snapshots advance only on the next message, even before the
        // first EEW starts the clock. Keep explicit cancellations and expiry.
        if (IsReplay || Status is TsunamiStatus.Unknown or TsunamiStatus.Pending or TsunamiStatus.Cancelled)
            return Status;
        if (TrustedUntil is null || now >= TrustedUntil)
            return TsunamiStatus.Stale;
        if (Status is TsunamiStatus.Active or TsunamiStatus.ForecastOnly && now >= ReportUntil)
            return TsunamiStatus.Expired;
        return Status;
    }

    public static TsunamiReport Parse(JsonElement root)
    {
        var report = Field(root, "report");
        var status = Text(root, "status") switch
        {
            "active" => TsunamiStatus.Active,
            "forecast_only" => TsunamiStatus.ForecastOnly,
            "cleared" => TsunamiStatus.Cleared,
            "expired" => TsunamiStatus.Expired,
            "none_reported" => TsunamiStatus.NoneReported,
            "uninitialized" => TsunamiStatus.Pending,
            _ => TsunamiStatus.Unknown
        };
        if (Text(report, "status") == "cancelled")
            status = TsunamiStatus.Cancelled;
        else if (Text(report, "product") is not ("" or "VTSE41"))
            status = TsunamiStatus.Unknown;

        var trustedUntil = Field(root, "trusted").ValueKind == JsonValueKind.True
            ? Time(root, "validUntil") : null;
        var issuedAt = Time(report, "issuedAt") ?? Time(report, "time");
        var issueDay = issuedAt?.ToJapanTime().Date;
        var eventIds = Items(report, "eventIds").Where(id => id.ValueKind == JsonValueKind.String)
            .Select(id => id.GetString()!.Trim()).Where(id => id.Length > 0).Distinct().ToArray();
        var confirmed = ObservedCoasts(root, eventIds);
        var areas = new Dictionary<string, TsunamiArea>();
        // Only the national snapshot sets alert levels. Observations and lastKnown
        // have separate lifetimes and must never resurrect an old warning.
        var items = Field(root, "areas");
        if (items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                TsunamiLevel? level = Text(item, "level") switch
                {
                    "major_warning" => TsunamiLevel.MajorWarning,
                    "warning" => TsunamiLevel.Warning,
                    "advisory" => TsunamiLevel.Advisory,
                    "forecast" => TsunamiLevel.Forecast,
                    _ => null
                };
                var code = Text(item, "code");
                if (level is null || code.Length == 0 ||
                    (areas.TryGetValue(code, out var previous) && previous.Level >= level))
                    continue;

                var name = Text(item, "name");
                var first = Field(item, "firstWave");
                var at = Time(first, "time");
                var arrival = confirmed.Contains(code) ? TsunamiArea.Confirmed :
                    ArrivalCondition(Text(first, "condition")) ?? ArrivalCondition(Text(first, "text")) ??
                    (at is { } instant ? TsunamiArea.FormatArrival(instant, issueDay) : Wave(first));
                areas[code] = new TsunamiArea(code, name.Length > 0 ? name : code, level.Value,
                    arrival, Wave(Field(item, "maxWave")))
                { FirstWaveAt = at };
            }
        }

        var ordered = areas.Values.OrderByDescending(a => a.Level).ThenBy(a => a.Code, StringComparer.Ordinal).ToArray();
        if (status == TsunamiStatus.Active && !ordered.Any(a => a.Level >= TsunamiLevel.Advisory) ||
            status == TsunamiStatus.ForecastOnly && (ordered.Length == 0 || ordered[0].Level != TsunamiLevel.Forecast) ||
            status is TsunamiStatus.Cleared or TsunamiStatus.NoneReported && ordered.Length > 0)
            status = TsunamiStatus.Unknown;

        return new TsunamiReport(status, issuedAt,
            trustedUntil, Time(report, "validUntil"), ordered, ReadObservations(root).ToArray(), Text(report, "id"))
        { EventIds = eventIds };
    }

    // A condition can accompany an ETA. Do not concatenate the two before interpreting it.
    private static string? ArrivalCondition(string value) => value.Replace('１', '1') switch
    {
        "第1波の到達を確認" or "第1波の津波到達を確認" or "到達確認" or "既に到達" or TsunamiArea.Confirmed
            => TsunamiArea.Confirmed,
        "津波到達中と推測" or "既に津波到達と推測" or TsunamiArea.Possible => TsunamiArea.Possible,
        "ただちに津波来襲と予測" or "直ちに津波来襲と予測" or TsunamiArea.Imminent => TsunamiArea.Imminent,
        _ => null
    };

    private static HashSet<string> ObservedCoasts(JsonElement root, string[] events)
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        if (events.Length == 0)
            return codes;

        // Offshore measurements, coastal estimates and other earthquakes cannot
        // establish first-wave arrival in a warning area.
        foreach (var observation in Items(root, "observations"))
        {
            if (Text(observation, "product") != "VTSE51" ||
                Text(observation, "status") is not ("issued" or "corrected") ||
                !Items(observation, "eventIds").Any(id => id.ValueKind == JsonValueKind.String && events.Contains(id.GetString())))
                continue;
            var issued = Time(observation, "issuedAt") ?? Time(observation, "time");
            foreach (var area in Items(observation, "observed"))
            {
                foreach (var station in Items(area, "stations"))
                {
                    if (Time(Field(station, "firstWave"), "time") is { } measured && measured <= issued)
                    {
                        codes.Add(Text(area, "code"));
                        break;
                    }
                }
            }
        }
        return codes;
    }

    private static IEnumerable<TsunamiObservation> ReadObservations(JsonElement root)
    {
        foreach (var report in Items(root, "observations"))
        {
            var product = Text(report, "product");
            if (product is not ("VTSE51" or "VTSE52") || Text(report, "status") is not ("issued" or "corrected"))
                continue;

            var time = Time(report, "time") ?? Time(report, "issuedAt");
            var suffix = time is { } at
                ? " · " + at.ToJapanTime().ToString("MM/dd HH:mm", CultureInfo.InvariantCulture) : "";
            var source = (product == "VTSE51" ? "沿岸实测" : "近海实测") + suffix;
            foreach (var area in Items(report, "observed"))
            {
                foreach (var station in Items(area, "stations"))
                    yield return Observation(source, station, measured: true);
            }

            foreach (var area in Items(report, "estimated"))
                yield return Observation("沿岸推定" + suffix, area, measured: false);
        }

        static TsunamiObservation Observation(string source, JsonElement item, bool measured)
        {
            var first = Field(item, "firstWave");
            var maximum = Field(item, "maxWave");
            var height = Field(maximum, "height");
            return new(source, Text(item, "name"), Wave(first, false), Wave(maximum, false),
                measured && (HasHeight(first) || HasHeight(maximum)), Time(first, "time"), Time(maximum, "time"),
                height.ValueKind == JsonValueKind.Number && height.TryGetDecimal(out var meters) ? meters : null);
        }

        // Inspect the wave fields before formatting, so a timestamp alone never counts.
        static bool HasHeight(JsonElement wave)
        {
            if (Field(wave, "height").ValueKind == JsonValueKind.Number)
                return true;
            var text = Text(wave, "text").Normalize(System.Text.NormalizationForm.FormKC);
            return text.Any(char.IsDigit) && (text.Contains('m') || text.Contains("メートル"));
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string Text(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString().Trim() : "";
    }

    private static DateTimeOffset? Time(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        if (value.ValueKind != JsonValueKind.String || !value.TryGetDateTimeOffset(out var time))
            return null;
        var raw = value.GetString()!;
        return raw.EndsWith('Z') || raw.Length >= 6 && raw[^6] is '+' or '-' ? time : null;
    }

    private static string Wave(JsonElement wave, bool includeTime = true)
    {
        var text = Text(wave, "text");
        var condition = Text(wave, "condition");
        if (text.Length == 0 && Field(wave, "height").ValueKind == JsonValueKind.Number)
            text = Text(wave, "height") + " m";
        var qualifier = Text(wave, "heightCondition");
        if (qualifier.Length > 0 && (qualifier != "不明" || text.Length == 0) &&
            !text.Contains(qualifier, StringComparison.Ordinal))
            text += qualifier;
        var time = includeTime ? Time(wave, "time")?.ToJapanTime().ToString("MM/dd HH:mm", CultureInfo.InvariantCulture) : null;
        return string.Join(" ", new[] { time, text, condition }.Where(s => !string.IsNullOrEmpty(s)));
    }
}
