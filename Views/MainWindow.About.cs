using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using QuakeO.Models;
using QuakeO.Services;

namespace QuakeO.Views;

public partial class MainWindow
{
    private AboutWindow? _aboutWindow;
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(6) };
    private CancellationTokenSource? _releaseCheck;
    private DateTimeOffset _nextReleaseCheck;
    private ReleaseInfo? _latestRelease;
    private bool _releaseCheckFailed;
    private CancellationTokenSource? _transfer;
    private int? _downloadPercent;
    private string? _packageFile;
    private bool _previousInstallFailed;
    private string? _updateMessage;
    private bool _restarting;

    private ReleaseInfo? AvailableRelease => _latestRelease?.Version > GitHubReleases.Current ? _latestRelease : null;

    private void StartUpdateChecks()
    {
        if (WindowsUpdate.Target is { } target)
        {
            _ = Task.Run(async () =>
            {
                // A previous instance may still be finishing its shutdown after a restart.
                await Task.Delay(TimeSpan.FromSeconds(5));
                try { WindowsUpdate.CleanBackup(target, GitHubReleases.Current); }
                catch (Exception ex) { Debug.WriteLine(ex); }
            });
        }
        _updateTimer.Tick += (_, _) => _ = CheckReleasesAsync(force: true);
        ConfigureUpdateChecks();
    }

    private void ConfigureUpdateChecks()
    {
        if (_settings.Fictional || !_settings.AutoDownloadUpdates)
        {
            _updateTimer.Stop();
            if (_downloadPercent.HasValue)
                _transfer?.Cancel();
            return;
        }
        _updateTimer.Start();
        _ = CheckReleasesAsync(force: true);
    }

    private void OpenAbout()
    {
        if (_aboutWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }

        var dialog = new AboutWindow { Icon = Icon };
        _aboutWindow = dialog;
        dialog.Closed += (_, _) => _aboutWindow = null;
        dialog.CheckRequested += () => _ = CheckReleasesAsync(force: true);
        dialog.UpdateRequested += () => _ = TransferUpdateAsync();
        dialog.OpenFolderRequested += () =>
        {
            try { OpenUpdatePath(UpdatePackage.Folder(_settings.CacheRoot)); }
            catch (Exception ex)
            {
                _updateMessage = ex.Message;
                RefreshReleaseStatus();
            }
        };
        dialog.Show(this);
        _ = CheckReleasesAsync();
    }

    private void RefreshReleaseStatus()
    {
        var update = AvailableRelease;
        var ready = _packageFile is not null;
        _settingsWindow?.ShowUpdate(update?.Version, _downloadPercent, ready, _previousInstallFailed);
        if (_aboutWindow is not { } dialog)
            return;
        dialog.ShowStatus(update?.Version, _releaseCheck is not null, _releaseCheckFailed);
        var busy = _transfer is not null || _releaseCheck is not null;
        var (details, action) = update switch
        {
            null => (null, null),
            { Package: null } => (Strings.UpdateManualOnly, null),
            _ when _downloadPercent is int percent => (string.Format(Strings.UpdatePercent, percent), null),
            _ when _transfer is not null => (Strings.UpdatePreparing, null),
            _ when !ready => (null, Strings.DownloadUpdate),
            _ when _previousInstallFailed && WindowsUpdate.Target is not null =>
                (Strings.UpdateExitFailed, Strings.InstallAndRestart),
            _ when WindowsUpdate.Target is not null => (_settings.InstallUpdatesOnExit
                ? Strings.UpdateOnExit : Strings.UpdateReady, Strings.InstallAndRestart),
            _ when OperatingSystem.IsLinux() => (Strings.UpdateDebReady, Strings.OpenDeb),
            _ => (Strings.UpdateManualReady, null)
        };
        dialog.ShowTransfer(_updateMessage ?? details, _downloadPercent, action, ready, busy);
    }

    private async Task CheckReleasesAsync(bool force = false)
    {
        if (_closed || _exiting)
            return;
        if (_settings.Fictional)
        {
            _aboutWindow?.ShowOffline();
            return;
        }
        // Both windows share the in-flight request and the last successful result.
        if (_releaseCheck is not null || _transfer is not null || (!force && DateTimeOffset.UtcNow < _nextReleaseCheck))
        {
            RefreshReleaseStatus();
            return;
        }

        using var check = new CancellationTokenSource();
        _releaseCheck = check;
        RefreshReleaseStatus();
        ReleaseInfo? latest = null;
        try
        {
            // System proxy discovery may block, especially on Linux desktops.
            latest = await Task.Run(() => GitHubReleases.GetLatestAsync(check.Token), check.Token);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
        finally
        {
            _releaseCheck = null;
        }
        if (_closed || _exiting)
            return;
        _releaseCheckFailed = latest is null;
        _updateTimer.Interval = TimeSpan.FromMinutes(_releaseCheckFailed ? 5 : 360);
        _nextReleaseCheck = DateTimeOffset.UtcNow + _updateTimer.Interval;
        if (latest is not null)
        {
            if (_latestRelease != latest)
            {
                _packageFile = null;
                _previousInstallFailed = false;
            }
            _latestRelease = latest;
            _updateMessage = null;
            if (AvailableRelease?.Package is not null && _settings.AutoDownloadUpdates && _packageFile is null)
            {
                await TransferUpdateAsync();
                return;
            }
        }
        RefreshReleaseStatus();
    }

    private async Task TransferUpdateAsync()
    {
        if (_closed || _exiting || _settings.Fictional || _releaseCheck is not null || _transfer is not null ||
            AvailableRelease?.Package is not { } package)
            return;
        using var operation = new CancellationTokenSource();
        _transfer = operation;
        _updateMessage = null;
        var file = _packageFile;
        try
        {
            if (file is null)
            {
                _downloadPercent = 0;
                RefreshReleaseStatus();
                var progress = new Progress<int>(value =>
                {
                    if (_transfer != operation || _closed)
                        return;
                    _downloadPercent = value;
                    RefreshReleaseStatus();
                });
                var root = _settings.CacheRoot;
                var result = await Task.Run(async () =>
                {
                    var path = await package.DownloadAsync(root, progress, operation.Token);
                    return (path, failed: File.Exists(path + UpdatePackage.FailureSuffix));
                });
                if (!operation.IsCancellationRequested)
                    (_packageFile, _previousInstallFailed) = result;
                return;
            }

            RefreshReleaseStatus();
            if (OperatingSystem.IsLinux())
            {
                using var verified = await Task.Run(() => package.OpenVerifiedAsync(file, operation.Token));
                if (!operation.IsCancellationRequested && _packageFile == file)
                    OpenUpdatePath(file);
            }
            else if (WindowsUpdate.Target is { } target && CanRestartForUpdate())
            {
                using var staged = await Task.Run(() => WindowsUpdate.PrepareAsync(package, file, target,
                    GitHubReleases.Current, operation.Token));
                if (!operation.IsCancellationRequested && _packageFile == file && CanRestartForUpdate())
                {
                    staged.Apply(StartNewInstance);
                    ExitApplication();
                }
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            if (ex is InvalidDataException || (file is not null && !File.Exists(file)))
            {
                _packageFile = null;
                _previousInstallFailed = false;
            }
            _updateMessage = ex is InvalidDataException ? Strings.UpdateInvalid :
                file is null ? Strings.UpdateDownloadFailed : Strings.UpdateInstallFailed;
        }
        finally
        {
            _downloadPercent = null;
            _transfer = null;
            if (!_closed)
                RefreshReleaseStatus();
        }
    }

    private static void OpenUpdatePath(string path)
    {
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private bool CanRestartForUpdate()
    {
        if (_earthquakes.Count == 0 && _tsunamiStatus != TsunamiStatus.Active)
            return true;
        _updateMessage = Strings.UpdateWaitForAlerts;
        return false;
    }

    // Called after closing the desktop lifetime, never when just hiding to the tray.
    internal void InstallUpdateOnExit()
    {
        if (!_exiting || _restarting || !_settings.InstallUpdatesOnExit || _settings.Fictional ||
            WindowsUpdate.Target is not { } target || AvailableRelease?.Package is not { } package ||
            _packageFile is not { } file)
            return;
        WindowsUpdate.InstallOnExit(package, file, target, GitHubReleases.Current);
    }
}
