using Avalonia;
using Avalonia.Controls;
using System.Diagnostics;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;
using QuakeO.Services;

namespace QuakeO.Views;

public partial class MainWindow : Window
{
    private static readonly TimeSpan IdleUpdateInterval = TimeSpan.FromMilliseconds(100);

    private AppSettings _settings;
    private readonly ReplayClock _clock;
    private readonly DispatcherTimer _timer;
    private readonly List<Earthquake> _earthquakes = new();
    private readonly List<EarthquakeLifecycle> _earthquakeLifecycles = new();
    private readonly Stopwatch _statusStopwatch = Stopwatch.StartNew();
    private readonly EarthquakeAudioService _audio;
    private CancellationTokenSource? _wolfxCancellation;
    private Task? _wolfxTask;
    private CancellationTokenSource? _flashCancellation;
    private Task? _flashTask;
    private readonly JmaFlashHistory _flashHistory = new();
    private CancellationTokenSource? _kyoshinCancellation;
    private Task? _kyoshinTask;
    private KyoshinFrame? _latestStations;
    private KyoshinFrame? _shownStations;
    private string _stationStatus = "";
    private WolfxEewClient? _wolfxClient;
    private Func<string, Task>? _commandSender;
    private bool _sendingCommand;
    private TsunamiReport? _tsunami;
    private TsunamiReport? _simulatedTsunami;
    private TsunamiSimulationDialog? _tsunamiDialog;
    private TsunamiSoundState _simulationSounds = new();
    private readonly TsunamiSoundState _tsunamiSounds = new();
    private TsunamiStatus _tsunamiStatus = TsunamiStatus.Pending;
    private DateTimeOffset? _latestTsunamiIssue;
    private readonly DispatcherTimer _alertWindowTimer = new();
    private bool _restoreTopmost;
    private bool _retryActivation;
    private bool _closed;
    private SimulationDialog? _simulationDialog;
    private Window? _pickOwner;
    private EarthquakeInformation? _focusedEarthquakeInformation;
    private bool _viewingHistory;
    private CancellationTokenSource? _observationRequest;
    private long _informationStartedAt;
    private const int ReconnectNoticeThreshold = 3;
    private bool _invalidWolfxAddress;
    private volatile bool _stationFailed;
    private volatile bool _jmaFailed;
    private (bool Wolfx, bool Stations, bool Jma) _offline;
    private long _lastDisplaySecond = long.MinValue;
    private string _audioStatus = string.Empty;
    private bool _f9IsDown;
    private int _focusedEarthquakeIndex = -1;
    private DateTimeOffset _nextFocusChangeAt;
    private MapCanvas _map = null!;
    private Control[] _cameraPanels = [];
    private TextBlock _mapStatus = null!;
    private TextBlock _debugStatus = null!;

    public MainWindow() : this(AppSettings.Load(AppContext.BaseDirectory))
    {
    }

    public MainWindow(AppSettings settings)
    {
        _settings = settings;
        _clock = new ReplayClock(settings.WolfxReplay);
        _audio = new EarthquakeAudioService(
            Path.Combine(AppContext.BaseDirectory, "SFX"),
            message => Dispatcher.UIThread.Post(() =>
            {
                _audioStatus = message;
                UpdateDebugStatus();
            }));
        _audio.Muted = settings.MutedSounds;
        InitializeComponent();
        History.ApplySettings(settings);
        History.Selected += information =>
        {
            if (!_closed && _earthquakes.Count == 0)
                ShowInformation(information, fromHistory: true);
        };
        EarthquakePanel.Tapped += (_, e) =>
        {
            if (_focusedEarthquakeInformation is null)
                return;
            e.Handled = true;
            DismissInformation();
        };
        ReplayCommandInput.AddHandler(InputElement.KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ReplayCancel.Click += (_, _) => CloseReplayCommand();
        ReplaySend.Click += async (_, _) => await SendReplayCommandAsync();
        using (var iconStream = AssetLoader.Open(new Uri("avares://QuakeO/QuakeO.png")))
        {
            Icon = new WindowIcon(iconStream);
        }

        _map = this.FindControl<MapCanvas>("Map")!;
        _map.EventClock = _clock.WaveClock;
        _map.ConfigureLocation(settings);
        ConfigureCameraPanels();
        DebugPanel.IsVisible = settings.Debug;
        ClockRow.IsVisible = !settings.Debug;
        if (!settings.Debug)
            UpdateClock(_clock.GetUtcNow());
        ReplayTimeText.IsVisible = settings.WolfxReplay;
        _map.PointPicked += OnPointPicked;
        FpsText.IsVisible = settings.ShowFps;
        TsunamiPanel.ReservationChanged += UpdateHistoryInset;
        FpsText.SizeChanged += (_, _) => UpdateHistoryInset();
        _mapStatus = this.FindControl<TextBlock>("MapStatusText")!;
        _debugStatus = this.FindControl<TextBlock>("DebugStatusText")!;
        PopulateIntensityLegend();
        _mapStatus.Text = _map.MapStatus;
        if (!settings.Fullscreen)
        {
            WindowState = WindowState.Normal;
            WindowDecorations = Avalonia.Controls.WindowDecorations.Full;
        }

        _alertWindowTimer.Tick += AlertWindowTick;
        _timer = new DispatcherTimer { Interval = IdleUpdateInterval };
        _timer.Tick += (_, _) =>
        {
            var now = _clock.GetUtcNow();
            if (_kyoshinTask is not null)
                UpdateStations();
            var waveNow = _clock.WaveClock.GetUtcNow();
            UpdateLocalAlerts(waveNow);
            AdvanceEarthquakeLifecycle(waveNow);
            if (_simulatedTsunami is null && _tsunami is not null && _tsunami.StatusAt(now) != _tsunamiStatus)
                ShowTsunami(_tsunami, now);
            else
                TsunamiPanel.Advance(now);
            UpdateConnectionNotice();
            if (!_settings.Debug || (ReplayTimeText.IsVisible && !_settings.WolfxReplay))
                UpdateClock(now);
            if (_settings.Debug && _mapStatus.Text != _map.MapStatus)
            {
                _mapStatus.Text = _map.MapStatus;
            }

            if (_settings.ShowFps || (_settings.Debug && _settings.WolfxReplay))
                UpdateStatusCounters();
            AdvanceEarthquakeFocus();
        };
        _timer.Start();
        Opened += OnOpened;
        Closed += OnClosed;
        KeyDown += OnKeyDown;
        KeyDown += OnClearSimulationsKeyDown;
        KeyUp += OnKeyUp;
    }

    private bool _exiting;

    internal string? StartupError { get; set; }

    internal void ConfigureLaunch(bool autoStarted)
    {
        if (!autoStarted || !_settings.AutoStart || !_settings.MinimizeOnAutoStart)
            return;
        // Minimize before Show so Opened still starts the feeds without taking focus.
        ShowActivated = false;
        WindowState = WindowState.Minimized;
        PropertyChanged += OnFirstRestore;
    }

    private void OnFirstRestore(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != WindowStateProperty || WindowState == WindowState.Minimized)
            return;
        PropertyChanged -= OnFirstRestore;
        ShowActivated = true;
        if (_settings.Fullscreen)
            WindowState = WindowState.FullScreen;
    }

