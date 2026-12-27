namespace QuakeO.Services;

// Owned by the fictional session's UI thread. Changing rates preserves
// the simulated instant, even when the OS repeats a held key.
internal sealed class SimulationClock(TimeProvider source) : TimeProvider
{
    private const int AlertRate = 10;
    private const int IdleRate = 60;
    private DateTimeOffset _time = source.GetUtcNow();
    private long _timestamp = source.GetTimestamp();
    internal int Rate { get; private set; } = 1;
    internal bool Fast => Rate > 1;

    private DateTimeOffset At(long timestamp) =>
        _time + source.GetElapsedTime(_timestamp, timestamp) * Rate;

    public override DateTimeOffset GetUtcNow() => At(source.GetTimestamp());

    internal bool SetFast(bool fast, bool hasActiveAlerts)
    {
        var rate = !fast ? 1 : hasActiveAlerts ? AlertRate : IdleRate;
        if (Rate == rate)
            return false;
        var now = source.GetTimestamp();
        _time = At(now);
        _timestamp = now;
        Rate = rate;
        return true;
    }
}
