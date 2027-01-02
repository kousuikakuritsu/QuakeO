using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Maps;

public sealed class MapCanvas : Control, IDisposable
{
    private const double MinimumEarthquakeZoom = 0.8;
    private const double EarthRadiusKm = 6371.0088;
    private const double EarthRadiusMeters = 6378137;
    private const double EpicenterMarkerRadius = 16.5;
    private const int EpicenterBlinkMs = 500;
    private const double WaveProgressBarWidth = 8;
    private const double WaveProgressBarHeight = EpicenterMarkerRadius * 2;
    private const double WaveProgressBarSpacing = 4;
    private const double TileOverlap = 0.5;
    private const double WaveVisibilityMarginPixels = 4;
    private const double MaximumWaveChordError = 0.2;
    private const double CacheMargin = 1.15;
    private const int RevisionPreviewLimitMs = 120;
    private const double RouteWidths = 3;
    private const double RouteHeights = 1.5;
    private const int DenseRoutePixelLimit = 4_000_000;
    private static readonly int[] WaveSegmentCounts = [48, 72, 90, 120, 144, 180, 240, 360, 720];
    private static readonly (double Sin, double Cos)[] WaveBearings = CreateWaveBearings(720);
    private static readonly Pen EpicenterOutlinePen = new(
        new SolidColorBrush(Color.Parse("#FFF0AA")),
        10,
        lineCap: PenLineCap.Round);
    private static readonly Pen EpicenterPen = new(
        new SolidColorBrush(Color.Parse("#E21D1D")),
        6,
        lineCap: PenLineCap.Round);
    private static readonly Pen InformationEpicenterOutlinePen = new(
        new SolidColorBrush(Color.Parse("#EAF8FF")),
        8);
    private static readonly Pen DefaultInformationEpicenterPen = new(
        new SolidColorBrush(Color.Parse("#00BCD4")),
        4);
    private static readonly SolidColorBrush WaveProgressBackgroundBrush =
        new(Color.Parse("#D1152028"));
    private static readonly Pen WaveProgressBorderPen = new(
        new SolidColorBrush(Color.Parse("#AAB8C1")),
        1);
    private static readonly SolidColorBrush LocationBlue = new(Color.Parse("#168BFF"));
    private static readonly Pen LocationHalo = new(new SolidColorBrush(Color.Parse("#BD071521")), 2);

    private AppSettings _settings;
    internal TimeProvider EventClock { get; set; } = TimeProvider.System;
    private SolarTerminator? _terminator;
    private DateTimeOffset? _displayTime;

    // Replay bulletins can reset the displayed time without rewinding active waves.
    internal void UpdateMapTime(DateTimeOffset now)
    {
        var midnightMoved = _dateLinePen is not null && _displayTime?.ToUnixTimeSeconds() != now.ToUnixTimeSeconds();
        _displayTime = now;
        if (midnightMoved || _settings.ShowTerminator && _terminator?.NeedsRedraw(now) == true)
            InvalidateVisual();
        else if (_revealSources)
            foreach (var front in _hiddenTsunamis)
                if (front.NeedsRedraw(now))
                {
                    InvalidateVisual();
                    break;
                }
    }

    internal LocalSite? Site { get; private set; }
    internal void ConfigureLocation(AppSettings settings)
    {
        if (Site?.Location == settings.Location)
            return;
        Site = LocalSite.Resolve(settings, _intensityLayers);
        RefreshLocalCamera();
        InvalidateVisual();
    }
    private readonly SolidColorBrush _oceanBrush;
    private readonly SolidColorBrush _pWaveBrush;
    private readonly SolidColorBrush _sWaveBrush;
    private readonly SolidColorBrush _sWaveWarningBrush;
    private readonly Pen _pWavePen;
    private Pen _informationEpicenterPen = DefaultInformationEpicenterPen;
    private VectorTileCache? _tileCache;
    private TsunamiLayer? _tsunamiLayer;
    private KyoshinLayer _kyoshin;
    private KyoshinLayer? _mainlandStations;
    private WavePathState[] _hiddenSources = [];
    private VirtualTsunamiFront[] _hiddenTsunamis = [];
    private bool _revealSources;
    private bool ShowSourceWaves => _revealSources && _hiddenSources.Length != 0;
    private bool PreviewingSource => _revealSources && (_hiddenSources.Length != 0 || _hiddenTsunamis.Length != 0);
    private static readonly SolidColorBrush SourceWave = new(Color.Parse("#D8DFE5"));
    internal IReadOnlyList<IntensityRegionLayer> IntensityLayers => _intensityLayers;
    private readonly DispatcherTimer _tsunamiWake = new();
    private readonly System.Diagnostics.Stopwatch _tsunamiElapsed = new();
    private bool _tsunamiFading;
    internal IReadOnlyDictionary<string, string>? TsunamiNames => _tsunamiLayer?.Names;
    private IntensityRegionLayer[] _intensityLayers = [];
    private Earthquake[] _earthquakes = [];
    private readonly SWaveFade.GradientCache _waveGradients = new();
    private WavePathState[] _wavePathStates = [];
    private Earthquake? _earthquake;
    private EarthquakeInformation? _earthquakeInformation;
    // Bulletin estimates only feed the region layers, never the live wave or alert list.
    private Earthquake? _informationEstimate;
    private bool _estimateJapanOnly;
    internal bool ShowingInformationEstimate { get; private set; }
    // CENC provides a peak without a follow-up regional observation feed.
    private bool BlinkInformationRing => ShowingInformationEstimate && _earthquakeInformation?.Source == EarthquakeSource.Jma;
    private readonly DispatcherTimer _estimateBlink = new();
    private StreamGeometry? _estimatedRing;
    private static readonly IReadOnlyDictionary<string, byte> PendingObservations = new Dictionary<string, byte>();
    private IReadOnlyDictionary<string, byte>? _observations;
    private IntensityRegionScale? _virtualObservationScale;
    internal string? FlashAreas { get; private set; }
    internal IReadOnlyDictionary<string, string> JapanAreaNames { get; private set; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> CountyNames { get; private set; } = new Dictionary<string, string>();
    internal int? FlashPeak => FlashAreas is not null && _observations is { Count: > 0 } ? _observations.Values.Max() : null;
    private double _flashTransitionSeconds;
    private double _waveAgeSeconds;
    private double _zoom = 1;
    private double _centerLatitude;
    private double _centerLongitude;
    private int _renderZoom;
    private double _renderTileScale;
    private double _renderWorldPixelSize;
    private double _renderCenterWorldX;
    private double _renderCenterWorldY;
    // Temporarily override only the rendered camera. Live alerts continue tracking underneath.
    private (double X, double Y, double Zoom)? _pickView;
    private IPointer? _pickPointer;
    private Point _pressPoint;
    private Point _lastPoint;
    private bool _dragging;
    private CameraTransition? _cameraTransition;
    private Rect[] _cameraPanels = [];
    private LocalCamera? _localCamera;
    private LocalCamera? _upcomingCamera;
    private bool _framePending;
    private bool _disposed;
    private Snapshot? _background;
    private Snapshot? _lastTransition;
    private Earthquake? _upcomingEarthquake;
    private Snapshot? _pendingSnapshot;
    private Snapshot? _preview;
    private long _revisionPreviewDeadline;
    private int _requestedTileZoom;
    private bool _tilesChanged;
    private long _lastSnapshotMs;
    private long _renderFrameCount;
    private string _baseMapStatus = Strings.MapLoading;

    public string MapStatus { get; private set; } = Strings.MapLoading;
    internal event Action<double, double>? PointPicked;

    public MapCanvas() : this(AppSettings.Load(AppContext.BaseDirectory))
    {
    }

    public MapCanvas(AppSettings settings)
    {
        _settings = settings;
        _dateLinePen = CreateDateLinePen(settings);
        _kyoshin = new KyoshinLayer(settings);
        WaveTravel.WarmUp();
        _oceanBrush = new SolidColorBrush(settings.Ocean);
        _pWaveBrush = new SolidColorBrush(settings.PWave);
        _sWaveBrush = new SolidColorBrush(settings.SWave);
        _sWaveWarningBrush = new SolidColorBrush(settings.SWaveWarning);
        _pWavePen = new Pen(_pWaveBrush, 2);
        _zoom = settings.Zoom;
        _centerLatitude = settings.CenterLatitude;
        _centerLongitude = settings.CenterLongitude;
        ClipToBounds = true;
        _tsunamiWake.Tick += (_, _) =>
        {
            _tsunamiWake.Stop();
            InvalidateVisual();
        };
        _estimateBlink.Tick += (_, _) =>
        {
            _estimateBlink.Stop();
            InvalidateVisual();
        };
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
        LoadMap();
        ConfigureLocation(settings);
        SizeChanged += (_, _) =>
        {
            if (_settings.PreferAffectedLand || Site?.Location.FitStrongAlert == true)
                RefreshLocalCamera();
            if (CanFocusTsunami && _tsunamiLayer?.ActiveBounds is not null)
                TransitionToIdleView(0);
        };
        Dispatcher.UIThread.Post(WarmDrawingResources, DispatcherPriority.Background);
    }

    internal void ApplySettings(AppSettings settings, Setting field)
    {
        var previous = _settings;
        _settings = settings;
        _dateLinePen = CreateDateLinePen(settings);
        if (field.Id is "map.show_date_line" or "map.date_line_color" or "map.date_line_width" or "map.date_line_dashed")
        {
            InvalidateVisual();
            return;
        }
        if (field.Id is "map.show_terminator" or "map.terminator_color" or "map.terminator_width" or "map.night_overlay_opacity")
        {
            if (!settings.ShowTerminator)
                _terminator = null;
            else
                _terminator?.ApplySettings(settings);
            InvalidateVisual();
            return;
        }
        _pWaveBrush.Color = settings.PWave;
        _sWaveBrush.Color = settings.SWave;
        _sWaveWarningBrush.Color = settings.SWaveWarning;
        var notationChanged = previous.RomanIntensity != settings.RomanIntensity;
        var stationsChanged = previous.KyoshinStyle != settings.KyoshinStyle ||
                              previous.KyoshinShowShindo != settings.KyoshinShowShindo || field.IsPalette;
        if (stationsChanged)
        {
            var frame = _kyoshin.Frame;
            _kyoshin = new KyoshinLayer(settings);
            _kyoshin.Update(frame);
        }
        if ((stationsChanged || notationChanged) && _mainlandStations is { } previousStations)
        {
            _mainlandStations = new KyoshinLayer(settings, mainland: true);
            _mainlandStations.Update(previousStations.Frame);
        }
        if (previous.TsunamiFlash != settings.TsunamiFlash)
            _tsunamiWake.Stop();
        if (!previous.SimulationEnabled && settings.SimulationEnabled && _tsunamiLayer is null)
            LoadTsunamiLayer();

        var recalibrate = field.Section == "intensity";
        if (field.IsPalette || recalibrate || notationChanged)
        {
            foreach (var layer in _intensityLayers)
                layer.ApplySettings(settings, recalibrate);
            if (recalibrate)
                UpdateIntensityLayers();
            if (field.IsPalette)
            {
                ReleaseBackground(keepBaseMap: true);
                if (_earthquakeInformation is { } info)
                    _informationEpicenterPen = GetInformationEpicenterPen(info);
            }
        }
        if (previous.Location != settings.Location || recalibrate)
            Site = LocalSite.Resolve(settings, _intensityLayers);
        if (field.Section is "location" or "map" or "wave" || recalibrate)
        {
            RefreshLocalCamera();
            if (field.Section == "map" && CanFocusTsunami && _tsunamiLayer?.ActiveBounds is null)
                TransitionToIdleView(EditingDefaultView ? 0 : settings.EarthquakeFocusTransitionSeconds);
            else if (field.Key == "earthquake_zoom" && _earthquakeInformation is { IsJmaFlash: false } current)
                StartCameraTransition(current.Latitude, current.Longitude, settings.EarthquakeZoom,
                    settings.EarthquakeFocusTransitionSeconds, followEarthquakeZoom: false);
        }
        UpdateMapStatus();
        InvalidateVisual();
    }

    private void WarmDrawingResources()
    {
        if (_disposed || _earthquakes.Length != 0)
        {
            return;
        }

        // Initialize the platform path, stroke and bitmap pipelines off-screen while idle.
        // This must not create an event or change the active forecast.
        using var surface = new RenderTargetBitmap(new PixelSize(32, 32));
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(new Point(0, 0), true);
            path.LineTo(new Point(16, 16));
            path.LineTo(new Point(32, 0));
            path.EndFigure(true);
        }

        using var context = surface.CreateDrawingContext();
        context.DrawGeometry(_oceanBrush, _pWavePen, geometry);
        context.DrawLine(EpicenterPen, default, new Point(16, 16));
    }

