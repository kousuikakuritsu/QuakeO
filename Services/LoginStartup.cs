using Microsoft.Win32;

namespace QuakeO.Services;

internal static class LoginStartup
{
    internal const string Argument = "--autostart";

    internal static void SetEnabled(bool enabled)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException(Strings.MissingExecutable);
        var entryPoint = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(Environment.GetCommandLineArgs()[0])
            : null;
        var command = Command(executable, entryPoint, OperatingSystem.IsLinux());
        if (OperatingSystem.IsWindows())
        {
            const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string name = "QuakeO";
            using var current = Registry.CurrentUser.OpenSubKey(run);
            var registered = current?.GetValue(name) as string;
            if (enabled)
            {
                if (registered == command)
                    return;
                if (command.Length > 260)
                    throw new InvalidOperationException(Strings.PathTooLong);
                using var key = Registry.CurrentUser.CreateSubKey(run);
                key.SetValue(name, command, RegistryValueKind.String);
            }
            else if (string.Equals(registered, command, StringComparison.OrdinalIgnoreCase))
            {
                // A different installation (for example a Release build) owns its own registration.
                using var key = Registry.CurrentUser.OpenSubKey(run, writable: true);
                key?.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(config) || !Path.IsPathFullyQualified(config))
                config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            SetDesktopEntry(config, command, enabled);
        }
        else if (enabled)
            throw new PlatformNotSupportedException(Strings.StartupUnsupported);
    }

    internal static string Command(string executable, string? entryPoint, bool desktopEntry)
    {
        string Quote(string value)
        {
            if (value.Contains('\n') || value.Contains('\r'))
                throw new InvalidOperationException(Strings.InvalidPath);
            if (desktopEntry)
            {
                // Exec is parsed twice: first as a desktop-entry string, then as quoted arguments.
                value = value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`")
                    .Replace("\\", "\\\\").Replace("%", "%%");
            }
            return "\"" + value + "\"";
        }

        var host = entryPoint is null ? Quote(executable) : Quote(executable) + " " + Quote(entryPoint);
        return host + " " + Argument;
    }

    internal static void SetDesktopEntry(string config, string command, bool enabled)
    {
        var directory = Path.Combine(config, "autostart");
        var path = Path.Combine(directory, "QuakeO.desktop");
        var entry = $"[Desktop Entry]\nType=Application\nName=QuakeO\nExec={command}\nTerminal=false\n";
        var current = File.Exists(path) ? File.ReadAllText(path) : null;
        if (!enabled)
        {
            if (current == entry)
                File.Delete(path);
            return;
        }
        if (current == entry)
            return;
        Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, entry);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
