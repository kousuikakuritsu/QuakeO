using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

// Owned by the window's UI thread. Workers publish completed observations or
// location estimates only through the tasks polled here, never via posted alerts.
internal sealed class VirtualEarthquakes
{
    private sealed class Scenario(Earthquake source, string japanId, Task<VirtualNetwork>? japan,
        Task<VirtualNetwork>? china, Task<VirtualNetwork>? taiwan)
    {
        internal readonly Earthquake Source = source;
        internal readonly string JapanId = japanId;
        internal Task<VirtualNetwork>? Japan = japan;
        internal Task<VirtualNetwork>? China = china;
        internal Task<VirtualNetwork>? Taiwan = taiwan;
        internal VirtualNetwork? Cwa;
        internal VirtualNetwork? Jma;
        internal VirtualNetwork? Cenc;
    }

    private readonly MapCanvas _map;
    private readonly Action<Earthquake> _publish;
    internal event Action<Exception>? Failed;
    internal event Action<EarthquakeInformation>? Information;
    internal VirtualTsunamis Tsunamis { get; }
    private readonly KyoshinStation[] _sites;
    private readonly KyoshinStation[] _taiwanSites;
    private readonly KyoshinStation[] _displaySites;
    private readonly List<Scenario> _events = [];
    private readonly List<VirtualNetwork> _pendingReports = [];
    // The warning lifetime is independent of wave propagation and late bulletins.
    private readonly Dictionary<string, VirtualNetwork> _mainlandAlerts = [];
    private bool _showMainlandStations;
    private readonly Dictionary<KyoshinStation, int> _countyIndices = [];
    private KyoshinStation[] _counties = [];
    private KyoshinFrame? _shindoFrame;
    private KyoshinFrame? _chinaFrame;
    private CancellationTokenSource? _stop;
    private DateTimeOffset _nextFrame;
    private int _sequence;

    internal VirtualEarthquakes(MapCanvas map, Action<Earthquake> publish, bool showMainlandStations)
    {
        _map = map;
        _publish = publish;
        _showMainlandStations = showMainlandStations;
        Tsunamis = new VirtualTsunamis(map.CreateVirtualOcean());
        Tsunamis.FrontsChanged += map.SetHiddenTsunamis;
        Tsunamis.Failed += error => Failed?.Invoke(error);
        _sites = KyoshinMonitor.LoadReference().Where(p => p is [>= -90 and <= 90, >= -180 and <= 180])
            .Select(p => new KyoshinStation(p[0], p[1])).Distinct().ToArray();
        _taiwanSites = map.IntensityLayers.SelectMany(layer => layer.TaiwanSites()).Distinct().ToArray();
        _displaySites = [.. _sites, .. _taiwanSites];
        DrawFrame(DateTimeOffset.UtcNow);
    }

    internal void Add(Earthquake source)
    {
        var id = ++_sequence;
        string EventId(IntensityRegionScale scale) => $"SIM:{scale}:{id}";
        var japanId = EventId(IntensityRegionScale.JapanShindo);
        Tsunamis.Begin(japanId, source);
        var token = (_stop ??= new CancellationTokenSource()).Token;
        Task<VirtualNetwork>? Observe(IntensityRegionScale scale)
        {
            var layer = _map.IntensityLayers.FirstOrDefault(x => x.Scale == scale);
            if (layer is null)
                return null;
            return Task.Run(() =>
            {
                var network = new VirtualNetwork(layer, EventId(scale));
                network.Observe(source, scale == IntensityRegionScale.TaiwanCwa ? _taiwanSites : _sites,
                    token, _map.IsLand);
                return network;
            }, token);
        }
        _events.Add(new Scenario(source, japanId, Observe(IntensityRegionScale.JapanShindo),
            Observe(IntensityRegionScale.ChinaMacroseismic), Observe(IntensityRegionScale.TaiwanCwa)));
        _map.SetHiddenSources(_events.Select(x => x.Source));
    }

    internal void Advance(DateTimeOffset now)
    {
        // A quiet station network may still owe a five-minute bulletin.
        // Do not keep its wave circles or station frame updates alive.
        for (var i = _pendingReports.Count - 1; i >= 0; i--)
        {
            var network = _pendingReports[i];
            Report(network, now);
            if (!network.AwaitingReport)
            {
                Tsunamis.Finish(network.EventId);
                _pendingReports.RemoveAt(i);
            }
        }
        var changed = false;
        for (var i = _events.Count - 1; i >= 0; i--)
        {
            var entry = _events[i];
            Receive(ref entry.Japan, ref entry.Jma);
            Receive(ref entry.China, ref entry.Cenc);
            Receive(ref entry.Taiwan, ref entry.Cwa);
            Report(entry.Cwa, now);
            Report(entry.Jma, now);
            Report(entry.Cenc, now);
            bool Finished(VirtualNetwork? network) => network is null || now >= network.End;
            if (entry.Japan is null && entry.China is null && entry.Taiwan is null &&
                Finished(entry.Jma) && Finished(entry.Cenc) && Finished(entry.Cwa))
            {
                if (entry.Jma is { AwaitingReport: true } japan)
                    _pendingReports.Add(japan);
                else
                    Tsunamis.Finish(entry.JapanId);
                if (entry.Cenc is { AwaitingReport: true } china)
                    _pendingReports.Add(china);
                if (entry.Cwa is { AwaitingReport: true } taiwan)
                    _pendingReports.Add(taiwan);
                _events.RemoveAt(i);
                changed = true;
            }
        }
        // Apply every seismic revision on this tick before publishing a coast snapshot.
        Tsunamis.Advance(now);
        if (_events.Count == 0 && !changed)
            return;
        if (changed)
            _map.SetHiddenSources(_events.Select(x => x.Source));
        if (changed || now >= _nextFrame)
        {
            DrawFrame(now);
            _nextFrame = now.AddMilliseconds(250);
        }
    }

