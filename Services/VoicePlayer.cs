using System.Diagnostics;
using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Services;

// Speech is serialized independently of the existing sound effects.
internal sealed class VoicePlayer : IAsyncDisposable
{
    private readonly record struct Clip(int Line, object? Owner, long QueuedAt, Action<string>? PreviewError = null, string? Text = null,
        bool Fast = false, TsunamiSpeech.ObservationKey? Observation = null, decimal Centimeters = 0,
        TsunamiArea? Forecast = null, bool SharedHeight = false)
    {
        internal bool Countdown => Line is >= 17 and <= 36;
        internal int Priority => Line switch
        {
            37 or 38 or VoiceLines.Cancelled => 0,
            VoiceLines.NewAlert or 15 or 16 or 0 or 3 => 1,
            >= 17 and <= 36 => 2,
            SourceLine or AreasLine or CountiesLine => 4,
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
            if (_pendingReports.Keys.Any(c => edge.CachePath(c.Text!, true, c.Fast) == path))
                return true;
            if (_playing is null)
                return false;
            return _current.Text is { } text ? edge.CachePath(text, true, _current.Fast) == path : edge.Cached(_current.Line) == path;
        }
    }

    private Task? _worker;
    private Clip _current;
    private bool _playStarted;
    private Clip? _preview;
    private CancellationTokenSource? _playing;
    private bool _closed;

