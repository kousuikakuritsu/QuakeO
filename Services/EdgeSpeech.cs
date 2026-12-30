using System.Security.Cryptography;
using System.Text;
using NAudio.Wave;
using NLayer;
using QuakeO.Configuration;

namespace QuakeO.Services;

internal sealed class EdgeSpeech(EdgeVoice profile)
{
    private readonly string _root = Path.Combine(profile.CacheRoot, profile.Custom is null ? "EdgeSpeech" : "CustomSpeech");
    private readonly SemaphoreSlim _slots = new(profile.Parallelism);
    private readonly Dictionary<string, TaskCompletionSource> _writers = [];

    private readonly EdgeVoice _fast = profile with { Rate = profile.Rate + 20 };

    internal string CachePath(string text, bool dynamic, bool fast = false)
    {
        var voice = fast ? _fast : profile;
        var key = Encoding.UTF8.GetBytes($"v1\n{voice.Language}\n{voice.VoiceId}\n{voice.Rate}\n{text}");
        if (voice.Custom is { } service)
            key = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { voice.Language, voice.Name, voice.Rate, text, service });
        return Path.Combine(_root, dynamic ? "reports" : "lines", Convert.ToHexString(SHA256.HashData(key)) + ".wav");
    }

    internal string Cached(int line) => CachePath(profile.SpeechLine(line), false);

    internal async Task PrepareAsync(Action<string> status, CancellationToken token, Action<int>? progress = null)
    {
        await Task.Delay(900, token);
        var missing = Enumerable.Range(0, VoiceSettings.Count).Where(i => !File.Exists(Cached(i))).ToList();
        var ready = VoiceSettings.Count - missing.Count;
        // Each worker owns a connection. A WebSocket carries only one synthesis turn at a time.
        var work = new Queue<int>(missing.OrderBy(i => i is >= 14 and <= 16 ? 0 : i is >= 27 and <= 38 ? 1 : 2));
        void Update(bool completed = false)
        {
            lock (work)
            {
                if (completed)
                    ready++;
                progress?.Invoke(ready);
                status(string.Format(Strings.EdgeProgress, ready, VoiceSettings.Count));
            }
        }
        Update();
        await Task.WhenAll(Enumerable.Range(0, Math.Min(work.Count, profile.Parallelism))
            .Select(_ => Task.Run(WorkerAsync, token)));

        async Task WorkerAsync()
        {
            using var session = profile.Custom is null ? new EdgeSocket() : null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int i;
                lock (work)
                    if (!work.TryDequeue(out i))
                        return;
                var text = profile.SpeechLine(i);
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await EnsureAsync(text, false, token, session);
                        break;
                    }
                    catch (Exception ex) when (attempt < 2 && ex is HttpRequestException or TimeoutException)
                    {
                        lock (work)
                            status(string.Format(Strings.EdgeRetrying, ready, VoiceSettings.Count));
                        await Task.Delay(TimeSpan.FromSeconds(2 << attempt), token);
                    }
                }
                Update(completed: true);
            }
        }
    }

    internal async Task<string> EnsureAsync(string text, bool dynamic, CancellationToken token, EdgeSocket? session = null, bool fast = false)
    {
        var voice = fast ? _fast : profile;
        var path = CachePath(text, dynamic, fast);
        if (File.Exists(path))
            return path;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException(Strings.EdgeFailed);
        // Share a cache miss with previews and concurrent reports. A cancelled writer
        // wakes other consumers so one of them can retry with its own token.
        TaskCompletionSource writer;
        while (true)
        {
            Task pending;
            lock (_writers)
            {
                if (!_writers.TryGetValue(path, out var existing))
                {
                    writer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _writers.Add(path, writer);
                    break;
                }
                pending = existing.Task;
            }
            await pending.WaitAsync(token);
            if (File.Exists(path))
                return path;
        }
        var acquired = false;
        try
        {
            await _slots.WaitAsync(token);
            acquired = true;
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
                    ? await (session ?? single!).SynthesizeAsync(voice, text, timeout.Token)
                    : await CustomSpeech.GenerateAsync(voice, text, temp, timeout.Token);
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
            if (acquired)
                _slots.Release();
            lock (_writers)
                _writers.Remove(path);
            writer.SetResult();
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
