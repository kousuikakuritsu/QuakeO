using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

// Owned by the window's UI thread. Workers publish completed observations or
// location estimates only through the tasks polled here, never via posted alerts.
internal sealed class VirtualEarthquakes
{
    private sealed class Scenario(Earthquake source, Task<VirtualNetwork>? japan, Task<VirtualNetwork>? china)
    {
        internal readonly Earthquake Source = source;
        internal Task<VirtualNetwork>? Japan = japan;
        internal Task<VirtualNetwork>? China = china;
        internal VirtualNetwork? Jma;
        internal VirtualNetwork? Cenc;
    }

    private readonly MapCanvas _map;
    private readonly Action<Earthquake> _publish;
    internal event Action<Exception>? Failed;
    internal event Action<EarthquakeInformation>? Information;
    internal VirtualTsunamis Tsunamis { get; }
    private readonly KyoshinStation[] _sites;
    private readonly List<Scenario> _events = [];
    private readonly List<VirtualNetwork> _pendingReports = [];
    private readonly Dictionary<KyoshinStation, int> _countyIndices = [];
    private KyoshinStation[] _counties = [];
    private KyoshinFrame? _japanFrame;
    private KyoshinFrame? _chinaFrame;
    private CancellationTokenSource? _stop;
    private DateTimeOffset _nextFrame;
    private int _sequence;

    internal VirtualEarthquakes(MapCanvas map, Action<Earthquake> publish)
    {
        _map = map;
        _publish = publish;
        Tsunamis = new VirtualTsunamis(map.CreateVirtualOcean());
        Tsunamis.Failed += error => Failed?.Invoke(error);
        _sites = KyoshinMonitor.LoadReference().Where(p => p is [>= -90 and <= 90, >= -180 and <= 180])
            .Select(p => new KyoshinStation(p[0], p[1])).Distinct().ToArray();
        DrawFrame(DateTimeOffset.UtcNow);
    }

    internal void Add(Earthquake source)
    {
        var id = ++_sequence;
        string EventId(IntensityRegionScale scale) => $"SIM:{scale}:{id}";
        Tsunamis.Add(source with { EventId = EventId(IntensityRegionScale.JapanShindo) });
        var token = (_stop ??= new CancellationTokenSource()).Token;
        Task<VirtualNetwork>? Observe(IntensityRegionScale scale)
        {
            var layer = _map.IntensityLayers.FirstOrDefault(x => x.Scale == scale);
            if (layer is null)
                return null;
            return Task.Run(() =>
            {
                var network = new VirtualNetwork(layer, EventId(scale));
                network.Observe(source, _sites, token, _map.IsLand);
                return network;
            }, token);
        }
        _events.Add(new Scenario(source, Observe(IntensityRegionScale.JapanShindo),
            Observe(IntensityRegionScale.ChinaMacroseismic)));
        _map.SetHiddenSources(_events.Select(x => x.Source));
    }

    internal void Advance(DateTimeOffset now)
    {
        Tsunamis.Advance(now);
        // A quiet station network may still owe a five-minute bulletin.
        // Do not keep its wave circles or station frame updates alive.
        for (var i = _pendingReports.Count - 1; i >= 0; i--)
        {
            var network = _pendingReports[i];
            Report(network, now);
            if (!network.AwaitingReport)
                _pendingReports.RemoveAt(i);
        }
        if (_events.Count == 0)
            return;
        var changed = false;
        for (var i = _events.Count - 1; i >= 0; i--)
        {
            var entry = _events[i];
            Receive(ref entry.Japan, ref entry.Jma);
            changed |= Receive(ref entry.China, ref entry.Cenc);
            Report(entry.Jma, now);
            Report(entry.Cenc, now);
            bool Finished(VirtualNetwork? network) => network is null || now >= network.End;
            if (entry.Japan is null && entry.China is null && Finished(entry.Jma) && Finished(entry.Cenc))
            {
                if (entry.Jma is { AwaitingReport: true } japan)
                    _pendingReports.Add(japan);
                if (entry.Cenc is { AwaitingReport: true } china)
                    _pendingReports.Add(china);
                _events.RemoveAt(i);
                changed = true;
            }
        }
        if (changed)
        {
            _map.SetHiddenSources(_events.Select(x => x.Source));
            _countyIndices.Clear();
            foreach (var entry in _events)
                foreach (var signal in entry.Cenc?.Signals ?? [])
                    _countyIndices.TryAdd(signal.Site, _countyIndices.Count);
            _counties = _countyIndices.Keys.ToArray();
        }
        if (changed || now >= _nextFrame)
        {
            DrawFrame(now);
            _nextFrame = now.AddMilliseconds(250);
        }
    }

    // A failed calculation at one network must not discard the other network's
    // measurements or cancel unrelated earthquakes.
    private bool Receive(ref Task<VirtualNetwork>? pending, ref VirtualNetwork? network)
    {
        if (pending is not { IsCompleted: true } completed)
            return false;
        pending = null;
        if (completed.Exception is { } error)
            Failed?.Invoke(error.GetBaseException());
        if (!completed.IsCompletedSuccessfully)
            return false;
        network = completed.Result;
        return true;
    }

    private void Report(VirtualNetwork? network, DateTimeOffset now)
    {
        if (network is null)
            return;
        Earthquake? result;
        EarthquakeInformation? info;
        try
        {
            var token = _stop!.Token;
            // A delayed final can outlive the visible station and wave frames.
            result = now < network.End || network.AwaitingFinal ? network.Advance(now, token) : null;
            info = network.AdvanceInformation(now, token);
        }
        catch (Exception error)
        {
            Failed?.Invoke(error);
            return;
        }
        if (result is not null)
            _publish(result);
        if (info is not null)
            Information?.Invoke(info);
    }

    private void DrawFrame(DateTimeOffset now)
    {
        var japan = new byte[_sites.Length];
        Array.Fill(japan, (byte)3);
        var china = new byte[_counties.Length];
        foreach (var entry in _events)
        {
            foreach (var signal in entry.Jma?.Signals ?? [])
            {
                var band = signal.Level(now);
                var code = band switch { 0 => 3, <= 4 => 6 + 2 * band, _ => 11 + band };
                japan[signal.Index] = Math.Max(japan[signal.Index], (byte)code);
            }
            foreach (var signal in entry.Cenc?.Signals ?? [])
            {
                var index = _countyIndices[signal.Site];
                china[index] = Math.Max(china[index], (byte)signal.Level(now));
            }
        }
        if (_japanFrame is null || !japan.AsSpan().SequenceEqual(_japanFrame.Levels))
        {
            _japanFrame = new KyoshinFrame(now, _sites, japan);
            _map.SetKyoshinFrame(_sites.Length == 0 ? null : _japanFrame);
        }
        if (_chinaFrame is null || !ReferenceEquals(_counties, _chinaFrame.Stations) ||
            !china.AsSpan().SequenceEqual(_chinaFrame.Levels))
        {
            _chinaFrame = new KyoshinFrame(now, _counties, china);
            _map.SetMainlandStations(china.Length == 0 ? null : _chinaFrame);
        }
    }

    internal void Clear()
    {
        Tsunamis.Clear();
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
        _events.Clear();
        _pendingReports.Clear();
        _countyIndices.Clear();
        _counties = [];
        _map.SetHiddenSources([]);
        DrawFrame(DateTimeOffset.UtcNow);
    }
}
