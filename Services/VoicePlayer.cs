using System.Diagnostics;
using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Services;

// Speech is serialized independently of the existing sound effects.
internal sealed class VoicePlayer : IAsyncDisposable
{
    private readonly record struct Clip(int Line, object? Owner, long QueuedAt, Action<string>? PreviewError = null, string? Text = null)
    {
        internal bool Countdown => Line is >= 17 and <= 36;
        internal int Priority => Line switch
        {
            37 or 38 or VoiceLines.Cancelled => 0,
            VoiceLines.NewAlert or 15 or 16 or 0 or 3 => 1,
            >= 17 and <= 36 => 2,
            SourceLine or AreasLine => 4,
            _ => 3
        };
    }

    private readonly object _gate = new();
    private readonly List<Clip> _queue = [];
    private readonly Func<string, CancellationToken, Task> _play;
    private readonly Action<string> _onError;
    private VoiceSettings _settings;
    private EdgeSpeech? _edge;
    private CancellationTokenSource? _warming;
    private Task _warmTask = Task.CompletedTask;
    internal int Ready { get; private set; }
    internal string Status { get; private set; } = "";
    internal event Action<string>? StatusChanged;

    public VoicePlayer(VoiceSettings settings, Action<string> onError,
        Func<string, CancellationToken, Task>? play = null)
    {
        _settings = settings;
        _onError = onError;
        _play = play ?? EarthquakeAudioService.PlayFileAsync;
        RestartCache();
    }

    internal void RestartCache()
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _warming?.CancelAsync();
            _warming = null;
            _edge = null;
            Status = "";
            Ready = 0;
            if (_settings.Edge is not { } profile)
                return;

