using System.Security.Cryptography;
using System.Text;
using NAudio.Wave;
using NLayer;
using QuakeO.Configuration;

namespace QuakeO.Services;

internal sealed class EdgeSpeech(EdgeVoice profile)
{
    private readonly string _root = Path.Combine(profile.CacheRoot, profile.Custom is null ? "EdgeSpeech" : "CustomSpeech");
    private readonly SemaphoreSlim _custom = new(1);

    internal string CachePath(string text, bool dynamic)
    {
        var key = Encoding.UTF8.GetBytes($"v1\n{profile.Language}\n{profile.VoiceId}\n{profile.Rate}\n{text}");
        if (profile.Custom is { } service)
            key = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { profile.Language, profile.Name, profile.Rate, text, service });
        return Path.Combine(_root, dynamic ? "reports" : "lines", Convert.ToHexString(SHA256.HashData(key)) + ".wav");
    }

    internal string Cached(int line) => CachePath(EdgeVoice.Line(profile.Language, line), false);

    internal async Task PrepareAsync(Action<string> status, CancellationToken token, Action<int>? progress = null)
    {
        await Task.Delay(900, token);
        var missing = Enumerable.Range(0, VoiceSettings.Count).Where(i => !File.Exists(Cached(i))).ToList();
        var ready = VoiceSettings.Count - missing.Count;
        using var session = profile.Custom is null ? new EdgeSocket() : null;
        void Update()
        {
            progress?.Invoke(ready);
            status(string.Format(Strings.EdgeProgress, ready, VoiceSettings.Count));
        }
        Update();

        // Prepare the alert, local warning and short countdown before longer bulletins.
        foreach (var i in missing.OrderBy(i => i is >= 14 and <= 16 ? 0 : i is >= 27 and <= 38 ? 1 : 2))
        {
            token.ThrowIfCancellationRequested();
            var text = EdgeVoice.Line(profile.Language, i);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await EnsureAsync(text, false, token, session);
                    break;
                }
                catch (Exception ex) when (attempt < 2 && ex is HttpRequestException or TimeoutException)
                {
                    status(string.Format(Strings.EdgeRetrying, ready, VoiceSettings.Count));
                    await Task.Delay(TimeSpan.FromSeconds(2 << attempt), token);
                }
            }
            ready++;
            Update();
        }
    }

    internal async Task<string> EnsureAsync(string text, bool dynamic, CancellationToken token, EdgeSocket? session = null)
    {
        var path = CachePath(text, dynamic);
        if (File.Exists(path))
            return path;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException(Strings.EdgeFailed);
        if (profile.Custom is not null)
            await _custom.WaitAsync(token);
        try
        {
            if (File.Exists(path))
                return path;
            token.ThrowIfCancellationRequested();
            var folder = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var single = session is null && profile.Custom is null ? new EdgeSocket() : null;
                using var audio = profile.Custom is null
                    ? await (session ?? single!).SynthesizeAsync(profile, text, timeout.Token)
                    : await CustomSpeech.GenerateAsync(profile, text, temp, timeout.Token);
                token.ThrowIfCancellationRequested();
                Decode(audio, temp + ".wav");
                token.ThrowIfCancellationRequested();
                // Preview can finish the same line while the batch is in flight.
                try { File.Move(temp + ".wav", path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException(Strings.EdgeTimeout);
            }
            finally
            {
                File.Delete(temp + ".wav");
            }
            if (dynamic)
                Trim(folder, 64);
            return path;
        }
        finally
        {
            if (profile.Custom is not null)
                _custom.Release();
        }
    }

    private static void Trim(DirectoryInfo folder, int limit)
    {
        try
        {
            foreach (var f in folder.EnumerateFiles("*.wav").Where(f => f.Name.Length == 68).OrderByDescending(f => f.LastWriteTimeUtc).Skip(limit))
                f.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Decode(MemoryStream audio, string wav)
    {
        Span<byte> header = stackalloc byte[12];
        if (audio.Read(header) != header.Length)
            throw new InvalidDataException(Strings.TtsBadAudio);
        audio.Position = 0;
        if (header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8))
        {
            using var wave = new WaveFileReader(audio);
            var samples = wave.ToSampleProvider();
            WriteSpeech(wav, wave.WaveFormat.SampleRate, wave.WaveFormat.Channels,
                (buffer, offset, count) => samples.Read(buffer.AsSpan(offset, count)));
            return;
        }
        if (!header[..3].SequenceEqual("ID3"u8) && !(header[0] == 0xff && (header[1] & 0xe0) == 0xe0))
            throw new InvalidDataException(Strings.TtsBadAudio);
        using var source = new MpegFile(audio);
        WriteSpeech(wav, source.SampleRate, source.Channels, source.ReadSamples);
    }

    // Edge pads even a single spoken digit to well over a second. Retain the
    // pauses between words but strip leading and trailing silence before caching.
    internal static void WriteSpeech(string wav, int rate, int channels, Func<float[], int, int, int> read)
    {
        using var output = new WaveFileWriter(wav, new WaveFormat(rate, 16, channels));
        var block = new float[rate / 100 * channels];
        var silence = new float[block.Length];
        var started = false;
        var pending = 0;
        int count;
        while ((count = read(block, 0, block.Length)) > 0)
        {
            if (!block.AsSpan(0, count).ContainsAnyExceptInRange(-0.0015f, 0.0015f))
            {
                pending++;
                continue;
            }
            for (var i = started ? pending : Math.Min(4, pending); i > 0; i--)
                output.WriteSamples(silence, 0, silence.Length);
            output.WriteSamples(block, 0, count);
            started = true;
            pending = 0;
        }
        if (!started)
            throw new InvalidDataException(Strings.EdgeFailed);
        for (var i = 0; i < Math.Min(pending, 8); i++)
            output.WriteSamples(silence, 0, silence.Length);
    }
}
