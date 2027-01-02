using Avalonia;
using Avalonia.Media;
using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Maps;

public enum IntensityRegionScale
{
    JapanShindo,
    ChinaMacroseismic,
    TaiwanCwa
}

public sealed partial class IntensityRegionLayer
{
    private const double EarthRadiusMeters = 6378137;
    private const double EarthRadiusKm = 6371.0088;
    private const double HalfWorld = VectorTileCache.HalfWorld;
    private const double WorldWidth = VectorTileCache.WorldWidth;
    private const double RenderGridCellMeters = 500_000;
    private const double FiniteSourceMagnitudeThreshold = 8.2;
    private const double InterfaceRuptureAreaIntercept = -3.476;
    private const double InterfaceRuptureAreaMagnitudeSlope = 0.952;
    private const int MaximumCachedEpicenters = 8;
    private const int CityStroke = -1;

    private AppSettings _settings;
    private readonly ProjectedRegion[] _regions;
    private readonly SolidColorBrush[] _intensityBrushes;
    private readonly IntensityRegionScale _scale;
    private readonly int _maximumBand;
    private readonly Dictionary<EpicenterKey, EpicenterDistances> _distanceCache = [];
    private readonly Queue<EpicenterKey> _distanceOrder = new();
    private readonly Queue<EventForecast> _recentForecasts = new();
    private EventForecast[] _activeForecasts = [];
    private byte[] _mergedBands;
    private byte[] _nextBands;
    private bool _showingObservations;
    private RenderBand[] _renderBands = [];
    private readonly Dictionary<RenderBandKey, RenderBand> _previousFills = [];
    private readonly Dictionary<RenderBandKey, int> _groupIndices = [];
    private readonly List<List<ProjectedPolygon>> _groupBuffers = [];
    private readonly RenderBand[] _outlines;
    private readonly Dictionary<int, RenderBand[]> _cityOutlines = [];
    private readonly Pen _cityHalo = new(new SolidColorBrush(Color.FromArgb(185, 12, 23, 34)), 1, lineJoin: PenLineJoin.Round);
    private readonly Pen _cityPen = new(new SolidColorBrush(Color.FromArgb(205, 226, 238, 247)), 1, lineJoin: PenLineJoin.Round);
    private readonly Pen _outlineHalo = new(new SolidColorBrush(Color.FromArgb(205, 12, 23, 34)), 1, lineJoin: PenLineJoin.Round);
    private readonly Pen _outlinePen = new(new SolidColorBrush(Color.FromArgb(235, 245, 250, 255)), 1, lineJoin: PenLineJoin.Round);

    public IntensityRegionLayer(
        IReadOnlyList<SeismicRegion> regions,
        AppSettings settings,
        IntensityRegionScale scale = IntensityRegionScale.JapanShindo,
        IEnumerable<MapFeature>? boundaries = null)
    {
        _settings = settings;
        _scale = scale;
        _maximumBand = scale == IntensityRegionScale.ChinaMacroseismic ? 12 : 9;
        _intensityBrushes = Enumerable.Range(1, _maximumBand)
            .Select(band => new SolidColorBrush(GetOverlayColor(band)))
            .ToArray();
        _regions = regions
            .Select(ProjectRegion)
            .Where(region => region is not null)
            .Cast<ProjectedRegion>()
            .ToArray();
        _mergedBands = new byte[_regions.Length];
        _nextBands = new byte[_regions.Length];
        // Band zero is a stroke-only pass. Cache its paths across forecast changes.
        var outlines = boundaries?.Select(feature => new ProjectedPolygon(ProjectRings(feature.Rings)))
            ?? (scale == IntensityRegionScale.TaiwanCwa ? _regions.SelectMany(r => r.Polygons) : []);
        _outlines = GroupPolygons(outlines.Select(p => new PolygonForecast(0, p)));
        if (scale == IntensityRegionScale.ChinaMacroseismic)
        {
            foreach (var province in regions.Where(r => r.CityEdges.Count > 0).GroupBy(r => ProvinceOf(r.Code)))
            {
                _cityOutlines[province.Key] = GroupPolygons(province.SelectMany(r => r.CityEdges)
                    .Select(arc => new PolygonForecast(CityStroke, new ProjectedPolygon([ProjectRing(arc)]))));
            }
        }
        ForecastSummary = GetLoadedSummary();
    }

    public string ForecastSummary { get; private set; }
    internal void ApplySettings(AppSettings settings, bool recalibrate)
    {
        var formatChanged = _settings.RomanIntensity != settings.RomanIntensity;
        _settings = settings;
        if (formatChanged && _scale == IntensityRegionScale.ChinaMacroseismic && !_showingObservations && BandCount > 0)
            ForecastSummary = BuildSummary();
        for (var i = 0; i < _intensityBrushes.Length; i++)
            _intensityBrushes[i].Color = GetOverlayColor(i + 1);
        if (!recalibrate)
            return;
        // Distances and projected geometry are independent of the attenuation model.
        _activeForecasts = [];
        _recentForecasts.Clear();
    }

    internal object RenderIdentity => _renderBands;
    internal int BandCount => _renderBands.Length;
    internal IntensityRegionScale Scale => _scale;
    internal (double NearestKm, int Band) GetEventPeak(int index) => _activeForecasts[index].Peak;
    internal LandFocus GetLandFocus(Earthquake quake) => GetForecast(quake).Land;
    internal ReadOnlySpan<byte> MergedBands => _mergedBands;