    // A failed calculation at one network must not discard the other network's
    // measurements or cancel unrelated earthquakes.
    private void Receive(ref Task<VirtualNetwork>? pending, ref VirtualNetwork? network)
    {
        if (pending is not { IsCompleted: true } completed)
            return;
        pending = null;
        if (completed.Exception is { } error)
            Failed?.Invoke(error.GetBaseException());
        if (!completed.IsCompletedSuccessfully)
            return;
        network = completed.Result;
        if (network.RequiresEewForTsunamiForecast)
            Tsunamis.RequireEewForForecast(network.EventId);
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
        {
            if (result.Source == EarthquakeSource.Jma)
                Tsunamis.Accept(result);
            _publish(result);
            if (result is { Source: EarthquakeSource.Cenc, EventId: { } id } &&
                _mainlandAlerts.TryAdd(id, network) && _showMainlandStations)
                RebuildMainlandStations(now);
        }
        if (info is not null)
        {
            if (info.Source == EarthquakeSource.Jma && !info.IsJmaFlash &&
                info.CreateIntensityEstimate() is { } measured)
                Tsunamis.Accept(measured, measured: true);
            Information?.Invoke(info);
        }
    }

    private void DrawFrame(DateTimeOffset now)
    {
        // Shared shindo renderer only. The two inversions never share picks.
        var levels = new byte[_displaySites.Length];
        void Merge(VirtualNetwork? network, int offset)
        {
            if (network is null)
                return;
            foreach (var signal in network.Signals)
            {
                var band = signal.Level(now);
                var code = band switch { 0 => KyoshinFrame.SimulatedQuiet, <= 4 => 6 + 2 * band, _ => 11 + band };
                var index = offset + signal.Index;
                levels[index] = Math.Max(levels[index], (byte)code);
            }
        }
        foreach (var entry in _events)
        {
            Merge(entry.Jma, 0);
            Merge(entry.Cwa, _sites.Length);
        }
        if (_shindoFrame is null || !levels.AsSpan().SequenceEqual(_shindoFrame.Levels))
        {
            _shindoFrame = new KyoshinFrame(now, _displaySites, levels);
            _map.SetKyoshinFrame(_displaySites.Length == 0 ? null : _shindoFrame);
        }
        if (_counties.Length > 0)
            DrawMainlandStations(now);
    }

    internal void SetMainlandStationsVisible(bool visible)
    {
        _showMainlandStations = visible;
        RebuildMainlandStations(_map.EventClock.GetUtcNow());
    }

    internal void EndAlert(Earthquake alert)
    {
        if (alert.EventId is not { } id || !_mainlandAlerts.Remove(id, out var network))
            return;
        network.EndMainlandAlert();
        if (_showMainlandStations)
            RebuildMainlandStations(_map.EventClock.GetUtcNow());
    }

    private void RebuildMainlandStations(DateTimeOffset now)
    {
        _countyIndices.Clear();
        if (!_showMainlandStations || _mainlandAlerts.Count == 0)
        {
            _counties = [];
            _chinaFrame = null;
            _map.SetMainlandStations(null);
            return;
        }

        foreach (var network in _mainlandAlerts.Values)
            foreach (var signal in network.Signals)
                _countyIndices.TryAdd(signal.Site, _countyIndices.Count);
        _counties = _countyIndices.Keys.ToArray();
        DrawMainlandStations(now);
    }

    private void DrawMainlandStations(DateTimeOffset now)
    {
        var china = new byte[_counties.Length];
        foreach (var network in _mainlandAlerts.Values)
            foreach (var signal in network.Signals)
            {
                var index = _countyIndices[signal.Site];
                china[index] = Math.Max(china[index], (byte)signal.Level(now));
            }
        if (_chinaFrame is null || !ReferenceEquals(_counties, _chinaFrame.Stations) ||
            !china.AsSpan().SequenceEqual(_chinaFrame.Levels))
        {
            _chinaFrame = new KyoshinFrame(now, _counties, china);
            _map.SetMainlandStations(_chinaFrame);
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
        _mainlandAlerts.Clear();
        RebuildMainlandStations(_map.EventClock.GetUtcNow());
        _map.SetHiddenSources([]);
        DrawFrame(DateTimeOffset.UtcNow);
    }
}
