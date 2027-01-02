using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using QuakeO.Configuration;
using QuakeO.Models;
using QuakeO.Services;

namespace QuakeO.Views;

public partial class MainWindow
{
    private SettingsWindow? _settingsWindow;

    internal void ShowSettingsHintOnce(string stateDirectory)
    {
        var marker = Path.Combine(stateDirectory, "settings-hint-shown");
        if (File.Exists(marker))
            return;
        try
        {
            Directory.CreateDirectory(stateDirectory);
            using var file = File.Open(marker, FileMode.CreateNew, FileAccess.Write);
        }
        catch (IOException) when (File.Exists(marker))
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only profile must not prevent the window or alert feeds from starting.
            Debug.WriteLine(ex);
        }
        SettingsHint.IsVisible = true;
        DispatcherTimer.RunOnce(() => SettingsHint.IsVisible = false, TimeSpan.FromSeconds(8));
    }

    private void OpenSettings()
    {
        SettingsHint.IsVisible = false;
        if (_settingsWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var dialog = CreateSettingsWindow();
        _settingsWindow = dialog;
        dialog.Closed += (_, _) => _settingsWindow = null;
        dialog.Show(this);
        _ = CheckReleasesAsync();
    }

    internal SettingsWindow CreateSettingsWindow(Action<bool>? setAutoStart = null)
    {
        var dialog = new SettingsWindow { Icon = Icon };
        dialog.AboutRequested += OpenAbout;
        dialog.UpdatesCleared += () =>
        {
            if (_packageFile is not null && !File.Exists(_packageFile))
            {
                _packageFile = null;
                _previousInstallFailed = false;
                _updateMessage = null;
                RefreshReleaseStatus();
            }
        };
        dialog.VoicePreviewRequested += line => _voice.Preview(line,
            message => Dispatcher.UIThread.Post(() => dialog.ShowError(message)));
        void ShowStatus(string _) => Dispatcher.UIThread.Post(() => dialog.ShowEdgeStatus(_voice.Status, _voice.Ready));
        dialog.EdgeRetryRequested += _voice.RestartCache;
        _voice.StatusChanged += ShowStatus;
        dialog.ShowEdgeStatus(_voice.Status, _voice.Ready);
        dialog.Closed += (_, _) =>
        {
            _voice.StatusChanged -= ShowStatus;
            _voice.StopPreview();
        };
        dialog.LocationPickRequested += () => BeginMapPick(dialog);
        dialog.ViewEditRequested += () => BeginMapPick(dialog, editView: true);
        dialog.Closed += (_, _) => CancelMapPick(dialog);
        try
        {
            var store = new SettingsStore(_settings, setAutoStart);
            dialog.ConfigureCaches(new DiskCaches(_settings, _voice));
            dialog.Configure(store, ApplySettings, RestartApplication);
            if (StartupError is not null)
                dialog.ShowError(StartupError);
        }
        catch (Exception ex)
        {
            dialog.ShowError(string.Format(Strings.ReadConfigError, ex.Message));
        }
        return dialog;
    }

    internal static ProcessStartInfo RestartCommand()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException(Strings.MissingExecutable);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Environment.CurrentDirectory,
            UseShellExecute = false
        };
        // With dotnet QuakeO.dll the host also needs the managed entry point.
        var host = Path.GetFileNameWithoutExtension(executable);
        var skip = host.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        foreach (var argument in Environment.GetCommandLineArgs().Skip(skip))
            if (argument != LoginStartup.Argument)
                start.ArgumentList.Add(argument);
        return start;
    }

    private void StartNewInstance()
    {
        using var next = Process.Start(RestartCommand()) ?? throw new InvalidOperationException(Strings.RestartFailed);
        _restarting = true;
    }

    private void RestartApplication()
    {
        StartNewInstance();
        ExitApplication();
    }

    private void ConfigureCameraPanels()
    {
        LayoutUpdated -= UpdateCameraPanels;
        if (_settings.PreferAffectedLand || _settings.Location?.FitStrongAlert == true)
        {
            _cameraPanels = [EarthquakePanel, LegendPanel, LocalCard, TsunamiPanel.VisibleTable, TickerHost,
                ClockRow, DebugPanel, FpsText, ConnectionNotice, ReplayCommandPanel];
            LayoutUpdated += UpdateCameraPanels;
        }
        else
        {
            _cameraPanels = [];
            _map.SetCameraPanels([]);
        }
    }

    private void ApplySettings(AppSettings settings, Setting field)
    {
        if (_closed || _exiting)
            return;
        var old = _settings;
        _settings = settings;
        if (old.AutoDownloadUpdates != settings.AutoDownloadUpdates)
            ConfigureUpdateChecks();
        if (old.InstallUpdatesOnExit != settings.InstallUpdatesOnExit)
            RefreshReleaseStatus();
        if (field.Id == "app.auto_start")
            StartupError = null;
        _audio.Muted = settings.MutedSounds;
        var siteChanged = old.Location?.Latitude != settings.Location?.Latitude ||
                          old.Location?.Longitude != settings.Location?.Longitude;
        if (old.Voice != settings.Voice || siteChanged)
            _voice.Configure(settings.Voice, siteChanged);
        _map.ApplySettings(settings, field);
        if (old.SimulationShowMainlandStations != settings.SimulationShowMainlandStations)
            _virtual?.SetMainlandStationsVisible(settings.SimulationShowMainlandStations);
        var notationChanged = old.RomanIntensity != settings.RomanIntensity;
        if (old.NhkTicker != settings.NhkTicker || field.IsPalette || notationChanged)
        {
            Ticker.ApplySettings(settings.NhkTicker, settings);
            ArrangeTicker();
        }
        if (old.PreferAffectedLand != settings.PreferAffectedLand ||
            old.Location?.FitStrongAlert != settings.Location?.FitStrongAlert)
            ConfigureCameraPanels();
        if (field.Section == "wolfx")
            _wolfxClient?.UpdateReceiveOptions(settings.WolfxReplyToHeartbeat, settings.WolfxMaxAlertAgeSeconds,
                settings.WolfxValidateAlertTime, settings.EewSources);
        if (old.Fullscreen != settings.Fullscreen)
        {
            WindowDecorations = settings.Fullscreen ? WindowDecorations.None : WindowDecorations.Full;
            WindowState = settings.Fullscreen ? WindowState.FullScreen : WindowState.Normal;
        }
        if (old.ShowFps != settings.ShowFps)
        {
            _map.ConsumeRenderedFrameCount();
            _statusStopwatch.Restart();
            FpsText.Text = Strings.FpsPending;
            FpsText.IsVisible = settings.ShowFps;
            UpdateHistoryInset();
        }
        if (old.Debug != settings.Debug)
        {
            DebugPanel.IsVisible = settings.Debug;
            ClockRow.IsVisible = !settings.Debug;
            _lastDisplaySecond = long.MinValue;
            UpdateClock(_clock.GetUtcNow());
            UpdateDebugStatus();
        }
        if ((old.ShowTsunamiForecast != settings.ShowTsunamiForecast || old.Debug != settings.Debug ||
             old.TsunamiMaxRows != settings.TsunamiMaxRows || old.TsunamiPageSeconds != settings.TsunamiPageSeconds) &&
            (_simulatedTsunami ?? _tsunami) is { } report)
            ShowTsunami(report, _clock.GetUtcNow());

        if (field.Section is "location" or "intensity")
        {
            for (var i = 0; i < _earthquakes.Count; i++)
            {
                var quake = _earthquakes[i];
                _earthquakeLifecycles[i].UpdateLocal(_map.Site?.Estimate(quake));
                if (field.Section == "intensity")
                    _earthquakeLifecycles[i].MaximumAffectedRegionDistanceKm = _map.GetMaximumAffectedRegionDistanceKm(quake);
            }
            if (_map.Site is null)
                LocalCard.Update(settings, null, _clock.WaveClock.GetUtcNow());
            else
                UpdateLocalAlerts(_clock.WaveClock.GetUtcNow());
            TryFocusStrongAlert();
        }

        if (field.Section == "colors" || notationChanged)
            LocalCard.RefreshColors(settings);
        if (old.HistoryShowSource != settings.HistoryShowSource || old.HistoryCenterSource != settings.HistoryCenterSource)
            History.ApplySettings(settings);
        else if (old.HistoryLatestScale != settings.HistoryLatestScale)
            History.ApplySettings(settings, refreshContent: false);
        if (field.IsPalette || notationChanged)
        {
            IntensityLegend.Children.Clear();
            PopulateIntensityLegend();
        }
        if (field.IsPalette || notationChanged || old.ShowCwaSource != settings.ShowCwaSource ||
            old.ShowCencSource != settings.ShowCencSource || old.ShowJmaSource != settings.ShowJmaSource ||
            field.Section == "intensity")
        {
            History.ApplySettings(settings);
            if (_focusedEarthquakeInformation is { } info)
            {
                EventCard.ShowInformation(settings, info, _map.FlashAreas, _map.FlashPeak);
                if (field.Section == "intensity" && !info.IsVirtual &&
                    info.JmaObservationTitle == EarthquakeInformation.DetailTitle && ObservationStatus.Text != Strings.JapanObserved)
                    ObservationStatus.Text = PendingObservationStatus(_observationRequest is not null);
                else if (_viewingHistory && field.Section == "intensity" && (ObservationStatus.Text == Strings.ModelEstimate || ObservationStatus.Text == Strings.NoRegions))
                    ObservationStatus.Text = _map.ShowingInformationEstimate ? Strings.ModelEstimate : Strings.NoRegions;
            }
            else if ((uint)_focusedEarthquakeIndex < (uint)_earthquakes.Count)
                EventCard.ShowAlert(settings, _earthquakes[_focusedEarthquakeIndex], _map.GetSimulationPeak(_focusedEarthquakeIndex));
        }
        if (old.EarthquakeFocusSeconds != settings.EarthquakeFocusSeconds && _focusedEarthquakeIndex >= 0)
            _nextFocusChangeAt = DateTimeOffset.UtcNow.AddSeconds(settings.EarthquakeFocusSeconds);
    }
}
