using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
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
    internal event Action? ViewEditRequested;
    internal event Action? AboutRequested;
    internal event Action<int>? VoicePreviewRequested;
    internal event Action? EdgeRetryRequested;
    private readonly Dictionary<int, (TextBlock Label, Button Preview)> _voiceRows = [];
    private string _edgeStatus = "";

    internal void ShowEdgeStatus(string message, int ready)
    {
        SpeechProgress.Value = ready;
        _edgeStatus = message;
        if (EdgeRetry.IsVisible)
            Description.Text = message;
    }

    private void RefreshVoicePage()
    {
        string Value(string id) => _store.Get(Setting.All.First(f => f.Id == id));
        var mode = Value("voice.mode");
        var custom = mode == "custom";
        var command = custom && Value("voice.custom_transport") == "command";
        var online = mode == "edge" || custom;
        var language = online ? _store.Get(Setting.All.First(f => f.Id == "voice.edge_language")) : "ja";
        var page = Categories.SelectedIndex >= 0 && Setting.Groups[Categories.SelectedIndex].Title == Strings.Group_Voice &&
            string.IsNullOrWhiteSpace(Search.Text);
        EdgeRetry.IsVisible = SpeechProgress.IsVisible = page && online;
        if (page)
            Description.Text = online && _edgeStatus.Length > 0 ? _edgeStatus : Strings.SaveHelp;
        foreach (var (field, row) in _rows)
        {
            if (field.Section != "voice" || field.VoiceLine.HasValue || field.Key == "mode")
                continue;
            row.IsVisible = !page || field.Key switch
            {
                "tone" => !online,
                "edge_zh" or "edge_ja" or "edge_en" => mode == "edge" && field.Key == "edge_" + language,
                "custom_transport" or "custom_voice" => custom,
                "custom_url" or "custom_body" => custom && !command,
                "custom_program" or "custom_args" => command,
                _ => online
            };
        }
        foreach (var (index, controls) in _voiceRows)
        {
            controls.Label.Text = VoiceSettings.Label(language, index);
            controls.Preview.IsEnabled = online || VoiceSettings.Tones.Length > 0;
            Avalonia.Automation.AutomationProperties.SetName(controls.Preview, $"{Strings.VoicePreview} {controls.Label.Text}");
        }
    }
    private SettingsStore _store = null!;
    private Action<AppSettings, Setting> _apply = null!;

    public SettingsWindow()
    {
        InitializeComponent();
        About.Content = string.Format(Strings.AboutShortcut, GitHubReleases.CurrentLabel);
        EdgeRetry.Click += (_, _) => EdgeRetryRequested?.Invoke();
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
        EditView.Click += (_, _) =>
        {
            Flush();
            ViewEditRequested?.Invoke();
        };
        ResetView.Click += (_, _) =>
        {
            Flush();
            var defaults = new AppSettings();
            SetDefaultView(defaults.CenterLatitude, defaults.CenterLongitude, defaults.Zoom);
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

    internal void ShowUpdate(Version? update, int? percent, bool ready, bool failed)
    {
        UpdateLink.IsVisible = update is not null;
        UpdateLink.Content = update is null ? null : string.Format(Strings.UpdateAvailable, update);
        About.Content = update is null ? string.Format(Strings.AboutShortcut, GitHubReleases.CurrentLabel)
            : percent.HasValue ? string.Format(Strings.UpdatePercent, percent.Value)
            : failed ? Strings.UpdateFailureShortcut
            : ready ? Strings.UpdateReadyShortcut : Strings.UpdateShortcut;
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

    internal void SetPickedLocation(double latitude, double longitude) =>
        SaveMapSelection(latitude, longitude, null);

    internal void SetDefaultView(double latitude, double longitude, double zoom) =>
        SaveMapSelection(latitude, longitude, zoom);

    private void SaveMapSelection(double latitude, double longitude, double? zoom)
    {
        static (Setting Field, string Input) Value(string id, double value) =>
            (Setting.All.Single(f => f.Id == id), value.ToString("0.######", CultureInfo.InvariantCulture));
        var changes = zoom is double scale
            ? new[] { Value("map.center_latitude", latitude), Value("map.center_longitude", longitude), Value("map.zoom", scale) }
            : new[] { Value("location.latitude", latitude), Value("location.longitude", longitude) };
        try
        {
            var settings = _store.SaveChanges(changes);
            foreach (var (field, _) in changes)
            {
                _errors.Remove(field);
                if (_coordinates.TryGetValue(field, out var box))
                {
                    box.Text = _store.Get(field);
                    _rows[field].BorderBrush = null;
                }
            }
            _apply(settings, changes[0].Field);
            UpdateFooter();
            if (zoom is null && settings.Location is null)
                Message(Strings.LocationSaved, Amber);
        }
        catch (Exception ex)
        {
            ShowError(string.Format(zoom.HasValue ? Strings.DefaultViewError : Strings.LocationError, ex.Message));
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
        var showCaches = query.Length == 0 ? group.Title == Strings.Group_Cache :
            Strings.Group_Cache.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            query.Equals("cache", StringComparison.OrdinalIgnoreCase);
        DisplayCaches(showCaches);
        Description.Text = showCaches ? Strings.CachePageHelp : items.Length == 0 ? Strings.NoResults :
            items.Any(f => f.IsColor) ? Strings.ColorHelp :
            Strings.SaveHelp;
        AdvancedWarning.IsVisible = items.Any(f => f.IsAdvanced);
        PickLocation.IsVisible = items.Any(f => f.IsCoordinate || f.Id == "location.enabled");
        ViewActions.IsVisible = items.Any(f => f.IsDefaultView);
        Rows.Children.Clear();
        foreach (var field in items)
        {
            if (!_rows.TryGetValue(field, out var row))
                _rows[field] = row = CreateRow(field);
            row.IsEnabled = !field.IsAdvanced || _advancedUnlocked;
            Rows.Children.Add(row);
        }
        RefreshVoicePage();
        Scroller.Offset = default;
    }

    private Border CreateRow(Setting field)
    {
        var wide = field.Key is "websocket_url" or "title" or "custom_program" or "custom_args" or "custom_url" or "custom_body" || field.Id == "cache.directory";
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 12,
            RowSpacing = wide ? 9 : 0
        };
        var title = new StackPanel
        {
            Orientation = field.Section == "voice" ? Orientation.Vertical : Orientation.Horizontal,
            Spacing = 10
        };
        title.Children.Add(new TextBlock
        {
            Text = field.Label, FontSize = 15, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap
        });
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
        if (field.Id is "cache.directory" or "voice.custom_program" && editor is TextBox input)
        {
            var browse = new Button { Content = Strings.BrowsePath };
            browse.Click += async (_, _) =>
            {
                try
                {
                    IStorageItem? item = field.Id == "cache.directory"
                        ? (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = field.Label })).FirstOrDefault()
                        : (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = field.Label })).FirstOrDefault();
                    if (item?.TryGetLocalPath() is { } path)
                    {
                        input.Text = path;
                        Flush();
                    }
                }
                catch (Exception ex) { ShowError(ex.Message); }
            };
            Grid.SetColumn(browse, 1);
            editor = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { input, browse } };
        }
        if (field.VoiceLine is int line)
        {
            var preview = new Button
            {
                Content = Strings.VoicePreview,
                Padding = new Thickness(12, 5),
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = VoiceSettings.Tones.Length > 0
            };
            Avalonia.Automation.AutomationProperties.SetName(preview, $"{Strings.VoicePreview} {field.Label}");
            _voiceRows[line] = ((TextBlock)title.Children[0], preview);
            preview.Click += (_, _) =>
            {
                Flush();
                VoicePreviewRequested?.Invoke(line);
            };
            editor = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 12,
                Children = { preview, editor }
            };
        }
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
        if (field.Id is "cache.mode" or "voice.custom_transport")
        {
            var cache = field.Section == "cache";
            string[] values = cache ? ["system", "program", "custom"] : ["http", "command"];
            var selector = new ComboBox
            {
                ItemsSource = cache ? new[] { Strings.CacheSystem, Strings.CacheProgram, Strings.CacheCustom }
                    : new[] { Strings.TtsHttp, Strings.TtsCommand },
                SelectedIndex = Math.Max(0, Array.IndexOf(values, current)),
                Width = 212
            };
            selector.SelectionChanged += (_, _) =>
            {
                if (selector.SelectedIndex < 0 || _store.Get(field) == values[selector.SelectedIndex])
                    return;
                Flush();
                Save(field, values[selector.SelectedIndex]);
                selector.SelectedIndex = Math.Max(0, Array.IndexOf(values, _store.Get(field)));
                if (_errors.Remove(field, out var error))
                {
                    _rows[field].BorderBrush = null;
                    UpdateFooter();
                    ShowError(error);
                }
                RefreshVoicePage();
            };
            return selector;
        }
        if (field.Section == "voice" && field.Default is string && !field.Key.StartsWith("custom_", StringComparison.Ordinal))
        {
            var mode = field.Key == "mode";
            string[] values = field.Key switch
            {
                "mode" => ["off", "fixed", "edge", "custom"],
                "tone" => VoiceSettings.Tones,
                "edge_language" => EdgeVoice.Languages,
                _ => EdgeVoice.Voices(field.Key[5..])
            };
            var choices = new ComboBox { Width = 192 };
            if (mode)
            {
                choices.Items.Add(Strings.VoiceOff);
                choices.Items.Add(new ComboBoxItem { Content = Strings.VoiceFixed, IsEnabled = VoiceSettings.Tones.Length > 0 });
                choices.Items.Add(Strings.VoiceOnline);
                choices.Items.Add(Strings.VoiceCustom);
            }
            else if (field.Key == "edge_language")
                choices.ItemsSource = new[] { Strings.EdgeJapanese, Strings.EdgeChinese, Strings.EdgeEnglish };
            else if (values.Length == 0)
            {
                choices.Items.Add(Strings.VoiceMissing);
                choices.IsEnabled = false;
            }
            else
                choices.ItemsSource = values;
            int Selected()
            {
                var index = Array.IndexOf(values, _store.Get(field));
                return index >= 0 ? index : Math.Max(0, Array.IndexOf(values, "teto"));
            }
            choices.SelectedIndex = Selected();
            choices.SelectionChanged += (_, _) =>
            {
                if ((uint)choices.SelectedIndex >= (uint)values.Length || choices.SelectedIndex == Selected())
                    return;
                Flush();
                Save(field, values[choices.SelectedIndex]);
                choices.SelectedIndex = Selected();
                RefreshVoicePage();
            };
            return choices;
        }
        if (field.IsShindo || field.Id is "kyoshin_monitor.style" or "app.mode")
        {
            string[] values = field.IsShindo ? Setting.ShindoChoices : field.Id == "app.mode"
                ? ["normal", "replay", "fictional"] : ["mix", "nied", "srev"];
            string[] labels = field.IsShindo ? ["0", "1", "2", "3", "4", Strings.Choice5Weak, Strings.Choice5Strong, Strings.Choice6Weak, Strings.Choice6Strong, "7"]
                : field.Id == "app.mode" ? [Strings.NormalMode, Strings.ReplayMode, Strings.FictionalMode]
                : [Strings.Mixed, Strings.NiedStyle, Strings.SrevStyle];
            if (field.IsMinimumShindo)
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
        if (field.Id == "voice.custom_body")
        {
            box.AcceptsReturn = true;
            box.MinHeight = 120;
            box.MaxHeight = 280;
            box.VerticalContentAlignment = VerticalAlignment.Top;
            ScrollViewer.SetVerticalScrollBarVisibility(box, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        }
        if (!wide)
            box.Width = 132;
        if (field.Key is "custom_args" or "custom_body")
            box.TextWrapping = TextWrapping.Wrap;
        if (field.IsCoordinate || field.IsDefaultView)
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
            if ((field.IsCoordinate || field.IsDefaultView) && input == _store.Get(field) && !_errors.ContainsKey(field))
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
