using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace QuakeO.Services;

// The bundle extracts its assemblies and resources elsewhere. Only replace the original apphost.
internal sealed class WindowsUpdate : IDisposable
{
    private readonly string _archive;
    private readonly string _target;
    private readonly string _staged;
    private readonly Version _current;

    private WindowsUpdate(string archive, string target, Version current)
    {
        _archive = archive;
        _target = target;
        _current = current;
        _staged = target + "." + Guid.NewGuid().ToString("N") + ".new";
    }

    internal static string? Target
    {
        get
        {
#if QUAKEO_BUNDLE
            if (OperatingSystem.IsWindows() && Environment.ProcessPath is { } path &&
                Path.GetFileName(path).Equals("QuakeO.exe", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                    StringComparison.OrdinalIgnoreCase))
                return path;
#endif
            return null;
        }
    }

    private static Version ReadVersion(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException();
        var info = FileVersionInfo.GetVersionInfo(path);
        if (info.ProductName != "QuakeO" || info.OriginalFilename != "QuakeO.dll")
            throw new InvalidDataException();
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
    }

    internal static async Task<WindowsUpdate> PrepareAsync(UpdatePackage package, string archive, string target,
        Version current, CancellationToken token)
    {
        if (package.Version <= current || package.Version.Build < 0)
            throw new InvalidDataException();
        using var input = await package.OpenVerifiedAsync(archive, token).ConfigureAwait(false);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var entry = zip.GetEntry("QuakeO/QuakeO.exe");
        if (entry is null || entry.Length is <= 0 or > 1024 * 1024 * 1024)
            throw new InvalidDataException();

        var update = new WindowsUpdate(archive, target, current);
        try
        {
            // Never extract arbitrary archive paths, config files or scripts.
            using (var output = new FileStream(update._staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var source = await entry.OpenAsync(token).ConfigureAwait(false))
            {
                await source.CopyToAsync(output, token).ConfigureAwait(false);
                if (output.Length != entry.Length)
                    throw new InvalidDataException();
                output.Flush(flushToDisk: true);
            }
            var version = ReadVersion(update._staged);
            using var pe = new PEReader(File.OpenRead(update._staged));
            var expected = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Machine.Arm64 : Machine.Amd64;
            if (pe.PEHeaders.CoffHeader.Machine != expected ||
                version.ToString(3) != package.Version.ToString(3) || version.Revision != Math.Max(0, package.Version.Revision))
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            return update;
        }
        catch
        {
            update.Dispose();
            throw;
        }
    }

    internal static void InstallOnExit(UpdatePackage package, string archive, string target, Version current)
    {
        try
        {
            using var staged = PrepareAsync(package, archive, target, current, CancellationToken.None)
                .GetAwaiter().GetResult();
            staged.Apply(null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            // The UI is gone. Report this failed attempt next time the same update is available.
            try
            {
                using var marker = File.Open(archive + UpdatePackage.FailureSuffix, FileMode.CreateNew, FileAccess.Write);
            }
            catch (Exception error) { Debug.WriteLine(error); }
        }
    }

    // Windows permits renaming the running image. Keep it until the next successful startup.
    internal void Apply(Action? restart)
    {
        var backup = _target + ".quakeo-previous";
        if (ReadVersion(_target) != _current || File.Exists(backup))
            throw new IOException();

        try
        {
            File.Replace(_staged, _target, backup);
        }
        catch
        {
            if (!File.Exists(_target) && File.Exists(backup))
                File.Move(backup, _target);
            throw;
        }
        try
        {
            restart?.Invoke();
        }
        catch
        {
            File.Move(backup, _target, overwrite: true);
            throw;
        }
        try { File.Delete(_archive + UpdatePackage.FailureSuffix); }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    internal static void CleanBackup(string target, Version current)
    {
        var backup = target + ".quakeo-previous";
        if (File.Exists(backup) && ReadVersion(backup) < current && ReadVersion(target) == current)
            File.Delete(backup);
    }

    public void Dispose()
    {
        try { File.Delete(_staged); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine(ex); }
    }
}
