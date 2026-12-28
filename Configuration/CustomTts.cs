using Tomlyn.Model;

namespace QuakeO.Configuration;

internal sealed record CustomTts(bool Command, string Endpoint, string Template)
{
    internal const string DefaultBody = """{"text":"{text}","language":"{language}","voice":"{voice}","rate":{rate}}""";

    internal static CustomTts Read(TomlTable table)
    {
        string Get(string key, string fallback) => table.TryGetValue(key, out var value) && value is string text
            ? text.Trim() : fallback;
        return Get("custom_transport", "http") == "command"
            ? new(true, Get("custom_program", ""), Get("custom_args", "[]"))
            : new(false, Get("custom_url", "http://127.0.0.1:5000/tts"), Get("custom_body", DefaultBody));
    }
}
