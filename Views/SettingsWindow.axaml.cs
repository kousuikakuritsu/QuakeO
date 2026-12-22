using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using QuakeO.Configuration;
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
    private SettingsStore _store = null!;
    private Action<AppSettings, Setting> _apply = null!;

    public SettingsWindow()
    {
        InitializeComponent();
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
            if (e.Key == Key.Escape)
                Close();
            if (e.Key == Key.Enter)
                Flush();
        };
    }

    internal void Configure(SettingsStore store, Action<AppSettings, Setting> apply, Action restart)
    {
        _store = store;
        _apply = apply;
        FileLocation.Text = Path.GetFileName(store.FilePath) == "config.local.toml"
            ? $"开发模式 · config.local.toml · {store.FilePath}"
            : store.FilePath;
        ToolTip.SetTip(FileLocation, store.FilePath);
        Restart.Click += (_, _) =>
        {
            Flush();
            if (_errors.Count > 0 || store.PendingRestart.Count == 0)
                return;
            try { restart(); }
            catch (Exception ex) { Message("无法重启 · " + ex.Message, Failure); }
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
                Message("已保存坐标 · 打开「启用所在地」后显示标记和本地提醒", Amber);
        }
        catch (Exception ex)
        {
            ShowError("无法设置所在地 · " + ex.Message);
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
        Heading.Text = query.Length == 0 ? group.Title : $"搜索结果 · {items.Length}";
        Description.Text = items.Length == 0 ? "未找到匹配项，请尝试其他关键词" :
            items.Any(f => f.IsColor) ? "点击色块选择颜色，或输入 #RRGGBB 或 #AARRGGBB。更改自动保存。" :
            "更改自动保存，标有「需重启」的设置将在重启后生效。";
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
            title.Children.Add(new TextBlock { Text = "高级", FontSize = 12, Foreground = Amber, VerticalAlignment = VerticalAlignment.Center });
        if (field.Restart)
            title.Children.Add(new TextBlock { Text = "需重启", FontSize = 12, Foreground = Amber, VerticalAlignment = VerticalAlignment.Center });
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
                OnContent = "开启",
                OffContent = "关闭",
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
                    ShowError($"{field.Label} · {error}");
                }
            };
            return toggle;
        }
        if (field.IsShindo || field.Id == "kyoshin_monitor.style")
        {
            var values = field.IsShindo ? Setting.ShindoChoices : ["mix", "nied", "srev"];
            string[] labels = field.IsShindo ? ["0", "1", "2", "3", "4", "5 弱", "5 强", "6 弱", "6 强", "7"]
                : ["混合", "NIED", "SREV"];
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

        var box = new TextBox { Text = current, PlaceholderText = field.IsCoordinate ? "未设置" : "" };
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
            ToolTip.SetTip(preview, "点击选择颜色");
            Avalonia.Automation.AutomationProperties.SetName(preview, "选择" + field.Label);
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
            Message("正在编辑…", Muted);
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
        Restart.Content = $"重启 QuakeO  ·  {pending.Count}";
        Restart.IsEnabled = _errors.Count == 0;
        ToolTip.SetTip(Restart, string.Join("\n", Setting.All.Where(f => pending.Contains(f.Id)).Select(f => f.Label)));
        if (_errors.Count > 0)
        {
            var (field, message) = _errors.First();
            Message($"{field.Label} · {message}。本项未应用，关闭时将放弃无效输入。", Failure);
        }
        else if (pending.Count > 0)
            Message($"已保存 · {pending.Count} 项等待重启", Amber);
        else
            Message("自动保存已开启 · 更改即时生效", Accent);
    }

    private void Message(string text, IBrush brush)
    {
        Status.Text = text;
        Status.Foreground = brush;
    }
}