    internal (double Latitude, double Longitude, double Zoom, string Areas)? GetFlashFocus(Size viewport)
    {
        if (!_showingObservations || _scale != IntensityRegionScale.JapanShindo || _renderBands.Length == 0)
            return null;

        // Use only reported polygons. Prefecture outlines extend far beyond the observations.
        Rect? extent = null;
        foreach (var band in _renderBands)
        {
            if (band.Key.Band <= 0)
                continue;
            var box = new Rect(band.MinX, band.MinY, band.MaxX - band.MinX, band.MaxY - band.MinY);
            extent = extent?.Union(box) ?? box;
        }
        if (extent is not { } bounds)
            return null;

        var max = _mergedBands.Max();
        var names = _regions.Where((_, i) => _mergedBands[i] == max).Select(r => r.Name).ToArray();
        var areas = names.Length <= 2 ? string.Join(Strings.RegionSeparator, names) : string.Format(Strings.OtherRegions, names[0], names.Length - 1);
        var aspect = viewport.Width > 0 && viewport.Height > 0 ? viewport.Height / viewport.Width : 9d / 16;
        var zoom = Math.Min(90, WorldWidth * Math.Min(0.55 / Math.Max(1, bounds.Width),
            0.58 * aspect / Math.Max(1, bounds.Height)));
        var latitude = Math.Atan(Math.Sinh(bounds.Center.Y / EarthRadiusMeters)) * 180 / Math.PI;
        var longitude = bounds.Center.X * 360 / WorldWidth;
        return (latitude, longitude, zoom, areas);
    }

    // Resolve the configured point once. Polygon bounds skip the great majority
    // of rings, and the existing distance test handles holes and islands.
    internal int FindContainingRegion(double latitude, double longitude)
    {
        var x = longitude * Math.PI / 180 * EarthRadiusMeters;
        var y = HalfWorld - MapCanvas.GetWorldPixelY(latitude, WorldWidth);
        var scale = Math.Max(0.01, Math.Cos(latitude * Math.PI / 180));
        for (var i = 0; i < _regions.Length; i++)
        {
            foreach (var polygon in _regions[i].Polygons)
            {
                var localX = polygon.NearestWorldX(x);
                if (localX < polygon.MinX || localX > polygon.MaxX || y < polygon.MinY || y > polygon.MaxY)
                    continue;
                if (GetDistanceToRegionKm(latitude, x, scale, _regions[i]) == 0)
                    return i;
                break;
            }
        }
        return -1;
    }

    internal int EstimateAtPoint(Earthquake quake, double distanceKm, int regionIndex)
    {
        if (!IsEstimable(quake))
            return 0;
        var source = PrepareAttenuation(quake);
        // The China map's minimum visible band should not suppress a local notification.
        return EstimateIntensityBand(source, distanceKm, regionIndex, atPoint: true);
    }

    public double? GetMaximumAffectedRegionDistanceKm(Earthquake earthquake)
        => _regions.Length == 0 ? null : GetForecast(earthquake).MaximumDistanceKm;

    private EventForecast GetForecast(Earthquake earthquake)
    {
        var key = new EarthquakeEstimateKey(earthquake.Latitude, earthquake.Longitude,
            earthquake.Magnitude, earthquake.DepthKm, earthquake.IsVirtualReport);
        // Active events remain reusable even when more than eight epicenters are live.
        foreach (var entry in _activeForecasts)
            if (entry.Key == key)
                return entry;
        foreach (var entry in _recentForecasts)
            if (entry.Key == key)
                return entry;

        if (!IsEstimable(earthquake))
            return new EventForecast(key, [], (double.PositiveInfinity, 0), 0);

        var distances = GetDistances(earthquake);
        var source = PrepareAttenuation(earthquake);
        var bands = new byte[_regions.Length];
        var peak = 0;
        var nearest = double.PositiveInfinity;
        var maximum = 0d;
        var land = new LandFocus();
        var origin = new Point(earthquake.Longitude / 360 * WorldWidth,
            HalfWorld - MapCanvas.GetWorldPixelY(earthquake.Latitude, WorldWidth));
        var groundScale = Math.Cos(earthquake.Latitude * Math.PI / 180);
        for (var i = 0; i < bands.Length; i++)
        {
            var distance = distances.Nearest[i];
            nearest = Math.Min(nearest, distance);
            var band = EstimateIntensityBand(source, distance, i);
            if (band == 0)
                continue;
            bands[i] = (byte)band;
            peak = Math.Max(peak, band);
            maximum = Math.Max(maximum, distances.FarthestKm(i, _regions[i]));
            // Approximate the shared legend ranks so a Chinese county and a Japanese
            // or Taiwanese region of comparable shaking have comparable weights.
            var rank = _scale == IntensityRegionScale.ChinaMacroseismic
                ? Math.Max(1, band - 2) : band;
            foreach (var polygon in _regions[i].Polygons)
                land.Add(polygon.Center - origin, polygon.Area, rank, groundScale);
        }

        var result = new EventForecast(key, bands, (nearest, peak), maximum, land);
        if (_recentForecasts.Count == MaximumCachedEpicenters)
            _recentForecasts.Dequeue();
        _recentForecasts.Enqueue(result);
        return result;
    }

    public void SetEarthquake(Earthquake earthquake)
        => SetEarthquakes([earthquake]);

