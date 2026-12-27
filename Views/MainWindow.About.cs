using System.Diagnostics;
using Avalonia.Controls;
using QuakeO.Services;

namespace QuakeO.Views;

public partial class MainWindow
{
    private AboutWindow? _aboutWindow;
    private CancellationTokenSource? _releaseCheck;
    private DateTimeOffset _nextReleaseCheck;
    private Version? _latestRelease;
    private bool _releaseCheckFailed;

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
        dialog.Show(this);
        _ = CheckReleasesAsync();
    }

    private void RefreshReleaseStatus()
    {
        var update = _latestRelease > GitHubReleases.Current ? _latestRelease : null;
        _settingsWindow?.ShowUpdate(update);
        _aboutWindow?.ShowStatus(update, _releaseCheck is not null, _releaseCheckFailed);
    }

    private async Task CheckReleasesAsync(bool force = false)
    {
        if (_settings.Fictional)
        {
            _aboutWindow?.ShowOffline();
            return;
        }
        // Both windows share the in-flight request and the last successful result.
        if (_releaseCheck is not null || (!force && DateTimeOffset.UtcNow < _nextReleaseCheck))
        {
            RefreshReleaseStatus();
            return;
        }

        using var check = new CancellationTokenSource();
        _releaseCheck = check;
        RefreshReleaseStatus();
        Version? latest = null;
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
        if (_closed)
            return;
        _releaseCheckFailed = latest is null;
        _latestRelease = latest ?? _latestRelease;
        _nextReleaseCheck = DateTimeOffset.UtcNow.AddMinutes(_releaseCheckFailed ? 5 : 360);
        RefreshReleaseStatus();
    }
}
