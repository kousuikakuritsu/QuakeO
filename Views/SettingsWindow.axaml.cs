using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using QuakeO.Configuration;
using QuakeO.Services;
using System.Globalization;

namespace QuakeO.Views;

public partial class SettingsWindow : Window
{
    private static readonly IBrush Muted = Brush.Parse("#A7BBCC");
    private static readonly IBrush Accent = Brush.Parse("#73E1C2");
    private static readonly IBrush Amber = Brush.Parse("#FFCB72");
    private static readonly IBrush Failure = Brush.Parse("#FF9A94");
    private static readonly IBrush Surface = Brush.Parse("#17293B");
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Dictionary<Setting, string> _pending = [];
    private readonly Dictionary<Setting, string> _errors = [];
    private readonly Dictionary<Setting, Border> _rows = [];
    private readonly Dictionary<Setting, TextBox> _coordinates = [];
    private bool _advancedUnlocked;
    internal event Action? LocationPickRequested;
    internal event Action? AboutRequested;
    private SettingsStore _store = null!;
    private Action<AppSettings, Setting> _apply = null!;

    public SettingsWindow()
    {
        InitializeComponent();
        About.Content = string.Format(Strings.AboutShortcut, GitHubReleases.CurrentLabel);
        About.Click += (_, _) => AboutRequested?.Invoke();
        UpdateLink.NavigateUri = GitHubReleases.LatestPage;
        ConfirmRisk.Click += (_, _) =>
        {
            _advancedUnlocked = true;
            ConfirmRisk.IsVisible = false;
            foreach (var (field, row) in _rows)
                if (field.IsAdvanced)
                    row.IsEnabled = true;
        };
        _debounce.Tick += (_, _) => Flush();
        Closing += (_, _) => Flush();
        PickLocation.Click += (_, _) =>
        {
            Flush();
            LocationPickRequested?.Invoke();
        };
        Done.Click += (_, _) =>
        {
            Flush();
            if (_errors.Count == 0)
                Close();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F2)
            {
                e.Handled = true;
                AboutRequested?.Invoke();
            }
            if (e.Key == Key.Escape)
                Close();
            if (e.Key == Key.Enter)
                Flush();
        };
    }

    internal void ShowUpdate(Version? update)
    {
        UpdateLink.IsVisible = update is not null;
        UpdateLink.Content = update is null ? null : string.Format(Strings.UpdateAvailable, update);
    }

    internal void Configure(SettingsStore store, Action<AppSettings, Setting> apply, Action restart)
    {
        _store = store;
        _apply = apply;
        FileLocation.Text = Path.GetFileName(store.FilePath) == "config.local.toml"
            ? string.Format(Strings.DevelopmentConfig, store.FilePath)
            : store.FilePath;
        ToolTip.SetTip(FileLocation, store.FilePath);
        Restart.Click += (_, _) =>
        {
            Flush();
            if (_errors.Count > 0 || store.PendingRestart.Count == 0)
                return;
            try { restart(); }
            catch (Exception ex) { Message(string.Format(Strings.RestartError, ex.Message), Failure); }
        };
        Categories.ItemsSource = Setting.Groups.Select(g => g.Title).ToArray();
        Categories.SelectionChanged += (_, _) =>
        {
            Search.Text = "";
            DisplayPage();
        };
        Search.TextChanged += (_, _) => DisplayPage();
        Categories.SelectedIndex = 0;
        UpdateFooter();
    }

    internal void ShowError(string message) => Message(message, Failure);

    internal void SetPickedLocation(double latitude, double longitude)
    {
        var lat = Setting.All.Single(f => f.Id == "location.latitude");
        var lon = Setting.All.Single(f => f.Id == "location.longitude");
        try
        {
            var settings = _store.SaveChanges(
                (lat, latitude.ToString("0.######", CultureInfo.InvariantCulture)),
                (lon, longitude.ToString("0.######", CultureInfo.InvariantCulture)));
            foreach (var field in new[] { lat, lon })
            {
                _errors.Remove(field);
                if (_coordinates.TryGetValue(field, out var box))
                {
                    box.Text = _store.Get(field);
                    _rows[field].BorderBrush = null;
                }
            }
            _apply(settings, lat);
            UpdateFooter();
            if (settings.Location is null)
                Message(Strings.LocationSaved, Amber);
        }
        catch (Exception ex)
        {
            ShowError(string.Format(Strings.LocationError, ex.Message));
        }
    }

    private void DisplayPage()
    {
        if (Categories.SelectedIndex < 0)
            return;
        var group = Setting.Groups[Categories.SelectedIndex];
        var query = Search.Text?.Trim() ?? "";
        var items = query.Length == 0 ? group.Items : Setting.All.Where(f =>
            f.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            f.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            f.Hint.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Heading.Text = query.Length == 0 ? group.Title : string.Format(Strings.SearchResults, items.Length);
        Description.Text = items.Length == 0 ? Strings.NoResults :
            items.Any(f => f.IsColor) ? Strings.ColorHelp :
            Strings.SaveHelp;
        AdvancedWarning.IsVisible = items.Any(f => f.IsAdvanced);
        PickLocation.IsVisible = items.Any(f => f.IsCoordinate || f.Id == "location.enabled");
        Rows.Children.Clear();
        foreach (var field in items)
        {
            if (!_rows.TryGetValue(field, out var row))
                _rows[field] = row = CreateRow(field);
            row.IsEnabled = !field.IsAdvanced || _advancedUnlocked;
            Rows.Children.Add(row);
        }
        Scroller.Offset = default;
    }

    private Border CreateRow(Setting field)
    {
        var wide = field.Key is "websocket_url" or "title";
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 12,
            RowSpacing = wide ? 9 : 0
        };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        title.Children.Add(new TextBlock { Text = field.Label, FontSize = 15, FontWeight = FontWeight.Medium });
        if (field.IsAdvanced)
            title.Children.Add(new TextBlock { Text = Strings.Advanced, FontSize = 12, Foreground = Amber, VerticalAlignment = VerticalAlignment.Center });
        if (field.Restart)
            title.Children.Add(new TextBlock { Text = Strings.RestartRequired, FontSize = 12, Foreground = Amber, VerticalAlignment = VerticalAlignment.Center });
        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(title);
        if (field.Hint.Length > 0)
            labels.Children.Add(new TextBlock { Text = field.Hint, FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap });
        ToolTip.SetTip(labels, field.Id);
        grid.Children.Add(labels);
        var editor = CreateEditor(field, wide);
        editor.Tag = field.Id;
        Avalonia.Automation.AutomationProperties.SetName(editor, field.Label);
        if (wide)
        {
            Grid.SetColumnSpan(labels, 2);
            Grid.SetRow(editor, 1);
            Grid.SetColumnSpan(editor, 2);
        }
        else
            Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);
        return new Border
        {
            Background = Surface,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(15, 11),
            Child = grid
        };
    }

    private Control CreateEditor(Setting field, bool wide)
    {
        var current = _store.Get(field);
        if (field.Default is bool)
        {
            var toggle = new ToggleSwitch
            {
                IsChecked = bool.TryParse(current, out var enabled) && enabled,
                OnContent = Strings.Enabled,
                OffContent = Strings.Disabled,
                MinWidth = 92
            };
            toggle.IsCheckedChanged += (_, _) =>
            {
                var value = (toggle.IsChecked == true).ToString();
                if (_store.Get(field) == value)
                    return;
                Save(field, value);
                if (_errors.Remove(field, out var error))
                {
                    toggle.IsChecked = bool.Parse(_store.Get(field));
                    _rows[field].BorderBrush = null;
                    UpdateFooter();
                    ShowError(string.Format(Strings.NamedError, field.Label, error));
                }
            };
            return toggle;
        }
        if (field.IsShindo || field.Id is "kyoshin_monitor.style" or "app.mode")
        {
            string[] values = field.IsShindo ? Setting.ShindoChoices : field.Id == "app.mode"
                ? ["normal", "replay", "fictional"] : ["mix", "nied", "srev"];
            string[] labels = field.IsShindo ? ["0", "1", "2", "3", "4", Strings.Choice5Weak, Strings.Choice5Strong, Strings.Choice6Weak, Strings.Choice6Strong, "7"]
                : field.Id == "app.mode" ? [Strings.NormalMode, Strings.ReplayMode, Strings.FictionalMode]
                : [Strings.Mixed, Strings.NiedStyle, Strings.SrevStyle];
            if (field.IsTickerShindo)
            {
                values = values[1..];
                labels = labels[1..];
            }
            var combo = new ComboBox
            {
                ItemsSource = labels,
                SelectedIndex = Math.Max(0, Array.IndexOf(values, current.ToLowerInvariant())),
                Width = 132
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex >= 0)
                    Save(field, values[combo.SelectedIndex]);
            };
            return combo;
        }

        var box = new TextBox { Text = current, PlaceholderText = field.IsCoordinate ? Strings.NotSet : "" };
        if (!wide)
            box.Width = 132;
        if (field.IsCoordinate)
            _coordinates[field] = box;
        ColorPicker? preview = null;
        var syncingColor = false;
        if (field.IsColor)
        {
            preview = new ColorPicker
            {
                Color = Color.Parse(current),
                Width = 54,
                Height = 34,
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(preview, Strings.ChooseColor);
            Avalonia.Automation.AutomationProperties.SetName(preview, string.Format(Strings.ChooseField, field.Label));
            preview.ColorChanged += (_, _) =>
            {
                if (!syncingColor)
                    box.Text = Setting.Hex(preview.Color);
            };
        }
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty)
                return;
            var input = box.Text ?? "";
            if (preview is not null && Setting.TryColor(input, out var color) && color != preview.Color)
            {
                syncingColor = true;
                try { preview.Color = color; }
                finally { syncingColor = false; }
            }
            if (field.IsCoordinate && input == _store.Get(field) && !_errors.ContainsKey(field))
            {
                _pending.Remove(field);
                return;
            }
            _pending[field] = input;
            _debounce.Stop();
            _debounce.Start();
            Message(Strings.Editing, Muted);
        };
        box.LostFocus += (_, _) => Flush();
        if (preview is null)
            return box;
        var colors = new StackPanel { Orientation = Orientation.Horizontal };
        colors.Children.Add(preview);
        colors.Children.Add(box);
        return colors;
    }

    private void Flush()
    {
        _debounce.Stop();
        foreach (var (field, input) in _pending.ToArray())
            Save(field, input);
        _pending.Clear();
    }

    private void Save(Setting field, string input)
    {
        if (field.IsAdvanced && !_advancedUnlocked)
            return;
        try
        {
            if (_store.Get(field) != input)
            {
                var settings = _store.Save(field, input);
                if (!field.Restart)
                    _apply(settings, field);
            }
            _errors.Remove(field);
            _rows[field].BorderBrush = null;
        }
        catch (Exception ex)
        {
            _errors[field] = ex.Message;
            _rows[field].BorderBrush = Failure;
        }
        UpdateFooter();
    }

    private void UpdateFooter()
    {
        var pending = _store.PendingRestart;
        Restart.IsVisible = pending.Count != 0;
        Restart.Content = string.Format(Strings.RestartButton, pending.Count);
        Restart.IsEnabled = _errors.Count == 0;
        ToolTip.SetTip(Restart, string.Join("\n", Setting.All.Where(f => pending.Contains(f.Id)).Select(f => f.Label)));
        if (_errors.Count > 0)
        {
            var (field, message) = _errors.First();
            Message(string.Format(Strings.FieldError, field.Label, message), Failure);
        }
        else if (pending.Count > 0)
            Message(string.Format(Strings.PendingRestart, pending.Count), Amber);
        else
            Message(Strings.AutoSave, Accent);
    }

    private void Message(string text, IBrush brush)
    {
        Status.Text = text;
        Status.Foreground = brush;
    }
}
