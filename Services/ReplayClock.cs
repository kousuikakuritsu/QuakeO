namespace QuakeO.Services;

// Shared by the receiver and UI for one session, including WebSocket reconnects.
internal sealed class ReplayClock : TimeProvider
{
    private sealed record Anchor(DateTimeOffset IssuedAt, DateTimeOffset WaveTime, long Timestamp);
    private readonly TimeProvider _source;
    private Anchor? _anchor;
    private readonly object _sync = new();
    private bool _wavesActive;

    public ReplayClock(bool enabled, TimeProvider? source = null)
    {
        Enabled = enabled;
        _source = source ?? System;
        WaveClock = enabled ? new WaveTimeProvider(this) : _source;
    }

    public bool Enabled { get; }
    public TimeProvider WaveClock { get; }
    public bool Waiting => Enabled && Volatile.Read(ref _anchor) is null;

    public void SetWavesActive(bool active)
    {
        lock (_sync)
        {
            _wavesActive = active;
            if (!active && _anchor is { } anchor && anchor.WaveTime != anchor.IssuedAt)
                Volatile.Write(ref _anchor, anchor with { WaveTime = anchor.IssuedAt });
        }
    }

    public bool Accept(DateTimeOffset? issuedAt) => Sync(issuedAt, false, false);
    public bool AcceptAlert(DateTimeOffset? issuedAt) => Sync(issuedAt, true, false);
    public void AcceptTsunami(DateTimeOffset? issuedAt) => Sync(issuedAt, false, true);

    private bool Sync(DateTimeOffset? issuedAt, bool alert, bool tsunamiSnapshot)
    {
        if (!Enabled)
            return true;

        lock (_sync)
        {
            if (issuedAt is null && _anchor is null)
                return false;
            // Another bulletin may arrive before the UI processes the queued alert.
            if (alert)
                _wavesActive = true;
            if (issuedAt is null)
                return true;

            var timestamp = _source.GetTimestamp();
            var issued = issuedAt.Value.ToUniversalTime();
            var waveTime = issued;
            // A refreshed tsunami snapshot can repeat an old warning time. Sync
            // the displayed replay clock, but keep propagating waves at 1x.
            if (tsunamiSnapshot && _wavesActive)
            {
                var current = _anchor is { } previous
                    ? previous.WaveTime + _source.GetElapsedTime(previous.Timestamp, timestamp)
                    : _source.GetUtcNow();
                if (current > waveTime)
                    waveTime = current;
            }
            Volatile.Write(ref _anchor, new Anchor(issued, waveTime, timestamp));
        }
        return true;
    }

    public override DateTimeOffset GetUtcNow()
    {
        var anchor = Volatile.Read(ref _anchor);
        return anchor is null ? _source.GetUtcNow() : anchor.IssuedAt + _source.GetElapsedTime(anchor.Timestamp);
    }

    private sealed class WaveTimeProvider(ReplayClock clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            var anchor = Volatile.Read(ref clock._anchor);
            return anchor is null ? clock._source.GetUtcNow() :
                anchor.WaveTime + clock._source.GetElapsedTime(anchor.Timestamp);
        }
    }
}