    internal void EnableTray(TrayIcon tray)
    {
        Closing += (_, e) => OnTrayClosing(tray, e);
        AddHandler(InputElement.KeyDownEvent, OnExitShortcut,
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void OnExitShortcut(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F4 || !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            return;
        e.Handled = true;
        ExitApplication();
    }

    private void OnTrayClosing(TrayIcon tray, WindowClosingEventArgs e)
    {
        if (_exiting || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
            return;
        if (!e.IsProgrammatic && CloseShortcut.IsAltF4Down())
        {
            _exiting = true;
            return;
        }
        e.Cancel = true;
        _settingsWindow?.Close();
        _simulationDialog?.Close();
        _tsunamiDialog?.Close();
        if (tray.IsVisible && tray.NativeMenuExporter is not null)
            Hide();
        else
            WindowState = WindowState.Minimized;
    }

    internal void ExitApplication()
    {
        if (_closed || _exiting)
            return;
        _exiting = true;
        Close();
    }

    internal void RestoreFromTray()
    {
        if (_closed || _exiting)
            return;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = _settings.Fullscreen ? WindowState.FullScreen : WindowState.Normal;
        Activate();
    }

    private void UpdateHistoryInset()
    {
        var top = FpsText.IsVisible ? 32 + FpsText.Bounds.Height + FpsText.Margin.Bottom : 0;
        if (TsunamiPanel.ReservedHeight > 0)
            top = Math.Max(32, top) + Math.Ceiling(TsunamiPanel.ReservedHeight) + 6;
        History.Margin = new Thickness(0, top, 0, 0);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_pickOwner is { } picker && e.Key is Key.Escape or Key.F1 or Key.F9)
        {
            e.Handled = true;
            CancelMapPick(picker);
            if (IsVisible)
                picker.Show(this);
            return;
        }
        if (e.Key == Key.F1)
        {
            e.Handled = true;
            OpenSettings();
            return;
        }
        if (ReplayCommandPanel.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseReplayCommand();
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _ = SendReplayCommandAsync();
            }
            return;
        }
        if (_pickOwner is null && e.Key == Key.Enter && _wolfxClient?.ReplaySender is { } senderForConnection)
        {
            e.Handled = true;
            _commandSender = senderForConnection;
            ReplayCommandHint.Text = Strings.ReplayHint;
            ReplayCommandPanel.IsVisible = true;
            ReplayCommandInput.Focus();
            return;
        }
        if (e.Key == Key.F12)
        {
            e.Handled = true;
            _tsunamiDialog?.Close();
            ClearSimulatedTsunami();
            return;
        }
        if (e.Key == Key.F11)
        {
            e.Handled = true;
            OpenTsunamiSimulation();
            return;
        }
        if (e.Key != Key.F9)
        {
            return;
        }

        e.Handled = true;
        if (_f9IsDown)
        {
            return;
        }

        if (_simulationDialog is not null)
        {
            e.Handled = true;
            return;
        }

        _f9IsDown = true;
        if (!_settings.SimulationEnabled)
        {
            _debugStatus.Text = Strings.SimulationDisabled;
            return;
        }

        var dialog = new SimulationDialog(_settings) { EventClock = _clock.WaveClock };
        dialog.KeyDown += OnClearSimulationsKeyDown;
        _simulationDialog = dialog;
        dialog.MapPickRequested += (_, _) => BeginMapPick(dialog);
        dialog.Closed += (_, _) =>
        {
            CancelMapPick(dialog);
            if (ReferenceEquals(_simulationDialog, dialog))
            {
                _simulationDialog = null;
            }

            if (dialog.CreatedEarthquake is { } earthquake)
            {
                QueueEarthquake(earthquake);
                _debugStatus.Text = Strings.SimulationStarted;
            }
        };
        dialog.Show(this);
        _f9IsDown = false;
    }

    private void CloseReplayCommand()
    {
        if (_sendingCommand)
            return;
        ReplayCommandPanel.IsVisible = false;
        ReplayCommandInput.Text = string.Empty;
        _commandSender = null;
        Focus();
    }

    private async Task SendReplayCommandAsync()
    {
        if (_sendingCommand || _commandSender is not { } send)
            return;
        var text = ReplayCommandInput.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            ReplayCommandHint.Text = Strings.ReplayEmpty;
            ReplayCommandInput.Focus();
            return;
        }
        if (!ReferenceEquals(send, _wolfxClient?.ReplaySender))
        {
            ReplayCommandHint.Text = Strings.ReplayDisconnected;
            return;
        }
        _sendingCommand = true;
        ReplaySend.IsEnabled = ReplayCancel.IsEnabled = false;
        ReplayCommandInput.IsReadOnly = true;
        ReplayCommandHint.Text = Strings.Sending;
        try
        {
            await send(text);
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or
                                   InvalidOperationException or OperationCanceledException or IOException)
        {
            ReplayCommandHint.Text = Strings.SendFailed;
            return;
        }
        finally
        {
            _sendingCommand = false;
            ReplayCommandInput.IsReadOnly = false;
            ReplaySend.IsEnabled = ReplayCancel.IsEnabled = true;
        }
        CloseReplayCommand();
        UpdateDebugStatus();
        _debugStatus.Text += (_debugStatus.Text?.Length > 0 ? "；" : "") + Strings.ReplaySent;
    }