    public void SetEarthquakes(IReadOnlyList<Earthquake> earthquakes,
        IReadOnlyDictionary<string, byte>? observations = null, Earthquake? bulletinEstimate = null)
    {
        var hadEvents = _activeForecasts.Length > 0;
        var next = earthquakes.Count == 0 ? Array.Empty<EventForecast>() : new EventForecast[earthquakes.Count];
        Array.Clear(_nextBands);
        for (var i = 0; i < next.Length; i++)
        {
            var forecast = next[i] = GetForecast(earthquakes[i]);
            if (observations is null && bulletinEstimate is null && forecast.Peak.Band > 0)
                System.Numerics.Tensors.TensorPrimitives.Max<byte>(forecast.Bands, _nextBands, _nextBands);
        }

        // Keep event peaks current for EEW cards, but never fill unreported
        // observation areas from an active forecast.
        if (observations is not null)
        {
            for (var i = 0; i < _regions.Length; i++)
                _nextBands[i] = observations.GetValueOrDefault(_regions[i].Code);
        }
        else if (bulletinEstimate is not null)
        {
            // Keep the EEW peak indices intact while the bulletin owns the map.
            GetForecast(bulletinEstimate).Bands.AsSpan().CopyTo(_nextBands);
        }

        // A reorder or a weaker event may change card peaks without changing any map pixel.
        _activeForecasts = next;
        var changed = !_mergedBands.AsSpan().SequenceEqual(_nextBands);
        if (changed)
        {
            _previousFills.Clear();
            foreach (var band in _renderBands)
                if (band.Key.Band > 0)
                    _previousFills.Add(band.Key, band);
            var fills = GroupPolygons(EnumerateFills(_nextBands));
            _previousFills.Clear();
            var bands = new List<RenderBand>(fills);
            if (_cityOutlines.Count > 0 && fills.Length > 0)
            {
                // Use the union of visible forecasts. Bounding boxes would also
                // light up neighboring provinces that have no shaded counties.
                Span<bool> affected = stackalloc bool[100];
                affected.Clear();
                for (var i = 0; i < _nextBands.Length; i++)
                    if (_nextBands[i] > 0)
                        affected[_regions[i].Province] = true;
                foreach (var (province, edges) in _cityOutlines)
                    if (affected[province])
                        bands.AddRange(edges);
            }
            foreach (var edge in _outlines)
            {
                foreach (var fill in fills)
                {
                    if (edge.MinX > fill.MaxX || edge.MaxX < fill.MinX ||
                        edge.MinY > fill.MaxY || edge.MaxY < fill.MinY)
                        continue;
                    bands.Add(edge);
                    break;
                }
            }
            // Publish a complete render pass only after fills and outlines are ready.
            _renderBands = bands.ToArray();
            (_mergedBands, _nextBands) = (_nextBands, _mergedBands);
        }
        if (observations is not null)
            ForecastSummary = observations.Count == 0 ? GetLoadedSummary() :
                string.Format(_scale switch
                {
                    IntensityRegionScale.ChinaMacroseismic => Strings.ObservedChina,
                    IntensityRegionScale.TaiwanCwa => Strings.ObservedTaiwan,
                    _ => Strings.ObservedJapan
                }, _mergedBands.Count(b => b > 0));
        else if (changed || hadEvents != (next.Length > 0) || _showingObservations)
            ForecastSummary = next.Length == 0 && bulletinEstimate is null ? GetLoadedSummary() : BuildSummary();
        _showingObservations = observations is not null;
    }

    private IEnumerable<PolygonForecast> EnumerateFills(byte[] bands)
    {
        for (var i = 0; i < bands.Length; i++)
            if (bands[i] > 0)
                foreach (var polygon in _regions[i].Polygons)
                    yield return new PolygonForecast(bands[i], polygon);
    }

    private string BuildSummary()
    {
        var count = 0;
        var maximumBand = 0;
        foreach (var band in _mergedBands)
        {
            if (band == 0)
                continue;
            count++;
            maximumBand = Math.Max(maximumBand, band);
        }
        var peak = maximumBand == 0 && _scale == IntensityRegionScale.ChinaMacroseismic
            ? Strings.BelowThreshold
            : string.Format(Strings.PeakBand, GetBandLabel(maximumBand, _scale));
        if (_scale == IntensityRegionScale.TaiwanCwa && maximumBand > 0)
        {
            var names = _regions.Where((_, i) => _mergedBands[i] == maximumBand).Select(r => r.Name).ToArray();
            peak += names.Length <= 3
                ? $"（{string.Join("、", names)}）"
                : string.Format(Strings.OtherCounties, names[0], names.Length);
        }
        return string.Format(Strings.ForecastSummary, GetForecastLabel(_scale), count, _regions.Length, peak);
    }

    private RenderBand[] GroupPolygons(IEnumerable<PolygonForecast> forecasts)
    {
        // Assign indices in first-seen order to preserve the original drawing order.
        _groupIndices.Clear();
        foreach (var (band, polygon) in forecasts)
        {
            var key = new RenderBandKey(band, polygon.CellX, polygon.CellY);
            if (!_groupIndices.TryGetValue(key, out var index))
            {
                index = _groupIndices.Count;
                _groupIndices.Add(key, index);
                if (index == _groupBuffers.Count)
                    _groupBuffers.Add([]);
            }
            _groupBuffers[index].Add(polygon);
        }

        var result = new RenderBand[_groupIndices.Count];
        foreach (var (key, index) in _groupIndices)
        {
            var polygons = _groupBuffers[index];
            // Never mutate geometry that a current frame or pending snapshot may use.
            // Identical cell and level alone do not guarantee identical polygon coverage.
            if (_previousFills.TryGetValue(key, out var previous) &&
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(polygons).SequenceEqual(previous.Polygons))
            {
                result[index] = previous;
            }
            else
            {
                var minX = double.PositiveInfinity;
                var maxX = double.NegativeInfinity;
                var minY = double.PositiveInfinity;
                var maxY = double.NegativeInfinity;
                foreach (var polygon in polygons)
                {
                    minX = Math.Min(minX, polygon.MinX);
                    maxX = Math.Max(maxX, polygon.MaxX);
                    minY = Math.Min(minY, polygon.MinY);
                    maxY = Math.Max(maxY, polygon.MaxY);
                }
                result[index] = new RenderBand(key, polygons.ToArray(), minX, maxX, minY, maxY);
            }
            polygons.Clear();
        }
        return result;
    }

