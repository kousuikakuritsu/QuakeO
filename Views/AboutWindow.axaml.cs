using Avalonia.Controls;
using Avalonia.Input;
using QuakeO.Services;

namespace QuakeO.Views;

public partial class AboutWindow : Window
{
    internal event Action? CheckRequested;
    internal event Action? UpdateRequested;
    internal event Action? OpenFolderRequested;

    public AboutWindow()
    {
        InitializeComponent();
        AppVersion.Text = GitHubReleases.CurrentLabel;
        ProjectLink.NavigateUri = GitHubReleases.ProjectPage;
        ReleaseLink.NavigateUri = GitHubReleases.LatestPage;
        CheckNow.Click += (_, _) => CheckRequested?.Invoke();
        UpdateAction.Click += (_, _) => UpdateRequested?.Invoke();
        OpenDownloads.Click += (_, _) => OpenFolderRequested?.Invoke();
        Done.Click += (_, _) => Close();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    internal void ShowOffline()
    {
        CheckNow.IsEnabled = false;
        UpdateStatus.Text = Strings.FictionalOffline;
    }

    internal void ShowTransfer(string? details, int? percent, string? action, bool ready, bool busy)
    {
        UpdateDetails.Text = details;
        UpdateDetails.IsVisible = details is not null;
        DownloadProgress.IsVisible = percent.HasValue;
        DownloadProgress.Value = percent ?? 0;
        UpdateButtons.IsVisible = ready || action is not null;
        UpdateAction.IsVisible = action is not null;
        UpdateAction.Content = action;
        UpdateAction.IsEnabled = !busy;
        OpenDownloads.IsVisible = ready;
        if (busy)
            CheckNow.IsEnabled = false;
    }

    internal void ShowStatus(Version? update, bool checking, bool failed)
    {
        CheckNow.IsEnabled = !checking;
        ReleaseLink.IsVisible = update is not null;
        UpdateStatus.Text = (checking, failed, update) switch
        {
            (true, _, _) => Strings.CheckingUpdates,
            (_, true, _) => Strings.UpdateCheckFailed,
            (_, _, { } version) => string.Format(Strings.UpdateAvailable, version),
            _ => Strings.NoUpdates
        };
    }
}