    public void Configure(VoiceSettings next, bool siteChanged = false)
    {
        lock (_gate)
        {
            var edgeChanged = next.Edge != _settings.Edge;
            var toneChanged = edgeChanged || next.Tone != _settings.Tone;
            var reset = toneChanged || !next.Enabled;
            var invalidateReminder = _settings.DisasterReminder && (siteChanged || !next.DisasterReminder);
            var shindoChanged = next.JmaMinimumBand != _settings.JmaMinimumBand;
            if (toneChanged)
                ClearPreview();
            _settings = next;
            if (edgeChanged)
                RestartCache();
            bool Muted(Clip c) => reset || c.Line switch
            {
                SourceLine => !next.AnnounceSource,
                AreasLine => !next.AnnounceJmaAreas || shindoChanged,
                CountiesLine => !next.AnnounceCencAreas,
                TsunamiWarningLine => !next.AnnounceTsunamiWarnings || (c.Fast && invalidateReminder),
                TsunamiObservationLine => !next.AnnounceTsunamiObservations,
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
            PrepareReport();
            if (ReferenceEquals(_current.Owner, owner))
                _playing?.CancelAsync();
        }
    }

    private const int SourceLine = VoiceSettings.Count;
    private const int AreasLine = SourceLine + 1;

    private const int TsunamiWarningLine = AreasLine + 1;
    private const int TsunamiObservationLine = TsunamiWarningLine + 1;
    private const int CountiesLine = TsunamiObservationLine + 1;

    private sealed record PendingReport(CancellationTokenSource Stop, Task<string> Audio);
    private readonly Dictionary<Clip, PendingReport> _pendingReports = [];
    private readonly List<Clip> _prefetchWindow = new(EdgeVoice.MaxParallelism);

    // Prefetch a bounded window. Only DrainAsync consumes it, in playback priority order.
    private void PrepareReport()
    {
        if (_pendingReports.Count == 0 && (_edge is null || _queue.Count == 0))
            return;
        var limit = _settings.Edge?.Parallelism ?? 0;
        if (limit > 0)
        {
            foreach (var queued in _queue)
            {
                if (queued.Text is null)
                    continue;
                _prefetchWindow.Add(queued);
                if (_prefetchWindow.Count == limit)
                    break;
            }
        }
        // Dictionary permits removing the current entry during enumeration.
        foreach (var clip in _pendingReports.Keys)
        {
            if (_prefetchWindow.Contains(clip))
                continue;
            _pendingReports.Remove(clip, out var obsolete);
            _ = DiscardAsync(obsolete!);
        }
        foreach (var clip in _prefetchWindow)
        {
            if (_edge is not { } edge || _pendingReports.ContainsKey(clip))
                continue;
            var stop = new CancellationTokenSource();
            _pendingReports.Add(clip, new PendingReport(stop,
                Task.Run(() => edge.EnsureAsync(clip.Text!, true, stop.Token, fast: clip.Fast))));
        }
        _prefetchWindow.Clear();
    }

    private static async Task DiscardAsync(PendingReport report)
    {
        await report.Stop.CancelAsync();
        await ((Task)report.Audio).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        report.Stop.Dispose();
    }

    internal void StopReport(EarthquakeSource? source = null)
    {
        bool Superseded(Clip clip) => clip.Line switch
        {
            SourceLine => true,
            AreasLine => source is null or EarthquakeSource.Jma,
            CountiesLine => source is null or EarthquakeSource.Cenc,
            _ => false
        };

        lock (_gate)
        {
            _queue.RemoveAll(Superseded);
            PrepareReport();
            if (Superseded(_current))
                _playing?.CancelAsync();
        }
    }

    internal void Source(EarthquakeInformation info)
    {
        if (_settings is { Edge: { } edge, AnnounceSource: true } &&
            ReportSpeech.Source(info, edge.Language, edge.JapaneseKana) is { } text)
            QueueReport(SourceLine, text);
    }

    internal bool SpeaksCounties => _settings is { Edge: not null, AnnounceCencAreas: true };

    internal void Areas(IReadOnlyDictionary<string, byte> observations, IReadOnlyDictionary<string, string> mapNames)
    {
        if (_settings is { Edge: { } edge, AnnounceJmaAreas: true })
            QueueSentences(AreasLine, ReportSpeech.Areas(observations, mapNames, edge.Language, _settings.JmaMinimumBand, edge.JapaneseKana));
    }

    internal void Counties(IReadOnlyDictionary<string, byte> bands, IReadOnlyDictionary<string, string> names,
        int minimum, bool simulated)
    {
        if (_settings is { Edge: { } edge, AnnounceCencAreas: true })
            QueueSentences(CountiesLine, ReportSpeech.Counties(bands, names, minimum, edge.Language, simulated, edge.JapaneseKana));
    }

    internal void Tsunami(TsunamiSoundState owner, TsunamiReport report, TsunamiReport? previous,
        DateTimeOffset now, bool simulated, bool showForecast, int? line = null, string? localCode = null)
    {
        var status = report.StatusAt(now);
        if (status is not (TsunamiStatus.Active or TsunamiStatus.ForecastOnly))
        {
            Speak(line, owner);
            return;
        }
        if (previous is { EventIds.Length: > 0 } && report.EventIds.Length > 0 &&
            !previous.EventIds.Intersect(report.EventIds).Any())
            previous = null;

        if (previous is null)
        {
            lock (_gate)
            {
                owner.SpokenPeaks = [];
                owner.SpokenForecasts.Clear();
                CancelTsunamiDetails(owner, TsunamiWarningLine);
                CancelTsunamiDetails(owner, TsunamiObservationLine);
            }
        }
        if (!_settings.Enabled)
            return;

        var areas = report.VisibleAreas(status, showForecast);
        var before = previous?.VisibleAreas(previous.Status, showForecast) ?? [];
        var old = before.ToDictionary(a => a.Code);
        var changed = areas.Where(a => !old.Remove(a.Code, out var prior) ||
            !SameForecast(a, prior)).ToArray();
        var removed = old.Count > 0;
        var announceUpdate = changed.Length > 0 || removed || line is 2 or 6 or 10 or 13 || previous is null;
        if (_settings.Edge is not { } edge)
        {
            if (announceUpdate || line == VoiceLines.Observations)
                Speak(line, owner);
            return;
        }
        var intro = line is int id && _settings.Plays(id) ? line : null;
        var speech = new TsunamiSpeech(edge.Language, simulated, now, intro, edge.JapaneseKana);
        var scripted = _settings.AnnounceTsunamiWarnings && changed.Any(a => a.Level >= TsunamiLevel.Advisory);
        // A fresh timestamp, a reordered list or a station observation must not
        // restart the nationwide announcement. Preserve explicit clear messages.
        if (!scripted && intro != VoiceLines.Observations && announceUpdate)
            Speak(intro, owner);
        if (_settings.AnnounceTsunamiWarnings)
        {
            lock (_gate)
            {
                foreach (var code in old.Keys)
                    owner.SpokenForecasts.Remove(code);
                if (changed.Length > 0 || removed)
                {
                    // Rebuild the remaining script on a material revision, preserving
                    // areas that were waiting when the old script was superseded.
                    var speaking = _playStarted && ReferenceEquals(_current.Owner, owner) &&
                                   _playing is { IsCancellationRequested: false } ? _current.Forecast : null;
                    var keepCurrent = speaking != null &&
                        areas.Any(a => a.Code == speaking.Code && SameForecast(a, speaking));
                    var remaining = areas.Where(a => !(keepCurrent && a.Code == speaking!.Code) &&
                        (!owner.SpokenForecasts.TryGetValue(a.Code, out var spoken) ||
                         !SameForecast(a, spoken))).ToArray();
                    CancelTsunamiDetails(owner, TsunamiWarningLine, keepCurrent);
                    var coast = _settings.DisasterReminder ? localCode : null;
                    var fast = remaining.Any(a => a.Level >= TsunamiLevel.Advisory);
                    if (!_closed && _edge != null)
                    {
                        var count = _queue.Count;
                        foreach (var row in speech.WarningLines(remaining, coast))
                            InsertReport(TsunamiWarningLine, row.Text, owner, fast, row.Area, row.Shared);
                        if (_queue.Count > count)
                            StartReports();
                    }
                }
                else
                    RefreshForecastTimes(owner, areas, speech, now);
                owner.ForecastScriptTime = now;
            }
        }

        if (!_settings.AnnounceTsunamiObservations && intro != VoiceLines.Observations)
            return;
        var order = new Dictionary<TsunamiSpeech.ObservationKey, int>();
        var observations = speech.ObservationLines(report.WithVisibleObservations(areas), previous, order).ToArray();
        if (observations.Length == 0)
            return;
        if (_settings.AnnounceTsunamiObservations)
            MergeObservations(owner, observations, order);
        else if (intro == VoiceLines.Observations)
            Speak(intro, owner);
    }

    private void MergeObservations(TsunamiSoundState owner, TsunamiSpeech.ObservationLine[] updates,
        Dictionary<TsunamiSpeech.ObservationKey, int> order)
    {
        bool Matches(Clip clip) => clip.Observation.HasValue && ReferenceEquals(clip.Owner, owner);
        lock (_gate)
        {
            if (_closed || _edge is null || !_settings.AnnounceTsunamiObservations)
                return;
            ClearPreview();
            var current = Matches(_current) && _playing is { IsCancellationRequested: false }
                ? _current.Observation : null;
            var pending = _queue.Where(Matches).ToDictionary(c => c.Observation!.Value);
            var sections = pending.Keys.Select(key => key.Offshore).Distinct().ToList();
            if (current is { } active && !sections.Contains(active.Offshore))
                sections.Insert(0, active.Offshore);

            foreach (var (key, raw, centimeters) in updates)
            {
                if (key.Station != null)
                {
                    var peak = owner.SpokenPeaks.GetValueOrDefault(key, -1m);
                    if (key == current && _playStarted)
                        peak = Math.Max(peak, _current.Centimeters);
                    if (centimeters <= peak)
                    {
                        // A correction can also retract an increase still waiting to play.
                        pending.Remove(key);
                        if (key == current && !_playStarted)
                            _ = _playing!.CancelAsync();
                        continue;
                    }
                }
                if (!sections.Contains(key.Offshore))
                    sections.Add(key.Offshore);
                else if (key.Station is null)
                    continue; // This section's introduction is queued or already playing.

                var text = _settings.Edge?.Language == "ja" ? EdgeVoice.CorrectJapanese(raw) : raw;
                if (key == current)
                {
                    if (_current.Text == text)
                    {
                        pending.Remove(key);
                        continue;
                    }
                    // A dequeued station can still be waiting for synthesis.
                    // Once playback starts, let it finish before any correction.
                    if (!_playStarted)
                        _ = _playing!.CancelAsync();
                }
                pending[key] = pending.TryGetValue(key, out var existing)
                    ? existing with { Text = text, Centimeters = centimeters }
                    : new Clip(TsunamiObservationLine, owner, Stopwatch.GetTimestamp(),
                        Text: text, Fast: true, Observation: key, Centimeters: centimeters);
            }

            // Time-only changes must not enqueue an orphaned section introduction.
            foreach (var offshore in sections)
                if (!pending.Keys.Any(k => k.Offshore == offshore && k.Station != null))
                    pending.Remove(new TsunamiSpeech.ObservationKey(offshore, null));

            // Preserve unchanged clip identities so their prefetches stay usable.
            // Keep missing rows from incremental pushes and do not cross sources.
            var first = _queue.FindIndex(Matches);
            _queue.RemoveAll(c => Matches(c));
            var sorted = pending.OrderBy(p => sections.IndexOf(p.Key.Offshore))
                .ThenBy(p => p.Key.Station is null ? -1 : order.GetValueOrDefault(p.Key, int.MaxValue))
                .Select(p => p.Value);
            if (first >= 0)
                _queue.InsertRange(first, sorted);
            else
                foreach (var clip in sorted)
                    Insert(clip);
            PrepareReport();
            _worker ??= Task.Run(DrainAsync);
        }
    }

    private static bool SameForecast(TsunamiArea current, TsunamiArea prior) =>
        current.Level == prior.Level &&
        (current.MaxWave == prior.MaxWave || TsunamiHeight.Read(current.MaxWave) == TsunamiHeight.Read(prior.MaxWave));

    // Called under _gate. Never restart an introduction or an audible area for an ETA update.
    private void RefreshForecastTimes(TsunamiSoundState owner, TsunamiArea[] areas, TsunamiSpeech speech, DateTimeOffset now)
    {
        Dictionary<string, TsunamiArea>? latest = null;
        Clip Refresh(Clip clip)
        {
            if (!ReferenceEquals(clip.Owner, owner) || clip.Forecast is not { } prior ||
                !(latest ??= areas.ToDictionary(a => a.Code)).TryGetValue(prior.Code, out var area))
                return clip;
            // A station-only revision can still cross the imminent/arrival boundary,
            // including when a replay jumps backwards.
            if (prior == area && TsunamiArea.ArrivalAt(prior.FirstWave, prior.FirstWaveAt, owner.ForecastScriptTime) ==
                TsunamiArea.ArrivalAt(area.FirstWave, area.FirstWaveAt, now))
                return clip;

            var text = speech.ForecastRow(area, clip.SharedHeight);
            if (_settings.Edge?.Language == "ja")
                text = EdgeVoice.CorrectJapanese(text);
            return text == clip.Text ? clip : clip with { Forecast = area, Text = text };
        }

        var changed = false;
        for (var i = 0; i < _queue.Count; i++)
        {
            if (_queue[i].Forecast is null)
                continue;
            var updated = Refresh(_queue[i]);
            if (updated == _queue[i])
                continue;
            changed = true;
            _queue[i] = updated;
        }
        if (!_playStarted && _playing is { IsCancellationRequested: false })
        {
            var updated = Refresh(_current);
            if (updated != _current)
            {
                _ = _playing.CancelAsync();
                _queue.Insert(0, updated);
                changed = true;
            }
        }
        if (changed)
            PrepareReport();
    }

    private void CancelTsunamiDetails(object owner, int line, bool keepCurrent = false)
    {
        lock (_gate)
        {
            _queue.RemoveAll(c => c.Line == line && ReferenceEquals(c.Owner, owner));
            PrepareReport();
            if (!keepCurrent && _current.Line == line && ReferenceEquals(_current.Owner, owner))
                _playing?.CancelAsync();
        }
    }

    private void QueueSentences(int line, IEnumerable<string> sentences, object? owner = null, bool fast = false)
    {
        // Independent requests let custom engines and urgent bulletins start playing
        // while the next rows are still being synthesized.
        if (fast || _settings.Edge is { Custom: not null, Parallelism: > 1 })
        {
            foreach (var sentence in sentences)
                QueueReport(line, sentence, owner, fast);
            return;
        }
        // Group short sentences to avoid a network pause between every band.
        var batch = new System.Text.StringBuilder();
        foreach (var text in sentences)
        {
            if (batch.Length > 0 && batch.Length + text.Length > 200)
            {
                QueueReport(line, batch.ToString(), owner);
                batch.Clear();
            }
            if (batch.Length > 0)
                batch.Append(' ');
            batch.Append(text);
        }
        if (batch.Length > 0)
            QueueReport(line, batch.ToString(), owner);
    }

    private void QueueReport(int line, string text, object? owner = null, bool fast = false)
    {
        lock (_gate)
        {
            if (_closed || _edge is null)
                return;
            InsertReport(line, text, owner, fast);
            StartReports();
        }
    }

    // Under _gate, enqueue the complete warning script before choosing what to synthesize.
    private void InsertReport(int line, string text, object? owner, bool fast,
        TsunamiArea? forecast = null, bool sharedHeight = false)
    {
        if (_settings.Edge?.Language == "ja")
            text = EdgeVoice.CorrectJapanese(text);
        Insert(new Clip(line, owner, Stopwatch.GetTimestamp(), Text: text, Fast: fast, Forecast: forecast, SharedHeight: sharedHeight));
    }

    private void StartReports()
    {
        ClearPreview();
        PrepareReport();
        _worker ??= Task.Run(DrainAsync);
    }

    private void Insert(Clip clip)
    {
        var index = _queue.Count;
        while (index > 0 && _queue[index - 1].Priority > clip.Priority)
            index--;
        _queue.Insert(index, clip);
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
            Insert(clip);
            // Multi-row reports may be longer than the short-clip queue limit.
            if (_queue.Count > 24 && _queue.Count(c => c.Text is null) > 24)
                _queue.RemoveAt(_queue.FindLastIndex(c => c.Text is null));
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
                if (_pendingReports.Remove(_current, out var report))
                {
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
                    path = await (prepared ?? edge!.EnsureAsync(text, true, stop.Token, fast: _current.Fast));
                else if (edge is not null && _current.PreviewError is not null)
                    path = await edge.EnsureAsync(settings.Edge!.SpeechLine(_current.Line), false, stop.Token);
                else
                {
                    // Automatic alerts never wait for a network request.
                    path = edge?.Cached(_current.Line) ?? settings.PathFor(_current.Line);
                    if (edge is not null && !File.Exists(path))
                        path = settings.PathFor(_current.Line);
                }
                lock (_gate)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    _playStarted = true;
                }
                if (File.Exists(path))
                {
                    await _play(path, stop.Token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (!stop.IsCancellationRequested && _current.Owner is TsunamiSoundState state &&
                            _current.Forecast is { } area)
                            state.SpokenForecasts[area.Code] = area;
                        if (!stop.IsCancellationRequested && _current.Owner is TsunamiSoundState owner &&
                            _current.Observation is { Station: not null } key)
                            owner.SpokenPeaks[key] = Math.Max(owner.SpokenPeaks.GetValueOrDefault(key), _current.Centimeters);
                    }
                }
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
                    _playStarted = false;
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