    public void SetEarthquake(Earthquake earthquake)
        => SetEarthquake(earthquake, 0);

    public void TransitionToEarthquake(Earthquake earthquake, double durationSeconds)
        => SetEarthquake(earthquake, durationSeconds);

    public void TransitionToEarthquakeInformation(
        EarthquakeInformation information,
        double durationSeconds,
        bool fromHistory = false)
    {
        if (_cameraTransition is not null)
        {
            AdvanceCameraTransition(DateTimeOffset.UtcNow);
        }

        // Active alerts are already drawn from the current list. While information
        // has focus, do not also draw an old alert instance after a revision.
        _earthquake = null;
        _earthquakeInformation = information;
        _informationEpicenterPen = GetInformationEpicenterPen(information);
        var observations = information.IsVirtual || information.IsJmaIntensityReport ? information.Observations : null;
        if (!information.IsVirtual && observations is { Count: 0 })
            observations = null;
        var liveDetail = !fromHistory && !information.IsVirtual &&
                         information.JmaObservationTitle == EarthquakeInformation.DetailTitle;
        var estimate = (fromHistory || liveDetail) && observations is null
            ? information.CreateIntensityEstimate() : null;
        if (information.IsJmaIntensityReport && estimate is null)
            observations ??= PendingObservations;
        SetInformationLayers(observations, estimate, information, estimateJapanOnly: liveDetail);
        FlashAreas = null;
        if (information.IsJmaFlash)
        {
            // Stay at the current camera until the observation areas are available.
            _cameraTransition = null;
            _upcomingEarthquake = null;
            _flashTransitionSeconds = durationSeconds;
            FocusFlashAreas();
        }
        else
        {
            StartCameraTransition(information.Latitude, information.Longitude, _settings.EarthquakeZoom,
                durationSeconds, followEarthquakeZoom: false);
        }
        UpdateMapStatus();
        InvalidateVisual();
    }

    internal bool ShowObservations(EarthquakeInformation info, IReadOnlyDictionary<string, byte> observations)
    {
        if (!ReferenceEquals(_earthquakeInformation, info) || !info.IsJmaIntensityReport ||
            !observations.Any(pair => pair.Value > 0 && JapanAreaNames.ContainsKey(pair.Key)))
            return false;
        SetInformationLayers(observations, information: info);
        if (info.IsJmaFlash && FlashAreas is null)
            FocusFlashAreas();
        UpdateMapStatus();
        InvalidateVisual();
        return _intensityLayers.Any(l => l.Scale == IntensityRegionScale.JapanShindo && l.BandCount > 0);
    }

    private void FocusFlashAreas()
    {
        var japan = _intensityLayers.FirstOrDefault(l => l.Scale == IntensityRegionScale.JapanShindo);
        if (japan?.GetFlashFocus(Bounds.Size) is not { } focus)
            return;
        FlashAreas = focus.Areas;
        StartCameraTransition(focus.Latitude, focus.Longitude, focus.Zoom, _flashTransitionSeconds,
            followEarthquakeZoom: false);
    }

    internal void RefreshVirtualObservations(EarthquakeInformation info)
    {
        if (!info.IsVirtual || _earthquakeInformation?.EventId != info.EventId ||
            _earthquakeInformation.IsJmaFlash != info.IsJmaFlash)
            return;
        _earthquakeInformation = info;
        _informationEpicenterPen = GetInformationEpicenterPen(info);
        SetInformationLayers(info.Observations, information: info);
        UpdateMapStatus();
        InvalidateVisual();
    }

    private void SetInformationLayers(IReadOnlyDictionary<string, byte>? observations, Earthquake? estimate = null,
        EarthquakeInformation? information = null, bool estimateJapanOnly = false)
    {
        if (observations is null)
            FlashAreas = null;
        var estimatesChanged = estimate is not null || _informationEstimate is not null;
        IntensityRegionScale? scale = information is { IsVirtual: true } && observations is not null
            ? information.Source switch
            {
                EarthquakeSource.Jma => IntensityRegionScale.JapanShindo,
                EarthquakeSource.Cwa => IntensityRegionScale.TaiwanCwa,
                _ => IntensityRegionScale.ChinaMacroseismic
            }
            : null;
        var scaleChanged = _virtualObservationScale != scale;
        if (!estimatesChanged && !scaleChanged && ReferenceEquals(_observations, observations))
            return;
        var updateJapanOnly = !scaleChanged && scale is null &&
                              (_informationEstimate is null || _estimateJapanOnly) &&
                              (estimate is null || estimateJapanOnly);
        _informationEstimate = estimate;
        _estimateJapanOnly = estimateJapanOnly;
        _observations = observations;
        _virtualObservationScale = scale;
        UpdateIntensityLayers(japanOnly: updateJapanOnly);
    }

    private bool CanFocusTsunami => _earthquakes.Length == 0 && _earthquakeInformation is null &&
                                    Bounds.Width > 0 && Bounds.Height > 0;

    public void TransitionToIdleView(double durationSeconds)
    {
        if (_cameraTransition is not null)
        {
            AdvanceCameraTransition(DateTimeOffset.UtcNow);
        }

        _earthquake = null;
        _earthquakeInformation = null;
        SetInformationLayers(null);
        _waveAgeSeconds = 0;
        var (latitude, longitude, zoom) = CanFocusTsunami && _tsunamiLayer?.ActiveBounds is { } coast
            ? TsunamiLayer.GetFocus(coast, Bounds.Size)
            : (_settings.CenterLatitude, _settings.CenterLongitude, _settings.Zoom);
        StartCameraTransition(latitude, longitude, zoom, durationSeconds, followEarthquakeZoom: false);
        UpdateMapStatus();
        InvalidateVisual();
    }

    public bool IsCameraTransitioning => _cameraTransition is not null;

    internal void PrepareTransitionTo(Earthquake earthquake)
    {
        if (ReferenceEquals(_upcomingEarthquake, earthquake))
            return;
        _upcomingEarthquake = earthquake;
        _upcomingCamera = FitLocalCamera(earthquake);
    }

    internal void SetCameraPanels(ReadOnlySpan<Rect> panels)
    {
        if (panels.SequenceEqual(_cameraPanels))
            return;
        _cameraPanels = panels.ToArray();
        RefreshLocalCamera();
    }

    private LocalCamera? FitLocalCamera(Earthquake? quake)
    {
        if (quake is null || Bounds.Width <= 0 || Bounds.Height <= 0)
            return null;
        var location = Site is { Location.FitStrongAlert: true } site && site.Estimate(quake) is { Strong: true }
            ? site.Location : null;
        var land = new LandFocus();
        if (_settings.PreferAffectedLand)
            foreach (var layer in _intensityLayers)
                land.Merge(layer.GetLandFocus(quake));

        return location is null && land.Offset == default
            ? null
            : LocalCamera.Fit(quake, location, Bounds.Size, _settings.EarthquakeZoom, _cameraPanels, land.Offset);
    }

    private void RefreshLocalCamera()
    {
        var previous = _localCamera;
        _localCamera = FitLocalCamera(_earthquake);
        _upcomingCamera = FitLocalCamera(_upcomingEarthquake);
        if (previous == _localCamera || _earthquake is null || _cameraTransition is not null)
            return;
        (_centerLatitude, _centerLongitude, _zoom) = EarthquakeTarget(_earthquake, _waveAgeSeconds,
            _localCamera, _centerLongitude);
        InvalidateVisual();
    }

    public long ConsumeRenderedFrameCount()
        => Interlocked.Exchange(ref _renderFrameCount, 0);

    private void SetEarthquake(Earthquake earthquake, double transitionDurationSeconds)
    {
        var now = DateTimeOffset.UtcNow;
        if (_cameraTransition is not null)
        {
            AdvanceCameraTransition(now);
        }

        _earthquake = earthquake;
        _earthquakeInformation = null;
        SetInformationLayers(null);
        if (!_earthquakes.Contains(earthquake))
        {
            _earthquakes = [.. _earthquakes, earthquake];
            UpdateWavePathStates();
            UpdateIntensityLayers();
        }

        _waveAgeSeconds = Math.Max(0, (EventClock.GetUtcNow() - earthquake.OriginTimeUtc).TotalSeconds);
        _localCamera = FitLocalCamera(earthquake);
        var target = EarthquakeTarget(earthquake, _waveAgeSeconds, _localCamera, _centerLongitude);
        StartCameraTransition(
            target.Latitude,
            target.Longitude,
            target.Zoom,
            transitionDurationSeconds,
            followEarthquakeZoom: true);

        UpdateMapStatus();
        InvalidateVisual();
    }

    public void SetEarthquakes(IReadOnlyList<Earthquake> earthquakes)
    {
        _upcomingEarthquake = null;
        var forecastInputsChanged = ForecastInputsChanged(_earthquakes, earthquakes);
        var revision = forecastInputsChanged && SameEpicenters(_earthquakes, earthquakes);
        _earthquakes = earthquakes.ToArray();
        UpdateWavePathStates();
        if (forecastInputsChanged)
        {
            UpdateIntensityLayers(revision);
        }

        UpdateMapStatus();
        InvalidateVisual();
    }

    internal (IntensityRegionScale Scale, int Band)? GetSimulationPeak(int index)
    {
        if ((uint)index >= (uint)_earthquakes.Length || _earthquakes[index].Source != EarthquakeSource.Simulation)
            return null;

        // Select the nearest mapped region rather than comparing unlike national scales.
        var nearest = double.PositiveInfinity;
        (IntensityRegionScale, int)? result = null;
        foreach (var layer in _intensityLayers)
        {
            var (distance, band) = layer.GetEventPeak(index);
            if (distance < nearest)
            {
                nearest = distance;
                result = (layer.Scale, band);
            }
        }
        return result;
    }

    public double? GetMaximumAffectedRegionDistanceKm(Earthquake earthquake)
    {
        double? maximum = null;
        foreach (var layer in _intensityLayers)
        {
            if (layer.GetMaximumAffectedRegionDistanceKm(earthquake) is double distance)
            {
                maximum = Math.Max(maximum ?? 0, distance);
            }
        }
        return maximum;
    }

    public void ClearFocusedEarthquake()
    {
        _earthquake = null;
        _waveAgeSeconds = 0;
        UpdateMapStatus();
        InvalidateVisual();
    }

    public void ClearEarthquake()
    {
        _earthquakes = [];
        _wavePathStates = [];
        UpdateIntensityLayers();
        TransitionToIdleView(_tsunamiLayer?.ActiveBounds is null ? 0 : _settings.EarthquakeFocusTransitionSeconds);
    }

    internal bool EditingDefaultView { get; private set; }
    internal (double Latitude, double Longitude, double Zoom)? EditedView =>
        EditingDefaultView && _pickView is { } view
            ? (Math.Atan(Math.Sinh(Math.PI * (1 - 2 * view.Y))) * 180 / Math.PI,
                (view.X - Math.Floor(view.X)) * 360 - 180, view.Zoom)
            : null;

