using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuakeO.Models;

namespace QuakeO.Services;

// Only the most recent history snapshot from each source. Never store alerts or replay messages.
internal sealed class EarthquakeHistoryCache(string directory, Uri endpoint)
{
    // A relay may serve a different catalogue. Keep its URL (including any token) out of file names.
    private readonly string _prefix = Path.Combine(directory, "History",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri))));
    private Task _pending = Task.CompletedTask;

    private string FileName(bool cenc) => _prefix + (cenc ? "-cenc.json" : "-jma.json");

    internal EarthquakeInformation[] Load(bool cenc)
    {
        try
        {
            var file = new FileInfo(FileName(cenc));
            if (!file.Exists || file.Length is <= 0 or > WolfxEewClient.MaximumMessageBytes)
                return [];
            var age = DateTime.UtcNow - file.LastWriteTimeUtc;
            if (age < TimeSpan.Zero || age > TimeSpan.FromDays(1))
                return [];
            using var document = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String || type.GetString() != (cenc ? "cenc_eqlist" : "jma_eqlist"))
                return [];
            return WolfxEewClient.ParseHistory(root, cenc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    // The single receive loop queues writes in arrival order without waiting for disk I/O.
    internal void Save(bool cenc, string json)
    {
        var previous = _pending;
        _pending = Task.Run(async () =>
        {
            await previous;
            var path = FileName(cenc);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                try
                {
                    File.WriteAllText(temp, json);
                    File.Move(temp, path, overwrite: true);
                }
                finally
                {
                    File.Delete(temp);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A read-only or full cache directory must not interrupt the live feed.
            }
        });
    }

    internal Task FlushAsync() => _pending;
}
