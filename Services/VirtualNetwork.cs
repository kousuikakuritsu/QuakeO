using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Services;

// One observation stream and report sequence per earthquake and per agency.
internal sealed class VirtualNetwork(IntensityRegionLayer layer, string eventId)
{
    internal readonly record struct Signal(KyoshinStation Site, int Index, int Peak, DateTimeOffset P,
        DateTimeOffset S, double LogPgv, string? AreaCode, VirtualMotion Motion, double BandsPerDecade)
    {
        internal double Duration => Motion.Rise + 5 * Motion.Tail;
        private double PAmplitude(DateTimeOffset now) =>
            Motion.PAmplitude((now - P).TotalSeconds / Math.Max(1e-6, (S - P).TotalSeconds));

        // Logarithmic band spacing anchored to the station's existing peak.
        private long Crossing(int band) => Motion.Crossing(Math.Pow(10, (band - Peak) / BandsPerDecade));
        internal DateTimeOffset Reached(int band) => S.AddTicks(Crossing(band));

        internal int Observed(DateTimeOffset now)
        {
            if (now < S || Peak == 0)
                return 0;
            var ticks = (now - S).Ticks;
            if (ticks >= Motion.Crossing(1))
                return Peak;
            var level = Math.Clamp((int)(Peak + BandsPerDecade * Math.Log10(Motion.Running((now - S).TotalSeconds))), 0, Peak - 1);
            // Keep the queue's tick-rounded crossing and the sampled level identical.
            if (level > 0 && ticks < Crossing(level))
                return level - 1;
            return ticks >= Crossing(level + 1) ? level + 1 : level;
        }

        internal VirtualPick Read(DateTimeOffset now)
        {
            var age = (now - S).TotalSeconds;
            var p = Math.Round(LogPgv + Math.Log10(age < 0 ? PAmplitude(now) : Motion.PShare), 2);
            if (age < 0)
                return new VirtualPick(Site, P, null, p, (now - P).TotalSeconds);
            return new VirtualPick(Site, P, S, Math.Round(LogPgv + Math.Log10(Motion.Running(age)), 2), age, p);
        }

        internal bool HasSettled(DateTimeOffset now)
        {
            var age = (now - S).TotalSeconds;
            return age >= 2 && Motion.Running(age) == Motion.Running(age - 2);
        }

        internal int Level(DateTimeOffset now)
        {
            if (now <= P || Peak == 0)
                return 0;
            var age = (now - S).TotalSeconds;
            if (age < 0)
                return Math.Max(0, (int)(Peak + BandsPerDecade * Math.Log10(PAmplitude(now))));
            if (age <= Motion.Rise)
                return Observed(now);
            if (age >= Duration)
                return 0;
            return Math.Max(0, (int)Math.Round(Peak + BandsPerDecade * Math.Log10(Motion.Decay(age))));
        }
    }

    private readonly bool _japan = layer.Scale == IntensityRegionScale.JapanShindo;
    private readonly bool _taiwan = layer.Scale == IntensityRegionScale.TaiwanCwa;
    private const double DistantSeaKm = 200;
    private const int MainlandThreshold = 5;
    private const int JapanOffshoreThreshold = 4;
    private bool _distantSea;
    // Seconds from first eligibility. All three agencies revise rapidly as picks
    // arrive, then JMA continues at a slower cadence until its separate final.
    private static readonly int[] EarlyUpdates = [0, 2, 4, 6, 8, 10, 15, 20, 25, 30];
    private static readonly int[] JmaUpdates = [.. EarlyUpdates, 40, 50, 60, 75, 90, 105, 120, 135, 150, 165];
    private const int JmaFinalDelaySeconds = 180;
    internal string EventId => eventId;
    internal Signal[] Signals { get; private set; } = [];
    internal DateTimeOffset End { get; private set; }
    private int _next;
    private int _serial;
    private bool _warning;
    private bool _complete;
    private DateTimeOffset _ready;
    private DateTimeOffset _thirdS;
    private DateTimeOffset _nextFollowUp;
    private Task<Earthquake?>? _solution;
    private Earthquake? _last;
    private VirtualBulletins? _bulletins;
    // With fewer than three domestic picks JMA cannot locate an event at all.
    internal bool RequiresEewForTsunamiForecast => _japan && (_distantSea || Signals.Length < 3);

