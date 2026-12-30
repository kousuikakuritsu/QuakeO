using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using QuakeO.Configuration;
using QuakeO.Services;

namespace QuakeO.Views;

public partial class SettingsWindow
{
    private sealed record CacheRow(CacheKind Kind, string Title, TextBlock Files, TextBlock Size,
        Button Clear, Button Confirm, Button Cancel);

    private readonly List<CacheRow> _cacheRows = [];
    private DiskCaches _caches = null!;
    private CancellationTokenSource? _scan;
    private bool _clearing;
    internal event Action? UpdatesCleared;

    internal void ConfigureCaches(DiskCaches caches)
    {
        _caches = caches;
        CacheRoot.Text = string.Format(Strings.CacheRootActive, caches.Root);
        ToolTip.SetTip(CacheRoot, caches.Root);
        RefreshCaches.Click += async (_, _) => await RefreshCachesAsync();
        ChangeCacheLocation.Click += (_, _) =>
        {
            Search.Text = "";
            Categories.SelectedIndex = Setting.Groups.Length - 1;
        };
        Closed += (_, _) => DisplayCaches(false);
        AddCache(CacheKind.Tiles, Strings.CacheTileName);
        AddCache(CacheKind.History, Strings.CacheHistoryName);
        AddCache(CacheKind.EdgeLines, Strings.CacheEdgeLines);
        AddCache(CacheKind.EdgeReports, Strings.CacheEdgeReports);
        AddCache(CacheKind.CustomLines, Strings.CacheCustomLines);
        AddCache(CacheKind.CustomReports, Strings.CacheCustomReports);
        AddCache(CacheKind.Updates, Strings.CacheUpdates);
    }

    private void AddCache(CacheKind kind, string title)
    {
        var files = new TextBlock { FontSize = 12, Foreground = Muted };
        var size = new TextBlock { FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
        var clear = new Button { Content = Strings.CacheClear, Tag = kind, IsEnabled = false };
        var confirm = new Button { Content = Strings.CacheClearConfirm, Foreground = Failure, IsVisible = false };
        var cancel = new Button { Content = Strings.Cancel, IsVisible = false };
        AutomationProperties.SetName(clear, string.Format(Strings.CacheClearName, title));
        var row = new CacheRow(kind, title, files, size, clear, confirm, cancel);
        _cacheRows.Add(row);
        clear.Click += (_, _) => ConfirmCache(row);
        confirm.Click += async (_, _) => await ClearCacheAsync(row);
        cancel.Click += (_, _) => ConfirmCache(null);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { clear, confirm, cancel }
        };
        var label = new StackPanel
        {
            Spacing = 2,
            Children = { new TextBlock { Text = title, FontSize = 15, TextWrapping = TextWrapping.Wrap }, files }
        };
        Grid.SetColumn(size, 1);
        Grid.SetColumn(actions, 2);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 16,
            Children = { label, size, actions }
        };
        ToolTip.SetTip(label, _caches.Folder(kind));
        CacheRows.Children.Add(new Border
        {
            Background = Surface,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(15, 9),
            Child = grid
        });
    }

    private void DisplayCaches(bool visible)
    {
        if (CachePanel.IsVisible == visible)
            return;
        CachePanel.IsVisible = visible;
        if (!visible)
            _scan?.Cancel();
        else if (!_clearing)
            _ = RefreshCachesAsync();
    }

    private void CacheNotice(string? text, IBrush brush)
    {
        CacheMessage.Text = text;
        CacheMessage.Foreground = brush;
        CacheMessage.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void ConfirmCache(CacheRow? selected)
    {
        foreach (var row in _cacheRows)
        {
            row.Clear.IsVisible = row != selected;
            row.Cancel.IsVisible = row.Confirm.IsVisible = row == selected;
        }
        CacheNotice(selected?.Kind switch
        {
            null => null,
            CacheKind.EdgeLines or CacheKind.CustomLines => Strings.CacheConfirmLines,
            CacheKind.Updates => Strings.CacheConfirmUpdates,
            _ => Strings.CacheConfirmOther
        }, Amber);
    }

    private static string DisplayBytes(long bytes)
    {
        ReadOnlySpan<string> units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double amount = bytes;
        int index = 0;
        while (amount >= 1024 && index < units.Length - 1)
        {
            amount /= 1024;
            index++;
        }
        return $"{amount:0.##} {units[index]}";
    }

    private async Task RefreshCachesAsync(bool keepMessage = false)
    {
        _scan?.Cancel();
        using var scan = new CancellationTokenSource();
        _scan = scan;
        if (!keepMessage)
            ConfirmCache(null);
        CacheTotal.Text = Strings.CacheRefreshing;
        CacheRows.IsEnabled = RefreshCaches.IsEnabled = false;
        try
        {
            var sizes = await Task.WhenAll(_cacheRows.Select(row => _caches.MeasureAsync(row.Kind, scan.Token)));
            if (scan.IsCancellationRequested)
                return;
            long total = 0;
            foreach (var (row, usage) in _cacheRows.Zip(sizes))
            {
                total += usage.Bytes;
                row.Files.Text = usage.Skipped == 0 ? string.Format(Strings.CacheFiles, usage.Files) : Strings.CachePartial;
                row.Size.Text = usage.Skipped == 0 ? DisplayBytes(usage.Bytes) :
                    string.Format(Strings.CacheAtLeast, DisplayBytes(usage.Bytes));
                ToolTip.SetTip(row.Size, string.Format(Strings.CacheUsageDetail, usage.Bytes));
                row.Clear.IsEnabled = usage.Files > 0;
            }
            var value = sizes.Any(s => s.Skipped > 0)
                ? string.Format(Strings.CacheAtLeast, DisplayBytes(total)) : DisplayBytes(total);
            CacheTotal.Text = string.Format(Strings.CacheUsageTotal, value);
            CacheRows.IsEnabled = true;
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
        catch (Exception ex)
        {
            CacheTotal.Text = Strings.CachePartial;
            CacheNotice(string.Format(Strings.CacheFailed, ex.Message), Failure);
        }
        finally
        {
            if (_scan == scan)
            {
                _scan = null;
                RefreshCaches.IsEnabled = true;
            }
        }
    }

    private async Task ClearCacheAsync(CacheRow row)
    {
        if (_clearing || _scan is not null || !row.Confirm.IsVisible)
            return;
        _clearing = true;
        ConfirmCache(null);
        CacheRows.IsEnabled = RefreshCaches.IsEnabled = false;
        CacheNotice(string.Format(Strings.CacheDeleting, row.Title), Muted);
        try
        {
            var cleared = await _caches.ClearAsync(row.Kind);
            if (row.Kind == CacheKind.Updates && cleared.Files > 0)
                UpdatesCleared?.Invoke();
            var message = string.Format(Strings.CacheSuccess, row.Title, DisplayBytes(cleared.Bytes));
            if (cleared.Skipped > 0)
                message += string.Format(Strings.CacheSkipped, cleared.Skipped);
            CacheNotice(message, cleared.Skipped == 0 ? Accent : Amber);
        }
        catch (Exception ex)
        {
            CacheNotice(string.Format(Strings.CacheFailed, ex.Message), Failure);
        }
        finally
        {
            _clearing = false;
        }
        if (CachePanel.IsVisible)
            await RefreshCachesAsync(keepMessage: true);
    }
}
