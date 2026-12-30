using Tomlyn.Model;

namespace QuakeO.Configuration;

internal sealed record VoiceSettings(bool Enabled = false, string Tone = "teto", ulong Muted = 0,
    EdgeVoice? Edge = null, bool AnnounceSource = true, bool AnnounceJmaAreas = true,
    bool AnnounceTsunamiWarnings = true, bool AnnounceTsunamiObservations = true,
    bool AnnounceCencAreas = true, int JmaMinimumBand = 3, bool DisasterReminder = true)
{
    internal const int Count = 51;
    private static readonly string DirectoryPath = Path.Combine(AppContext.BaseDirectory, "Voices");
    internal static readonly string[] Tones = FindTones();

    private static string[] FindTones()
    {
        try
        {
            return Directory.EnumerateDirectories(DirectoryPath)
                .Where(folder => Directory.EnumerateFiles(folder, "??-QuakeO.flac").Any())
                .Select(folder => Path.GetFileName(folder)).Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static VoiceSettings Read(TomlTable table, string? cacheRoot = null)
    {
        ulong muted = 0;
        foreach (var (key, value) in table)
            if (value is false && key.Length == 7 && key.StartsWith("line_", StringComparison.Ordinal) &&
                uint.TryParse(key.AsSpan(5), out var index) && index < Count)
                muted |= 1UL << (int)index;
        var tone = table.TryGetValue("tone", out var name) && name is string text && Tones.Contains(text)
            ? text : Tones.Contains("teto") ? "teto" : Tones.FirstOrDefault() ?? "";
        table.TryGetValue("mode", out var mode);
        var speech = mode is "edge" or "custom" ? EdgeVoice.Read(table) with
        {
            CacheRoot = cacheRoot ?? AppSettings.CacheDirectory,
            Custom = mode is "custom" ? CustomTts.Read(table) : null
        } : null;
        var legacyAreas = !table.TryGetValue("announce_areas", out var areas) || areas is not false;
        table.TryGetValue("jma_minimum_shindo", out var minimum);
        return new VoiceSettings(mode is "fixed" || speech is not null, tone, muted, speech,
            !table.TryGetValue("announce_source", out var source) || source is not false,
            table.TryGetValue("announce_jma_areas", out var jma) ? jma is not false : legacyAreas,
            !table.TryGetValue("announce_tsunami_warnings", out var warnings) || warnings is not false,
            !table.TryGetValue("announce_tsunami_observations", out var observations) || observations is not false,
            table.TryGetValue("announce_cenc_areas", out var cenc) ? cenc is not false : legacyAreas,
            NhkTickerSettings.ReadMinimumBand(minimum),
            !table.TryGetValue("disaster_reminder", out var reminder) || reminder is not false);
    }

    internal bool Plays(int line) => Enabled && (uint)line < Count && (Muted & (1UL << line)) == 0;
    internal string PathFor(int line) => Path.Combine(DirectoryPath, Tone, $"{line:00}-QuakeO.flac");

    internal static string Label(string language, int index) =>
        EdgeVoice.DisplayLine(language, index) is { Length: > 0 } text ? $"{index:00}  {text}" : string.Format(Strings.VoiceLine, index);

    internal static IEnumerable<Setting> Lines()
    {
        for (var i = 0; i < Count; i++)
        {
            var label = Label("ja", i);
            var category = i switch
            {
                <= 13 => Strings.VoiceTsunami,
                <= 16 => Strings.VoiceAlert,
                <= 36 => Strings.VoiceCountdown,
                <= 38 => Strings.VoiceArrival,
                39 => Strings.VoiceCancel,
                _ => Strings.VoiceInformation
            };
            yield return new Setting($"voice.line_{i:00}", label, category) { VoiceLine = i };
        }
    }
}