    // Forward model. The input source is discarded before the first inverse solution.
    internal void Observe(Earthquake source, KyoshinStation[] sites, CancellationToken token,
        Func<double, double, bool>? isLand = null)
    {
        End = source.OriginTimeUtc.AddSeconds(180);
        var s = WaveTravel.For(source, false);
        var surface = s.Arrival(0);
        // F9 accepts any finite depth. Don't schedule signals outside the
        // simulation clock's date range, including their reporting window.
        var lastArrival = (DateTimeOffset.MaxValue - source.OriginTimeUtc).TotalSeconds - 1200;
        if (surface >= lastArrival)
            return;
        // A deep source may still be underground after the quiet-network timeout.
        if (surface > 120)
            End = source.OriginTimeUtc.AddSeconds(surface + 60);
        if (source.Magnitude <= 0)
            return;
        var attenuation = layer.PrepareAttenuation(source, virtualSource: true);
        var p = WaveTravel.For(source, true);
        var signals = new List<Signal>();
        // Deterministic for each exercise. Nearby paths share part of their
        // timing and amplitude bias, so a dense cluster cannot average it away.
        var seed = 17;
        foreach (var c in eventId)
            seed = unchecked(seed * 31 + c);
        var random = new Random(seed);
        double Scatter() => 2 * random.NextDouble() - 1;
        var phase = Scatter() * Math.PI;
        var sourceBias = Scatter() * 0.15;
        var east = Math.Cos(phase) * Math.Cos(source.Latitude * Math.PI / 180);
        var north = Math.Sin(phase);
        var phaseBias = Scatter() * 0.4;
        // Separate stream keeps travel-time errors stable when changing the envelope.
        var waveformRandom = new Random(seed ^ 0x7314);

        void Add(KyoshinStation site, int index, string? code)
        {
            var km = MapCanvas.DistanceKm(source.Latitude, source.Longitude, site.Latitude, site.Longitude);
            var region = _japan || _taiwan ? layer.StationRegion(site, out code) : -1;
            // County eligibility uses the nearest part of the county. The actual
            // instrument samples its own location, which can be much farther away.
            var band = layer.EstimateIntensityBand(attenuation, km, region, atPoint: true);
            if ((_japan || _taiwan) && band == 0)
                return;
            // Local response, path delay and phase picking are imperfect.
            // Only delay triggers, never observe a phase before it arrives.
            var path = Math.Sin(site.Latitude * 1.9 + site.Longitude * 1.3 + phase);
            // A coherent arrival-time gradient across the network survives
            // averaging. It shifts the inferred source without changing the
            // hidden source or randomly moving a station between revisions.
            var along = 111.2 * (east * Math.IEEERemainder(site.Longitude - source.Longitude, 360) +
                                 north * (site.Latitude - source.Latitude));
            var direction = Math.Clamp(along / Math.Max(15, km), -1, 1);
            var delay = 1.15 + 0.85 * direction + 0.30 * path;
            var pTime = p.Arrival(km) + delay + 0.45 * (1 + Scatter());
            var sTime = s.Arrival(km) + 1.65 * delay + 0.40 + phaseBias + 0.60 * (1 + Scatter());
            if (sTime >= lastArrival)
                return;
            var logPgv = attenuation.LogPgv(km) + sourceBias + 0.14 * path + 0.25 * Scatter();
            DateTimeOffset Sample(double t) => source.OriginTimeUtc.AddSeconds(Math.Ceiling(t * 5) / 5);
            var range = Math.Sqrt(km * km + source.DepthKm * source.DepthKm);
            var motion = VirtualMotion.Create(source.Magnitude, range, waveformRandom, layer.Scale);
            var spacing = _japan || _taiwan ? 1.9 + 0.25 * Math.Max(0, band - 4) : 3;
            signals.Add(new Signal(site, index, band, Sample(pTime), Sample(Math.Max(pTime, sTime)),
                logPgv, code, motion, spacing));
        }
        if (_japan || _taiwan)
        {
            for (var i = 0; i < sites.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                Add(sites[i], i, null);
            }
            _distantSea = signals.Count > 0 && isLand?.Invoke(source.Latitude, source.Longitude) != true &&
                           layer.IsDistantFromRegions(source, DistantSeaKm, token);
        }
        else
        {
            var nearest = double.PositiveInfinity;
            foreach (var (site, code, km, _) in layer.MainlandSites(source, token, attenuation))
            {
                Add(site, signals.Count, code);
                nearest = Math.Min(nearest, km);
            }
            // Exercise eligibility only. A noisy offshore P-only solution may
            // otherwise invent strong mainland shaking. Keep all stations and
            // post-event bulletins, and never pass the input source to Locate.
            _distantSea = signals.Count > 0 && nearest >= DistantSeaKm &&
                           isLand?.Invoke(source.Latitude, source.Longitude) != true;
        }
        // Offshore inversions need a corroborating local footprint. A single
        // outlying estimate must not trigger an exercise for the whole network.
        if (_distantSea)
        {
            var threshold = _japan ? JapanOffshoreThreshold : MainlandThreshold;
            _complete = _taiwan || !signals.Any(s => s.Peak >= threshold) ||
                        signals.Count(s => s.Peak >= threshold - 1) < 3;
        }
        Signals = signals.OrderBy(x => x.P).ToArray();
        foreach (var signal in Signals)
        {
            var quiet = signal.Peak == 0 ? 0 :
                signal.Motion.QuietAt(Math.Pow(10, (0.5 - signal.Peak) / signal.BandsPerDecade));
            var until = signal.S.AddSeconds(Math.Max(60, quiet));
            if (until > End)
                End = until;
        }
        if (Signals.Length > 0 && !(_taiwan && _distantSea))
            _bulletins = new VirtualBulletins(layer, eventId, Signals, source.OriginTimeUtc);
        if (Signals.Length >= 3)
        {
            _thirdS = Signals.Select(x => x.S).Order().ElementAt(2);
            _ready = Signals.Length >= 4 && Signals[3].P < _thirdS ? Signals[3].P : _thirdS;
        }
    }

