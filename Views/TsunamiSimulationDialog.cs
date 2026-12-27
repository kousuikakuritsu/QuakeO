using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using QuakeO.Models;

namespace QuakeO.Views;

internal sealed class TsunamiSimulationDialog : Window
{
    private sealed record Row(string Code, string Name, CheckBox Include, ComboBox Level, TextBox Arrival, TextBox Height);

    public TsunamiSimulationDialog(IReadOnlyDictionary<string, string> names, TsunamiReport? previous,
        TimeProvider clock, bool showForecast, Action<TsunamiReport> publish, Action clear)
    {
        Title = Strings.TsunamiSimulationTitle;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 850;
        Height = 600;
        MinHeight = 380;
        MinWidth = 780;
        var now = clock.GetUtcNow();
        var levels = Enum.GetValues<TsunamiLevel>().Where(l => showForecast || l != TsunamiLevel.Forecast).ToArray();
        var labels = levels.Select(level => level switch
        {
            TsunamiLevel.MajorWarning => Strings.MajorWarning,
            TsunamiLevel.Warning => Strings.TsunamiWarning,
            TsunamiLevel.Advisory => Strings.AdvisoryLevel,
            _ => Strings.ForecastLevel
        }).ToArray();
        ComboBox LevelPicker(TsunamiLevel level) => new()
        {
            ItemsSource = labels,
            SelectedIndex = Array.IndexOf(levels, level),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var list = new StackPanel { Spacing = 5 };
        var rows = new List<Row>();
        var select = new Button { Content = Strings.SelectAll };
        var reset = new Button { Content = Strings.ClearSelection };
        var batch = LevelPicker(TsunamiLevel.Warning);
        batch.Width = 146;
        var apply = new Button { Content = Strings.ApplySelection };
        var submit = new Button { Content = previous is null ? Strings.IssueSimulation : Strings.UpdateSimulation, IsDefault = true };
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var error = new TextBlock { Foreground = Brushes.Orange, TextWrapping = TextWrapping.Wrap };
        void Refresh()
        {
            var count = rows.Count(row => row.Include.IsChecked == true);
            status.Text = string.Format(Strings.AreaCount, count, rows.Count);
            submit.IsEnabled = apply.IsEnabled = count > 0;
            error.Text = "";
        }

        foreach (var (code, name) in names.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var old = previous?.Areas.FirstOrDefault(area => area.Code == code && levels.Contains(area.Level));
            var include = new CheckBox
            {
                Content = $"{code}   {name}",
                IsChecked = previous is null ? code == "210" : old is not null
            };
            var level = LevelPicker(old?.Level ?? TsunamiLevel.Warning);
            var arrival = new TextBox
            {
                PlaceholderText = Strings.ArrivalPlaceholder,
                Text = old is null ? "" : TsunamiSimulation.ArrivalInput(old, now)
            };
            var height = new TextBox
            {
                PlaceholderText = Strings.HeightPlaceholder,
                Text = old?.VirtualHeightMeters?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                    ?? old?.MaxWave.Replace(" m", "", StringComparison.Ordinal) ?? ""
            };
            var row = new Row(code, name, include, level, arrival, height);
            rows.Add(row);
            void EnableInputs() => level.IsEnabled = arrival.IsEnabled = height.IsEnabled = include.IsChecked == true;
            EnableInputs();
            include.IsCheckedChanged += (_, _) => { EnableInputs(); Refresh(); };
            list.Children.Add(Columns(include, level, arrival, height));
        }
        Refresh();
        select.Click += (_, _) => rows.ForEach(row => row.Include.IsChecked = true);
        reset.Click += (_, _) => rows.ForEach(row => row.Include.IsChecked = false);
        apply.Click += (_, _) =>
        {
            foreach (var row in rows.Where(row => row.Include.IsChecked == true))
                row.Level.SelectedIndex = batch.SelectedIndex;
        };
        submit.Click += (_, _) =>
        {
            var issued = clock.GetUtcNow();
            var areas = new List<TsunamiArea>();
            foreach (var row in rows.Where(row => row.Include.IsChecked == true))
            {
                try
                {
                    areas.Add(TsunamiSimulation.CreateArea(row.Code, row.Name, levels[row.Level.SelectedIndex],
                        row.Arrival.Text ?? "", row.Height.Text ?? "", issued));
                }
                catch (FormatException ex)
                {
                    error.Text = string.Format(Strings.NamedError, row.Name, ex.Message);
                    row.Include.BringIntoView();
                    return;
                }
            }
            publish(TsunamiSimulation.CreateReport(areas, issued));
            Close();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Escape or Key.F12))
                return;
            e.Handled = true;
            Close();
            if (e.Key == Key.F12)
                clear();
        };
        var header = new StackPanel
        {
            Spacing = 9,
            Children =
            {
                new TextBlock { Text = string.Format(System.Globalization.CultureInfo.InvariantCulture, Strings.TsunamiSimulationTime, now.ToJapanTime()), FontSize = 16 },
                new TextBlock { Text = Strings.ArrivalHelp, FontSize = 13 },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10,
                    Children = { select, reset, batch, apply, status } },
                Columns(Label(Strings.Area), Label(Strings.Level), Label(Strings.ArrivalJapan), Label(Strings.WaveHeight))
            }
        };
        var footer = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(submit, Dock.Right);
        footer.Children.Add(submit);
        footer.Children.Add(error);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new DockPanel
        {
            Margin = new Thickness(18),
            Children = { header, footer, new ScrollViewer { Content = list, Margin = new Thickness(0, 8) } }
        };
    }

    private static TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeight.Bold };

    private static Grid Columns(params Control[] cells)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,146,184,124"),
            ColumnSpacing = 10,
            Margin = new Thickness(0, 0, 18, 0)
        };
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }
}