    internal void BeginPointPicking(bool editView = false)
    {
        EditingDefaultView = editView;
        _pickView = editView
            ? ((_settings.CenterLongitude + 180) / 360, GetWorldPixelY(_settings.CenterLatitude, 1), _settings.Zoom)
            : ((_centerLongitude + 180) / 360, GetWorldPixelY(_centerLatitude, 1), _zoom);
        Cursor = new Cursor(editView ? StandardCursorType.Hand : StandardCursorType.Cross);
        InvalidateVisual();
    }

    internal void CancelPointPicking()
    {
        EditingDefaultView = false;
        _pickView = null;
        _pickPointer?.Capture(null);
        _pickPointer = null;
        Cursor = null;
        InvalidateVisual();
    }

    private const double MaximumWorldSize = VectorTileCache.TileSize * (1 << 19);
    private double PickScale(double zoom) => Math.Clamp(Bounds.Width * zoom, VectorTileCache.TileSize, MaximumWorldSize);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (_pickView is not { } view || Bounds.Width <= 0 || e.Delta.Y == 0)
        {
            base.OnPointerWheelChanged(e);
            return;
        }
        var point = e.GetPosition(this);
        var scale = PickScale(view.Zoom);
        var next = scale * Math.Pow(1.4, e.Delta.Y);
        if (EditingDefaultView)
            next = Math.Clamp(next, Bounds.Width * 0.1, Bounds.Width * 10);
        next = Math.Clamp(next, VectorTileCache.TileSize, MaximumWorldSize);
        var shift = 1 / scale - 1 / next;
        _pickView = (view.X + (point.X - Bounds.Width / 2) * shift,
            Math.Clamp(view.Y + (point.Y - Bounds.Height / 2) * shift, 0, 1), next / Bounds.Width);
        if (_pickPointer is not null)
            _dragging = true;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (_pickView.HasValue && _pickPointer is null && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            _renderWorldPixelSize > 0 &&
            _renderTileScale > 0)
        {
            _pressPoint = _lastPoint = e.GetPosition(this);
            _dragging = false;
            _pickPointer = e.Pointer;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        base.OnPointerPressed(e);
    }