            var edge = _edge = new EdgeSpeech(profile);
            var cancel = _warming = new CancellationTokenSource();
            int count = 0;
            void Update(string text)
            {
                lock (_gate)
                {
                    if (_warming != cancel || _closed)
                        return;
                    Ready = count;
                    Status = string.Format(Strings.EdgeStatus, profile.VoiceId, profile.Rate, text);
                    StatusChanged?.Invoke(Status);
                }
            }
            Update(Strings.EdgeChecking);
            _warmTask = Task.Run(async () =>
            {
                try { await edge.PrepareAsync(Update, cancel.Token, value => count = value); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                catch (Exception ex) { Update(ex.Message); }
                finally
                {
                    lock (_gate)
                        if (_warming == cancel)
                            _warming = null;
                    cancel.Dispose();
                }
            });
        }
    }

    // A manual clear should not race the batch or immediately download the same files.
    internal Task PauseCacheAsync(bool custom)
    {
        lock (_gate)
        {
            if (_settings.Edge is not { } profile || (profile.Custom is not null) != custom)
                return Task.CompletedTask;
            _warming?.CancelAsync();
            _warming = null;
            return _warmTask;
        }
    }

    internal void RecountCache(bool custom)
    {
        EdgeSpeech edge;
        lock (_gate)
        {
            if (_closed || _edge is null || (_settings.Edge?.Custom is not null) != custom)
                return;
            edge = _edge;
        }
        var ready = Enumerable.Range(0, VoiceSettings.Count).Count(i => File.Exists(edge.Cached(i)));
        lock (_gate)
        {
            if (_closed || edge != _edge || _settings.Edge is not { } profile)
                return;
            Ready = ready;
            Status = string.Format(Strings.EdgeStatus, profile.VoiceId, profile.Rate,
                string.Format(Strings.EdgeProgress, ready, VoiceSettings.Count));
            StatusChanged?.Invoke(Status);
        }
    }

    internal bool IsCacheInUse(string path)
    {
        lock (_gate)
        {
            if (_edge is not { } edge)
                return false;
            if (_nextReport is { } report && edge.CachePath(report.Clip.Text!, true) == path)
                return true;
            if (_playing is null)
                return false;
            return _current.Text is { } text ? edge.CachePath(text, true) == path : edge.Cached(_current.Line) == path;
        }
    }

    private Task? _worker;
    private Clip _current;
    private Clip? _preview;
    private CancellationTokenSource? _playing;
    private bool _closed;

    public void Configure(VoiceSettings next)
    {
        lock (_gate)
        {
            var edgeChanged = next.Edge != _settings.Edge;
            var toneChanged = edgeChanged || next.Tone != _settings.Tone;
            var reset = toneChanged || !next.Enabled;
            if (toneChanged)
                ClearPreview();
            _settings = next;
            if (edgeChanged)
                RestartCache();
            bool Muted(Clip c) => reset || c.Line switch
            {
                SourceLine => !next.AnnounceSource,
                AreasLine => !next.AnnounceAreas,
                _ => !next.Plays(c.Line)
            };
            _queue.RemoveAll(Muted);
            PrepareReport();
            if (_current.PreviewError is null && Muted(_current))
                _playing?.CancelAsync();
        }
    }

    // Auditions ignore automatic speech switches and never interrupt an alert.
    public void Preview(int line, Action<string> reportError)
    {
        lock (_gate)
        {
            if (_closed || (uint)line >= VoiceSettings.Count)
                return;
            ClearPreview();
            _preview = new Clip(line, null, 0, reportError);
            _worker ??= Task.Run(DrainAsync);
        }
    }

    public void StopPreview()
    {
        lock (_gate)
            ClearPreview();
    }

    private void ClearPreview()
    {
        _preview = null;
        if (_current.PreviewError is not null)
            _playing?.CancelAsync();
    }

    public void Stop(object owner)
    {
        lock (_gate)
        {
            _queue.RemoveAll(c => ReferenceEquals(c.Owner, owner));
            if (ReferenceEquals(_current.Owner, owner))
                _playing?.CancelAsync();
        }
    }

    private const int SourceLine = VoiceSettings.Count;
    private const int AreasLine = SourceLine + 1;

    private sealed record PendingReport(Clip Clip, CancellationTokenSource Stop, Task<string> Audio);
    private PendingReport? _nextReport;

    // Keep just one clip ahead, including while a cached information line is playing.
    // Only the playback worker consumes audio, so network timing cannot reorder reports.
    private void PrepareReport()
    {
        var next = _queue.Find(clip => clip.Text is not null);
        if (_nextReport is { } previous)
        {
            if (previous.Clip == next)
                return;
            _nextReport = null;
            _ = DiscardAsync(previous);
        }
        if (next.Text is not { } text || _edge is not { } edge)
            return;
        var stop = new CancellationTokenSource();
        _nextReport = new PendingReport(next, stop,
            Task.Run(() => edge.EnsureAsync(text, true, stop.Token)));
    }

    private static async Task DiscardAsync(PendingReport report)
    {
        await report.Stop.CancelAsync();
        await ((Task)report.Audio).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        report.Stop.Dispose();
    }

    internal void StopReport()
    {
        lock (_gate)
        {
            _queue.RemoveAll(c => c.Text is not null);
            PrepareReport();
            if (_current.Text is not null)
                _playing?.CancelAsync();
        }
    }

    internal void Source(EarthquakeInformation info)
    {
        if (_settings is { Edge: { } edge, AnnounceSource: true } &&
            ReportSpeech.Source(info, edge.Language) is { } text)
            QueueReport(SourceLine, text);
    }

    internal void Areas(IReadOnlyDictionary<string, byte> observations, IReadOnlyDictionary<string, string> mapNames)
    {
        if (_settings is not { Edge: { } edge, AnnounceAreas: true })
            return;

        // Group short sentences to avoid a network pause between every band.
        var batch = new System.Text.StringBuilder();
        foreach (var text in ReportSpeech.Areas(observations, mapNames, edge.Language))
        {
            if (batch.Length > 0 && batch.Length + text.Length > 200)
            {
                QueueReport(AreasLine, batch.ToString());
                batch.Clear();
            }
            if (batch.Length > 0)
                batch.Append(' ');
            batch.Append(text);
        }
        if (batch.Length > 0)
            QueueReport(AreasLine, batch.ToString());
    }

    private void QueueReport(int line, string text)
    {
        lock (_gate)
        {
            if (_closed)
                return;
            ClearPreview();
            _queue.Add(new Clip(line, null, Stopwatch.GetTimestamp(), Text: text));
            PrepareReport();
            _worker ??= Task.Run(DrainAsync);
        }
    }

    public void Speak(int? line, object? owner = null)
    {
        if (line is not int id)
            return;
        lock (_gate)
        {
            if (_closed || !_settings.Plays(id))
                return;
            ClearPreview();
            var clip = new Clip(id, owner, Stopwatch.GetTimestamp());
            if (clip.Countdown || id is 37 or 38)
                _queue.RemoveAll(c => c.Countdown);
            if (id == 16)
                _queue.RemoveAll(c => c.Line == 15 && ReferenceEquals(c.Owner, owner));
            if (clip.Priority < _current.Priority && (_current.Countdown || _current.Line >= 40))
                _playing?.CancelAsync();

            // Keep the first alert before its local forecast, even if a timer tick
            // arrives before the worker starts. Shed low-priority bursts in fast-forward.
            var index = _queue.Count;
            while (index > 0 && _queue[index - 1].Priority > clip.Priority)
                index--;
            _queue.Insert(index, clip);
            if (_queue.Count > 24)
            {
                _queue.RemoveAt(_queue.Count - 1);
                PrepareReport();
            }
            _worker ??= Task.Run(DrainAsync);
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            VoiceSettings settings;
            EdgeSpeech? edge;
            CancellationTokenSource stop;
            Task<string>? prepared = null;
            lock (_gate)
            {
                if (_queue.Count > 0)
                {
                    _current = _queue[0];
                    _queue.RemoveAt(0);
                    if (_current.Countdown && Stopwatch.GetElapsedTime(_current.QueuedAt).TotalMilliseconds > 350)
                        continue;
                }
                else if (_preview is { } preview)
                {
                    _current = preview;
                    _preview = null;
                }
                else
                {
                    _worker = null;
                    return;
                }
                settings = _settings;
                edge = _edge;
                if (_nextReport is { } report && _current == report.Clip)
                {
                    _nextReport = null;
                    prepared = report.Audio;
                    stop = _playing = report.Stop;
                    PrepareReport();
                }
                else
                    stop = _playing = new CancellationTokenSource();
            }

            var reportError = _current.PreviewError ?? _onError;
            try
            {
                string path;
                if (_current.Text is { } text)
                    path = await (prepared ?? edge!.EnsureAsync(text, true, stop.Token));
                else if (edge is not null && _current.PreviewError is not null)
                    path = await edge.EnsureAsync(EdgeVoice.Line(settings.Edge!.Language, _current.Line), false, stop.Token);
                else
                {
                    // Automatic alerts never wait for a network request.
                    path = edge?.Cached(_current.Line) ?? settings.PathFor(_current.Line);
                    if (edge is not null && !File.Exists(path))
                        path = settings.PathFor(_current.Line);
                }
                stop.Token.ThrowIfCancellationRequested();
                if (File.Exists(path))
                    await _play(path, stop.Token).ConfigureAwait(false);
                else
                    reportError(string.Format(Strings.AudioMissing, path));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                reportError(string.Format(Strings.AudioPlaybackFailed, ex.Message));
            }
            finally
            {
                lock (_gate)
                {
                    _playing = null;
                    _current = default;
                }
                stop.Dispose();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closed = true;
            _queue.Clear();
            PrepareReport();
            _preview = null;
            _playing?.CancelAsync();
            _warming?.CancelAsync();
            return new ValueTask(Task.WhenAll(_warmTask, _worker ?? Task.CompletedTask));
        }
    }
}
