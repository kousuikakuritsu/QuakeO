using QuakeO.Configuration;

namespace QuakeO.Services;

internal enum CacheKind { Tiles, History, EdgeLines, EdgeReports, CustomLines, CustomReports, Updates }

internal readonly record struct CacheSize(long Bytes, long Files, long Skipped);

internal sealed class DiskCaches(AppSettings settings, VoicePlayer voice)
{
    internal string Root => settings.CacheRoot;

    internal string Folder(CacheKind kind) => kind switch
    {
        CacheKind.Tiles => settings.TileCacheDirectory,
        CacheKind.History => Path.Combine(Root, "History"),
        CacheKind.Updates => UpdatePackage.Folder(Root),
        CacheKind.EdgeLines => Path.Combine(Root, "EdgeSpeech", "lines"),
        CacheKind.EdgeReports => Path.Combine(Root, "EdgeSpeech", "reports"),
        CacheKind.CustomLines => Path.Combine(Root, "CustomSpeech", "lines"),
        CacheKind.CustomReports => Path.Combine(Root, "CustomSpeech", "reports"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal Task<CacheSize> MeasureAsync(CacheKind kind, CancellationToken token) =>
        Task.Run(() => Visit(kind, false, token), token);

    internal async Task<CacheSize> ClearAsync(CacheKind kind)
    {
        bool lines = kind is CacheKind.EdgeLines or CacheKind.CustomLines;
        bool custom = kind == CacheKind.CustomLines;
        if (lines)
            await voice.PauseCacheAsync(custom).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            var result = Visit(kind, true, CancellationToken.None);
            if (lines)
                voice.RecountCache(custom);
            return result;
        }).ConfigureAwait(false);
    }

    // Only visit published QuakeO files. A custom root can also contain user data.
    // Temporary files belong to live writers. Retain directories for concurrent tile saves.
    private CacheSize Visit(CacheKind kind, bool clear, CancellationToken token)
    {
        long bytes = 0, files = 0, skipped = 0;
        var folder = new DirectoryInfo(Folder(kind));
        bool speech = kind is not (CacheKind.Tiles or CacheKind.History or CacheKind.Updates);
        try
        {
            bool underRoot = kind != CacheKind.Tiles || settings.TileCacheDirectory == Path.Combine(Root, "MapTiles");
            if ((underRoot && IsLink(Root)) || (speech && IsLink(folder.Parent!.FullName)) || IsLink(folder.FullName))
                return new CacheSize(0, 0, 1);
            Walk(folder, 0);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
        return new CacheSize(bytes, files, skipped);

        void Walk(DirectoryInfo directory, int depth)
        {
            foreach (var child in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (kind == CacheKind.Tiles && depth < 3)
                    {
                        if (child is DirectoryInfo sub && (depth == 0 ? Hex(sub.Name, 24) : Number(sub.Name)))
                            Walk(sub, depth + 1);
                        continue;
                    }
                    if (child is not FileInfo file || !Matches(kind, file.Name))
                        continue;

                    var length = file.Length;
                    if (clear)
                    {
                        if (speech && voice.IsCacheInUse(file.FullName))
                        {
                            skipped++;
                            continue;
                        }
                        file.Delete();
                    }
                    bytes += length;
                    files++;
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
            }
        }
    }

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool Matches(CacheKind kind, string name) => kind switch
    {
        CacheKind.Tiles => name.EndsWith(".png", StringComparison.Ordinal) && Number(name.AsSpan(0, name.Length - 4)),
        CacheKind.History => name.Length > 64 && Hex(name.AsSpan(0, 64), 64) &&
            name.AsSpan(64) is "-cenc.json" or "-jma.json",
        CacheKind.Updates => UpdatePackage.IsCacheFile(name),
        _ => name.Length == 68 && name.EndsWith(".wav", StringComparison.Ordinal) && Hex(name.AsSpan(0, 64), 64)
    };

    private static bool Hex(ReadOnlySpan<char> value, int length) =>
        value.Length == length && !value.ContainsAnyExcept("0123456789ABCDEF");

    private static bool Number(ReadOnlySpan<char> value) =>
        value.Length is > 0 and <= 10 && !value.ContainsAnyExceptInRange('0', '9');
}