    public void Render(
        DrawingContext context,
        Size bounds,
        int zoom,
        double tileScale,
        double centerWorldX,
        double centerWorldY,
        int? bandIndex = null,
        double? previewDensity = null)
    {
        if (_renderBands.Length == 0)
        {
            return;
        }

        var worldPixelSize = (double)VectorTileCache.TileSize * (1 << zoom);
        var pixelsPerMeter = worldPixelSize / WorldWidth * tileScale;
        var centerX = centerWorldX / worldPixelSize * WorldWidth - HalfWorld;
        var centerY = HalfWorld - centerWorldY / worldPixelSize * WorldWidth;
        var bands = bandIndex.HasValue ? _renderBands.AsSpan(bandIndex.Value, 1) : _renderBands.AsSpan();
        foreach (var band in bands)
        {
            if (!TryGetVisibleWorldOffset(
                band.MinX,
                band.MaxX,
                band.MinY,
                band.MaxY,
                bounds,
                pixelsPerMeter,
                centerX,
                centerY,
                out var worldOffsetX))
            {
                continue;
            }

            using (context.PushTransform(new Matrix(
                pixelsPerMeter,
                0,
                0,
                -pixelsPerMeter,
                bounds.Width / 2 + (worldOffsetX - centerX) * pixelsPerMeter,
                bounds.Height / 2 + centerY * pixelsPerMeter)))
            {
                if (band.Key.Band == CityStroke)
                {
                    _cityHalo.Thickness = 1.8 / pixelsPerMeter;
                    _cityPen.Thickness = 0.8 / pixelsPerMeter;
                    context.DrawGeometry(null, _cityHalo, band.Geometry);
                    context.DrawGeometry(null, _cityPen, band.Geometry);
                }
                else if (band.Key.Band == 0)
                {
                    // Compensate for the world transform to keep line widths in DIPs.
                    // A one-device-pixel halo uses the fast hairline path for a temporary preview.
                    var halo = previewDensity is { } density ? Math.Min(2.4, 1 / density) : 2.4;
                    _outlineHalo.Thickness = halo / pixelsPerMeter;
                    _outlinePen.Thickness = 1.05 / pixelsPerMeter;
                    context.DrawGeometry(null, _outlineHalo, band.Geometry);
                    context.DrawGeometry(null, _outlinePen, band.Geometry);
                }
                else
                {
                    context.DrawGeometry(_intensityBrushes[band.Key.Band - 1], null, band.Geometry);
                }
            }
        }
    }

    private static bool TryGetVisibleWorldOffset(
        double minX,
        double maxX,
        double minY,
        double maxY,
        Size bounds,
        double pixelsPerMeter,
        double centerX,
        double centerY,
        out double worldOffsetX)
    {
        var polygonCenterX = (minX + maxX) / 2;
        worldOffsetX = Math.Round((centerX - polygonCenterX) / WorldWidth) * WorldWidth;
        var left = bounds.Width / 2 + (minX + worldOffsetX - centerX) * pixelsPerMeter;
        var right = bounds.Width / 2 + (maxX + worldOffsetX - centerX) * pixelsPerMeter;
        var top = bounds.Height / 2 - (maxY - centerY) * pixelsPerMeter;
        var bottom = bounds.Height / 2 - (minY - centerY) * pixelsPerMeter;
        return right >= 0 && left <= bounds.Width && bottom >= 0 && top <= bounds.Height;
    }

    private static StreamGeometry CreateGeometry(IReadOnlyList<ProjectedPolygon> polygons, bool closed)
    {
        // One path per visible band keeps holes and shared boundaries under the same fill rule.
        var geometry = new StreamGeometry();
        using var path = geometry.Open();
        path.SetFillRule(FillRule.EvenOdd);
        foreach (var polygon in polygons)
        {
            foreach (var ring in polygon.Rings)
            {
                var points = ring.Points;
                path.BeginFigure(new Point(points[0].X, points[0].Y), closed);
                for (var index = 1; index < points.Length; index++)
                {
                    path.LineTo(new Point(points[index].X, points[index].Y));
                }

                path.EndFigure(closed);
            }
        }

        return geometry;
    }

    private static ProjectedRegion? ProjectRegion(SeismicRegion region)
    {
        var polygons = region.Polygons
            .Select(polygon => new ProjectedPolygon(ProjectRings(polygon.Rings), measureLand: true))
            .Where(polygon => polygon.Rings.Length > 0)
            .ToArray();
        if (polygons.Length == 0)
        {
            return null;
        }

        return new ProjectedRegion(region.Code, region.Name, polygons);
    }

    private static ProjectedRing[] ProjectRings(
        IReadOnlyList<IReadOnlyList<(double Longitude, double Latitude)>> coordinates)
    {
        var rings = coordinates
            .Select(ProjectRing)
            .Where(ring => ring.Points.Length >= 3)
            .ToArray();
        if (rings.Length < 2)
        {
            return rings;
        }

        var outerCenterX = (rings[0].Points.Min(point => point.X) +
                            rings[0].Points.Max(point => point.X)) / 2;
        for (var index = 1; index < rings.Length; index++)
        {
            var ringCenterX = (rings[index].Points.Min(point => point.X) +
                               rings[index].Points.Max(point => point.X)) / 2;
            var offsetX = Math.Round((outerCenterX - ringCenterX) / WorldWidth) * WorldWidth;
            if (offsetX == 0)
            {
                continue;
            }

            rings[index] = new ProjectedRing(rings[index].Points
                .Select(point => point with { X = point.X + offsetX })
                .ToArray());
        }

        return rings;
    }

