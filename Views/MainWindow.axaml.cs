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
    private readonly SimulationClock? _simulationClock;
    private bool _doubleFastForward;
    private readonly DispatcherTimer _timer;
    private readonly List<Earthquake> _earthquakes = new();
    private readonly List<EarthquakeLifecycle> _earthquakeLifecycles = new();
    private readonly Stopwatch _statusStopwatch = Stopwatch.StartNew();
    private readonly EarthquakeAudioService _audio;
    private readonly VoicePlayer _voice;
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
    private readonly VirtualEarthquakes? _virtual;
    private readonly Queue<string> _virtualInformation = [];
    private Window? _pickOwner;
    private EarthquakeInformation? _focusedEarthquakeInformation;
    private EarthquakeInformation? _liveBulletin;
    private CancellationTokenSource? _countyBulletin;
    private bool _viewingHistory;
    private CancellationTokenSource? _observationRequest;
    private sealed record DetailLookup(EarthquakeInformation Info, CancellationTokenSource Stop,
        Task<IReadOnlyDictionary<string, byte>?> Result);
    private readonly List<DetailLookup> _pendingDetails = [];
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

    public MainWindow(AppSettings settings, bool connectEarly = false)
    {
        _settings = settings;
        _simulationClock = settings.Fictional ? new SimulationClock(TimeProvider.System) : null;
        _clock = new ReplayClock(settings.WolfxReplay, _simulationClock);
        // In the desktop app, overlap the handshake and cache read with synchronous map loading.
        // UI work is dispatched back to this thread. Replay starts only after the window opens.
        if (connectEarly && settings.Mode == RunMode.Normal)
            StartWolfx();
        void ReportAudioError(string message) => Dispatcher.UIThread.Post(() =>
        {
            _audioStatus = message;
            UpdateDebugStatus();
        });
        _audio = new EarthquakeAudioService(Path.Combine(AppContext.BaseDirectory, "SFX"), ReportAudioError);
        _voice = new VoicePlayer(settings.Voice, ReportAudioError);
        _audio.Muted = settings.MutedSounds;
        InitializeComponent();
        Ticker.ApplySettings(settings.NhkTicker, settings);
        Ticker.CurrentTsunamiNotice = info =>
        {
            var now = _clock.GetUtcNow();
            if (!info.IsVirtual)
                return TickerTsunami.FromReport(info, _tsunami, now);
            if (_virtual?.Tsunamis.IsUnresolved(info.EventId) == true)
                return null;
            return _virtual?.Tsunamis.LevelFor(info.EventId) is { } level
                ? TickerTsunami.FromLevel(level) : Strings.TickerNoTsunami;
        };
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
            StopObservations();
            ClearTicker();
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
        _map.SizeChanged += (_, _) => ArrangeTicker();
        History.SizeChanged += (_, _) => ArrangeTicker();
        _map.EventClock = _clock.WaveClock;
        _map.UpdateMapTime(_clock.GetUtcNow());
        if (settings.Fictional)
        {
            _virtual = new VirtualEarthquakes(_map, QueueEarthquake, settings.SimulationShowMainlandStations);
            _virtual.Information += ReceiveVirtualInformation;
            _virtual.Tsunamis.Updated += report =>
            {
                if (report is null)
                {
                    if (_simulatedTsunami?.IsVirtual == true)
                        DismissSimulatedTsunami();
                }
                else if (_simulatedTsunami is null or { IsVirtual: true })
                    PublishSimulatedTsunami(report);
            };
            _virtual.Failed += error =>
            {
                Debug.WriteLine(error);
                _stationStatus = Strings.FictionalFailure;
                UpdateDebugStatus();
            };
            Deactivated += (_, _) =>
            {
                _map.RevealSources(false);
                SetFastForward(false);
            };
        }
        _map.ConfigureLocation(settings);
        ConfigureCameraPanels();
        DebugPanel.IsVisible = settings.Debug;
        ClockRow.IsVisible = !settings.Debug;
        if (!settings.Debug)
            UpdateClock(_clock.GetUtcNow());
        ReplayTimeText.IsVisible = settings.WolfxReplay || settings.Fictional;
        _map.PointPicked += OnPointPicked;
        SaveView.Click += (_, _) => FinishViewEdit(true);
        CancelView.Click += (_, _) => FinishViewEdit(false);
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
            _map.UpdateMapTime(now);
            if (Ticker.Active)
            {
                Ticker.Advance();
                if (!Ticker.Active)
                    ArrangeTicker();
            }
            if (_kyoshinTask is not null)
                UpdateStations();
            var waveNow = _clock.WaveClock.GetUtcNow();
            _virtual?.Advance(waveNow);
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
            if (_virtualInformation.Count > 0)
                ShowNextVirtualInformation();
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
        _aboutWindow?.Close();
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

    private void ClearTicker()
    {
        _countyBulletin?.Cancel();
        _liveBulletin = null;
        Ticker.Clear();
        ArrangeTicker();
    }

    private void ArrangeTicker()
    {
        TickerHost.IsVisible = Ticker.Active && _pickOwner is null;
        // Keep both side panels in place if there is room between them. At narrow
        // widths make space above the panels without resizing the map or its camera.
        var side = Math.Max(EventCard.Width + 32, History.Bounds.Width) + 12;
        var gap = _map.Bounds.Width - 2 * side;
        var separate = TickerHost.IsVisible && gap < Ticker.Width * 0.75;
        TickerHost.MaxWidth = separate || !TickerHost.IsVisible ? Ticker.Width : Math.Min(Ticker.Width, gap);
        var inset = separate ? Ticker.Height + 12 : 0;
        HistoryLayout.Margin = new Thickness(0, inset, 0, 0);
        PanelLayout.Margin = new Thickness(32, Math.Max(32, inset), 32, 32);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_map.EditingDefaultView && e.Key == Key.Enter)
        {
            e.Handled = true;
            FinishViewEdit(true);
            return;
        }
        if (e.Key == Key.F2)
        {
            e.Handled = true;
            OpenAbout();
            return;
        }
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
        if (_simulationClock?.Fast == true && e.Key is Key.LeftShift or Key.RightShift)
        {
            SetFastForward(true, doubleSpeed: true);
            return;
        }
        if (e.Key == Key.Right && _simulationClock is not null &&
            e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            SetFastForward(true, doubleSpeed: e.KeyModifiers == KeyModifiers.Shift);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && _virtual is not null)
        {
            _map.RevealSources(true);
            e.Handled = true;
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
        if (!_settings.SimulationEnabled && _virtual is null)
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
                if (_virtual is not null)
                {
                    _virtual.Add(earthquake);
                    _debugStatus.Text = Strings.FictionalStarted;
                }
                else
                {
                    QueueEarthquake(earthquake);
                    _debugStatus.Text = Strings.SimulationStarted;
                }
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

    private void BeginMapPick(Window owner, bool editView = false)
    {
        if (_pickOwner is { } previous)
        {
            CancelMapPick(previous);
            previous.Show(this);
        }
        _pickOwner = owner;
        _map.BeginPointPicking(editView);
        ViewButtons.IsVisible = editView;
        PickHint.IsHitTestVisible = editView;
        PickHintText.Text = editView ? Strings.EditViewHint : owner is SettingsWindow
            ? Strings.PickSite
            : Strings.PickEpicenter;
        PickHint.IsVisible = true;
        ArrangeTicker();
        History.IsVisible = false;
        ConnectionNotice.IsVisible = false;
        owner.Hide();
        if (IsVisible)
            Activate();
    }

    private void FinishViewEdit(bool save)
    {
        if (_pickOwner is not SettingsWindow settings || !_map.EditingDefaultView)
            return;
        if (save && _map.EditedView is { } view)
            settings.SetDefaultView(view.Latitude, view.Longitude, view.Zoom);
        CancelMapPick(settings);
        if (IsVisible)
            settings.Show(this);
    }

    private void CancelMapPick(Window owner)
    {
        if (!ReferenceEquals(_pickOwner, owner))
            return;
        _map.CancelPointPicking();
        _pickOwner = null;
        PickHint.IsVisible = false;
        ArrangeTicker();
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

    private void SetFastForward(bool fast, bool doubleSpeed = false)
    {
        if (_simulationClock is null || !_simulationClock.SetFast(fast, _earthquakes.Count > 0, doubleSpeed))
            return;
        _doubleFastForward = doubleSpeed;
        FictionalBadge.IsVisible = fast;
        if (fast)
            FictionalLabel.Text = string.Format(Strings.FictionalFast, _simulationClock.Rate);
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (_simulationClock?.Fast == true && e.Key is Key.LeftShift or Key.RightShift)
            SetFastForward(true);
        if (e.Key == Key.Right && _simulationClock is not null)
        {
            SetFastForward(false);
            e.Handled = true;
        }
        if (e.Key == Key.Space && _virtual is not null)
        {
            _map.RevealSources(false);
            e.Handled = true;
        }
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
        _virtual?.Clear();
        if (_virtual is not null)
        {
            if (_simulatedTsunami?.IsVirtual == true)
                DismissSimulatedTsunami();
            _virtualInformation.Clear();
            _voice.StopReport();
            ClearTicker();
            if (_focusedEarthquakeInformation is { IsVirtual: true })
                DismissInformation();
        }
        var removed = 0;
        var focusRemoved = false;
        for (var index = _earthquakes.Count - 1; index >= 0; index--)
        {
            if (!_earthquakes[index].IsSimulation)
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

        var jma = _earthquakes[index].Source == EarthquakeSource.Jma;
        RemoveEarthquakeAt(index);
        if (jma)
            _voice.Speak(VoiceLines.Cancelled);
    }

    private void RemoveEarthquakeAt(int index)
    {
        var focusRemoved = RemoveEarthquakeEntry(index);
        RefreshAfterRemoval(focusRemoved, index);
    }

    private bool RemoveEarthquakeEntry(int index)
    {
        _virtual?.EndAlert(_earthquakes[index]);
        _earthquakes.RemoveAt(index);
        if (_earthquakes.Count == 0)
        {
            if (_simulationClock?.Fast == true)
                SetFastForward(true, _doubleFastForward);
            History.SetAlertActive(false, _settings);
            _clock.SetWavesActive(false);
        }
        _voice.Stop(_earthquakeLifecycles[index]);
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
        UpdateAlertPageNumber();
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
        if (TryFocusStrongAlert())
            return;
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
        StartUpdateChecks();
        if (_virtual is not null)
            return;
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
        StartWolfx();
        if (_invalidWolfxAddress)
        {
            ConnectionHint.Text = Strings.InvalidEndpointHint;
            UpdateConnectionNotice();
        }
        UpdateDebugStatus();
    }

    private void StartWolfx()
    {
        if (_settings.WolfxEnabled && _wolfxClient is null && !_invalidWolfxAddress)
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
                    entries => PostHistory(entries, preview: false),
                    historyCacheDirectory: _settings.CacheRoot,
                    eewSources: _settings.EewSources);
                _wolfxClient = client;
                _wolfxCancellation = new CancellationTokenSource();
                var token = _wolfxCancellation.Token;
                _wolfxTask = Task.Run(() => client.RunAsync(token));
                if (client.HistoryCache is { } cache)
                {
                    _ = Task.Run(() =>
                    {
                        PostHistory(cache.Load(cenc: false), preview: true);
                        PostHistory(cache.Load(cenc: true), preview: true);
                    }, token);
                }
            }
            catch (ArgumentException)
            {
                _invalidWolfxAddress = true;
            }
        }
    }

    private void PostHistory(EarthquakeInformation[] entries, bool preview)
    {
        if (entries.Length == 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed)
                History.RecordSnapshot(_settings, entries, preview);
        });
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
        var dialog = new TsunamiSimulationDialog(names, _simulatedTsunami, _clock, _settings.ShowTsunamiForecast,
            PublishSimulatedTsunami, ClearSimulatedTsunami);
        _tsunamiDialog = dialog;
        dialog.Closed += (_, _) => _tsunamiDialog = null;
        dialog.Show(this);
    }

    private void PublishSimulatedTsunami(TsunamiReport report)
    {
        // An explicit F11 edit takes ownership until the simulation is cleared.
        if (!report.IsVirtual)
            _virtual?.Tsunamis.Clear();
        var now = _clock.GetUtcNow();
        _simulatedTsunami = report;
        NotifyTsunami(_simulationSounds, report, now);
        ShowTsunami(report, now);
    }

    private void ClearSimulatedTsunami()
    {
        _virtual?.Tsunamis.Clear();
        DismissSimulatedTsunami();
    }

    private void DismissSimulatedTsunami()
    {
        if (_simulatedTsunami is null)
            return;
        _voice.Stop(_simulationSounds);
        if (_simulatedTsunami.Status == TsunamiStatus.Active)
        {
            _audio.Play(EarthquakeSound.TsunamiClear);
            _voice.Speak(VoiceLines.Clear(_simulatedTsunami));
        }
        _simulatedTsunami = null;
        _simulationSounds = new();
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
            if (_simulatedTsunami is not null)
                _voice.Stop(_simulationSounds);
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
        var previous = state.Previous;
        var effect = state.Accept(report, now, out var line);
        if (effect is EarthquakeSound.TsunamiClear or EarthquakeSound.TsunamiAlert || line is 5 or 9 ||
            previous is not null && state.Previous is null)
            _voice.Stop(state);
        if (line.HasValue)
            _voice.Tsunami(state, report, previous, now, state == _simulationSounds, _settings.ShowTsunamiForecast,
                line, _settings.Voice.DisasterReminder ? _map.LocalCoastCode : null);
        if (effect is not { } sound)
            return;
        if (_settings.PopupOnTsunamiWarning && sound == EarthquakeSound.TsunamiAlert)
            WakeForAlert();
        _audio.Play(sound);
    }

    private void ShowTsunami(TsunamiReport report, DateTimeOffset now)
    {
        _tsunamiStatus = report.StatusAt(now);
        var areas = report.VisibleAreas(_tsunamiStatus, _settings.ShowTsunamiForecast);
        if (_tsunamiStatus is TsunamiStatus.Expired or TsunamiStatus.Stale or TsunamiStatus.Cancelled)
            _voice.Stop(_simulatedTsunami is null ? _tsunamiSounds : _simulationSounds);
        report = report.WithVisibleObservations(areas);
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
        ReplayTimeText.IsVisible = _settings.WolfxReplay || _settings.Fictional || wolfx || stations || jma;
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
            var reportsFinal = earthquake.Source is EarthquakeSource.Jma or EarthquakeSource.Fujian;
            var newlyFinal = reportsFinal && earthquake.IsFinal && !previous.IsFinal;
            if (reportsFinal && (previous == earthquake || (previous.IsFinal && !earthquake.IsFinal)))
                return;
            // A regional relay can win the race with the national report.
            // Use the national parameters for the same serial without sounding a second alert.
            var nationalCopy = previous.IsRegionalAlert && earthquake.Source == EarthquakeSource.Cenc &&
                               earthquake.Serial is not null && earthquake.Serial == previous.Serial;
            if (previous.Serial is int previousSerial &&
                earthquake.Serial is int incomingSerial &&
                (incomingSerial < previousSerial || (incomingSerial == previousSerial && !newlyFinal && !nationalCopy)))
            {
                return;
            }

            _earthquakeLifecycles[existingIndex].Accept(earthquake, received, _settings.JmaFinalReportTimeoutSeconds);
            var wasInformationFocused = _focusedEarthquakeInformation is not null;
            var upgraded = !previous.IsWarning && earthquake.IsWarning;
            var revisedLocal = _map.Site?.Estimate(earthquake);
            if (upgraded && _earthquakeLifecycles[existingIndex].ShouldAnnounceWarning(earthquake))
                _voice.Speak(VoiceLines.NewAlert, _earthquakeLifecycles[existingIndex]);
            NotifyForecast(upgraded, _earthquakeLifecycles[existingIndex], revisedLocal);
            var reportSound = earthquake.IsFinal
                ? EarthquakeSound.Final
                : EarthquakeSound.Update;
            if (upgraded)
            {
                _audio.PlayTogether(reportSound, EarthquakeSound.Alert);
            }
            else if (!nationalCopy)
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
            if (TryFocusStrongAlert(existingIndex))
                return;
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
        var lifecycle = new EarthquakeLifecycle(null);
        _voice.StopReport();
        if (lifecycle.ShouldAnnounceWarning(earthquake))
            _voice.Speak(VoiceLines.NewAlert, lifecycle);
        NotifyForecast(earthquake.IsWarning, lifecycle, initialLocal);
        if (earthquake.IsWarning)
        {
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
        if (_earthquakes.Count == 1 && _simulationClock?.Fast == true)
            SetFastForward(true, _doubleFastForward);
        UpdateAlertPageNumber();
        History.SetAlertActive(true, _settings);
        _clock.SetWavesActive(true);
        lifecycle.MaximumAffectedRegionDistanceKm = _map.GetMaximumAffectedRegionDistanceKm(earthquake);
        lifecycle.Accept(earthquake, received, _settings.JmaFinalReportTimeoutSeconds);
        lifecycle.UpdateLocal(initialLocal);
        _earthquakeLifecycles.Add(lifecycle);
        UpdateLocalAlerts(_clock.WaveClock.GetUtcNow());
        _map.SetEarthquakes(_earthquakes);
        if (TryFocusStrongAlert())
            return;
        if (!informationWasFocused || _viewingHistory || earthquake.IsWarning)
        {
            FocusEarthquake(
                _earthquakes.Count - 1,
                smoothTransition: informationWasFocused);
        }
    }

    private void NotifyForecast(bool newWarning, EarthquakeLifecycle lifecycle, LocalForecast? current)
    {
        var previous = lifecycle.Local;
        if (LocalAlerts.ForecastSound(previous, current) is { } sound)
        {
            _audio.Play(sound);
            _voice.Speak(VoiceLines.Local(sound), lifecycle);
        }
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
        var (forecast, sound) = LocalAlerts.Advance(_earthquakeLifecycles, now, _voice);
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

    private void ReceiveVirtualInformation(EarthquakeInformation info)
    {
        var previous = History.Find(info.EventId);
        History.Record(_settings, [info]);
        if (previous is not null && previous.IsJmaFlash == info.IsJmaFlash)
        {
            // Late instruments revise the stored bulletin without repeating
            // its sound, moving the camera or extending the display timer.
            if (_focusedEarthquakeInformation is { } current && current.EventId == info.EventId &&
                current.IsJmaFlash == info.IsJmaFlash)
            {
                _focusedEarthquakeInformation = info;
                _map.RefreshVirtualObservations(info);
                EventCard.ShowInformation(_settings, info, _map.FlashAreas, _map.FlashPeak);
            }
            if (info.IsJmaIntensityReport)
            {
                var wasActive = Ticker.Active;
                Ticker.AppendVirtualAreas(previous, info, _map.JapanAreaNames);
                if (!wasActive && Ticker.Active)
                    ArrangeTicker();
            }
            return;
        }

        _audio.Play(EarthquakeSound.Information);
        _voice.Speak(VoiceLines.Information(info));
        // Different agencies can publish on the same tick. Queue each new
        // bulletin once, independently of when its card receives focus.
        if (_earthquakes.Count == 0)
            _voice.Source(info);
        if (info.IsJmaIntensityReport && info.Observations is { } bands)
        {
            if (_settings.NhkTicker.JmaEnabled)
                _countyBulletin?.Cancel();
            if (_earthquakes.Count == 0)
                _voice.Areas(bands, _map.JapanAreaNames);
            Ticker.Start(info, bands, _map.JapanAreaNames);
            ArrangeTicker();
        }
        else if (info.Source == EarthquakeSource.Cenc)
            _ = PublishCountyForecastAsync(info);
        // The agencies can report on the same tick. Queue the cards separately
        // and resolve the latest snapshot when each one actually gets focus.
        if (!_virtualInformation.Contains(info.EventId))
            _virtualInformation.Enqueue(info.EventId);
        ShowNextVirtualInformation();
    }

    private void ShowNextVirtualInformation()
    {
        if ((_focusedEarthquakeInformation is not null && !_viewingHistory) ||
            GetStrongFocusIndex() is not null)
            return;
        if (_virtualInformation.TryDequeue(out var id) && History.Find(id) is { } info)
            ShowInformation(info, fromHistory: false);
    }

    private void FocusEarthquakeInformation(EarthquakeInformation information)
    {
        if (_closed)
            return;
        if (_settings.JmaFlashEnabled && !_flashHistory.Accept(information))
        {
            // Wolfx may arrive first. Fill in a still-visible flash without
            // replaying its sound or resetting its display timer.
            if (_liveBulletin is { IsJmaFlash: true } current &&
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
        if (!fromHistory && !information.IsVirtual)
        {
            _audio.Play(EarthquakeSound.Information);
            _voice.StopReport(information.Source);
            _voice.Speak(VoiceLines.Information(information));
            if (_earthquakes.Count == 0)
                _voice.Source(information);
        }
        StopObservations();
        if (fromHistory)
            ClearTicker();
        else if (!information.IsVirtual)
        {
            if (_settings.NhkTicker.Shows(information))
                ClearTicker();
            _liveBulletin = information.IsJmaIntensityReport ? information : null;
            if (information.Source == EarthquakeSource.Cenc)
                _ = PublishCountyForecastAsync(information);
        }
        if (TryFocusStrongAlert())
        {
            if (_liveBulletin is not null)
                _ = ShowObservationsAsync(information);
            return;
        }

        _viewingHistory = fromHistory;
        _focusedEarthquakeInformation = information;
        UpdateAlertPageNumber();
        _informationStartedAt = Stopwatch.GetTimestamp();
        _map.TransitionToEarthquakeInformation(
            information,
            _settings.EarthquakeFocusTransitionSeconds, fromHistory);
        EventCard.ShowInformation(_settings, information, _map.FlashAreas, _map.FlashPeak);
        EarthquakePanel.IsVisible = true;
        if (information.IsVirtual)
        {
            ObservationStatus.Text = information.UsesShindo ? Strings.VirtualShindo : Strings.VirtualIntensity;
            ObservationStatus.IsVisible = true;
        }
        else if (information.IsJmaIntensityReport)
            _ = ShowObservationsAsync(information);
        else if (fromHistory)
        {
            ObservationStatus.Text = _map.ShowingInformationEstimate ? Strings.ModelEstimate : Strings.NoRegions;
            ObservationStatus.IsVisible = true;
        }
    }

    private async Task PublishCountyForecastAsync(EarthquakeInformation info)
    {
        _countyBulletin?.Cancel();
        if ((!_settings.NhkTicker.CencEnabled && !_voice.SpeaksCounties) || info.CreateIntensityEstimate() is not { } quake ||
            _map.IntensityLayers.FirstOrDefault(l => l.Scale == IntensityRegionScale.ChinaMacroseismic) is not { } layer)
            return;

        using var request = new CancellationTokenSource();
        _countyBulletin = request;
        try
        {
            var bands = await layer.PredictCountiesAsync(quake, request.Token);
            var threshold = _settings.NhkTicker.MinimumIntensity;
            if (_closed || request.IsCancellationRequested || !bands.Values.Any(b => b >= threshold))
                return;
            if (_settings.NhkTicker.CencEnabled)
            {
                Ticker.Start(info, bands, _map.CountyNames);
                ArrangeTicker();
            }
            if (_earthquakes.Count == 0)
                _voice.Counties(bands, _map.CountyNames, threshold, info.IsVirtual);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Debug.WriteLine(ex); }
        finally
        {
            if (_countyBulletin == request)
                _countyBulletin = null;
        }
    }

    private void StopObservations(bool keepLive = false)
    {
        ObservationStatus.IsVisible = false;
        // A live bulletin can finish its crawl after an EEW takes the camera back.
        if (keepLive && _liveBulletin is not null)
            return;
        _observationRequest?.Cancel();
        _observationRequest = null;
    }

    // A live lookup belongs to the bulletin, not to the shorter camera timer.
    // Reopening the same history row joins the running lookup.
    private async Task<IReadOnlyDictionary<string, byte>?> LoadDetailAsync(EarthquakeInformation info,
        CancellationToken displayToken)
    {
        var existing = _pendingDetails.Find(p => p.Info.EventId == info.EventId);
        if (existing?.Info == info)
            return await existing.Result;
        if (!ReferenceEquals(_liveBulletin, info))
            return await Task.Run(() => JmaObservations.LoadAsync(info, displayToken), displayToken);

        if (existing is not null || _pendingDetails.Count >= 4)
        {
            var obsolete = existing ?? _pendingDetails[0];
            _pendingDetails.Remove(obsolete);
            obsolete.Stop.Cancel();
        }
        using var stop = new CancellationTokenSource();
        var token = stop.Token;
        var lookup = new DetailLookup(info, stop,
            Task.Run(() => JmaObservations.LoadAsync(info, token, liveDetail: true), token));
        _pendingDetails.Add(lookup);
        try
        {
            return await lookup.Result;
        }
        finally
        {
            _pendingDetails.Remove(lookup);
        }
    }

    private string PendingObservationStatus(bool fetching) =>
        _map.ShowingInformationEstimate ? Strings.ModelEstimate : fetching ? Strings.JapanFetching : Strings.JapanMissing;

    private async Task ShowObservationsAsync(EarthquakeInformation info,
        IReadOnlyDictionary<string, byte>? supplied = null)
    {
        using var request = new CancellationTokenSource();
        _observationRequest = request;
        if (ReferenceEquals(_focusedEarthquakeInformation, info))
        {
            ObservationStatus.Text = PendingObservationStatus(fetching: true);
            ObservationStatus.IsVisible = true;
        }
        try
        {
            var bands = supplied ?? info.Observations;
            if (bands is not { Count: > 0 } && !_settings.Fictional)
                bands = !_settings.WolfxReplay && info.JmaObservationTitle == EarthquakeInformation.DetailTitle
                    ? await LoadDetailAsync(info, request.Token)
                    : await Task.Run(() => JmaObservations.LoadAsync(info, request.Token), request.Token);
            if (_closed)
                return;
            if (bands is { Count: > 0 } && info.Observations is not { Count: > 0 })
                History.RememberObservations(info, bands);
            if (request.IsCancellationRequested)
                return;
            if (bands is { Count: > 0 } && ReferenceEquals(_liveBulletin, info))
            {
                Ticker.Start(info, bands, _map.JapanAreaNames);
                ArrangeTicker();
                if (_earthquakes.Count == 0 && info.Source == EarthquakeSource.Jma)
                    _voice.Areas(bands, _map.JapanAreaNames);
                _liveBulletin = null;
            }
            if (!ReferenceEquals(_focusedEarthquakeInformation, info))
                return;
            var shown = bands is not null && _map.ShowObservations(info, bands);
            ObservationStatus.Text = shown ? Strings.JapanObserved : PendingObservationStatus(fetching: false);
            if (info.IsJmaFlash && shown && bands is not null)
                EventCard.ShowInformation(_settings, info, _map.FlashAreas, bands.Values.Max());
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(request, _observationRequest))
                _observationRequest = null;
        }
    }

    private int? GetStrongFocusIndex()
        => _map.Site?.Location.FitStrongAlert == true && _earthquakeLifecycles.Count > 1
            ? LocalAlerts.StrongFocusIndex(_earthquakeLifecycles, _clock.WaveClock.GetUtcNow())
            : null;

    private bool TryFocusStrongAlert(int updatedIndex = -1)
    {
        if (GetStrongFocusIndex() is not int index)
            return false;

        // Keep the camera and event card on the same report without restarting a transition on each tick.
        if (_focusedEarthquakeInformation is not null || index != _focusedEarthquakeIndex)
            FocusEarthquake(index, smoothTransition: true);
        else if (index == updatedIndex)
            ShowEarthquake(_earthquakes[index], smoothTransition: _map.IsCameraTransitioning);
        return true;
    }

    private void AdvanceEarthquakeFocus()
    {
        if (TryFocusStrongAlert())
            return;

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

        StopObservations(keepLive: true);
        _viewingHistory = false;
        _focusedEarthquakeInformation = null;
        _focusedEarthquakeIndex = -1;
        _map.TransitionToIdleView(_settings.EarthquakeFocusTransitionSeconds);
        ShowIdleEarthquakeDisplay();
    }

    private void FocusEarthquake(int index, bool smoothTransition = false)
    {
        StopObservations(keepLive: true);
        _viewingHistory = false;
        _focusedEarthquakeInformation = null;
        _focusedEarthquakeIndex = index;
        UpdateAlertPageNumber();
        ShowEarthquake(_earthquakes[index], smoothTransition);
        var transitionSeconds = smoothTransition
            ? _settings.EarthquakeFocusTransitionSeconds
            : 0;
        _nextFocusChangeAt = DateTimeOffset.UtcNow.AddSeconds(
            _settings.EarthquakeFocusSeconds + transitionSeconds);
    }

    private void UpdateAlertPageNumber()
    {
        var count = _earthquakes.Count;
        var visible = count > 1 && _focusedEarthquakeInformation is null &&
                      (uint)_focusedEarthquakeIndex < (uint)count;
        AlertPageNumber.Text = visible ? string.Format(Strings.PageCount, _focusedEarthquakeIndex + 1, count) : "";
        AlertPageNumber.IsVisible = visible;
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
            if (intensity is int level)
                AddLabel((level == 10 ? "≥" : "") + _settings.FormatChinaIntensity(level), 0, HorizontalAlignment.Right);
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
        _virtual?.Clear();
        _updateTimer.Stop();
        _releaseCheck?.Cancel();
        _countyBulletin?.Cancel();
        _transfer?.Cancel();
        _aboutWindow?.Close();
        _settingsWindow?.Close();
        StopObservations();
        foreach (var lookup in _pendingDetails.ToArray())
            lookup.Stop.Cancel();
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
        await _voice.DisposeAsync();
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