    private void BeginMapPick(Window owner)
    {
        if (_pickOwner is { } previous)
        {
            CancelMapPick(previous);
            previous.Show(this);
        }
        _pickOwner = owner;
        _map.BeginPointPicking();
        PickHintText.Text = owner is SettingsWindow
            ? Strings.PickSite
            : Strings.PickEpicenter;
        PickHint.IsVisible = true;
        History.IsVisible = false;
        ConnectionNotice.IsVisible = false;
        owner.Hide();
        if (IsVisible)
            Activate();
    }

    private void CancelMapPick(Window owner)
    {
        if (!ReferenceEquals(_pickOwner, owner))
            return;
        _map.CancelPointPicking();
        _pickOwner = null;
        PickHint.IsVisible = false;
        History.IsVisible = true;
    }

    private void OnPointPicked(double latitude, double longitude)
    {
        if (_pickOwner is not { } owner)
            return;
        CancelMapPick(owner);
        if (owner is SettingsWindow settings)
            settings.SetPickedLocation(latitude, longitude);
        else if (owner is SimulationDialog simulation)
            simulation.SetPickedCoordinates(latitude, longitude);
        if (IsVisible)
            owner.Show(this);
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F9)
        {
            _f9IsDown = false;
        }
    }

    private void OnClearSimulationsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F10)
        {
            return;
        }

        e.Handled = true;
        var removed = 0;
        var focusRemoved = false;
        for (var index = _earthquakes.Count - 1; index >= 0; index--)
        {
            if (_earthquakes[index].Source != EarthquakeSource.Simulation)
            {
                continue;
            }

            focusRemoved |= RemoveEarthquakeEntry(index);
            removed++;
        }

        if (removed > 0)
        {
            RefreshAfterRemoval(focusRemoved);
            _debugStatus.Text = string.Format(Strings.SimulationsCleared, removed);
        }
    }

    private void RemoveEarthquake(string eventId)
    {
        _audio.Play(EarthquakeSound.Cancelled);
        var index = _earthquakes.FindIndex(item => item.EventId == eventId);
        if (index < 0)
        {
            return;
        }

        RemoveEarthquakeAt(index);
    }

    private void RemoveEarthquakeAt(int index)
    {
        var focusRemoved = RemoveEarthquakeEntry(index);
        RefreshAfterRemoval(focusRemoved, index);
    }

    private bool RemoveEarthquakeEntry(int index)
    {
        _earthquakes.RemoveAt(index);
        if (_earthquakes.Count == 0)
        {
            History.SetAlertActive(false, _settings);
            _clock.SetWavesActive(false);
        }
        _earthquakeLifecycles.RemoveAt(index);
        if (index == _focusedEarthquakeIndex)
        {
            _focusedEarthquakeIndex = -1;
            return true;
        }

        if (index < _focusedEarthquakeIndex)
        {
            _focusedEarthquakeIndex--;
        }

        return false;
    }

    private void RefreshAfterRemoval(bool focusRemoved, int? nextIndex = null)
    {
        UpdateLocalAlerts(_clock.WaveClock.GetUtcNow());
        // Refresh the map once, even when F10 removes several simulations.
        if (_earthquakes.Count == 0 && _focusedEarthquakeInformation is null)
        {
            _focusedEarthquakeIndex = -1;
            _map.ClearEarthquake();
            ShowIdleEarthquakeDisplay();
            return;
        }

        _map.SetEarthquakes(_earthquakes);
        if (_focusedEarthquakeInformation is not null)
        {
            if (focusRemoved)
            {
                _map.ClearFocusedEarthquake();
            }

            return;
        }

        if (focusRemoved)
        {
            var index = nextIndex ?? _earthquakes.FindIndex(earthquake => earthquake.IsWarning);
            FocusEarthquake(Math.Clamp(index, 0, _earthquakes.Count - 1), smoothTransition: true);
        }
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        // Showing a hidden window raises Opened again. Keep the existing feeds.
        Opened -= OnOpened;
        if (_settings.JmaFlashEnabled)
        {
            _flashCancellation = new CancellationTokenSource();
            var token = _flashCancellation.Token;
            _flashTask = Task.Run(() => new JmaFlashFeed(JmaObservations.Http).RunAsync(
                info => Dispatcher.UIThread.Post(() => FocusEarthquakeInformation(info)),
                failed => _jmaFailed = failed, token));
        }
        if (_settings.KyoshinMonitorEnabled)
        {
            _kyoshinCancellation = new CancellationTokenSource();
            var token = _kyoshinCancellation.Token;
            _kyoshinTask = Task.Run(async () =>
            {
                using var http = KyoshinMonitor.CreateClient();
                var monitor = new KyoshinMonitor(http, KyoshinMonitor.LoadReference());
                await monitor.RunAsync(frame =>
                {
                    Volatile.Write(ref _latestStations, frame);
                    _stationFailed = false;
                }, message =>
                {
                    _stationFailed = true;
                    if (!_settings.Debug)
                        return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_closed || !_stationFailed)
                            return;
                        _stationStatus = string.Format(Strings.MonitorRetry, message);
                        UpdateDebugStatus();
                    });
                }, token);
            });
        }
        if (_settings.WolfxEnabled)
        {
            try
            {
                var client = new WolfxEewClient(
                    _settings.WolfxWebSocketUrl,
                    _settings.WolfxReplyToHeartbeat,
                    _settings.WolfxMaxAlertAgeSeconds,
                    _settings.WolfxValidateAlertTime,
                    _clock,
                    earthquake => Dispatcher.UIThread.Post(() => QueueEarthquake(earthquake)),
                    information => Dispatcher.UIThread.Post(() => FocusEarthquakeInformation(information)),
                    eventId => Dispatcher.UIThread.Post(() => RemoveEarthquake(eventId)),
                    status => Dispatcher.UIThread.Post(() =>
                    {
                        if (_settings.Debug && _wolfxClient?.IsConnected != true)
                        {
                            ConnectionDetail.Text = status;
                            ConnectionDetail.IsVisible = true;
                        }
                        UpdateConnectionNotice();
                    }),
                    _settings.JmaTsunamiEnabled
                        ? report => Dispatcher.UIThread.Post(() => ReceiveTsunami(report))
                        : null,
                    entries => Dispatcher.UIThread.Post(() =>
                    {
                        if (!_closed)
                            History.Record(_settings, entries);
                    }));
                _wolfxClient = client;
                _wolfxCancellation = new CancellationTokenSource();
                _wolfxTask = Task.Run(() => client.RunAsync(_wolfxCancellation.Token));
            }
            catch (ArgumentException)
            {
                ConnectionHint.Text = Strings.InvalidEndpointHint;
                _invalidWolfxAddress = true;
                UpdateConnectionNotice();
            }
        }

        UpdateDebugStatus();
    }

    private void OpenTsunamiSimulation()
    {
        if (_tsunamiDialog is not null)
        {
            _tsunamiDialog.Activate();
            return;
        }
        if (!_settings.SimulationEnabled || _map.TsunamiNames is not { } names)
        {
            _debugStatus.Text = _settings.SimulationEnabled ? Strings.MissingTsunamiMap : Strings.SimulationUnavailable;
            return;
        }
        if (_tsunami?.StatusAt(_clock.GetUtcNow()) == TsunamiStatus.Active)
        {
            _debugStatus.Text = Strings.ActiveTsunami;
            return;
        }
        var dialog = new TsunamiSimulationDialog(names, _simulatedTsunami, _clock, _settings.ShowTsunamiForecast, report =>
        {
            var now = _clock.GetUtcNow();
            _simulatedTsunami = report;
            NotifyTsunami(_simulationSounds, report, now);
            ShowTsunami(report, now);
        }, ClearSimulatedTsunami);
        _tsunamiDialog = dialog;
        dialog.Closed += (_, _) => _tsunamiDialog = null;
        dialog.Show(this);
    }

    private void ClearSimulatedTsunami()
    {
        if (_simulatedTsunami is null)
            return;
        _simulatedTsunami = null;
        _simulationSounds = new();
        _audio.Play(EarthquakeSound.TsunamiClear);
        if (_tsunami is not null)
            ShowTsunami(_tsunami, _clock.GetUtcNow());
        else
        {
            _map.SetTsunamiAreas([]);
            TsunamiPanel.Clear();
            _tsunamiStatus = TsunamiStatus.Pending;
        }
    }

    private void ReceiveTsunami(TsunamiReport report)
    {
        if (_settings.WolfxReplay)
        {
            report = report with { IsReplay = true };
        }
        else
        {
            if (report.IssuedAt < _latestTsunamiIssue)
                return;
            _latestTsunamiIssue = report.IssuedAt ?? _latestTsunamiIssue;
        }
        var now = _clock.GetUtcNow();
        // Wolfx renews the trust deadline even when JMA has issued no new bulletin.
        var unchanged = _tsunami?.SameBulletin(report) == true && _tsunamiStatus == report.StatusAt(now);
        NotifyTsunami(_tsunamiSounds, report, now);
        _tsunami = report;
        if (report.StatusAt(now) == TsunamiStatus.Active)
        {
            _tsunamiDialog?.Close();
            unchanged &= _simulatedTsunami is null;
            _simulatedTsunami = null;
            _simulationSounds = new();
        }
        if (_simulatedTsunami is not null)
            return;
        if (!unchanged)
            ShowTsunami(report, now);
    }

    private void NotifyTsunami(TsunamiSoundState state, TsunamiReport report, DateTimeOffset now)
    {
        if (state.Accept(report, now) is not { } sound)
            return;
        if (_settings.PopupOnTsunamiWarning && sound == EarthquakeSound.TsunamiAlert)
            WakeForAlert();
        _audio.Play(sound);
    }

    private void ShowTsunami(TsunamiReport report, DateTimeOffset now)
    {
        _tsunamiStatus = report.StatusAt(now);
        var areas = report.VisibleAreas(_tsunamiStatus, _settings.ShowTsunamiForecast);
        var missing = _map.SetTsunamiAreas(areas);
        TsunamiPanel.Update(_settings, report, _tsunamiStatus, areas, missing, _simulatedTsunami is not null, now);
    }

    private void UpdateStations()
    {
        var frame = Volatile.Read(ref _latestStations);
        if (frame is not null && frame.IsStale(DateTimeOffset.UtcNow))
            frame = null;
        if (ReferenceEquals(frame, _shownStations))
            return;
        _shownStations = frame;
        _map.SetKyoshinFrame(frame);
        if (!_settings.Debug)
            return;
        _stationStatus = frame is null ? Strings.MonitorStale :
            string.Format(Strings.MonitorStatus, frame.Stations.Length, frame.Time);
        UpdateDebugStatus();
    }

    private void UpdateDebugStatus()
        => _debugStatus.Text = string.IsNullOrEmpty(_stationStatus) ? _audioStatus :
            string.IsNullOrEmpty(_audioStatus) ? _stationStatus : $"{_stationStatus}；{_audioStatus}";

    private void UpdateConnectionNotice()
    {
        var failures = _wolfxClient?.FailedReconnects ?? -1;
        var offline = _settings.WolfxEnabled && (_invalidWolfxAddress ||
            (failures >= 0 && _wolfxClient?.IsConnected == false));
        var stations = _settings.KyoshinMonitorEnabled && (_stationFailed ||
            (_shownStations is null && Volatile.Read(ref _latestStations)?.IsStale(DateTimeOffset.UtcNow) == true));
        var jma = _settings.JmaFlashEnabled && _jmaFailed;
        UpdateClockIndicators(offline, stations, jma);
        var visible = _pickOwner is null && offline && (_invalidWolfxAddress || failures >= ReconnectNoticeThreshold);
        if (ConnectionNotice.IsVisible == visible)
            return;
        ConnectionNotice.IsVisible = visible;
        if (!visible)
            ConnectionDetail.IsVisible = false;
    }

    internal void UpdateClockIndicators(bool wolfx, bool stations, bool jma)
    {
        if (_offline == (wolfx, stations, jma))
            return;
        _offline = (wolfx, stations, jma);
        ClockText.Foreground = wolfx ? Brushes.Red : stations ? Brushes.Yellow : Brushes.White;
        ReplayTimeText.Foreground = _settings.WolfxReplay && !wolfx
            ? Brush.Parse("#FFD166") : ClockText.Foreground;
        ReplayTimeText.IsVisible = _settings.WolfxReplay || wolfx || stations || jma;
        JmaOfflineText.IsVisible = jma;
        _lastDisplaySecond = long.MinValue;
        if (_settings.Debug && !_settings.WolfxReplay && ReplayTimeText.IsVisible)
            UpdateClock(_clock.GetUtcNow());
    }

    private void UpdateClock(DateTimeOffset now)
    {
        var second = now.ToUnixTimeSeconds();
        if (second == _lastDisplaySecond)
            return;

        _lastDisplaySecond = second;
        var replay = _clock.Enabled && !_clock.Waiting ? Strings.ReplayPrefix : "";
        var clock = _settings.Debug ? ReplayTimeText : ClockText;
        clock.Text = string.Format(Strings.LocalClock, replay, now.ToLocalTime());
    }

    private void UpdateStatusCounters()
    {
        var elapsed = _statusStopwatch.Elapsed;
        if (elapsed < TimeSpan.FromSeconds(1))
        {
            return;
        }

        if (_settings.ShowFps)
            FpsText.Text = string.Format(Strings.FrameRate, _map.ConsumeRenderedFrameCount() / elapsed.TotalSeconds);
        if (_settings.Debug && _settings.WolfxReplay && !_clock.Waiting)
            ReplayTimeText.Text = string.Format(Strings.ReplayClock, _clock.GetUtcNow().ToLocalTime());
        _statusStopwatch.Restart();
    }

    private void QueueEarthquake(Earthquake earthquake)
    {
        var received = _clock.WaveClock.GetUtcNow();
        var existingIndex = string.IsNullOrWhiteSpace(earthquake.EventId)
            ? -1
            : _earthquakes.FindIndex(item => item.EventId == earthquake.EventId);
        if (existingIndex >= 0)
        {
            var previous = _earthquakes[existingIndex];
            var jma = earthquake.Source == EarthquakeSource.Jma;
            var newlyFinal = jma && earthquake.IsFinal && !previous.IsFinal;
            if (jma && (previous == earthquake || (previous.IsFinal && !earthquake.IsFinal)))
                return;
            if (previous.Serial is int previousSerial &&
                earthquake.Serial is int incomingSerial &&
                (incomingSerial < previousSerial || (incomingSerial == previousSerial && !newlyFinal)))
            {
                return;
            }

            _earthquakeLifecycles[existingIndex].Accept(earthquake, received, _settings.JmaFinalReportTimeoutSeconds);
            var wasInformationFocused = _focusedEarthquakeInformation is not null;
            var upgraded = !previous.IsWarning && earthquake.IsWarning;
            var revisedLocal = _map.Site?.Estimate(earthquake);
            NotifyForecast(upgraded, _earthquakeLifecycles[existingIndex].Local, revisedLocal);
            if (earthquake.IsWarning)
            {
                _focusedEarthquakeInformation = null;
            }

            var reportSound = earthquake.IsFinal
                ? EarthquakeSound.Final
                : EarthquakeSound.Update;
            if (upgraded)
            {
                _audio.PlayTogether(reportSound, EarthquakeSound.Alert);
            }
            else
            {
                _audio.Play(reportSound);
            }

            if (previous.Latitude != earthquake.Latitude ||
                previous.Longitude != earthquake.Longitude ||
                previous.Magnitude != earthquake.Magnitude ||
                previous.DepthKm != earthquake.DepthKm)
            {
                _earthquakeLifecycles[existingIndex].MaximumAffectedRegionDistanceKm =
                    _map.GetMaximumAffectedRegionDistanceKm(earthquake);
            }

            _earthquakes[existingIndex] = earthquake;
            _earthquakeLifecycles[existingIndex].UpdateLocal(revisedLocal);
            UpdateLocalAlerts(_clock.WaveClock.GetUtcNow());
            _map.SetEarthquakes(_earthquakes);
            if (upgraded || (wasInformationFocused && earthquake.IsWarning))
            {
                FocusEarthquake(existingIndex, smoothTransition: true);
            }
            else if (_focusedEarthquakeInformation is null &&
                     existingIndex == _focusedEarthquakeIndex)
            {
                ShowEarthquake(earthquake, smoothTransition: _map.IsCameraTransitioning);
            }

            return;
        }

        if (_earthquakes.Contains(earthquake))
        {
            return;
        }

        var informationWasFocused = _focusedEarthquakeInformation is not null;
        var initialLocal = _map.Site?.Estimate(earthquake);
        NotifyForecast(earthquake.IsWarning, null, initialLocal);
        if (earthquake.IsWarning)
        {
            _focusedEarthquakeInformation = null;
            if (earthquake.IsFinal)
            {
                _audio.PlayTogether(
                    EarthquakeSound.New,
                    EarthquakeSound.Alert,
                    EarthquakeSound.Final);
            }
            else
            {
                _audio.PlayTogether(EarthquakeSound.New, EarthquakeSound.Alert);
            }
        }
        else if (earthquake.IsFinal)
        {
            _audio.PlayTogether(EarthquakeSound.New, EarthquakeSound.Final);
        }
        else
        {
            _audio.Play(EarthquakeSound.New);
        }

        _earthquakes.Add(earthquake);
        History.SetAlertActive(true, _settings);
        _clock.SetWavesActive(true);
        var lifecycle = new EarthquakeLifecycle(_map.GetMaximumAffectedRegionDistanceKm(earthquake));
        lifecycle.Accept(earthquake, received, _settings.JmaFinalReportTimeoutSeconds);
        lifecycle.UpdateLocal(initialLocal);
        _earthquakeLifecycles.Add(lifecycle);
        UpdateLocalAlerts(_clock.WaveClock.GetUtcNow());
        _map.SetEarthquakes(_earthquakes);
        if (!informationWasFocused || _viewingHistory || earthquake.IsWarning)
        {
            FocusEarthquake(
                _earthquakes.Count - 1,
                smoothTransition: informationWasFocused);
        }
    }

    private void NotifyForecast(bool newWarning, LocalForecast? previous, LocalForecast? current)
    {
        if (LocalAlerts.ForecastSound(previous, current) is { } sound)
            _audio.Play(sound);
        if (LocalAlerts.ShouldPopup(_settings, newWarning, previous, current))
            WakeForAlert();
    }

    private void WakeForAlert()
    {
        if (_closed)
            return;

        if (!_alertWindowTimer.IsEnabled)
            _restoreTopmost = Topmost;
        _alertWindowTimer.Stop();
        Topmost = true;
        RestoreFromTray();
        // Restore/unminimize is asynchronous on several desktop window managers.
        // Retry once after the window is mapped and any simulation dialog has closed.
        _retryActivation = true;
        _alertWindowTimer.Interval = TimeSpan.FromMilliseconds(150);
        _alertWindowTimer.Start();
    }

    private void AlertWindowTick(object? sender, EventArgs e)
    {
        _alertWindowTimer.Stop();
        if (_closed)
            return;
        if (_retryActivation && IsVisible && WindowState != WindowState.Minimized)
        {
            _retryActivation = false;
            if (!IsActive)
                Activate();
            _alertWindowTimer.Interval = TimeSpan.FromSeconds(3);
            _alertWindowTimer.Start();
            return;
        }
        Topmost = _restoreTopmost;
    }

    private void UpdateCameraPanels(object? sender, EventArgs e)
    {
        if (_earthquakes.Count == 0)
            return;
        Span<Rect> visible = stackalloc Rect[_cameraPanels.Length];
        var count = 0;
        foreach (var panel in _cameraPanels)
        {
            if (!panel.IsEffectivelyVisible || panel.TransformToVisual(_map) is not { } transform)
                continue;
            // Include Viewbox scaling, not just the unscaled layout size.
            var bounds = new Rect(panel.Bounds.Size).TransformToAABB(transform).Intersect(new Rect(_map.Bounds.Size));
            if (bounds.Width > 0 && bounds.Height > 0)
                visible[count++] = bounds;
        }
        _map.SetCameraPanels(visible[..count]);
    }

    private void UpdateLocalAlerts(DateTimeOffset now)
    {
        if (_map.Site is null)
            return;
        var (forecast, sound) = LocalAlerts.Advance(_earthquakeLifecycles, now);
        LocalCard.Update(_settings, forecast, now);
        if (sound.HasValue)
            _audio.Play(sound.Value);
    }

    private void AdvanceEarthquakeLifecycle(DateTimeOffset now)
    {
        var removed = false;
        int? nextFocus = null;
        for (var index = _earthquakes.Count - 1; index >= 0; index--)
        {
            var earthquake = _earthquakes[index];
            if (_earthquakeLifecycles[index].HasExpired(earthquake, now, _settings.EventDestructionCountdownSeconds))
            {
                removed = true;
                if (RemoveEarthquakeEntry(index))
                    nextFocus = index;
                else if (nextFocus.HasValue)
                    nextFocus--;
            }
        }
        // Several alerts can expire on one replay clock jump. Publish only the final set.
        if (removed)
            RefreshAfterRemoval(nextFocus.HasValue, nextFocus);
    }

    private void FocusEarthquakeInformation(EarthquakeInformation information)
    {
        if (_closed)
            return;
        if (_settings.JmaFlashEnabled && !_flashHistory.Accept(information))
        {
            // Wolfx may arrive first. Fill in a still-visible flash without
            // replaying its sound or resetting its display timer.
            if (_focusedEarthquakeInformation is { IsJmaFlash: true } current &&
                current.EventId == information.EventId && information.Observations is not null)
            {
                StopObservations();
                _ = ShowObservationsAsync(current, information.Observations);
            }
            return;
        }
        if (information.IsJmaFlash)
            History.Record(_settings, [information]);
        ShowInformation(information, fromHistory: false);
    }

    private void ShowInformation(EarthquakeInformation information, bool fromHistory)
    {
        StopObservations();
        _viewingHistory = fromHistory;
        _focusedEarthquakeInformation = information;
        _informationStartedAt = Stopwatch.GetTimestamp();
        _map.TransitionToEarthquakeInformation(
            information,
            _settings.EarthquakeFocusTransitionSeconds, fromHistory);
        if (!fromHistory)
            _audio.Play(EarthquakeSound.Information);

        EventCard.ShowInformation(_settings, information);
        EarthquakePanel.IsVisible = true;
        if (information.IsJmaIntensityReport)
            _ = ShowObservationsAsync(information);
        else if (fromHistory)
        {
            ObservationStatus.Text = _map.ShowingInformationEstimate ? Strings.ModelEstimate : Strings.NoRegions;
            ObservationStatus.IsVisible = true;
        }
    }

    private void StopObservations()
    {
        _observationRequest?.Cancel();
        _observationRequest = null;
        ObservationStatus.IsVisible = false;
    }

    private async Task ShowObservationsAsync(EarthquakeInformation info,
        IReadOnlyDictionary<string, byte>? supplied = null)
    {
        using var request = new CancellationTokenSource();
        _observationRequest = request;
        ObservationStatus.Text = _map.ShowingInformationEstimate ? Strings.ModelEstimate : Strings.JapanFetching;
        ObservationStatus.IsVisible = true;
        try
        {
            var bands = supplied ?? info.Observations ?? await Task.Run(
                () => JmaObservations.LoadAsync(info, request.Token), request.Token);
            if (_closed || request.IsCancellationRequested || !ReferenceEquals(_focusedEarthquakeInformation, info))
                return;
            var shown = bands is not null && _map.ShowObservations(info, bands);
            ObservationStatus.Text = shown ? Strings.JapanObserved : _map.ShowingInformationEstimate ? Strings.ModelEstimate : Strings.JapanMissing;
            if (shown && bands is not null && info.Observations is null)
                History.RememberObservations(info, bands);
            if (info.IsJmaFlash && shown && bands is not null)
                EventCard.ShowInformation(_settings, info, _map.FlashAreas, bands.Values.Max());
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(request, _observationRequest))
                _observationRequest = null;
        }
    }

    private void AdvanceEarthquakeFocus()
    {
        if (_focusedEarthquakeInformation is not null)
        {
            if (_viewingHistory)
                return;
            // Re-evaluate the active EEW list without restarting the current bulletin.
            var displaySeconds = _earthquakes.Count == 0
                ? _settings.InformationDisplaySeconds
                : _settings.InformationDisplaySecondsWithActiveAlerts;
            var elapsed = Stopwatch.GetElapsedTime(_informationStartedAt).TotalSeconds;
            if (elapsed < _settings.EarthquakeFocusTransitionSeconds + displaySeconds)
            {
                return;
            }

            DismissInformation();
            return;
        }

        if (_focusedEarthquakeIndex < 0)
        {
            return;
        }

        var remaining = _nextFocusChangeAt - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            // Allow cold disk tiles to finish before the camera starts moving.
            if (_earthquakes.Count > 1 && remaining.TotalSeconds <= 4 &&
                _settings.EarthquakeFocusTransitionSeconds > 0 && !_map.IsCameraTransitioning)
            {
                _map.PrepareTransitionTo(_earthquakes[(_focusedEarthquakeIndex + 1) % _earthquakes.Count]);
            }
            return;
        }

        if (_earthquakes.Count > 1)
        {
            FocusEarthquake(
                (_focusedEarthquakeIndex + 1) % _earthquakes.Count,
                smoothTransition: true);
        }
        else
        {
            _nextFocusChangeAt = DateTimeOffset.UtcNow.AddSeconds(_settings.EarthquakeFocusSeconds);
        }
    }

    private void DismissInformation()
    {
        if (_earthquakes.Count > 0)
        {
            var index = (uint)_focusedEarthquakeIndex < (uint)_earthquakes.Count ? _focusedEarthquakeIndex : 0;
            if (!_earthquakes[index].IsWarning)
            {
                var warning = _earthquakes.FindIndex(q => q.IsWarning);
                if (warning >= 0)
                    index = warning;
            }
            FocusEarthquake(index, smoothTransition: true);
            return;
        }

        StopObservations();
        _viewingHistory = false;
        _focusedEarthquakeInformation = null;
        _focusedEarthquakeIndex = -1;
        _map.TransitionToIdleView(_settings.EarthquakeFocusTransitionSeconds);
        ShowIdleEarthquakeDisplay();
    }

    private void FocusEarthquake(int index, bool smoothTransition = false)
    {
        StopObservations();
        _viewingHistory = false;
        _focusedEarthquakeInformation = null;
        _focusedEarthquakeIndex = index;
        ShowEarthquake(_earthquakes[index], smoothTransition);
        var transitionSeconds = smoothTransition
            ? _settings.EarthquakeFocusTransitionSeconds
            : 0;
        _nextFocusChangeAt = DateTimeOffset.UtcNow.AddSeconds(
            _settings.EarthquakeFocusSeconds + transitionSeconds);
    }

    private void ShowIdleEarthquakeDisplay() => EarthquakePanel.IsVisible = false;

    private void ShowEarthquake(Earthquake earthquake, bool smoothTransition = false)
    {
        if (smoothTransition)
        {
            _map.TransitionToEarthquake(
                earthquake,
                _settings.EarthquakeFocusTransitionSeconds);
        }
        else
        {
            _map.SetEarthquake(earthquake);
        }

        EventCard.ShowAlert(_settings, earthquake, _map.GetSimulationPeak(_focusedEarthquakeIndex));
        EarthquakePanel.IsVisible = true;
    }

    private void PopulateIntensityLegend()
    {
        (int? Intensity, string Shindo)[] steps =
        [
            (10, "7"), (null, "6+"), (9, "6−"), (8, "5+"), (7, "5−"), (6, "4"),
            (5, "3"), (4, "2"), (3, ""), (2, "1"), (1, "")
        ];
        foreach (var (intensity, shindo) in steps)
        {
            var row = new Grid { Height = 22, ColumnDefinitions = new ColumnDefinitions("*,18,*") };
            var color = intensity.HasValue ? _settings.GetChinaIntensityColor(intensity.Value) : _settings.Shindo6Strong;
            var stripe = new Border { Background = new SolidColorBrush(color) };
            Grid.SetColumn(stripe, 1);
            row.Children.Add(stripe);
            AddLabel(intensity == 10 ? "≥10" : intensity.ToString(), 0, HorizontalAlignment.Right);
            AddLabel(shindo, 2, HorizontalAlignment.Left);
            IntensityLegend.Children.Add(row);

            void AddLabel(string? text, int column, HorizontalAlignment alignment)
            {
                if (string.IsNullOrEmpty(text))
                    return;
                var label = new TextBlock
                {
                    Text = text,
                    Margin = new Thickness(2, 0),
                    HorizontalAlignment = alignment,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(label, column);
                row.Children.Add(label);
            }
        }
    }

    private async void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _settingsWindow?.Close();
        StopObservations();
        LayoutUpdated -= UpdateCameraPanels;
        _alertWindowTimer.Stop();
        _timer.Stop();
        TsunamiPanel.Clear();
        _tsunamiDialog?.Close();
        _wolfxCancellation?.Cancel();
        _flashCancellation?.Cancel();
        _kyoshinCancellation?.Cancel();
        _simulationDialog?.Close();
        _map.Dispose();
        if (_flashTask is not null)
            await _flashTask;
        _flashCancellation?.Dispose();
        if (_kyoshinTask is not null)
            await _kyoshinTask;
        _kyoshinCancellation?.Dispose();
        if (_wolfxTask is not null)
        {
            await _wolfxTask;
        }

        _wolfxCancellation?.Dispose();
        await _audio.DisposeAsync();
    }
}
