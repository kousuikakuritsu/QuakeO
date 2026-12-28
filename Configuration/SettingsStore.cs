using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using QuakeO.Services;

namespace QuakeO.Configuration;

internal sealed class SettingsStore
{
    private readonly string _directory;
    private readonly TomlTable _startup;
    private readonly Action<bool> _setAutoStart;
    private TomlTable _saved;
    private string _text;
    internal string FilePath { get; }
    internal HashSet<string> PendingRestart { get; } = [];

    internal SettingsStore(AppSettings settings, Action<bool>? setAutoStart = null)
    {
        _setAutoStart = setAutoStart ?? LoginStartup.SetEnabled;
        _directory = settings.BaseDirectory;
        FilePath = settings.ConfigPath;
        _text = File.ReadAllText(FilePath);
        _saved = AppSettings.ReadTable(_text);
        _startup = settings.Source ?? _saved;
        foreach (var item in RestartChanges(_saved))
            PendingRestart.Add(item.Id);
    }

    internal string Get(Setting field) => field.Display(field.Read(_saved));

    private IEnumerable<Setting> RestartChanges(TomlTable saved) => Setting.All.Where(item =>
        item.Restart && item.Display(item.Read(saved)) != item.Display(item.Read(_startup)));

    internal AppSettings Save(Setting field, string input)
        => SaveChanges((field, input));

    // A map selection must never publish a new latitude with the previous longitude.
    internal AppSettings SaveChanges(params (Setting Field, string Input)[] changes)
    {
        // Validate the defaults for the selected mode even while its restart is pending.
        var mode = AppSettings.ReadMode(_saved);
        var parsed = changes.Select(change => (change.Field, Value: change.Field.Parse(change.Input, mode))).ToArray();
        var text = _text;
        foreach (var (field, value) in parsed)
            text = Replace(text, field, value);
        var saved = AppSettings.ReadTable(text);
        foreach (var (field, value) in parsed)
            if (field.Display(field.Read(saved)) != field.Display(value))
                throw new InvalidDataException(Strings.SaveMismatch);
        if (parsed.Any(p => p.Field.Section == "cache") &&
            saved["cache"] is TomlTable cache && cache.TryGetValue("mode", out var location) && location is "custom" &&
            (!cache.TryGetValue("directory", out var folder) || folder is not string path || !Path.IsPathFullyQualified(path)))
            throw new InvalidDataException(Strings.CacheRequired);
        // Validate the complete next startup, even when applying only a live change.
        var settings = AppSettings.FromTable(_directory, saved, FilePath);
        var pending = RestartChanges(saved).ToArray();
        if (pending.Length > 0)
        {
            var live = AppSettings.ReadTable(text);
            foreach (var item in pending)
            {
                if (!live.TryGetValue(item.Section, out var existing))
                    live[item.Section] = existing = new TomlTable();
                var group = (TomlTable)existing;
                if (_startup.TryGetValue(item.Section, out var section) && section is TomlTable original &&
                    original.TryGetValue(item.Key, out var old))
                    group[item.Key] = old;
                else
                    group.Remove(item.Key);
            }
            settings = AppSettings.FromTable(_directory, live, FilePath);
        }

        if (File.ReadAllText(FilePath) != _text)
            throw new IOException(Strings.ConfigChanged);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(FilePath));
            var changeStartup = parsed.Any(p => p.Field.Id == "app.auto_start" &&
                !Equals(p.Field.Read(_saved), p.Value));
            if (changeStartup)
                _setAutoStart(settings.AutoStart);
            try
            {
                File.Move(temporary, FilePath, overwrite: true);
            }
            catch
            {
                if (changeStartup)
                    _setAutoStart(!settings.AutoStart);
                throw;
            }
        }
        finally
        {
            File.Delete(temporary);
        }
        _text = text;
        _saved = saved;
        PendingRestart.Clear();
        foreach (var item in pending)
            PendingRestart.Add(item.Id);
        return settings;
    }

    // Edit only the scalar span, leaving comments, alternate endpoints and other tables intact.
    private static string Replace(string text, Setting field, object? value)
    {
        var document = SyntaxParser.Parse(text);
        var group = document.Tables.FirstOrDefault(t => t.Name?.ToString().Trim() == field.Section);
        var entry = group?.Items.FirstOrDefault(p => p.Key?.ToString().Trim() == field.Key);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (value is null)
        {
            if (entry?.Key is null || entry.Value is null)
                return text;
            var start = entry.Key.Span.Offset;
            return text.Remove(start, entry.Value.Span.Offset + entry.Value.Span.Length - start);
        }
        var line = TomlSerializer.Serialize(new TomlTable { [field.Key] = value }).TrimEnd();
        if (entry?.Value is { } scalar)
        {
            var literal = line[(line.IndexOf('=') + 1)..].TrimStart();
            return text.Remove(scalar.Span.Offset, scalar.Span.Length).Insert(scalar.Span.Offset, literal);
        }
        if (group?.CloseBracket is not { } bracket)
            return text + newline + $"[{field.Section}]" + newline + line + newline;
        var end = text.IndexOf('\n', bracket.Span.Offset);
        return end < 0 ? text + newline + line + newline : text.Insert(end + 1, line + newline);
    }
}
