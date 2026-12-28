using Tomlyn.Model;

namespace QuakeO.Configuration;

internal sealed record EdgeVoice(string Language, string Name, int Rate)
{
    internal string CacheRoot { get; init; } = AppSettings.CacheDirectory;
    internal CustomTts? Custom { get; init; }

    internal static readonly string[] Languages = ["ja", "zh", "en"];
    internal static string[] Voices(string language) => language switch
    {
        "zh" => ["Xiaoxiao", "Xiaoyi", "Yunxi", "Yunjian", "Yunxia", "Yunyang"],
        "en" => ["Jenny", "Guy", "Ava", "Andrew", "Emma", "Brian", "Ana", "Aria", "Christopher",
            "Eric", "Michelle", "Roger", "Steffan", "AndrewMultilingual", "AvaMultilingual",
            "BrianMultilingual", "EmmaMultilingual"],
        _ => ["Nanami", "Keita"]
    };

    internal static EdgeVoice Read(TomlTable table)
    {
        var language = table.TryGetValue("edge_language", out var lang) && lang is "zh" or "en" ? (string)lang : "ja";
        var voices = Voices(language);
        var name = table.TryGetValue("mode", out var mode) && mode is "custom"
            ? table.TryGetValue("custom_voice", out var custom) && custom is string tag ? tag : "default"
            : table.TryGetValue("edge_" + language, out var speaker) && speaker is string id &&
            voices.Contains(id) ? id : voices[0];
        int rate = table.TryGetValue("edge_rate", out var value) && value is long number
            ? (int)Math.Clamp(number, -50, 100) : 0;
        return new EdgeVoice(language, name, rate);
    }

    internal string VoiceId => Custom is not null ? Name : (Language switch { "zh" => "zh-CN", "en" => "en-US", _ => "ja-JP" }) + "-" + Name + "Neural";

    private static readonly Lazy<string[]> Japanese = new(() => Load("Voices", "QuakeO.txt"));
    private static readonly Lazy<string[]> Chinese = new(() => Load("Localization", "Voice.zh.txt"));
    private static readonly Lazy<string[]> English = new(() => Load("Localization", "Voice.en.txt"));
    private static string[] Load(string directory, string name)
    {
        try { return File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, directory, name)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static string Line(string language, int index)
    {
        var lines = (language switch { "zh" => Chinese, "en" => English, _ => Japanese }).Value;
        return lines.ElementAtOrDefault(index) ?? "";
    }
}