    private static ProjectedRing ProjectRing(IReadOnlyList<(double Longitude, double Latitude)> coordinates)
    {
        var points = new ProjectedPoint[coordinates.Count];
        var previousX = double.NaN;
        for (var index = 0; index < coordinates.Count; index++)
        {
            var latitude = Math.Clamp(coordinates[index].Latitude, -85.0511287798066, 85.0511287798066);
            var longitude = coordinates[index].Longitude;
            var latitudeRadians = latitude * Math.PI / 180;
            var longitudeRadians = longitude * Math.PI / 180;
            var x = longitudeRadians * EarthRadiusMeters;
            if (double.IsFinite(previousX))
            {
                while (x - previousX > HalfWorld)
                {
                    x -= WorldWidth;
                }

                while (x - previousX < -HalfWorld)
                {
                    x += WorldWidth;
                }
            }

            var y = EarthRadiusMeters * Math.Log(Math.Tan(Math.PI / 4 + latitude * Math.PI / 360));
            points[index] = new ProjectedPoint(
                x,
                y,
                latitude,
                Math.Sin(latitudeRadians),
                Math.Cos(latitudeRadians),
                Math.Sin(longitudeRadians),
                Math.Cos(longitudeRadians));
            previousX = x;
        }

        return new ProjectedRing(points);
    }

    internal readonly record struct Attenuation(
        double DepthKm, double RadiusCorrectionKm, double SaturationKm, double LogAmplitude,
        IntensityCalibration.JapanSource Japan, IntensityCalibration.ChinaSource China,
        TaiwanIntensity.Source Taiwan = default)
    {
        internal double HypocentralKm(double epicentralKm)
        {
            var horizontal = Math.Max(0, epicentralKm - RadiusCorrectionKm);
            return Math.Sqrt(horizontal * horizontal + DepthKm * DepthKm);
        }

        internal double LogPgv(double epicentralKm) => Taiwan != default
            ? LogAmplitude - TaiwanIntensity.VelocityExponent * Math.Log10(Math.Max(5, HypocentralKm(epicentralKm)))
            : LogPgvAtDistance(HypocentralKm(epicentralKm));

        internal double LogPgvAtDistance(double distance) =>
            LogAmplitude - Math.Log10(distance + SaturationKm) - 0.002 * distance;
    }

    internal Attenuation PrepareAttenuation(Earthquake earthquake, bool virtualSource = false)
    {
        var depthKm = Math.Max(0, earthquake.DepthKm);
        // Virtual station signals and their inverse solution must use the same
        // magnitude range. Keep the input guard for live and replay reports.
        var magnitude = virtualSource || earthquake.IsVirtualReport
            ? earthquake.Magnitude
            : Math.Clamp(earthquake.Magnitude, 0, 10);
        if (_scale == IntensityRegionScale.TaiwanCwa)
        {
            return new Attenuation(depthKm, 0, 0, TaiwanIntensity.LogVelocity(magnitude), default, default,
                TaiwanIntensity.Prepare(magnitude));
        }

        // Apply only the excess radius so crossing Mw 8.2 does not abruptly expand the map.
        var radiusCorrectionKm = magnitude > FiniteSourceMagnitudeThreshold
            ? _settings.IntensityFiniteSourceDistanceFactor *
              (GetEquivalentInterfaceSourceRadiusKm(magnitude) -
               GetEquivalentInterfaceSourceRadiusKm(FiniteSourceMagnitudeThreshold))
            : 0;

        // Si & Midorikawa (1999), approximate PGV in cm/s. Two display safeguards
        // for extrapolation: floor the source term at 3 km for shallow small events
        // and stop increasing the depth bonus beyond 100 km. Neither is a fitted coefficient.
        var saturationKm = Math.Max(3, 0.0028 * Math.Pow(10, 0.5 * magnitude));
        var depthGain = 0.0038 * Math.Min(depthKm, 100);
        var logAmplitude = 0.58 * magnitude + depthGain -
                           1.29 + Math.Log10(_settings.IntensitySiteAmplification);
        if (double.IsPositiveInfinity(saturationKm))
        {
            // Keep log(amplitude / saturation) finite when 10^(M/2) overflows.
            saturationKm = double.MaxValue;
            logAmplitude -= 0.5 * magnitude + Math.Log10(0.0028) - Math.Log10(saturationKm);
        }
        var china = _scale == IntensityRegionScale.ChinaMacroseismic
            ? IntensityCalibration.PrepareChina(magnitude, depthKm,
                logAmplitude - Math.Log10(depthKm + saturationKm) - 0.002 * depthKm,
                logAmplitude - depthGain - Math.Log10(saturationKm), _settings.ChinaIntensityBias)
            : default;
        var japan = _scale == IntensityRegionScale.JapanShindo
            ? IntensityCalibration.PrepareJapan(magnitude, depthKm, earthquake.Latitude, earthquake.Longitude)
            : default;
        return new Attenuation(depthKm, radiusCorrectionKm, saturationKm, logAmplitude, japan, china);
    }

    internal int EstimateIntensityBand(in Attenuation source, double epicentralDistanceKm, int regionIndex,
        bool atPoint = false)
    {
        var distanceKm = source.HypocentralKm(epicentralDistanceKm);
        if (_scale == IntensityRegionScale.TaiwanCwa)
        {
            return TaiwanIntensity.Estimate(source.Taiwan, distanceKm);
        }

        var logPgv = source.LogPgvAtDistance(distanceKm);
        if (!double.IsFinite(logPgv))
        {
            return 0;
        }

        if (_scale == IntensityRegionScale.ChinaMacroseismic)
        {
            return EstimateChinaIntensity(logPgv, source.China, epicentralDistanceKm, atPoint,
                _settings.ChinaIntensityBias, atPoint ? 1 : _settings.ChinaMinimumIntensity);
        }

        var baseline = IntensityCalibration.Shindo(logPgv, source.Japan.Weight);
        var calibrated = IntensityCalibration.CorrectJapan(
            source, regionIndex < 0 ? default : _regions[regionIndex].JapanOffsets, baseline, epicentralDistanceKm, distanceKm, atPoint);
        return EstimateShindoBand(calibrated);
    }

