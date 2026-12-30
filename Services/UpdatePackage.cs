using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace QuakeO.Services;

internal sealed record UpdatePackage(Version Version, string Name, Uri Url, long Size, string Sha256)
{
    private const int BufferSize = 128 * 1024;
    internal const string FailureSuffix = ".install-failed";

    internal static string Folder(string root) => Path.Combine(root, "Updates");

    internal static bool IsPackageName(string name) =>
        Regex.IsMatch(name, @"\A(?:QuakeO-[0-9]+(?:\.[0-9]+){1,3}-win-(?:x64|arm64)\.zip|quakeo_[0-9]+(?:\.[0-9]+){1,3}_(?:amd64|arm64)\.deb)\z",
            RegexOptions.NonBacktracking);

    internal static bool IsCacheFile(string name) => IsPackageName(name) ||
        (name.EndsWith(FailureSuffix, StringComparison.Ordinal) && IsPackageName(name[..^FailureSuffix.Length]));

    internal async Task<string> DownloadAsync(string root, IProgress<int> progress, CancellationToken token,
        HttpClient? client = null)
    {
        var directory = Directory.CreateDirectory(Folder(root));
        var path = Path.Combine(directory.FullName, Name);
        if (File.Exists(path))
        {
            try
            {
                using var cached = await OpenVerifiedAsync(path, token).ConfigureAwait(false);
                return path;
            }
            catch (InvalidDataException) { } // Replace a damaged cache entry only after a successful download.
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.UserAgent.ParseAdd($"QuakeO/{GitHubReleases.Current.ToString(3)}");
        using var response = await (client ?? GitHubReleases.Http)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != Size)
            throw new InvalidDataException();

        using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       BufferSize, FileOptions.Asynchronous))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[BufferSize];
                long received = 0;
                int last = -1;
                while (true)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    int count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (count == 0)
                        break;
                    received += count;
                    if (received > Size)
                        throw new InvalidDataException();
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    int percent = (int)(received * 100 / Size);
                    if (percent != last)
                        progress.Report(last = percent);
                }
                if (received != Size || !Matches(hash.GetHashAndReset()))
                    throw new InvalidDataException();
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            return path;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    // Recheck the actual file at install time. A user-selected cache may be shared.
    internal async Task<FileStream> OpenVerifiedAsync(string path, CancellationToken token)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (stream.Length != Size || !Matches(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)))
                throw new InvalidDataException();
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private bool Matches(byte[] hash) => Convert.ToHexString(hash).Equals(Sha256, StringComparison.OrdinalIgnoreCase);
}