    internal EarthquakeInformation? AdvanceInformation(DateTimeOffset now, CancellationToken token) =>
        _bulletins?.Advance(now, _last, token);

    internal bool AwaitingFinal => _japan && _last is { IsFinal: false } && (!_complete || _solution is not null);
    internal bool AwaitingReport => AwaitingFinal || _bulletins?.AwaitingReport == true;

    internal void EndMainlandAlert()
    {
        // The bulletin owns the observations it still needs for the automatic report.
        _complete = true;
        Signals = [];
    }

    // Use precisely the same S readings to assess stability as to infer
    // magnitude. Sample before evaluating envelopes, even after fast-forward.
    internal static VirtualPick[] ReadPicks(Signal[] signals, DateTimeOffset now, out bool settled)
    {
        var count = 0;
        while (count < signals.Length && signals[count].P <= now)
            count++;
        var picks = new VirtualPick[Math.Min(48, count)];
        var arrived = 0;
        var stable = 0;
        for (var i = 0; i < picks.Length; i++)
        {
            var index = count <= 48 || i < 12 ? i : 11 + (i - 11) * (count - 12) / 36;
            ref readonly var signal = ref signals[index];
            picks[i] = signal.Read(now);
            if (signal.S > now)
                continue;
            arrived++;
            if (signal.HasSettled(now))
                stable++;
        }
        settled = stable >= 3 && stable * 2 > arrived;
        return picks;
    }

    internal Earthquake? Advance(DateTimeOffset now, CancellationToken token)
    {
        if (_solution is { IsCompleted: true } done)
        {
            _solution = null;
            var located = done.GetAwaiter().GetResult();
            located ??= _japan && _complete ? _last : null;
            // A solution already running at expiry must not recreate the alert.
            if (located is null || Signals.Length == 0)
                return null;
            var peak = layer.SimulatedPeak(located);
            // Only the current inferred maximum qualifies a distant JMA EEW.
            // Keep listening after a weak solution so a later revision can qualify.
            if (_distantSea && _japan && peak < JapanOffshoreThreshold)
                return null;
            if (_distantSea && !_japan)
            {
                // A weak inversion must not erase already observed shaking.
                foreach (var station in Signals)
                    if (station.S <= now)
                        peak = Math.Max(peak, station.Observed(now));
                if (peak < MainlandThreshold)
                    return null;
            }
            // Exercise threshold applies only to first issuance. Keep revisions
            // even when the estimated magnitude or intensity subsequently drops.
            if (_taiwan && _last is null && !CwaAlert.IsWarning(located.Magnitude, peak))
                return null;
            _warning |= !_japan || peak >= 5;
            var final = _japan && _complete;
            _last = located with
            {
                EventId = eventId,
                Serial = ++_serial,
                PublishedAtUtc = now,
                EstimatedMaximumIntensity = _japan || _taiwan ? Shindo.Parse(Shindo.Labels[peak]) : peak,
                IsWarning = _warning,
                IsFinal = final,
                Status = final ? Strings.SimulationFinal : _warning ? Strings.SimulationAlert : Strings.SimulationForecast
            };
            return _last;
        }
        if (_solution is not null || Signals.Length < 3 || _complete)
            return null;
        // All networks already waited for enough picks. Use the same processing
        // delay from that point, independent of travel time to the stations.
        var elapsed = (now - _ready).TotalSeconds - 0.5;
        var updates = _japan ? JmaUpdates : EarlyUpdates;
        // All simulated triggers have an S arrival. At great depths it can
        // follow P by several minutes, so don't close the inversion on P alone.
        var canFinish = now >= _thirdS && (!_japan || elapsed >= JmaFinalDelaySeconds);
        if (_next < updates.Length ? elapsed < updates[_next] : !canFinish)
            return null;
        // When starting part way through a simulation, don't play a backlog of old reports.
        while (_next < updates.Length && elapsed >= updates[_next])
            _next++;
        if (now < _nextFollowUp)
            return null;
        _complete = _next == updates.Length && canFinish;
        var picks = ReadPicks(Signals, now, out var settled);
        // A long rupture can outlast the regular 30 s revision sequence.
        if (_complete && !_japan && !settled)
        {
            _complete = false;
            _nextFollowUp = now.AddSeconds(10);
        }
        var previous = _last;
        _solution = Task.Run(() => VirtualLocator.Locate(picks, layer, previous, token), token);
        return null;
    }
}