    private static int EstimateShindoBand(double instrumentalIntensity)
    {
        return instrumentalIntensity switch
        {
            < 0.5 => 0,
            < 1.5 => 1,
            < 2.5 => 2,
            < 3.5 => 3,
            < 4.5 => 4,
            < 5.0 => 5,
            < 5.5 => 6,
            < 6.0 => 7,
            < 6.5 => 8,
            _ => 9
        };
    }

    private static int EstimateChinaIntensity(double logPgv, in IntensityCalibration.ChinaSource source,
        double epicentralKm, bool atPoint, double bias, int minimumIntensity)
    {
        // A calibrated PGV proxy, not a measured PGA/PGV intensity.
        var adjustedIntensity = IntensityCalibration.China(logPgv, bias, source, epicentralKm, atPoint);
        if (!double.IsFinite(adjustedIntensity) || adjustedIntensity < minimumIntensity - 0.5)
            return 0;

        return (int)Math.Clamp(Math.Floor(adjustedIntensity + 0.5), minimumIntensity, 12);
    }

    internal static double GetEquivalentInterfaceSourceRadiusKm(double magnitude)
    {
        // Strasser et al. (2010), median rupture-area relation for interface earthquakes.
        var ruptureAreaKm2 = Math.Pow(
            10,
            InterfaceRuptureAreaIntercept + InterfaceRuptureAreaMagnitudeSlope * magnitude);
        return Math.Sqrt(Math.Min(ruptureAreaKm2, double.MaxValue) / Math.PI);
    }

    internal double[] GetEpicenterDistances(Earthquake earthquake) => GetDistances(earthquake).Nearest;

    // The bulletin is for one source, even when the map combines several alerts or shows
    // virtual observations. Snapshot calibration on the UI thread and share only immutable distances.
    internal Task<Dictionary<string, byte>> PredictCountiesAsync(Earthquake earthquake, CancellationToken token)
    {
        if (_scale != IntensityRegionScale.ChinaMacroseismic || !IsEstimable(earthquake))
            return Task.FromResult(new Dictionary<string, byte>());
        var source = PrepareAttenuation(earthquake);
        var bias = _settings.ChinaIntensityBias;
        return Task.Run(() =>
        {
            var distances = GetDistances(earthquake, token).Nearest;
            var bands = new Dictionary<string, byte>();
            for (int i = 0; i < distances.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var km = distances[i];
                var band = EstimateChinaIntensity(source.LogPgv(km), source.China, km, false, bias, 1);
                if (band > 0)
                    bands[_regions[i].Code] = (byte)band;
            }
            return bands;
        }, token);
    }