    private void PanTo(Point point)
    {
        if (_pickView is not { } view || (!_dragging && Point.Distance(point, _pressPoint) < 4))
            return;
        _dragging = true;
        var scale = PickScale(view.Zoom);
        _pickView = (view.X - (point.X - _lastPoint.X) / scale,
            Math.Clamp(view.Y - (point.Y - _lastPoint.Y) / scale, 0, 1), view.Zoom);
        _lastPoint = point;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (e.Pointer != _pickPointer)
        {
            base.OnPointerMoved(e);
            return;
        }
        PanTo(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _pickPointer)
            _pickPointer = null;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pickPointer || _pickView is not { } view || e.InitialPressMouseButton != MouseButton.Left)
        {
            base.OnPointerReleased(e);
            return;
        }
        var point = e.GetPosition(this);
        PanTo(point);
        _pickPointer = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (EditingDefaultView || _dragging || !new Rect(Bounds.Size).Contains(point))
            return;
        var scale = PickScale(view.Zoom);
        var x = view.X + (point.X - Bounds.Width / 2) / scale;
        var y = Math.Clamp(view.Y + (point.Y - Bounds.Height / 2) / scale, 0, 1);
        var latitude = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * y))) * 180 / Math.PI;
        PointPicked?.Invoke(latitude, (x - Math.Floor(x)) * 360 - 180);
    }

    public string GetWaveStatus()
    {
        if (_earthquake is null)
        {
            return Strings.WaitingForEvent;
        }

        var ageSeconds = Math.Max(0, (EventClock.GetUtcNow() - _earthquake.OriginTimeUtc).TotalSeconds);
        return string.Format(Strings.PWaveStatus, FormatWaveStatus(WaveTravel.For(_earthquake, true), ageSeconds)) +
               string.Format(Strings.SWaveStatus, FormatWaveStatus(WaveTravel.For(_earthquake, false), ageSeconds));
    }

    private void Advance(TimeSpan timestamp)
    {
        _framePending = false;
        if (_disposed)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var cameraWasTransitioning = _cameraTransition is not null;
        if (_earthquake is not null)
        {
            _waveAgeSeconds = Math.Max(0, (EventClock.GetUtcNow() - _earthquake.OriginTimeUtc).TotalSeconds);
        }

        if (_cameraTransition is not null)
        {
            AdvanceCameraTransition(now);
        }
        else if (_earthquake is not null && _earthquakeInformation is null)
        {
            (_centerLatitude, _centerLongitude, _zoom) = EarthquakeTarget(
                _earthquake, _waveAgeSeconds, _localCamera, _centerLongitude);
        }

        if (_tsunamiFading ||
            _earthquake is not null ||
            _cameraTransition is not null ||
            cameraWasTransitioning ||
            _pendingSnapshot is not null ||
            _earthquakes.Length > 0 || ShowSourceWaves)
        {
            InvalidateVisual();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _tsunamiWake.Stop();
        _estimateBlink.Stop();
        ReleaseBackground();
        _waveGradients.Dispose();
        foreach (var front in _hiddenTsunamis)
            front.ReleaseDrawing();
        _tsunamiLayer?.Dispose();
        _tileCache?.Dispose();
    }

    private void RequestNextFrame()
    {
        if (!_framePending && (_tsunamiFading || _pendingSnapshot is not null || _cameraTransition is not null ||
            _earthquake is not null || _earthquakes.Length > 0 || ShowSourceWaves) && TopLevel.GetTopLevel(this) is { } host)
        {
            _framePending = true;
            host.RequestAnimationFrame(Advance);
        }
    }

    public override void Render(DrawingContext context)
    {
        if (_settings.ShowFps)
            Interlocked.Increment(ref _renderFrameCount);
        base.Render(context);
        if (_disposed)
        {
            return;
        }

        context.DrawRectangle(_oceanBrush, null, new Rect(Bounds.Size));

        if (_tileCache is null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            DrawMapPlaceholder(context);
            RequestNextFrame();
            return;
        }

        var now = EventClock.GetUtcNow();
        if (_revealSources)
            foreach (var front in _hiddenTsunamis)
                front.Prepare(now);
        var view = _pickView ?? SourceView(now);
        var zoomLevel = Math.Clamp(
            Math.Log2(Bounds.Width * (view?.Zoom ?? _zoom) / VectorTileCache.TileSize),
            0,
            19);
        _renderZoom = (int)(_cameraTransition is null ? Math.Ceiling(zoomLevel) : Math.Round(zoomLevel));
        // Avoid cycling visible tiles out of the LRU on large displays.
        while (_renderZoom > 0)
        {
            var tilesPerPixel = CacheMargin * Math.Pow(2, _renderZoom - zoomLevel) / VectorTileCache.TileSize;
            if ((Bounds.Width * tilesPerPixel + 2) * (Bounds.Height * tilesPerPixel + 2) <= VectorTileCache.MaximumCachedBitmaps)
            {
                break;
            }
            _renderZoom--;
        }
        _renderTileScale = Math.Pow(2, zoomLevel - _renderZoom);

        var matrixSize = 1 << _renderZoom;
        var worldPixelSize = (double)VectorTileCache.TileSize * matrixSize;
        _renderWorldPixelSize = worldPixelSize;
        _renderCenterWorldX = (view?.X ?? (_centerLongitude + 180) / 360) * worldPixelSize;
        _renderCenterWorldY = view?.Y * worldPixelSize ?? GetWorldPixelY(_centerLatitude, worldPixelSize);

        DrawBackground(context);
        if (_settings.ShowTerminator)
            (_terminator ??= new SolarTerminator(_settings)).Draw(context, Bounds.Size, _displayTime ?? now,
                _renderCenterWorldX / worldPixelSize, _renderCenterWorldY / worldPixelSize, worldPixelSize * _renderTileScale);
        if (_dateLinePen is not null)
            DrawDateLine(context, worldPixelSize, _displayTime ?? now);
        _kyoshin.Draw(context, Bounds.Size, _renderCenterWorldX / worldPixelSize,
            _renderCenterWorldY / worldPixelSize, worldPixelSize * _renderTileScale);
        _mainlandStations?.Draw(context, Bounds.Size, _renderCenterWorldX / worldPixelSize,
            _renderCenterWorldY / worldPixelSize, worldPixelSize * _renderTileScale);
        DrawTsunami(context, worldPixelSize);
        RequestNextFrame();

        var blinkTime = EventClock is Services.SimulationClock ? Environment.TickCount64 : now.ToUnixTimeMilliseconds();
        var epicenterVisible = (blinkTime / EpicenterBlinkMs) % 2 == 0;
        var viewportAngularRadius = GetViewportAngularRadius();
        foreach (var wavePathState in _wavePathStates)
        {
            DrawWave(context, wavePathState, now, viewportAngularRadius);
        }
        if (ShowSourceWaves)
            foreach (var state in _hiddenSources)
                DrawWave(context, state, now, viewportAngularRadius, reveal: true);
        if (_revealSources)
            foreach (var front in _hiddenTsunamis)
                front.Draw(context, Bounds.Size, _renderCenterWorldX / worldPixelSize,
                    _renderCenterWorldY / worldPixelSize, worldPixelSize * _renderTileScale);

        foreach (var earthquake in _earthquakes)
        {
            if (!ReferenceEquals(earthquake, _earthquake))
            {
                DrawEpicenter(context, earthquake, epicenterVisible, now);
            }
        }

        if (_earthquake is not null)
        {
            DrawEpicenter(context, _earthquake, epicenterVisible, now);
        }

        if (_earthquakeInformation is { IsJmaFlash: false })
        {
            // Once the camera settles, only wake the map on the next blink edge.
            if (BlinkInformationRing && !_estimateBlink.IsEnabled)
            {
                _estimateBlink.Interval = TimeSpan.FromMilliseconds(EpicenterBlinkMs - blinkTime % EpicenterBlinkMs);
                _estimateBlink.Start();
            }
            if (!BlinkInformationRing || epicenterVisible)
                DrawInformationEpicenter(context, _earthquakeInformation);
        }

        if (Site?.Location is { } location)
        {
            var point = WorldToScreen(location.Longitude, location.Latitude);
            context.DrawEllipse(LocationBlue, LocationHalo, point, 8, 8);
        }
    }

    private readonly record struct TileView(int Zoom, double Scale, double X, double Y);

    private sealed class Snapshot(RenderTargetBitmap bitmap, TileView tiles, Point center, double scale,
        Size viewport, double dpi, bool moving)
    {
        public readonly RenderTargetBitmap Bitmap = bitmap;
        public readonly TileView Tiles = tiles;
        public readonly Point Center = center;
        public readonly double Scale = scale;
        public readonly Size Viewport = viewport;
        public readonly double Dpi = dpi;
        public readonly bool Moving = moving;
        public bool BaseOnly;
        public bool Complete = true;
        public bool Ready;
        public bool TilesDone;
        public int NextTile;
        public int NextLayer;
        public int NextBand;
        public bool HasAncestorTiles;
        public HashSet<(int X, int Y)>? Gaps;
        public HashSet<(int X, int Y)>? RetryGaps;
        public long Deadline;
        public bool Expired => System.Diagnostics.Stopwatch.GetTimestamp() >= Deadline;

        public Rect Crop(Point current, double currentScale, Size size)
        {
            var offset = (current - Center) * Scale;
            return new Rect(Bitmap.Size).CenterRect(new Rect(size * (Scale / currentScale)))
                .Translate(new Vector(offset.X, offset.Y));
        }
    }

    private bool DrawTiles(DrawingContext? context, Size viewport, TileView view, Snapshot? job = null,
        HashSet<(int X, int Y)>? gapsOnly = null)
    {
        var complete = job?.Complete ?? true;
        var index = 0;
        var halfWidthInTilePixels = viewport.Width / (2 * view.Scale);
        var halfHeightInTilePixels = viewport.Height / (2 * view.Scale);
        var firstTileX = (int)Math.Floor((view.X - halfWidthInTilePixels) / VectorTileCache.TileSize);
        var lastTileX = (int)Math.Floor((view.X + halfWidthInTilePixels) / VectorTileCache.TileSize);
        var firstTileY = Math.Max(0, (int)Math.Floor((view.Y - halfHeightInTilePixels) / VectorTileCache.TileSize));
        var lastTileY = Math.Min((1 << view.Zoom) - 1, (int)Math.Floor((view.Y + halfHeightInTilePixels) / VectorTileCache.TileSize));

        for (var tileX = firstTileX; tileX <= lastTileX; tileX++)
        {
            for (var tileY = firstTileY; tileY <= lastTileY; tileY++)
            {
                if (gapsOnly is not null && !gapsOnly.Contains((tileX, tileY)))
                    continue;
                if (job is not null)
                {
                    if (index++ < job.NextTile)
                    {
                        continue;
                    }

                    // Commit at least one tile even when allocating and clearing the
                    // render target consumed the first frame's whole budget.
                    if (job.NextTile != 0 && job.Expired)
                    {
                        job.Complete = complete;
                        return false;
                    }
                    job.NextTile++;
                }

                var tile = _tileCache!.GetTile(view.Zoom, tileX, tileY);
                if (context is null)
                {
                    complete &= tile is not null;
                    continue;
                }

                var source = new Rect(0, 0, VectorTileCache.TileSize, VectorTileCache.TileSize);
                if (tile is null)
                {
                    // Use the matching quadrant of a resident ancestor until the exact tile arrives.
                    complete = false;
                    for (var level = 1; level <= Math.Min(3, view.Zoom); level++)
                    {
                        tile = _tileCache.GetTile(view.Zoom - level, tileX >> level, tileY >> level, cacheOnly: true);
                        if (tile is null)
                        {
                            continue;
                        }

                        var mask = (1 << level) - 1;
                        var side = VectorTileCache.TileSize >> level;
                        if (job is not null)
                            job.HasAncestorTiles = true;
                        source = new Rect((tileX & mask) * side, (tileY & mask) * side, side, side);
                        break;
                    }
                    if (tile is null)
                    {
                        if (job is not null)
                            (job.Gaps ??= []).Add((tileX, tileY));
                        continue;
                    }
                }

                var left = viewport.Width / 2 +
                           (tileX * VectorTileCache.TileSize - view.X) * view.Scale;
                var top = viewport.Height / 2 +
                          (tileY * VectorTileCache.TileSize - view.Y) * view.Scale;
                var size = VectorTileCache.TileSize * view.Scale;
                context.DrawImage(
                    tile,
                    source,
                    new Rect(
                        left - TileOverlap,
                        top - TileOverlap,
                        size + TileOverlap * 2,
                        size + TileOverlap * 2));
            }
        }
        if (job is not null)
        {
            job.Complete = complete;
            job.TilesDone = true;
        }
        return complete;
    }

    private bool AdvanceSnapshot(Snapshot job, int budgetMs, long startedAt)
    {
        job.Deadline = startedAt + System.Diagnostics.Stopwatch.Frequency * budgetMs / 1000;
        // Never retain an open drawing context across frames. Preserve completed work on resume.
        using var target = job.Bitmap.CreateDrawingContext(clear: job.NextTile == 0 && !job.TilesDone);
        using var options = target.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.LowQuality });
        var size = job.Bitmap.Size;
        var view = job.Tiles;
        if (!job.TilesDone && job.RetryGaps is null)
        {
            DrawTiles(target, size, view, job);
            if (!job.TilesDone)
            {
                return false;
            }
        }

        while (job.NextLayer < _intensityLayers.Length)
        {
            var layer = _intensityLayers[job.NextLayer];
            while (job.NextBand < layer.BandCount)
            {
                if (job.Expired)
                {
                    return false;
                }
                layer.Render(target, size, view.Zoom, view.Scale, view.X, view.Y, job.NextBand);
                job.NextBand++;
            }
            job.NextLayer++;
            job.NextBand = 0;
        }
        // On cold startup many tiles arrive while the forecast is being painted.
        // Give those holes one budgeted pass behind the finished layers before
        // publishing, so the same tiles need not be drawn on every following frame.
        if (job.Gaps is not null && job.RetryGaps is null)
        {
            job.RetryGaps = job.Gaps;
            job.Gaps = null;
            job.NextTile = 0;
        }
        if (job.RetryGaps is { } retry)
        {
            if (job.Expired)
                return false;
            using var behind = target.PushRenderOptions(new RenderOptions { BitmapBlendingMode = BitmapBlendingMode.DestinationOver });
            job.TilesDone = false;
            DrawTiles(target, size, view, job, retry);
            if (!job.TilesDone)
                return false;
            job.RetryGaps = null;
            job.Complete = job.Gaps is null && !job.HasAncestorTiles;
        }
        job.Ready = true;
        return true;
    }

    private (Point Center, double Scale) GetTransitionTarget(CameraTransition transition)
    {
        var (latitude, longitude, zoom) = TransitionDestination(transition);
        var center = new Point((longitude + 180) / 360, GetWorldPixelY(latitude, 1));
        return (center, Math.Max(VectorTileCache.TileSize, Bounds.Width * zoom));
    }

    private Snapshot CreateSnapshot(TileView view, Point center, double scale, double dpi, bool idle,
        (Point Center, double Scale)? destination = null)
    {
        var size = Bounds.Size * CacheMargin;
        var density = dpi;
        if (destination is { } route)
        {
            // Cover the path ahead in normalized Mercator coordinates. Limit the lookahead
            // for long flights and extreme zooms to keep both resolution and memory bounded.
            var (target, targetScale) = route;
            scale = Math.Clamp(targetScale, scale / 1.6, scale);
            var delta = (target - center) * scale;
            var dx = Math.Clamp(delta.X, -Bounds.Width * RouteWidths, Bounds.Width * RouteWidths);
            var dy = Math.Clamp(delta.Y, -Bounds.Height * RouteHeights, Bounds.Height * RouteHeights);
            center += new Vector(dx / (2 * scale), dy / (2 * scale));
            size = new Size(size.Width + Math.Abs(dx), size.Height + Math.Abs(dy));
            density = Math.Min(dpi * 0.8, Math.Sqrt(2_500_000 / (size.Width * size.Height)));
            // Short hops between concurrent alerts can afford a denser route
            // image. Sample it directly during the flight instead of filtering
            // every output pixel while all the wave fronts are being drawn.
            if (_earthquakes.Length >= 2 && size.Width * size.Height * dpi * dpi <= DenseRoutePixelLimit)
                density = dpi;

            var zoomLevel = Math.Clamp(
                (int)Math.Round(Math.Log2(scale * density / VectorTileCache.TileSize)), 0, view.Zoom);
            var world = (double)VectorTileCache.TileSize * (1 << zoomLevel);
            view = new TileView(zoomLevel, scale / world, center.X * world, center.Y * world);
            // Queue the entire corridor before the incremental drawing pass reaches it.
            DrawTiles(null, size, view);
        }

        density = Math.Min(density, Math.Sqrt(9_000_000 / (size.Width * size.Height)));
        var bitmap = new RenderTargetBitmap(PixelSize.FromSize(size, density), new Vector(96 * density, 96 * density));
        return new Snapshot(bitmap, view, center, scale, Bounds.Size, dpi, destination.HasValue) { BaseOnly = idle };
    }

    private bool CoversRoute(Snapshot snapshot, Point center, double scale, Point target, double targetScale, double dpi)
    {
        var area = new Rect(snapshot.Bitmap.Size);
        return snapshot.Viewport == Bounds.Size && snapshot.Dpi == dpi &&
               Math.Max(targetScale, scale) <= snapshot.Scale * 1.6 &&
               area.Contains(snapshot.Crop(center, scale, Bounds.Size)) &&
               area.Contains(snapshot.Crop(target, targetScale, Bounds.Size));
    }

    private bool CanKeepBackground(Point center, double scale, Point target, double targetScale, double dpi)
        => _background is { Complete: true, Ready: true, Moving: false, BaseOnly: false } current &&
           Math.Min(scale, targetScale) >= current.Scale * 0.92 &&
           Math.Max(scale, targetScale) <= current.Scale * 1.05 &&
           CoversRoute(current, center, scale, target, targetScale, dpi);

    private void PrepareNextSnapshot(Earthquake next, TileView view, Point center, double scale, double dpi)
    {
        var age = Math.Max(0, (EventClock.GetUtcNow() - next.OriginTimeUtc).TotalSeconds);
        var (latitude, longitude, zoom) = EarthquakeTarget(next, age, _upcomingCamera, _centerLongitude);
        var target = new Point((longitude + 180) / 360, GetWorldPixelY(latitude, 1));
        var targetScale = Math.Max(VectorTileCache.TileSize, Bounds.Width * zoom);
        if (CanKeepBackground(center, scale, target, targetScale, dpi))
            return;
        if (_lastTransition is not { } job || !CoversRoute(job, center, scale, target, targetScale, dpi))
        {
            // Avoid repeatedly preparing a route that cannot fit the bounded motion bitmap.
            var smaller = Math.Min(scale, targetScale);
            var delta = (target - center) * smaller;
            if (Math.Max(scale, targetScale) > smaller * 1.6 ||
                Math.Abs(delta.X) > Bounds.Width * RouteWidths || Math.Abs(delta.Y) > Bounds.Height * RouteHeights)
            {
                return;
            }
            _lastTransition?.Bitmap.Dispose();
            _lastTransition = CreateSnapshot(view, center, scale, dpi, false, (target, targetScale));
            return;
        }

        // Keep the current map visible. Do not bake missing tiles into a future frame.
        if (job.Ready || (job.NextTile == 0 && !DrawTiles(null, job.Bitmap.Size, job.Tiles)))
        {
            return;
        }
        var budgetMs = _earthquakes.Length >= 2 && job.Bitmap.Dpi.X >= dpi * 96 ? 1 : 2;
        if (AdvanceSnapshot(job, budgetMs, System.Diagnostics.Stopwatch.GetTimestamp()) && !job.Complete)
        {
            job.Bitmap.Dispose();
            _lastTransition = null;
        }
    }

    private void DrawBackground(DrawingContext context)
    {
        var moving = !PreviewingSource && _pickView is null && _cameraTransition is not null;
        var view = new TileView(_renderZoom, _renderTileScale, _renderCenterWorldX, _renderCenterWorldY);
        var idle = !moving && _earthquakes.Length == 0 && _informationEstimate is null &&
                   _observations is not { Count: > 0 };
        var dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var center = new Point(view.X / _renderWorldPixelSize, view.Y / _renderWorldPixelSize);
        var scale = _renderWorldPixelSize * view.Scale;
        // Prepared and reverse routes share one slot. Only publish a finished map
        // after checking both endpoints against the actual camera and zoom.
        var keepBackground = false;
        if (moving && _cameraTransition is { } transition && _background is not { Moving: true })
        {
            var (target, targetScale) = GetTransitionTarget(transition);
            // A short pan can fit entirely inside the existing full-resolution
            // snapshot. Keep its layers together and recheck each moving frame.
            keepBackground = _pendingSnapshot is null &&
                CanKeepBackground(center, scale, target, targetScale, dpi);
            if (!keepBackground && _lastTransition is { Complete: true } cached &&
                CoversRoute(cached, center, scale, target, targetScale, dpi))
            {
                _lastTransition = null;
                _pendingSnapshot?.Bitmap.Dispose();
                _pendingSnapshot = null;
                if (cached.Ready)
                {
                    _background?.Bitmap.Dispose();
                    _background = cached;
                }
                else
                {
                    // A switch can arrive before prefetch has finished. Continue the
                    // same job without publishing any of its partially painted layers.
                    _pendingSnapshot = cached;
                }
            }
        }
        var ratio = _background is null ? 1 : scale / _background.Scale;
        var source = _background?.Crop(center, scale, Bounds.Size) ?? default;
        var covered = _background is not null && new Rect(_background.Bitmap.Size).Contains(source);
        var refresh = _background is { Complete: false } && _tilesChanged &&
                      (idle || Environment.TickCount64 - _lastSnapshotMs >= 100);
        if (moving && covered && _requestedTileZoom != view.Zoom)
        {
            DrawTiles(null, Bounds.Size * CacheMargin, view);
            _requestedTileZoom = view.Zoom;
        }

        if (_pendingSnapshot is { } pending && (pending.BaseOnly != idle || pending.Moving != moving ||
            pending.Viewport != Bounds.Size || pending.Dpi != dpi ||
            !new Rect(pending.Bitmap.Size).Contains(pending.Crop(center, scale, Bounds.Size))))
        {
            pending.Bitmap.Dispose();
            _pendingSnapshot = null;
        }

        // Include allocation and the first clear in the budget when returning to full resolution.
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!keepBackground && _pendingSnapshot is null && (!covered || refresh || _background!.BaseOnly != idle ||
            _background.Viewport != Bounds.Size ||
            _background.Dpi != dpi || _background.Moving != moving || ratio < 0.92 || ratio > (moving ? 1.6 : 1.05)))
        {
            // Wait for the visible tiles before warming the default view. Tile arrivals
            // trigger redraws, so a cold disk cache needs no polling or repeated allocation.
            var drawDefaultView = idle && !covered;
            if (drawDefaultView && !DrawTiles(context, Bounds.Size, view))
            {
                return;
            }
            _tilesChanged = false;
            _pendingSnapshot = CreateSnapshot(view, center, scale, dpi, idle,
                moving && _cameraTransition is { } camera ? GetTransitionTarget(camera) : null);
            if (drawDefaultView)
            {
                return;
            }
        }

        if (!PreviewingSource && _pickView is null && _pendingSnapshot is null && !moving && _upcomingEarthquake is { } upcoming)
        {
            PrepareNextSnapshot(upcoming, view, center, scale, dpi);
        }

        // Keep the complete transition image while the destination tiles arrive.
        var settling = covered && !moving && _background is { Moving: true, Complete: true };
        // Leave more of the frame for the wave fronts when a finished image
        // already covers the view. Long flights can outrun the current crop,
        // so keep the larger work slice for those and for uncovered regions.
        var budgetMs = covered ? 2 : 3;
        if (covered && _earthquakes.Length >= 2 && (!moving || _pendingSnapshot?.Bitmap.Dpi.X >= dpi * 96))
            budgetMs = 1;
        if (_pendingSnapshot is { } next &&
            (!settling || next.NextTile != 0 || DrawTiles(null, next.Bitmap.Size, next.Tiles)) &&
            AdvanceSnapshot(next, budgetMs, startedAt))
        {
            if (!moving && _background is { Moving: true, Complete: true } previous)
            {
                _lastTransition?.Bitmap.Dispose();
                _lastTransition = previous;
            }
            else
            {
                _background?.Bitmap.Dispose();
            }
            _background = next;
            _pendingSnapshot = null;
            _lastSnapshotMs = Environment.TickCount64;
            source = next.Crop(center, scale, Bounds.Size);
            covered = true;
        }
        if (!idle && (!covered || _background!.BaseOnly) && _pendingSnapshot is { } pendingView &&
            _intensityLayers.Any(layer => layer.BandCount > 0))
        {
            DrawPreview(context, pendingView, center, scale);
            return;
        }
        ClearPreview();

        if (!covered)
        {
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.LowQuality }))
            {
                DrawTiles(context, Bounds.Size, view);
            }
            return;
        }

        DrawSnapshot(context, _background!, source, center, scale);
    }

    private void DrawSnapshot(DrawingContext context, Snapshot snapshot, Rect source, Point center, double scale)
    {
        // Keep the same fractional source rect as the markers. Low-density
        // previews and long flights still need bilinear filtering.
        var direct = _cameraTransition is not null && _pickView is null && _earthquakes.Length >= 2 &&
                     snapshot.Bitmap.Dpi.X >= snapshot.Dpi * 96 && scale <= snapshot.Scale * 1.2;
        var filter = direct ? BitmapInterpolationMode.None : BitmapInterpolationMode.LowQuality;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = filter }))
        {
            // Fill transparent gaps from newly arrived tiles, underneath the forecast.
            // Never modify an image that may still be in use by the compositor.
            if (snapshot.Gaps is { } gaps)
            {
                var zoom = snapshot.Tiles.Zoom;
                var world = (double)VectorTileCache.TileSize * (1 << zoom);
                DrawTiles(context, Bounds.Size,
                    new TileView(zoom, scale / world, center.X * world, center.Y * world), gapsOnly: gaps);
            }

            // Crop and marker projection use DIPs. DrawImage reads its source in bitmap
            // pixels, including when motion downsampling or display scaling changes DPI.
            var bitmap = snapshot.Bitmap;
            var scaleX = bitmap.PixelSize.Width / bitmap.Size.Width;
            var scaleY = bitmap.PixelSize.Height / bitmap.Size.Height;
            var pixels = new Rect(source.X * scaleX, source.Y * scaleY,
                source.Width * scaleX, source.Height * scaleY);
            context.DrawImage(bitmap, pixels, new Rect(Bounds.Size));
        }
    }

    private void DrawPreview(DrawingContext context, Snapshot job, Point center, double scale)
    {
        // When the camera outruns the last complete map, keep the whole forecast
        // visible while building the full-detail snapshot over multiple frames.
        if (_preview is not { } preview ||
            (_revisionPreviewDeadline != 0 && Environment.TickCount64 >= _revisionPreviewDeadline) ||
            preview.Viewport != Bounds.Size || preview.Dpi != job.Dpi ||
            job.Scale > preview.Scale * 1.6 ||
            !new Rect(preview.Bitmap.Size).Contains(preview.Crop(center, scale, Bounds.Size)))
        {
            ClearPreview();
            var size = job.Bitmap.Size;
            var density = Math.Min(Math.Min(job.Dpi * 0.65, 0.9), Math.Sqrt(1_600_000 / (size.Width * size.Height)));
            var bitmap = new RenderTargetBitmap(PixelSize.FromSize(size, density), new Vector(96 * density, 96 * density));
            var view = job.Tiles;
            preview = new Snapshot(bitmap, view, job.Center, job.Scale, Bounds.Size, job.Dpi, job.Moving)
            {
                Deadline = long.MaxValue
            };
            _preview = preview;
            using var target = bitmap.CreateDrawingContext();
            using var options = target.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.LowQuality });
            DrawTiles(target, bitmap.Size, view, preview);
            foreach (var layer in _intensityLayers)
            {
                layer.Render(target, bitmap.Size, view.Zoom, view.Scale, view.X, view.Y, previewDensity: density);
            }
        }
        DrawSnapshot(context, preview, preview.Crop(center, scale, Bounds.Size), center, scale);
    }

    private void ClearPreview()
    {
        _preview?.Bitmap.Dispose();
        _preview = null;
        _revisionPreviewDeadline = 0;
    }

    private void ReleaseBackground(bool keepBaseMap = false, bool revision = false)
    {
        _upcomingEarthquake = null;
        // For a magnitude/depth revision, use the last fully drawn map as the
        // interim preview. DrawPreview crops it using the current camera on every
        // frame. Never extend its lifetime across a stream of rapid revisions.
        if (revision && _background is { BaseOnly: false, Ready: true } previous)
        {
            ClearPreview();
            _preview = previous;
            _background = null;
        }
        if (!revision)
            ClearPreview();
        else if (_preview is not null && _revisionPreviewDeadline == 0)
            _revisionPreviewDeadline = Environment.TickCount64 + RevisionPreviewLimitMs;
        _lastTransition?.Bitmap.Dispose();
        _lastTransition = null;
        if (!keepBaseMap || _background is not { BaseOnly: true })
        {
            _background?.Bitmap.Dispose();
            _background = null;
        }
        _pendingSnapshot?.Bitmap.Dispose();
        _pendingSnapshot = null;
    }

    private void StartCameraTransition(
        double latitude,
        double longitude,
        double targetZoom,
        double durationSeconds,
        bool followEarthquakeZoom)
    {
        var targetLatitude = Math.Clamp(latitude, -85.0511287798066, 85.0511287798066);
        _upcomingEarthquake = null;
        var targetLongitude = _centerLongitude +
                              Math.IEEERemainder(longitude - _centerLongitude, 360);
        if (durationSeconds > 0)
        {
            _cameraTransition = new CameraTransition(
                _centerLatitude,
                _centerLongitude,
                _zoom,
                targetLatitude,
                targetLongitude,
                targetZoom,
                followEarthquakeZoom,
                DateTimeOffset.UtcNow,
                durationSeconds);
        }
        else
        {
            _cameraTransition = null;
            _centerLatitude = targetLatitude;
            _centerLongitude = targetLongitude;
            _zoom = targetZoom;
        }
    }

    private (double Latitude, double Longitude, double Zoom) TransitionDestination(CameraTransition transition)
        => transition.FollowEarthquakeZoom && _earthquake is not null
            ? EarthquakeTarget(_earthquake, _waveAgeSeconds, _localCamera, transition.StartLongitude)
            : (transition.TargetLatitude, transition.TargetLongitude, transition.TargetZoom);

    private (double Latitude, double Longitude, double Zoom) EarthquakeTarget(
        Earthquake quake, double age, LocalCamera? frame, double nearLongitude)
    {
        var waveZoom = GetEarthquakeZoom(quake, age);
        var (lat, lon, zoom) = frame?.Target(Bounds.Width, waveZoom)
            ?? (quake.Latitude, quake.Longitude, waveZoom);
        return (Math.Clamp(lat, -85.0511287798066, 85.0511287798066),
            nearLongitude + Math.IEEERemainder(lon - nearLongitude, 360), zoom);
    }

    private double GetEarthquakeZoom(Earthquake earthquake, double ageSeconds)
    {
        var pRadiusKm = WaveTravel.For(earthquake, true).Radius(ageSeconds) ?? 0;
        var sRadiusKm = WaveTravel.For(earthquake, false).Radius(ageSeconds) ?? 0;
        var maximumWaveRadiusKm = Math.Max(pRadiusKm, sRadiusKm);
        return Math.Max(
            Math.Min(MinimumEarthquakeZoom, _settings.EarthquakeZoom),
            _settings.EarthquakeZoom / (1 + maximumWaveRadiusKm / _settings.WaveZoomOutDistanceKm));
    }

    private void UpdateWavePathStates()
    {
        var states = new WavePathState[_earthquakes.Length * 2];
        for (var i = 0; i < _earthquakes.Length; i++)
        {
            var earthquake = _earthquakes[i];
            // P and S always travel as a pair. A revision can reuse their paths
            // only when both the origin and the travel-time inputs still match.
            for (var j = 0; j < _wavePathStates.Length; j += 2)
            {
                var previous = _wavePathStates[j].Earthquake;
                if (previous.OriginTimeUtc != earthquake.OriginTimeUtc ||
                    previous.DepthKm != earthquake.DepthKm ||
                    previous.Latitude != earthquake.Latitude ||
                    previous.Longitude != earthquake.Longitude)
                    continue;

                var p = _wavePathStates[j];
                var s = _wavePathStates[j + 1];
                states[i * 2] = ReferenceEquals(previous, earthquake) ? p : p with { Earthquake = earthquake };
                // A revised magnitude changes the S-wave tail, not the leading fronts.
                if (previous.Magnitude == earthquake.Magnitude)
                    states[i * 2 + 1] = ReferenceEquals(previous, earthquake) ? s : s with { Earthquake = earthquake };
                break;
            }
            states[i * 2] ??= new WavePathState(earthquake, true);
            states[i * 2 + 1] ??= new WavePathState(earthquake, false);
        }
        _wavePathStates = states;
    }

    private void AdvanceCameraTransition(DateTimeOffset now)
    {
        if (_cameraTransition is not { } transition)
        {
            return;
        }

        var progress = Math.Clamp(
            (now - transition.StartedAt).TotalSeconds / transition.DurationSeconds,
            0,
            1);
        var easedProgress = progress * progress * (3 - 2 * progress);
        var (latitude, longitude, targetZoom) = TransitionDestination(transition);
        _centerLatitude = transition.StartLatitude +
                          (latitude - transition.StartLatitude) * easedProgress;
        _centerLongitude = transition.StartLongitude +
                           (longitude - transition.StartLongitude) * easedProgress;
        _zoom = transition.StartZoom + (targetZoom - transition.StartZoom) * easedProgress;

        if (progress >= 1)
        {
            _centerLatitude = latitude;
            _centerLongitude = longitude;
            _zoom = targetZoom;
            _cameraTransition = null;
        }
    }

    private static bool SameEpicenters(Earthquake[] previous, IReadOnlyList<Earthquake> current)
    {
        if (previous.Length != current.Count)
            return false;
        for (var i = 0; i < previous.Length; i++)
        {
            var a = previous[i];
            var b = current[i];
            if (a.EventId != b.EventId || a.Latitude != b.Latitude || a.Longitude != b.Longitude)
                return false;
        }
        return true;
    }

    private static bool ForecastInputsChanged(
        Earthquake[] previous,
        IReadOnlyList<Earthquake> current)
    {
        if (previous.Length != current.Count)
        {
            return true;
        }

        for (var index = 0; index < previous.Length; index++)
        {
            var oldEarthquake = previous[index];
            var newEarthquake = current[index];
            if (oldEarthquake.Magnitude != newEarthquake.Magnitude ||
                oldEarthquake.DepthKm != newEarthquake.DepthKm ||
                oldEarthquake.Latitude != newEarthquake.Latitude ||
                oldEarthquake.Longitude != newEarthquake.Longitude)
            {
                return true;
            }
        }

        return false;
    }

    private static (IReadOnlyList<SeismicRegion> Regions, string Status) LoadRegions(
        string label, Func<IReadOnlyList<SeismicRegion>> load)
    {
        try
        {
            var regions = load();
            return (regions, string.Format(Strings.RegionCount, label, regions.Count));
        }
        catch (Exception exception) when (
            exception is IOException or System.Text.Json.JsonException or InvalidDataException or
                UnauthorizedAccessException or InvalidOperationException)
        {
            return ([], string.Format(Strings.RegionLoadError, label, exception.Message));
        }
    }

    // Override only the rendered view. The underlying alert, information
    // or tsunami camera continues to follow its own timeline while Space is held.
    private (double X, double Y, double Zoom)? SourceView(DateTimeOffset now)
    {
        if (!_revealSources)
            return null;
        if (_hiddenSources.Length == 0)
        {
            // Seismic waves usually retire long before the tsunami reaches Japan.
            for (var i = _hiddenTsunamis.Length - 1; i >= 0; i--)
                if (_hiddenTsunamis[i].View(Bounds.Size) is { } view)
                    return view;
            return null;
        }
        var source = _hiddenSources[^1].Earthquake;
        var age = Math.Max(0, (now - source.OriginTimeUtc).TotalSeconds);
        var (lat, lon, zoom) = EarthquakeTarget(source, age, null, _centerLongitude);
        return ((lon + 180) / 360, GetWorldPixelY(lat, 1), zoom);
    }

    internal void RevealSources(bool show)
    {
        if (_revealSources == show)
            return;
        _revealSources = show;
        InvalidateVisual();
    }

    internal void SetHiddenSources(IEnumerable<Earthquake> sources)
    {
        _hiddenSources = sources.SelectMany(q => new[] { new WavePathState(q, true), new WavePathState(q, false) }).ToArray();
        if (_revealSources)
            InvalidateVisual();
    }

    internal void SetHiddenTsunamis(VirtualTsunamiFront[] fronts)
    {
        foreach (var old in _hiddenTsunamis)
            if (!fronts.Contains(old))
                old.ReleaseDrawing();
        _hiddenTsunamis = fronts;
        if (_revealSources)
            InvalidateVisual();
    }

    internal void SetMainlandStations(QuakeO.Services.KyoshinFrame? frame)
    {
        if (frame is null)
        {
            if (_mainlandStations is null)
                return;
            _mainlandStations = null;
        }
        else
        {
            _mainlandStations ??= new KyoshinLayer(_settings, mainland: true);
            _mainlandStations.Update(frame);
        }
        InvalidateVisual();
    }

    internal void SetKyoshinFrame(QuakeO.Services.KyoshinFrame? frame)
    {
        _kyoshin.Update(frame);
        InvalidateVisual();
    }

    private void DrawTsunami(DrawingContext context, double worldPixelSize)
    {
        if (_tsunamiLayer?.ActiveBounds is null)
            return;

        var (opacity, delay) = _settings.TsunamiFlash.Sample(_tsunamiElapsed.Elapsed.TotalMilliseconds);
        _tsunamiFading = delay == 0;
        if (_tsunamiFading)
            _tsunamiWake.Stop();
        else if (delay is > 0 && !_tsunamiWake.IsEnabled)
        {
            _tsunamiWake.Interval = TimeSpan.FromMilliseconds(Math.Ceiling(delay.Value));
            _tsunamiWake.Start();
        }

        if (opacity <= 0)
            return;
        using var fade = context.PushOpacity(opacity);
        _tsunamiLayer.Render(context, Bounds.Size, _renderCenterWorldX / worldPixelSize,
            _renderCenterWorldY / worldPixelSize, worldPixelSize * _renderTileScale,
            TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
    }

    internal string? LocalCoastCode =>
        Site is { Scale: IntensityRegionScale.JapanShindo } site
            ? _tsunamiLayer?.NearestCode(site.Location.Latitude, site.Location.Longitude, site) : null;

    internal int SetTsunamiAreas(TsunamiArea[] areas)
    {
        var previous = _tsunamiLayer?.ActiveBounds;
        var changed = false;
        var missing = _tsunamiLayer?.SetAreas(areas, out changed) ?? areas.Length;
        if (!changed)
            return missing;
        if (_tsunamiLayer?.ActiveBounds is null)
        {
            _tsunamiElapsed.Reset();
            _tsunamiFading = false;
            _tsunamiWake.Stop();
        }
        else if (previous is null)
        {
            _tsunamiElapsed.Restart();
        }
        if (CanFocusTsunami && previous != _tsunamiLayer?.ActiveBounds)
            TransitionToIdleView(_settings.EarthquakeFocusTransitionSeconds);
        InvalidateVisual();
        return missing;
    }

    private void LoadMap()
    {
        try
        {
            var regionsPath = _settings.IntensityRegionsGeoJsonPath;
            var taiwanPath = _settings.TaiwanRegionsGeoJsonPath;
            var japan = LoadRegions(Strings.JapanRegions, () => GeoJsonLoader.LoadSeismicRegions(regionsPath));
            JapanAreaNames = japan.Regions.DistinctBy(r => r.Code).ToDictionary(r => r.Code, r => r.Name);
            var taiwan = LoadRegions(Strings.TaiwanRegions, () => GeoJsonLoader.LoadTaiwanRegions(taiwanPath));
            var hasTaiwan = taiwan.Regions.Count > 0;
            var counties = LoadRegions(Strings.ChinaCounties, () => TopoJsonSeismicRegionLoader.Load(
                _settings.ChinaCountiesTopoJsonPath,
                _settings.ChinaCountyOffsetLongitude,
                _settings.ChinaCountyOffsetLatitude,
                excludeTaiwan: hasTaiwan));

            var files = GeoJsonLoader.GetBaseMapFiles(_settings.GeoJsonDirectory, regionsPath, taiwanPath);
            var provinces = new List<MapFeature>();
            var prefectures = new List<MapFeature>();
            var features = GeoJsonLoader.LoadBaseMap(files, taiwan.Regions, provinces, prefectures);
            string[] tileSources = hasTaiwan ? [.. files, taiwanPath] : files;
            _tileCache = new VectorTileCache(
                features,
                _settings.TileCacheDirectory,
                tileSources,
                _settings.Ocean,
                _settings.Land,
                _settings.Boundary,
                OnTileReady,
                OnTileFailed);
            var layers = new List<IntensityRegionLayer>();
            if (japan.Regions.Count > 0)
            {
                layers.Add(new IntensityRegionLayer(japan.Regions, _settings, boundaries: prefectures));
            }
            if (counties.Regions.Count > 0)
            {
                CountyNames = counties.Regions.ToDictionary(r => r.Code, r => r.Name);
                layers.Add(new IntensityRegionLayer(counties.Regions, _settings, IntensityRegionScale.ChinaMacroseismic, provinces));
            }
            if (hasTaiwan)
            {
                layers.Add(new IntensityRegionLayer(taiwan.Regions, _settings, IntensityRegionScale.TaiwanCwa));
            }
            _intensityLayers = layers.ToArray();
            UpdateIntensityLayers();
            _baseMapStatus = string.Format(Strings.BaseMapSummary, tileSources.Length, features.Count) +
                             $"{japan.Status}、{counties.Status}、{taiwan.Status}";
            if (_settings.SimulationEnabled || (_settings.WolfxEnabled && _settings.JmaTsunamiEnabled))
                LoadTsunamiLayer();
            UpdateMapStatus();
        }
        catch (Exception exception) when (
            exception is IOException or
                System.Text.Json.JsonException or
                InvalidDataException or
                UnauthorizedAccessException)
        {
            _baseMapStatus = string.Format(Strings.MapUnavailable, exception.Message);
            UpdateMapStatus();
        }
    }

    private void OnTileReady()
    {
        _tilesChanged = true;
        InvalidateVisual();
    }

    private void OnTileFailed(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            MapStatus = string.Format(Strings.TileError, message);
            InvalidateVisual();
        });
    }

    internal bool IsLand(double latitude, double longitude) =>
        _tileCache?.ContainsLand(longitude * VectorTileCache.HalfWorld / 180,
            VectorTileCache.HalfWorld - GetWorldPixelY(latitude, VectorTileCache.WorldWidth)) == true;

    internal Lazy<VirtualOcean>? CreateVirtualOcean()
    {
        if (_tileCache is not { } tiles)
            return null;
        if (_tsunamiLayer is null)
            LoadTsunamiLayer();
        var path = Path.Combine(_settings.GeoJsonDirectory, GeoJsonLoader.TsunamiFile);
        return _tsunamiLayer is null ? null : new Lazy<VirtualOcean>(() => new VirtualOcean(tiles, path));
    }

    private void LoadTsunamiLayer()
    {
        try
        {
            _tsunamiLayer = new TsunamiLayer(Path.Combine(_settings.GeoJsonDirectory, GeoJsonLoader.TsunamiFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Text.Json.JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException)
        {
            _baseMapStatus += string.Format(Strings.TsunamiMapError, ex.Message);
        }
    }

    private void UpdateMapStatus()
    {
        MapStatus = _baseMapStatus;
        if (_settings.Debug && _earthquakes.Length > 0 && _intensityLayers.Length > 0)
        {
            var prefix = _earthquakes.Length > 1 ? string.Format(Strings.CombinedForecast, _earthquakes.Length) : "";
            MapStatus += Environment.NewLine + prefix +
                         string.Join("；", _intensityLayers.Select(layer => layer.ForecastSummary));
        }
    }

    private void UpdateIntensityLayers(bool revision = false, bool japanOnly = false)
    {
        ShowingInformationEstimate = false;
        var changed = false;
        var hasForecast = false;
        foreach (var layer in _intensityLayers)
        {
            var japan = layer.Scale == IntensityRegionScale.JapanShindo;
            if (japanOnly && !japan)
                continue;
            hasForecast |= layer.BandCount > 0;
            var previous = layer.RenderIdentity;
            // An exercise bulletin describes one network only. Avoid presenting
            // overlapping EEW forecasts from other layers as measured shaking.
            if (_virtualObservationScale is { } scale)
                layer.SetEarthquakes(_earthquakes, layer.Scale == scale ? _observations : PendingObservations);
            else
            {
                var useEstimate = _estimateJapanOnly ? japan : _earthquakes.Length == 0;
                var estimate = useEstimate ? _informationEstimate : null;
                layer.SetEarthquakes(_earthquakes, japan ? _observations : null, estimate);
                ShowingInformationEstimate |= estimate is not null && layer.BandCount > 0;
            }
            changed |= previous != layer.RenderIdentity;
        }
        if (!BlinkInformationRing)
            _estimateBlink.Stop();
        if (changed)
        {
            // A base map has no stale forecast and can cover the first alert's build.
            ReleaseBackground(keepBaseMap: true, revision: revision && hasForecast &&
                _intensityLayers.Any(layer => layer.BandCount > 0));
        }
        else if (!revision && _revisionPreviewDeadline != 0)
        {
            ClearPreview();
        }
    }

    private Pen? _dateLinePen;

    private static Pen? CreateDateLinePen(AppSettings settings) =>
        settings.ShowDateLine && settings.DateLineWidth > 0 && settings.DateLineColor.A > 0
            ? new Pen(new SolidColorBrush(settings.DateLineColor), settings.DateLineWidth,
                settings.DateLineDashed ? DashStyle.Dash : null)
            : null;

    // Local mean midnight moves west by one world per UTC day.
    internal static double MidnightWorldX(DateTimeOffset time) =>
        0.5 - time.UtcDateTime.TimeOfDay.Ticks / (double)TimeSpan.TicksPerDay;

    private void DrawDateLine(DrawingContext context, double worldSize, DateTimeOffset time)
    {
        var scale = worldSize * _renderTileScale;
        var x = Bounds.Width / 2 + (MidnightWorldX(time) * worldSize - _renderCenterWorldX) * _renderTileScale;
        var top = Bounds.Height / 2 - _renderCenterWorldY * _renderTileScale;
        var bottom = Math.Min(Bounds.Height, top + scale);
        top = Math.Max(0, top);
        if (bottom <= top)
            return;

        for (x -= Math.Floor(x / scale) * scale; x <= Bounds.Width; x += scale)
            context.DrawLine(_dateLinePen!, new Point(x, top), new Point(x, bottom));
    }

    internal static double GetWorldPixelY(double latitude, double worldPixelSize)
    {
        var clampedLatitude = Math.Clamp(latitude, -85.0511287798066, 85.0511287798066);
        var radians = clampedLatitude * Math.PI / 180;
        var normalizedY = (1 - Math.Asinh(Math.Tan(radians)) / Math.PI) / 2;
        return normalizedY * worldPixelSize;
    }

    internal Point WorldToScreen(double longitude, double latitude)
    {
        var x = (longitude + 180) / 360 * _renderWorldPixelSize;
        while (x - _renderCenterWorldX > _renderWorldPixelSize / 2)
        {
            x -= _renderWorldPixelSize;
        }

        while (x - _renderCenterWorldX < -_renderWorldPixelSize / 2)
        {
            x += _renderWorldPixelSize;
        }

        var y = GetWorldPixelY(latitude, _renderWorldPixelSize);
        return new Point(
            Bounds.Width / 2 + (x - _renderCenterWorldX) * _renderTileScale,
            Bounds.Height / 2 + (y - _renderCenterWorldY) * _renderTileScale);
    }

    private double GetViewportAngularRadius()
    {
        var pixelsPerMeter = _renderWorldPixelSize /
                             VectorTileCache.WorldWidth *
                             _renderTileScale;
        if (pixelsPerMeter <= 0)
        {
            return Math.PI;
        }

        var halfDiagonalPixels = Math.Sqrt(
            Bounds.Width * Bounds.Width +
            Bounds.Height * Bounds.Height) / 2 + WaveVisibilityMarginPixels;
        return Math.Min(
            Math.PI,
            halfDiagonalPixels / (pixelsPerMeter * EarthRadiusMeters));
    }

    internal static double DistanceKm(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        const double radians = Math.PI / 180;
        return EarthRadiusKm * GetCentralAngle(latitude1 * radians, longitude1 * radians,
            latitude2 * radians, longitude2 * radians);
    }

    private static double GetCentralAngle(
        double latitude1,
        double longitude1,
        double latitude2,
        double longitude2)
    {
        var latitudeDelta = latitude2 - latitude1;
        var longitudeDelta = Math.IEEERemainder(longitude2 - longitude1, 2 * Math.PI);
        var sinHalfLatitude = Math.Sin(latitudeDelta / 2);
        var sinHalfLongitude = Math.Sin(longitudeDelta / 2);
        var haversine = sinHalfLatitude * sinHalfLatitude +
                        Math.Cos(latitude1) * Math.Cos(latitude2) *
                        sinHalfLongitude * sinHalfLongitude;
        return 2 * Math.Asin(Math.Sqrt(Math.Clamp(haversine, 0, 1)));
    }

    private SolidColorBrush GetSWaveBrush(Earthquake earthquake)
        => earthquake.IsWarning ? _sWaveWarningBrush : _sWaveBrush;

    private void DrawWave(
        DrawingContext context,
        WavePathState state,
        DateTimeOffset now,
        double viewportAngularRadius, bool reveal = false)
    {
        var earthquake = state.Earthquake;
        var waveAgeSeconds = Math.Max(0, (now - earthquake.OriginTimeUtc).TotalSeconds);
        var travel = WaveTravel.For(earthquake, state.IsPWave);
        var surfaceRadiusKm = travel.Radius(waveAgeSeconds);
        if (surfaceRadiusKm is not double radiusKm)
        {
            return;
        }

        var angularDistance = (radiusKm / EarthRadiusKm) % (2 * Math.PI);
        var effectiveAngularDistance = Math.Min(angularDistance, 2 * Math.PI - angularDistance);
        var (innerKm, centerOpacity) = state.IsPWave
            ? (radiusKm, 0d)
            : travel.ShakingEnd(waveAgeSeconds, state.Duration);
        var innerDistance = innerKm / EarthRadiusKm;
        var centerLatitude = Math.Atan(Math.Sinh(
            Math.PI * (1 - 2 * _renderCenterWorldY / _renderWorldPixelSize)));
        var centerLongitude = _renderCenterWorldX / _renderWorldPixelSize * 2 * Math.PI - Math.PI;
        var epicenterDistance = GetCentralAngle(
            centerLatitude,
            centerLongitude,
            earthquake.Latitude * Math.PI / 180,
            earthquake.Longitude * Math.PI / 180);
        var earthRadiusCorrection = effectiveAngularDistance *
                                    (EarthRadiusMeters / 1000 / EarthRadiusKm - 1);
        // Keep the trailing band visible even after the leading stroke leaves the view.
        var margin = viewportAngularRadius + earthRadiusCorrection;
        if (epicenterDistance > effectiveAngularDistance + margin ||
            epicenterDistance < innerDistance - margin)
        {
            return;
        }

        var worldPixelSize = _renderWorldPixelSize;
        var pixelsPerMeter = worldPixelSize / VectorTileCache.WorldWidth * _renderTileScale;

        var segments = GetWaveSegmentCount(earthquake.Latitude, angularDistance, pixelsPerMeter);
        // Build both edges in the projection pass to avoid stroking many paths
        // on the compositor. Keep normal pen joins for tiny or pole-clipped rings.
        var screenThickness = state.IsPWave ? 2 : 3;
        var fillStroke = _earthquakes.Length >= 2 && angularDistance * EarthRadiusMeters * pixelsPerMeter > 8 &&
                         Math.Abs(earthquake.Latitude) + angularDistance * 180 / Math.PI < 85;
        var halfWidth = fillStroke ? screenThickness * 0.5 / pixelsPerMeter : 0;
        if (state.Geometry is null || state.LastAngularDistance != angularDistance || state.HalfWidth != halfWidth ||
            state.LastInnerDistance != innerDistance || state.Segments != segments)
        {
            state.Geometry = CreateWaveGeometry(state, angularDistance, innerDistance, segments, halfWidth);
            state.HalfWidth = halfWidth;
            state.Segments = segments;
            state.LastAngularDistance = angularDistance;
            state.LastInnerDistance = innerDistance;
        }

        var centerX = _renderCenterWorldX / worldPixelSize * VectorTileCache.WorldWidth -
                      VectorTileCache.HalfWorld;
        var centerY = VectorTileCache.HalfWorld -
                      _renderCenterWorldY / worldPixelSize * VectorTileCache.WorldWidth;
        var earthquakeX = earthquake.Longitude * Math.PI / 180 * EarthRadiusMeters;
        var worldOffsetX = Math.Round((centerX - earthquakeX) / VectorTileCache.WorldWidth) *
                           VectorTileCache.WorldWidth;
        var geometryBounds = state.Geometry.Bounds;
        var screenLeft = Bounds.Width / 2 +
                         (geometryBounds.Left + worldOffsetX - centerX) * pixelsPerMeter;
        var screenRight = Bounds.Width / 2 +
                          (geometryBounds.Right + worldOffsetX - centerX) * pixelsPerMeter;
        var screenTop = Bounds.Height / 2 -
                        (geometryBounds.Bottom - centerY) * pixelsPerMeter;
        var screenBottom = Bounds.Height / 2 -
                           (geometryBounds.Top - centerY) * pixelsPerMeter;
        if (screenRight < -WaveVisibilityMarginPixels ||
            screenLeft > Bounds.Width + WaveVisibilityMarginPixels ||
            screenBottom < -WaveVisibilityMarginPixels ||
            screenTop > Bounds.Height + WaveVisibilityMarginPixels)
        {
            return;
        }

        var brush = reveal ? SourceWave : state.IsPWave ? _pWaveBrush : GetSWaveBrush(earthquake);
        if (!fillStroke && (state.ScaledPen is null || !ReferenceEquals(state.ScaledPen.Brush, brush) ||
            Math.Abs(pixelsPerMeter - state.PenScale) / state.PenScale > 0.01))
        {
            state.ScaledPen = new Pen(brush, screenThickness / pixelsPerMeter);
            state.PenScale = pixelsPerMeter;
        }

        using (context.PushTransform(new Matrix(
            pixelsPerMeter,
            0,
            0,
            -pixelsPerMeter,
            Bounds.Width / 2 + (worldOffsetX - centerX) * pixelsPerMeter,
            Bounds.Height / 2 + centerY * pixelsPerMeter)))
        {
            if (state.Fade is { } fade && innerDistance < angularDistance)
                context.Custom(fade.CreateDrawOperation(geometryBounds, brush.Color, centerOpacity,
                    pixelsPerMeter, _waveGradients));
            if (fillStroke)
                context.DrawGeometry(brush, null, state.Geometry);
            else
                context.DrawGeometry(null, state.ScaledPen, state.Geometry);
        }
    }

    private static int GetWaveSegmentCount(double latitude, double radius, double pixelsPerMeter)
    {
        // Bound the deviation from a chord, rather than subdividing long, nearly
        // straight arcs every few pixels. Include Mercator stretching at the
        // poleward edge and the change in scale across the circle.
        var extreme = Math.Abs(latitude) * Math.PI / 180 + radius;
        if (extreme >= 85.0511287798066 * Math.PI / 180)
            return WaveSegmentCounts[^1];
        var (sin, cos) = Math.SinCos(extreme);
        var projected = radius / cos;
        var curvature = pixelsPerMeter * EarthRadiusMeters * projected * (1 + sin * projected);
        // Linear interpolation error <= max |p''| * (2 pi / n)^2 / 8.
        var requiredSquared = curvature * (Math.PI * Math.PI / (2 * MaximumWaveChordError));
        foreach (var count in WaveSegmentCounts)
            if (count * count >= requiredSquared)
                return count;
        return WaveSegmentCounts[^1];
    }

    private static StreamGeometry CreateWaveGeometry(
        WavePathState state,
        double angularDistance,
        double innerDistance,
        int segmentCount,
        double halfWidth)
    {
        var earthquake = state.Earthquake;
        var latitude1 = earthquake.Latitude * Math.PI / 180;
        var longitude1 = earthquake.Longitude * Math.PI / 180;
        var sinLatitude1 = Math.Sin(latitude1);
        var cosLatitude1 = Math.Cos(latitude1);
        var outer = Math.SinCos(angularDistance);
        var hasFade = !state.IsPWave && innerDistance < angularDistance;
        var inner = hasFade ? Math.SinCos(innerDistance) : default;
        var bearingStride = WaveBearings.Length / segmentCount;
        var geometry = new StreamGeometry();
        // A front enclosing a pole crosses the longitude cut opposite the epicenter.
        // Sample both sides of each meridian separately instead of closing across the map.
        var split = Math.Abs(latitude1) + angularDistance >= Math.PI / 2;
        var samples = split ? segmentCount + 2 : segmentCount;
        if (hasFade && state.Fade?.Segments != samples)
            state.Fade = new SWaveFade(samples, split);

        Point Project((double Sin, double Cos) bearing, (double Sin, double Cos) distance)
        {
            var sinLatitude = Math.Clamp(sinLatitude1 * distance.Cos +
                                        cosLatitude1 * distance.Sin * bearing.Cos, -1, 1);
            var longitude = longitude1 + Math.Atan2(
                bearing.Sin * distance.Sin * cosLatitude1,
                distance.Cos - sinLatitude1 * sinLatitude);
            // atan2 already gives a longitude offset within half a world of the epicenter.
            var y = Math.Clamp(Math.Atanh(sinLatitude), -Math.PI, Math.PI);
            return new Point(longitude * EarthRadiusMeters, y * EarthRadiusMeters);
        }

        using (var path = geometry.Open())
        {
            Span<Point> outside = stackalloc Point[samples];
            Span<Point> inside = halfWidth > 0 ? stackalloc Point[segmentCount] : [];
            if (halfWidth > 0)
                path.SetFillRule(FillRule.EvenOdd);

            // Mercator preserves east/west symmetry. Project one half of each
            // geodesic, including both meridians, and reflect in world space.
            var twiceCenterX = 2 * longitude1 * EarthRadiusMeters;
            Point Mirror(Point point) => new(twiceCenterX - point.X, point.Y);
            var center = hasFade && innerDistance == 0 ? Project(WaveBearings[0], inner) : default;
            for (var index = 0; index <= segmentCount / 2; index++)
            {
                var bearing = WaveBearings[index * bearingStride];
                if (index == 0 || index == segmentCount / 2)
                    bearing.Sin = 0;
                var point = Project(bearing, outer);
                // A split front has two distinct endpoints at the cut.
                var mirror = split ? samples - 1 - index : index == 0 ? 0 : samples - index;
                if (hasFade)
                {
                    var back = innerDistance == 0 ? center : Project(bearing, inner);
                    state.Fade!.SetPair(index, point, back);
                    if (mirror != index)
                        state.Fade.SetPair(mirror, Mirror(point), Mirror(back));
                }
                if (halfWidth > 0)
                {
                    // The projected radial derivative is normal to the ring
                    // (Mercator is conformal). Its common scale cancels out.
                    var radial = new Vector(cosLatitude1 * bearing.Sin,
                        cosLatitude1 * outer.Cos * bearing.Cos - sinLatitude1 * outer.Sin);
                    var offset = radial * (halfWidth / radial.Length);
                    inside[index] = point - offset;
                    if (mirror != index)
                        inside[mirror] = Mirror(inside[index]);
                    point += offset;
                }
                outside[index] = point;
                if (mirror != index)
                    outside[mirror] = Mirror(point);
            }

            var length = split ? samples / 2 : samples;
            for (var start = 0; start < samples; start += length)
            {
                path.BeginFigure(outside[start], halfWidth > 0);
                for (var i = start + 1; i < start + length; i++)
                    path.LineTo(outside[i]);
                path.EndFigure(!split);
            }
            if (halfWidth > 0)
            {
                path.BeginFigure(inside[0], true);
                for (int i = segmentCount - 1; i > 0; i--)
                    path.LineTo(inside[i]);
                path.EndFigure(true);
            }
        }

        return geometry;
    }

    private void DrawEpicenter(
        DrawingContext context,
        Earthquake earthquake,
        bool isRedVisible,
        DateTimeOffset now)
    {
        var epicenter = WorldToScreen(earthquake.Longitude, earthquake.Latitude);
        DrawWaveArrivalProgress(context, earthquake, epicenter, now);
        if (!isRedVisible)
        {
            return;
        }

        var firstStart = new Point(epicenter.X - EpicenterMarkerRadius, epicenter.Y - EpicenterMarkerRadius);
        var firstEnd = new Point(epicenter.X + EpicenterMarkerRadius, epicenter.Y + EpicenterMarkerRadius);
        var secondStart = new Point(epicenter.X - EpicenterMarkerRadius, epicenter.Y + EpicenterMarkerRadius);
        var secondEnd = new Point(epicenter.X + EpicenterMarkerRadius, epicenter.Y - EpicenterMarkerRadius);

        context.DrawLine(EpicenterOutlinePen, firstStart, firstEnd);
        context.DrawLine(EpicenterOutlinePen, secondStart, secondEnd);
        context.DrawLine(EpicenterPen, firstStart, firstEnd);
        context.DrawLine(EpicenterPen, secondStart, secondEnd);
    }

    private void DrawInformationEpicenter(
        DrawingContext context,
        EarthquakeInformation information)
    {
        var epicenter = WorldToScreen(information.Longitude, information.Latitude);
        if (BlinkInformationRing)
        {
            // The continuous color stroke covers the middle of the dashed outline.
            _estimatedRing ??= CreateEstimatedRing();
            using var transform = context.PushTransform(Matrix.CreateTranslation(epicenter.X, epicenter.Y));
            context.DrawGeometry(null, InformationEpicenterOutlinePen, _estimatedRing);
        }
        else
        {
            context.DrawEllipse(null, InformationEpicenterOutlinePen, epicenter, EpicenterMarkerRadius, EpicenterMarkerRadius);
        }
        context.DrawEllipse(null, _informationEpicenterPen, epicenter, EpicenterMarkerRadius, EpicenterMarkerRadius);
    }

    private static StreamGeometry CreateEstimatedRing()
    {
        const int segments = 8;
        const double step = Math.Tau / segments;
        static Point At(double angle) => new(EpicenterMarkerRadius * Math.Cos(angle), EpicenterMarkerRadius * Math.Sin(angle));

        var ring = new StreamGeometry();
        using var path = ring.Open();
        var radius = new Size(EpicenterMarkerRadius, EpicenterMarkerRadius);
        for (var i = 0; i < segments; i++)
        {
            path.BeginFigure(At(i * step), false);
            path.ArcTo(At((i + 0.6) * step), radius, 0, false, SweepDirection.Clockwise);
            path.EndFigure(false);
        }
        return ring;
    }

    private Pen GetInformationEpicenterPen(EarthquakeInformation information)
    {
        var shindo = information.UsesShindo;
        var band = shindo
            ? Shindo.GetBand(Shindo.Parse(information.MaximumIntensity))
            : AppSettings.ParseChinaIntensity(information.MaximumIntensity).Band;
        if (band is not > 0)
            return DefaultInformationEpicenterPen;
        var color = shindo ? _settings.GetIntensityColor(band.Value) : _settings.GetChinaIntensityColor(band.Value);
        return new Pen(new SolidColorBrush(color), DefaultInformationEpicenterPen.Thickness);
    }

    private void DrawWaveArrivalProgress(
        DrawingContext context,
        Earthquake earthquake,
        Point epicenter,
        DateTimeOffset now)
    {
        var depthKm = Math.Max(0, earthquake.DepthKm);
        if (depthKm <= 0)
        {
            return;
        }

        var ageSeconds = Math.Max(0, (now - earthquake.OriginTimeUtc).TotalSeconds);
        var left = epicenter.X + EpicenterMarkerRadius + 6;
        var top = epicenter.Y - EpicenterMarkerRadius;
        var pProgress = WaveTravel.For(earthquake, true).Progress(ageSeconds);
        if (pProgress < 1)
        {
            DrawWaveArrivalProgressBar(
                context,
                left,
                top,
                pProgress,
                _pWaveBrush);
        }

        var sProgress = WaveTravel.For(earthquake, false).Progress(ageSeconds);
        if (sProgress < 1)
        {
            DrawWaveArrivalProgressBar(
                context,
                left + WaveProgressBarWidth + WaveProgressBarSpacing,
                top,
                sProgress,
                GetSWaveBrush(earthquake));
        }
    }

    private static void DrawWaveArrivalProgressBar(
        DrawingContext context,
        double left,
        double top,
        double progress,
        IBrush waveBrush)
    {
        var bounds = new Rect(left, top, WaveProgressBarWidth, WaveProgressBarHeight);
        context.DrawRectangle(WaveProgressBackgroundBrush, WaveProgressBorderPen, bounds);
        var fillHeight = (WaveProgressBarHeight - 2) * Math.Clamp(progress, 0, 1);
        context.DrawRectangle(
            waveBrush,
            null,
            new Rect(
                left + 1,
                top + 1 + (WaveProgressBarHeight - 2) - fillHeight,
                WaveProgressBarWidth - 2,
                fillHeight));
    }

    private static string FormatWaveStatus(WaveTravel.Curve curve, double seconds)
        => curve.Radius(seconds) is double radius ? $"{radius:F0} km" : string.Format(Strings.WaveUnderground, curve.Progress(seconds));

    private static (double Sin, double Cos)[] CreateWaveBearings(int count)
    {
        var bearings = new (double Sin, double Cos)[count];
        for (var index = 0; index < bearings.Length; index++)
        {
            var bearing = 2 * Math.PI * index / bearings.Length;
            bearings[index] = (Math.Sin(bearing), Math.Cos(bearing));
        }

        return bearings;
    }

    private sealed record CameraTransition(
        double StartLatitude,
        double StartLongitude,
        double StartZoom,
        double TargetLatitude,
        double TargetLongitude,
        double TargetZoom,
        bool FollowEarthquakeZoom,
        DateTimeOffset StartedAt,
        double DurationSeconds);

    private sealed record WavePathState(Earthquake Earthquake, bool IsPWave)
    {
        public ShakingDuration Duration { get; } = IsPWave ? default : new ShakingDuration(Earthquake);
        public SWaveFade? Fade { get; set; }
        public int Segments { get; set; }
        public double HalfWidth { get; set; }
        public double LastInnerDistance { get; set; }
        public StreamGeometry? Geometry { get; set; }
        public double LastAngularDistance { get; set; }
        public Pen? ScaledPen { get; set; }
        public double PenScale { get; set; }
    }

    private void DrawMapPlaceholder(DrawingContext context)
    {
        var pen = new Pen(new SolidColorBrush(Color.Parse("#183240")), 1);
        for (var longitude = 0; longitude <= 360; longitude += 30)
        {
            var x = Bounds.Width * longitude / 360;
            context.DrawLine(pen, new Point(x, 0), new Point(x, Bounds.Height));
        }

        for (var latitude = 0; latitude <= 180; latitude += 30)
        {
            var y = Bounds.Height * latitude / 180;
            context.DrawLine(pen, new Point(0, y), new Point(Bounds.Width, y));
        }
    }
}
