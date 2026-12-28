using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using NAudio.Wave;

namespace QuakeO.Services;

public enum EarthquakeSound
{
    New,
    Alert,
    Update,
    Final,
    Cancelled,
    Information,
    TsunamiUpdate,
    TsunamiAlert,
    TsunamiClear,
    Countdown,
    Arrived,
    ArrivedStrong,
    ShakeAlert,
    StrongShakeAlert
}

public sealed class EarthquakeAudioService : IAsyncDisposable
{
    private static readonly (string Executable, bool Quiet)[] LinuxPlayers =
    [
        ("pw-play", false),
        ("paplay", false),
        ("aplay", true)
    ];

    private readonly string _sfxDirectory;
    private readonly Action<string> _onError;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly object _sync = new();
    private readonly HashSet<Task> _activePlaybacks = [];
    private bool _disposed;
    internal IReadOnlySet<EarthquakeSound> Muted { get; set; } = new HashSet<EarthquakeSound>();

    public EarthquakeAudioService(string sfxDirectory, Action<string> onError)
    {
        _sfxDirectory = sfxDirectory;
        _onError = onError;
    }

    public void Play(EarthquakeSound sound)
        => PlayTogether(sound);

    public void PlayTogether(params EarthquakeSound[] sounds)
    {
        if (sounds.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var requestedSounds = sounds.Where(sound => !Muted.Contains(sound)).ToArray();
            if (requestedSounds.Length == 0)
                return;
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                foreach (var sound in requestedSounds)
                {
                    var path = Path.Combine(_sfxDirectory, GetFileName(sound));
                    if (!File.Exists(path))
                    {
                        _onError(string.Format(Strings.AudioMissing, path));
                        continue;
                    }

                    TrackPlayback(PlayFileAsync(path, _cancellation.Token));
                }
            }
            else
            {
                TrackPlayback(Task.Run(() =>
                    PlaySoundsAsync(requestedSounds, _cancellation.Token)));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] activePlaybacks;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cancellation.Cancel();
            activePlaybacks = _activePlaybacks.ToArray();
        }