    private EpicenterDistances GetDistances(Earthquake earthquake, CancellationToken token = default)
    {
        var key = new EpicenterKey(earthquake.Latitude, earthquake.Longitude);
        lock (_distanceCache)
        {
            if (_distanceCache.TryGetValue(key, out var cachedDistances))
                return cachedDistances;
        }

        var epicenterLatitude = earthquake.Latitude * Math.PI / 180;
        var epicenterX = Math.IEEERemainder(earthquake.Longitude, 360) * Math.PI / 180 * EarthRadiusMeters;
        var longitudeScale = Math.Max(0.01, Math.Cos(epicenterLatitude));
        var distances = new double[_regions.Length];
        void Measure(int index)
        {
            token.ThrowIfCancellationRequested();
            distances[index] = GetDistanceToRegionKm(
                earthquake.Latitude,
                epicenterX,
                longitudeScale,
                _regions[index]);
        }

        if (_regions.Length >= 512 && Environment.ProcessorCount > 1)
        {
            // Workers only read projected coordinates. Publish the array after all ranges finish.
            Parallel.For(0, distances.Length, new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount)
            }, Measure);
        }
        else
        {
            for (var index = 0; index < distances.Length; index++)
            {
                Measure(index);
            }
        }

        lock (_distanceCache)
        {
            if (_distanceCache.TryGetValue(key, out var existing))
                return existing;
            if (_distanceCache.Count == MaximumCachedEpicenters)
                _distanceCache.Remove(_distanceOrder.Dequeue());
            _distanceOrder.Enqueue(key);
            var result = new EpicenterDistances(key, distances);
            _distanceCache.Add(key, result);
            return result;
        }
    }

    private sealed class EpicenterDistances(EpicenterKey key, double[] nearest)
    {
        public double[] Nearest { get; } = nearest;
        private readonly double[] _farthest = new double[nearest.Length];
        private readonly (double Sin, double Cos) _lat = Math.SinCos(key.Latitude * Math.PI / 180);
        private readonly (double Sin, double Cos) _lon = Math.SinCos(key.Longitude * Math.PI / 180);

        // Magnitude and depth revisions often cover the same large polygons.
        public double FarthestKm(int i, ProjectedRegion region)
        {
            if (_farthest[i] == 0)
                _farthest[i] = GetMaximumDistanceToRegionKm(region, _lat.Sin, _lat.Cos, _lon.Sin, _lon.Cos);
            return _farthest[i];
        }
    }

    // Apply the same input guard to the affected-distance calculation and the overlay.
    private static bool IsEstimable(Earthquake earthquake)
        => double.IsFinite(earthquake.Magnitude) &&
           earthquake.Magnitude > 0 &&
           double.IsFinite(earthquake.DepthKm) &&
           double.IsFinite(earthquake.Latitude) &&
           double.IsFinite(earthquake.Longitude);

    private static double GetDistanceToRegionKm(
        double epicenterLatitude,
        double epicenterX,
        double longitudeScale,
        ProjectedRegion region)
    {
        var minimumDistanceSquared = double.PositiveInfinity;
        foreach (var polygon in region.Polygons)
        {
            // ProjectRing already unwraps the vertices. Wrap the epicenter once for
            // the entire polygon so an opposite-meridian edge cannot cross the origin.
            var localX = polygon.NearestWorldX(epicenterX);
            var containsOuterRing = false;
            var containsHole = false;
            for (var ringIndex = 0; ringIndex < polygon.Rings.Length; ringIndex++)
            {
                var ring = polygon.Rings[ringIndex];
                var points = ring.Points;
                var containsOrigin = false;
                // A few actual vertices give a cheap upper bound even when the
                // closest edge is near the end of a long coastline.
                if (points.Length >= EdgesPerBlock * 4)
                {
                    for (var i = 0; i < points.Length; i += EdgesPerBlock * 2)
                    {
                        var sample = ToLocalPoint(points[i], epicenterLatitude, localX, longitudeScale);
                        minimumDistanceSquared = Math.Min(minimumDistanceSquared,
                            sample.X * sample.X + sample.Y * sample.Y);
                    }
                }
                for (var start = 0; start < points.Length; start += EdgesPerBlock)
                {
                    // A distant block can still change the odd/even containment
                    // test when the ray from the epicenter crosses it.
                    if (ring.Blocks.Length != 0 && ring.Blocks[start / EdgesPerBlock]
                        .CanSkip(localX, epicenterLatitude, longitudeScale, minimumDistanceSquared))
                        continue;

                    var previous = ToLocalPoint(points[start == 0 ? points.Length - 1 : start - 1],
                        epicenterLatitude, localX, longitudeScale);
                    var end = Math.Min(points.Length, start + EdgesPerBlock);
                    for (var index = start; index < end; index++)
                    {
                        var current = ToLocalPoint(points[index], epicenterLatitude, localX, longitudeScale);
                        if ((previous.Y > 0) != (current.Y > 0) &&
                            0 < (current.X - previous.X) * -previous.Y /
                            (current.Y - previous.Y) + previous.X)
                        {
                            containsOrigin = !containsOrigin;
                        }

                        minimumDistanceSquared = Math.Min(
                            minimumDistanceSquared,
                            DistanceSquaredToSegment(previous, current));
                        previous = current;
                    }
                }

                if (ringIndex == 0)
                {
                    containsOuterRing = containsOrigin;
                }
                else
                {
                    containsHole |= containsOrigin;
                }
            }

            if (containsOuterRing && !containsHole)
            {
                return 0;
            }
        }

        return Math.Sqrt(minimumDistanceSquared) / 1000;
    }

    private static double GetMaximumDistanceToRegionKm(
        ProjectedRegion region,
        double sinEpicenterLatitude,
        double cosEpicenterLatitude,
        double sinEpicenterLongitude,
        double cosEpicenterLongitude)
    {
        var minimumCosine = 1d;
        foreach (var polygon in region.Polygons)
        {
            foreach (var ring in polygon.Rings)
            {
                foreach (var point in ring.Points)
                {
                    var cosLongitudeDelta =
                        point.CosLongitude * cosEpicenterLongitude +
                        point.SinLongitude * sinEpicenterLongitude;
                    var cosine =
                        sinEpicenterLatitude * point.SinLatitude +
                        cosEpicenterLatitude * point.CosLatitude * cosLongitudeDelta;
                    minimumCosine = Math.Min(minimumCosine, cosine);
                }
            }
        }

        return Math.Acos(Math.Clamp(minimumCosine, -1, 1)) * EarthRadiusKm;
    }

    private static LocalPoint ToLocalPoint(
        in ProjectedPoint point,
        double earthquakeLatitude,
        double epicenterX,
        double longitudeScale)
        => new(
            (point.X - epicenterX) * longitudeScale,
            (point.Latitude - earthquakeLatitude) * Math.PI / 180 * EarthRadiusMeters);

    private static double DistanceSquaredToSegment(LocalPoint first, LocalPoint second)
    {
        var deltaX = second.X - first.X;
        var deltaY = second.Y - first.Y;
        var lengthSquared = deltaX * deltaX + deltaY * deltaY;
        var projection = lengthSquared == 0
            ? 0
            : Math.Clamp(-(first.X * deltaX + first.Y * deltaY) / lengthSquared, 0, 1);
        var nearestX = first.X + projection * deltaX;
        var nearestY = first.Y + projection * deltaY;
        return nearestX * nearestX + nearestY * nearestY;
    }

    private Color GetOverlayColor(int band)
        => _scale == IntensityRegionScale.ChinaMacroseismic
            ? _settings.GetChinaIntensityOverlayColor(band)
            : _settings.GetIntensityOverlayColor(band);

    private static string GetForecastLabel(IntensityRegionScale scale)
        => scale switch
        {
            IntensityRegionScale.JapanShindo => Strings.JapanForecast,
            IntensityRegionScale.ChinaMacroseismic => Strings.ChinaForecast,
            IntensityRegionScale.TaiwanCwa => Strings.TaiwanForecast,
            _ => throw new ArgumentOutOfRangeException(nameof(scale))
        };

    private string GetBandLabel(int band, IntensityRegionScale scale)
        => scale == IntensityRegionScale.ChinaMacroseismic
            ? _settings.FormatChinaIntensity(band)
            : band switch
            {
                1 => "1",
                2 => "2",
                3 => "3",
                4 => "4",
                5 => Strings.Shindo5Weak,
                6 => Strings.Shindo5Strong,
                7 => Strings.Shindo6Weak,
                8 => Strings.Shindo6Strong,
                9 => "7",
                _ => "0"
            };

    private string GetLoadedSummary()
        => string.Format(Strings.RegionsLoaded, GetForecastLabel(_scale), _regions.Length);

    private static int ProvinceOf(string code) =>
        code.Length == 6 && int.TryParse(code.AsSpan(0, 2), out var province) && province > 0 ? province : 0;

    private sealed record ProjectedRegion(
        string Code,
        string Name,
        ProjectedPolygon[] Polygons)
    {
        public JapanRegionOffsets JapanOffsets { get; } = JapanRegionOffsets.ForCode(Code);
        public int Province { get; } = ProvinceOf(Code);
    }

    private sealed class ProjectedPolygon
    {
        public ProjectedPolygon(ProjectedRing[] rings, bool measureLand = false)
        {
            Rings = rings;
            MinX = rings.Min(ring => ring.Points.Min(point => point.X));
            MaxX = rings.Max(ring => ring.Points.Max(point => point.X));
            MinY = rings.Min(ring => ring.Points.Min(point => point.Y));
            MaxY = rings.Max(ring => ring.Points.Max(point => point.Y));
            CellX = (int)Math.Floor(((MinX + MaxX) / 2) / RenderGridCellMeters);
            CellY = (int)Math.Floor(((MinY + MaxY) / 2) / RenderGridCellMeters);
            if (measureLand)
            {
                foreach (var ring in rings)
                    ring.IndexEdges();
                (Center, Area) = MeasureLand(rings);
            }
        }

        // Shoelace moments relative to a nearby point avoid cancellation on tiny islands.
        // Subtract holes independently of the source's winding convention.
        private static (Point Center, double Area) MeasureLand(ProjectedRing[] rings)
        {
            var first = rings[0].Points[0];
            var total = 0d;
            var moment = default(Vector);
            foreach (var ring in rings)
            {
                var area = 0d;
                var sum = default(Vector);
                var last = ring.Points[^1];
                var a = new Vector(last.X - first.X, last.Y - first.Y);
                foreach (var point in ring.Points)
                {
                    var b = new Vector(point.X - first.X, point.Y - first.Y);
                    var cross = a.X * b.Y - b.X * a.Y;
                    area += cross;
                    sum += (a + b) * cross;
                    a = b;
                }
                var sign = ring == rings[0] ? 1 : -1;
                total += sign * Math.Abs(area);
                moment += sum * (sign * Math.Sign(area));
            }
            if (total <= 0)
                return default;
            var center = new Point(first.X, first.Y) + moment / (3 * total);
            var distortion = Math.Cosh(center.Y / EarthRadiusMeters);
            return (center, total / (2 * distortion * distortion));
        }

        public Point Center { get; }
        public double Area { get; }
        public double NearestWorldX(double x) =>
            x + Math.Round(((MinX + MaxX) / 2 - x) / WorldWidth) * WorldWidth;
        public int CellX { get; }
        public int CellY { get; }
        public ProjectedRing[] Rings { get; }
        public double MinX { get; }
        public double MaxX { get; }
        public double MinY { get; }
        public double MaxY { get; }
    }
    private const int EdgesPerBlock = 16;

    private readonly record struct EdgeBounds(double MinX, double MaxX, double South, double North)
    {
        public bool CanSkip(double x, double latitude, double scale, double bestSquared)
        {
            if (latitude >= South && latitude < North && x <= MaxX)
                return false;

            // Use the same equirectangular metric as ToLocalPoint, not Mercator Y.
            var dx = Math.Max(0, Math.Max(MinX - x, x - MaxX)) * scale;
            var dy = Math.Max(0, Math.Max(South - latitude, latitude - North)) * Math.PI / 180 * EarthRadiusMeters;
            return dx * dx + dy * dy > bestSquared;
        }
    }

    private sealed record ProjectedRing(ProjectedPoint[] Points)
    {
        public EdgeBounds[] Blocks { get; private set; } = [];

        // Only forecast polygons need this index. Build it once after unwrapping
        // holes, before the parallel read-only distance scans start.
        public void IndexEdges()
        {
            if (Points.Length <= EdgesPerBlock)
                return;
            Blocks = new EdgeBounds[(Points.Length + EdgesPerBlock - 1) / EdgesPerBlock];
            for (var start = 0; start < Points.Length; start += EdgesPerBlock)
            {
                // Each edge ends at its indexed point, including the closing edge.
                ref readonly var first = ref Points[start == 0 ? Points.Length - 1 : start - 1];
                double minX = first.X, maxX = first.X, south = first.Latitude, north = first.Latitude;
                var end = Math.Min(Points.Length, start + EdgesPerBlock);
                for (var i = start; i < end; i++)
                {
                    ref readonly var point = ref Points[i];
                    minX = Math.Min(minX, point.X);
                    maxX = Math.Max(maxX, point.X);
                    south = Math.Min(south, point.Latitude);
                    north = Math.Max(north, point.Latitude);
                }
                Blocks[start / EdgesPerBlock] = new EdgeBounds(minX, maxX, south, north);
            }
        }
    }
    private sealed record EventForecast(EarthquakeEstimateKey Key, byte[] Bands,
        (double NearestKm, int Band) Peak, double MaximumDistanceKm, LandFocus Land = default);
    private readonly record struct RenderBandKey(int Band, int CellX, int CellY);
    private readonly record struct PolygonForecast(int Band, ProjectedPolygon Polygon);
    private sealed record RenderBand(
        RenderBandKey Key,
        ProjectedPolygon[] Polygons,
        double MinX,
        double MaxX,
        double MinY,
        double MaxY)
    {
        private StreamGeometry? _geometry;
        public StreamGeometry Geometry => _geometry ??= CreateGeometry(Polygons, Key.Band != CityStroke);
    }
    private readonly record struct EpicenterKey(double Latitude, double Longitude);
    private readonly record struct EarthquakeEstimateKey(
        double Latitude,
        double Longitude,
        double Magnitude,
        double DepthKm,
        bool IsVirtualReport);
    private readonly record struct ProjectedPoint(
        double X,
        double Y,
        double Latitude,
        double SinLatitude,
        double CosLatitude,
        double SinLongitude,
        double CosLongitude);
    private readonly record struct LocalPoint(double X, double Y);
}