        await Task.WhenAll(activePlaybacks);
        _cancellation.Dispose();
    }

    private void RemovePlayback(Task playback)
    {
        lock (_sync)
        {
            _activePlaybacks.Remove(playback);
        }
    }

    private void TrackPlayback(Task playback)
    {
        _activePlaybacks.Add(playback);
        _ = playback.ContinueWith(
            _ => RemovePlayback(playback),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task PlaySoundsAsync(
        IReadOnlyList<EarthquakeSound> sounds,
        CancellationToken cancellationToken)
    {
        string? generatedPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var paths = new List<string>(sounds.Count);
            foreach (var sound in sounds)
            {
                var path = Path.Combine(_sfxDirectory, GetFileName(sound));
                if (!File.Exists(path))
                {
                    _onError(string.Format(Strings.AudioMissing, path));
                    continue;
                }

                paths.Add(path);
            }

            if (paths.Count == 0)
            {
                return;
            }

            var pathToPlay = paths[0];
            if (OperatingSystem.IsWindows() || paths.Count > 1)
            {
                generatedPath = CreateMixedPcmWave(paths);
                pathToPlay = generatedPath;
            }

            await PlayFileAsync(pathToPlay, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (
            exception is IOException or
                InvalidOperationException or
                UnauthorizedAccessException or
                Win32Exception or
                NAudio.MmException or
                PlatformNotSupportedException)
        {
            _onError(string.Format(Strings.AudioPlaybackFailed, exception.Message));
        }
        finally
        {
            if (generatedPath is not null && File.Exists(generatedPath))
            {
                try
                {
                    File.Delete(generatedPath);
                }
                catch (IOException exception)
                {
                    _onError(string.Format(Strings.AudioCleanupFailed, exception.Message));
                }
                catch (UnauthorizedAccessException exception)
                {
                    _onError(string.Format(Strings.AudioCleanupFailed, exception.Message));
                }
            }
        }
    }

    internal static string GetFileName(EarthquakeSound sound)
        => sound switch
        {
            EarthquakeSound.New => "eew_new.wav",
            EarthquakeSound.Alert => "eew_alert.wav",
            EarthquakeSound.Update => "eew_update.wav",
            EarthquakeSound.Final => "eew_final.wav",
            EarthquakeSound.Cancelled => "eew_cancelled.wav",
            EarthquakeSound.Information => "eqinfo.wav",
            EarthquakeSound.TsunamiUpdate => "tsunami_update.wav",
            EarthquakeSound.TsunamiAlert => "tsunami_alert.wav",
            EarthquakeSound.TsunamiClear => "tsunami_clear.wav",
            EarthquakeSound.Countdown => "countdown.wav",
            EarthquakeSound.Arrived => "arrived.wav",
            EarthquakeSound.ArrivedStrong => "arrived_strong.wav",
            EarthquakeSound.ShakeAlert => "shake_alert.wav",
            EarthquakeSound.StrongShakeAlert => "strong_shake_alert.wav",
            _ => throw new ArgumentOutOfRangeException(nameof(sound))
        };

    internal static Task PlayFileAsync(string path, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            return PlayOnWindowsAsync(path, cancellationToken);
        }

        if (OperatingSystem.IsLinux())
        {
            return PlayOnLinuxAsync(path, cancellationToken);
        }

        if (OperatingSystem.IsMacOS())
        {
            return PlayWithProcessAsync("afplay", path, cancellationToken);
        }

        throw new PlatformNotSupportedException(Strings.AudioUnsupported);
    }

    [SupportedOSPlatform("windows")]
    private static async Task PlayOnWindowsAsync(string path, CancellationToken cancellationToken)
    {
        using WaveStream reader = IsFlac(path) ? new MediaFoundationReader(path) : new WaveFileReader(path);
        using var output = new WaveOut();
        var playbackStopped = new TaskCompletionSource<StoppedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, args) => playbackStopped.TrySetResult(args);
        output.Init(reader);
        cancellationToken.ThrowIfCancellationRequested();
        output.Play();
        using var cancellationRegistration = cancellationToken.Register(output.Stop);

        var result = await playbackStopped.Task;
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Exception is not null)
        {
            throw new InvalidOperationException(Strings.AudioWindowsFailed, result.Exception);
        }
    }

    private static bool IsFlac(string path) =>
        Path.GetExtension(path).Equals(".flac", StringComparison.OrdinalIgnoreCase);

    private static async Task PlayOnLinuxAsync(string path, CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        foreach (var (executable, quiet) in LinuxPlayers)
        {
            // aplay would interpret compressed data as raw samples.
            if (executable == "aplay" && IsFlac(path))
                continue;
            try
            {
                await PlayWithProcessAsync(executable, path, cancellationToken, quiet);
                return;
            }
            catch (Win32Exception exception)
            {
                failures.Add($"{executable}: {exception.Message}");
            }
            catch (InvalidOperationException exception)
            {
                failures.Add($"{executable}: {exception.Message}");
            }
            catch (IOException exception)
            {
                failures.Add($"{executable}: {exception.Message}");
            }
        }

        throw new InvalidOperationException(
            string.Format(Strings.AudioLinuxFailed, string.Join("；", failures)));
    }

    private static async Task PlayWithProcessAsync(
        string executable,
        string path,
        CancellationToken cancellationToken,
        bool quiet = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (quiet)
        {
            startInfo.ArgumentList.Add("-q");
        }

        startInfo.ArgumentList.Add(path);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException(string.Format(Strings.AudioPlayerStart, executable));
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.Format(Strings.AudioPlayerExit, executable, process.ExitCode));
        }
    }

    private static string CreateMixedPcmWave(IReadOnlyList<string> paths)
    {
        var waves = paths.Select(ReadFloatWave).ToArray();
        var sampleRate = waves[0].SampleRate;
        if (waves.Any(wave => wave.SampleRate != sampleRate))
        {
            throw new InvalidDataException(Strings.AudioSampleRate);
        }

        var outputChannels = waves.Max(wave => wave.Channels);
        var frameCount = waves.Max(wave => wave.Samples.Length / wave.Channels);
        var dataSize = checked(frameCount * outputChannels * sizeof(short));
        var outputPath = Path.Combine(Path.GetTempPath(), $"quakeo-audio-{Guid.NewGuid():N}.wav");

        using (var stream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(stream, Encoding.ASCII))
        {
            WriteFourCc(writer, "RIFF");
            writer.Write(checked((uint)(36 + dataSize)));
            WriteFourCc(writer, "WAVE");
            WriteFourCc(writer, "fmt ");
            writer.Write(16u);
            writer.Write((ushort)1);
            writer.Write((ushort)outputChannels);
            writer.Write((uint)sampleRate);
            writer.Write(checked((uint)(sampleRate * outputChannels * sizeof(short))));
            writer.Write(checked((ushort)(outputChannels * sizeof(short))));
            writer.Write((ushort)16);
            WriteFourCc(writer, "data");
            writer.Write(checked((uint)dataSize));

            for (var frame = 0; frame < frameCount; frame++)
            {
                for (var channel = 0; channel < outputChannels; channel++)
                {
                    var sampleSum = 0d;
                    foreach (var wave in waves)
                    {
                        var sourceFrameCount = wave.Samples.Length / wave.Channels;
                        if (frame >= sourceFrameCount)
                        {
                            continue;
                        }

                        var sourceChannel = wave.Channels == 1 ? 0 : channel;
                        var sample = wave.Samples[frame * wave.Channels + sourceChannel];
                        if (!float.IsFinite(sample))
                        {
                            continue;
                        }

                        sampleSum += sample;
                    }

                    var mixedSample = Math.Clamp(sampleSum / Math.Sqrt(waves.Length), -1, 1);
                    writer.Write((short)Math.Round(mixedSample * short.MaxValue));
                }
            }
        }

        return outputPath;
    }

    private static FloatWave ReadFloatWave(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 12 ||
            !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException(string.Format(Strings.AudioHeader, path));
        }

        ushort format = 0;
        ushort channels = 0;
        ushort bitsPerSample = 0;
        ushort blockAlign = 0;
        uint sampleRate = 0;
        var dataOffset = -1;
        var dataLength = 0;
        var offset = 12;

        while (offset + 8 <= bytes.Length)
        {
            var chunkLengthValue = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            if (chunkLengthValue > int.MaxValue)
            {
                throw new InvalidDataException(string.Format(Strings.AudioBlockSize, path));
            }

            var chunkLength = (int)chunkLengthValue;
            var chunkOffset = offset + 8;
            if (chunkLength > bytes.Length - chunkOffset)
            {
                throw new InvalidDataException(string.Format(Strings.AudioBlockLength, path));
            }

            if (bytes.AsSpan(offset, 4).SequenceEqual("fmt "u8))
            {
                if (chunkLength < 16)
                {
                    throw new InvalidDataException(string.Format(Strings.AudioFormatBlock, path));
                }

                format = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunkOffset, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunkOffset + 2, 2));
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(chunkOffset + 4, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunkOffset + 12, 2));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunkOffset + 14, 2));
            }
            else if (bytes.AsSpan(offset, 4).SequenceEqual("data"u8))
            {
                dataOffset = chunkOffset;
                dataLength = chunkLength;
            }

            offset = checked(chunkOffset + chunkLength + (chunkLength & 1));
        }

        if (format != 3 ||
            channels is < 1 or > 2 ||
            sampleRate is 0 or > int.MaxValue ||
            bitsPerSample != 32 ||
            blockAlign != channels * sizeof(float) ||
            dataOffset < 0 ||
            dataLength % blockAlign != 0)
        {
            throw new InvalidDataException(string.Format(Strings.AudioFormat, path));
        }

        var samples = new float[dataLength / sizeof(float)];
        for (var index = 0; index < samples.Length; index++)
        {
            var bits = BinaryPrimitives.ReadInt32LittleEndian(
                bytes.AsSpan(dataOffset + index * sizeof(float), sizeof(float)));
            samples[index] = BitConverter.Int32BitsToSingle(bits);
        }

        return new FloatWave(channels, (int)sampleRate, samples);
    }

    private static void WriteFourCc(BinaryWriter writer, string value)
        => writer.Write(Encoding.ASCII.GetBytes(value));

    private sealed record FloatWave(int Channels, int SampleRate, float[] Samples);

}
