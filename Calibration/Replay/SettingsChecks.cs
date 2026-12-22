using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Services;
using QuakeO.Views;
using Tomlyn.Model;

internal static class SettingsChecks
{
    public static void Run()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "config.toml");
        try
        {
            File.WriteAllText(path, AppSettings.DefaultToml + "\n[custom]\nextra = 42 # keep\n");
            CheckConfigurationIsolation(folder);
            CheckLoginCommand(folder.FullName);
            var store = new SettingsStore(AppSettings.Load(folder.FullName));
            var fields = Setting.All.ToDictionary(f => f.Id);
            var template = AppSettings.ReadTable(AppSettings.DefaultToml);
            string[] fileOnly = ["map.geojson_directory", "map.tile_cache_directory", "map.intensity_regions_geojson",
                "map.china_counties_topojson", "map.taiwan_regions_geojson"];
            if (fileOnly.Any(fields.ContainsKey))
                throw new InvalidDataException("Map paths should not appear in the settings editor.");
            foreach (var (section, value) in template)
                foreach (var key in ((TomlTable)value).Keys)
                    if (!fields.ContainsKey(section + "." + key) && !fileOnly.Contains(section + "." + key))
                        throw new InvalidDataException($"Missing field {section}.{key}");
            foreach (var field in Setting.All)
            {
                if (!field.IsCoordinate && field.Default is null)
                    throw new InvalidDataException(field.Id);
                try { store.Save(field, store.Get(field)); }
                catch (Exception e) { throw new InvalidDataException(field.Id, e); }
            }
            AppSettings Change(string id, string value) => store.Save(fields[id], value);
            Change("location.enabled", "true");
            Change("location.latitude", "32.55");
            Change("location.longitude", "110.4");
            if (Change("location.strong_shindo", "6+").Location?.StrongShindo != 8 ||
                Change("location.latitude", "").Location is not null)
                throw new InvalidDataException("Failed to configure or disable location.");
            Change("simulation.title", "测试 # = \"东京\" 🚉");
            Change("wolfx.replay", "true");
            var active = Change("display.show_fps", "true");
            var saved = AppSettings.Load(folder.FullName);
            if (!active.ShowFps || active.WolfxReplay || !active.JmaFlashEnabled || !saved.WolfxReplay ||
                saved.JmaFlashEnabled || saved.SimulationTitle != "测试 # = \"东京\" 🚉" ||
                !File.ReadAllText(path).Contains("extra = 42 # keep") || store.PendingRestart.Count != 1)
                throw new InvalidDataException("Staged settings leaked into live settings or comments changed.");
            Change("wolfx.replay", "false");
            if (store.PendingRestart.Count != 0)
                throw new InvalidDataException("Restart flag after reverting.");
            var before = File.ReadAllText(path);
            foreach (var (id, invalid) in new[] { ("map.zoom", "NaN"), ("colors.land", "#FF"),
                         ("display.tsunami_max_rows", "3.2"), ("wolfx.websocket_url", "bad") })
            {
                try { Change(id, invalid); throw new InvalidDataException("Invalid " + id); }
                catch (FormatException) { }
            }
            if (File.ReadAllText(path) != before)
                throw new InvalidDataException("Invalid change saved.");
            File.WriteAllText(path, "[location]\nlatitude = 35\nlongitude = 140\n");
            store = new SettingsStore(AppSettings.Load(folder.FullName));
            if (AppSettings.Load(folder.FullName).Location is null || store.Get(fields["location.enabled"]) != "True")
                throw new InvalidDataException("Previously configured location not enabled.");
            var originalLocation = File.ReadAllText(path);
            try
            {
                store.SaveChanges((fields["location.latitude"], "12"), (fields["location.longitude"], "210"));
                throw new InvalidDataException("Invalid pair accepted.");
            }
            catch (FormatException) { }
            if (File.ReadAllText(path) != originalLocation)
                throw new InvalidDataException("Part of a rejected coordinate pair was saved.");
            File.WriteAllText(path, "[app]\n fullscreen = false   # 保留\n");
            store = new SettingsStore(AppSettings.Load(folder.FullName));
            Change("app.fullscreen", "true");
            Change("colors.ocean", "#112233");
            Change("display.show_fps", "true");
            if (!File.ReadAllText(path).Contains(" fullscreen = true   # 保留") || !AppSettings.Load(folder.FullName).ShowFps)
                throw new InvalidDataException("Older config migration failed.");
            File.WriteAllText(path, AppSettings.DefaultToml);
            CheckSoundFilter(directory: folder.FullName).GetAwaiter().GetResult();
            CheckEditor(folder.FullName);
            Console.WriteLine($"Validated {fields.Count} settings, persistence, comments and staged restarts.");
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
    }

    private static void CheckConfigurationIsolation(DirectoryInfo project)
    {
        var output = project.CreateSubdirectory("bin");
        var marker = Path.Combine(output.FullName, "QuakeO.dev");
        var csproj = Path.Combine(project.FullName, "QuakeO.csproj");
        var local = Path.Combine(project.FullName, "config.local.toml");
        var published = Path.Combine(output.FullName, "config.toml");
        var template = Path.Combine(project.FullName, "config.toml");
        var original = File.ReadAllText(template);
        try
        {
            File.WriteAllText(csproj, "");
            File.WriteAllText(marker, project.FullName);
            File.WriteAllText(published, AppSettings.DefaultToml);
            var settings = AppSettings.Load(output.FullName);
#if DEBUG
            if (settings.ConfigPath != local || File.ReadAllText(local) != original)
                throw new InvalidDataException("Missing development copy.");
#else
            if (settings.ConfigPath != published || File.Exists(local))
                throw new InvalidDataException("Release used the development configuration.");
#endif
            var store = new SettingsStore(settings);
            var changed = store.Save(Setting.All.Single(f => f.Id == "display.show_fps"), "true");
            if (changed.ConfigPath != settings.ConfigPath || changed.BaseDirectory != output.FullName ||
                !AppSettings.Load(output.FullName).ShowFps || File.ReadAllText(template) != original)
                throw new InvalidDataException("Configuration isolation failed.");
            File.Delete(marker);
            if (AppSettings.Load(output.FullName).ConfigPath != published)
                throw new InvalidDataException("Published build used a development path.");
        }
        finally
        {
            File.Delete(marker);
            File.Delete(csproj);
            File.Delete(local);
            File.Delete(published);
            output.Delete();
        }
    }

    private static void CheckLoginCommand(string directory)
    {
        if (LoginStartup.Command(@"C:\Program Files\QuakeO.exe", null, false) !=
            "\"C:\\Program Files\\QuakeO.exe\" --autostart")
            throw new InvalidDataException("Incorrect Windows login command.");
        var command = LoginStartup.Command("/usr/bin/dotnet", "/my files/100%/$user/QuakeO.dll", true);
        if (command != "\"/usr/bin/dotnet\" \"/my files/100%%/\\\\$user/QuakeO.dll\" --autostart")
            throw new InvalidDataException($"Incorrect desktop command {command}");
        var folder = Path.Combine(directory, "autostart");
        var path = Path.Combine(folder, "QuakeO.desktop");
        try
        {
            LoginStartup.SetDesktopEntry(directory, command, false);
            if (Directory.Exists(folder))
                throw new InvalidDataException("Disabled startup created a directory.");
            LoginStartup.SetDesktopEntry(directory, command, true);
            LoginStartup.SetDesktopEntry(directory, command, true);
            LoginStartup.SetDesktopEntry(directory, "other", false);
            if (!File.ReadAllLines(path).Contains("Exec=" + command))
                throw new InvalidDataException("Missing desktop command.");
            LoginStartup.SetDesktopEntry(directory, command, false);
            if (File.Exists(path))
                throw new InvalidDataException("Desktop entry remained after disabling.");
        }
        finally
        {
            File.Delete(path);
            if (Directory.Exists(folder))
                Directory.Delete(folder);
        }
    }

    private static async Task CheckSoundFilter(string directory)
    {
        // Missing files in this empty directory expose exactly which WAVs reach playback.
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var audio = new EarthquakeAudioService(directory, message =>
        {
            errors.Enqueue(message);
            if (message.Contains("eew_alert.wav"))
                reached.TrySetResult();
        });
        audio.Muted = new HashSet<EarthquakeSound> { EarthquakeSound.New, EarthquakeSound.Countdown };
        audio.Play(EarthquakeSound.Countdown);
        audio.PlayTogether(EarthquakeSound.New, EarthquakeSound.Alert);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (errors.Count != 1)
            throw new InvalidDataException("A muted sound reached playback.");
    }

    private static void CheckEditor(string directory)
    {
        QuakeO.Program.BuildAvaloniaApp().SetupWithoutStarting();
        foreach (var name in new[] { "Noto Sans JP", "Noto Sans SC" })
        {
            var family = new FontFamily($"avares://QuakeO/Fonts#{name}");
            double previous = 0;
            foreach (var weight in new[] { FontWeight.Normal, FontWeight.Medium, FontWeight.Bold, FontWeight.Black })
            {
                var face = new Typeface(family, weight: weight);
                if (!FontManager.Current.TryGetGlyphTypeface(face, out var glyphs) || glyphs.Weight != weight)
                    throw new InvalidDataException($"Missing embedded weight {name} {weight}");

                // The single horizontal stroke exposes thin defaults and repeated synthetic weights.
                var stroke = new FormattedText("一", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, face, 100, Brushes.Black);
                var thickness = stroke.BuildGeometry(default)?.Bounds.Height ?? 0;
                if (thickness <= previous)
                    throw new InvalidDataException($"Unexpected stroke thickness for {name} {weight}");
                previous = thickness;
            }
        }
        if (!FontManager.Current.DefaultFontFamily.Name.Contains("Inter", StringComparison.Ordinal))
            throw new InvalidDataException($"Unexpected default font {FontManager.Current.DefaultFontFamily}");
        foreach (var (name, sample) in new[] { ("Noto Sans JP", "津波警報あ"), ("Noto Sans SC", "地震预警"), ("Space Mono", "12:34") })
        {
            var face = new Typeface(new FontFamily($"avares://QuakeO/Fonts#{name}"), weight: FontWeight.Bold);
            if (!FontManager.Current.TryGetGlyphTypeface(face, out var glyphs) ||
                !glyphs.FamilyName.StartsWith(name, StringComparison.Ordinal) || sample.Any(c => !glyphs.CharacterToGlyphMap.ContainsGlyph(c)))
                throw new InvalidDataException($"Missing embedded font {name}");
        }
        var main = new MainWindow(AppSettings.Load(directory));
        var firstRun = main.FindControl<Border>("SettingsHint")!;
        try
        {
            main.ShowSettingsHintOnce(directory);
            if (!firstRun.IsVisible || firstRun.IsHitTestVisible)
                throw new InvalidDataException("Missing or blocking first-run hint.");
            firstRun.Measure(new Size(640, 360));
            firstRun.Arrange(new Rect(firstRun.DesiredSize));
            using var hintPreview = new RenderTargetBitmap(PixelSize.FromSize(firstRun.Bounds.Size, 1));
            hintPreview.Render(firstRun);
            hintPreview.Save(Path.Combine(AppContext.BaseDirectory, "first-run.png"), PngBitmapEncoderOptions.Default);
            firstRun.IsVisible = false;
            main.ShowSettingsHintOnce(directory);
            if (firstRun.IsVisible)
                throw new InvalidDataException("First-run hint appeared twice.");
        }
        finally
        {
            File.Delete(Path.Combine(directory, "settings-hint-shown"));
        }
        var registrations = new List<bool>();
        var reject = true;
        var dialog = main.CreateSettingsWindow(value =>
        {
            if (reject)
                throw new UnauthorizedAccessException("拒绝自启测试");
            registrations.Add(value);
        });
        dialog.ApplyTemplate();
        dialog.Presenter?.UpdateChild();
        var root = (Control)dialog.Content!;
        var categories = dialog.FindControl<ListBox>("Categories")!;
        var rows = dialog.FindControl<StackPanel>("Rows")!;
        var restart = dialog.FindControl<Button>("Restart")!;
        var status = dialog.FindControl<TextBlock>("Status")!;
        var map = main.FindControl<MapCanvas>("Map")!;
        T Editor<T>(string key) where T : Control =>
            rows.GetVisualDescendants().OfType<T>().Single(c => Equals(c.Tag, key));
        void WaitForSave()
        {
            var frame = new DispatcherFrame();
            DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromMilliseconds(450));
            Dispatcher.UIThread.PushFrame(frame);
        }
        for (var i = 0; i < Setting.Groups.Length; i++)
        {
            categories.SelectedIndex = i;
            Dispatcher.UIThread.RunJobs();
            var size = new Size(900, 680);
            for (var pass = 0; pass < 3; pass++)
            {
                foreach (var child in root.GetVisualDescendants().OfType<Control>())
                    child.InvalidateMeasure();
                root.InvalidateMeasure();
                root.Measure(size);
                root.Arrange(new Rect(size));
                Dispatcher.UIThread.RunJobs();
            }
            if (rows.Children.Count != Setting.Groups[i].Items.Length || rows.Children.Any(c => c.Bounds.Height <= 0) ||
                categories.GetVisualDescendants().OfType<ListBoxItem>().Count() != Setting.Groups.Length)
                throw new InvalidDataException($"Incorrect row count at {i}. {status.Text}");
            if (i is 0 or 2 or 4 or 8 or 9)
            {
                using var preview = new RenderTargetBitmap(new PixelSize(900, 680));
                preview.Render(root);
                preview.Save(Path.Combine(AppContext.BaseDirectory, $"settings-{i}.png"), PngBitmapEncoderOptions.Default);
            }
        }
        categories.SelectedIndex = 0;
        if (dialog.FindControl<Image>("SettingsBanner")?.Source is null)
            throw new InvalidDataException("Settings banner was not loaded.");
        var scale = Editor<TextBox>("display.history_latest_scale");
        scale.Text = "1.5";
        WaitForSave();
        var history = main.FindControl<EarthquakeHistory>("History")!;
        history.Measure(new Size(700, 800));
        if (restart.IsVisible || history.DesiredSize.Width != 594 || AppSettings.Load(directory).HistoryLatestScale != 1.5)
            throw new InvalidDataException("Latest scale did not reload. " + status.Text);
        scale.Text = "1.2";
        WaitForSave();
        var autoStart = Editor<ToggleSwitch>("app.auto_start");
        var minimize = Editor<ToggleSwitch>("app.minimize_on_auto_start");
        if (autoStart.IsChecked != false || minimize.IsChecked != false)
            throw new InvalidDataException("Startup toggles should default to off.");
        autoStart.IsChecked = true;
        if (autoStart.IsChecked != false || AppSettings.Load(directory).AutoStart ||
            status.Text?.Contains("拒绝自启测试") != true)
            throw new InvalidDataException("Registration failed without reverting the editor and file.");
        reject = false;
        autoStart.IsChecked = true;
        main.ConfigureLaunch(true);
        if (main.WindowState != WindowState.FullScreen)
            throw new InvalidDataException("Login launch unexpectedly minimized.");
        minimize.IsChecked = true;
        main.ConfigureLaunch(false);
        if (main.WindowState != WindowState.FullScreen || restart.IsVisible ||
            AppSettings.Load(directory) is not { AutoStart: true, MinimizeOnAutoStart: true })
            throw new InvalidDataException("Manual launch or startup option persistence failed.");
        main.ConfigureLaunch(true);
        if (main.WindowState != WindowState.Minimized || main.ShowActivated)
            throw new InvalidDataException("Login launch did not minimize.");
        main.WindowState = WindowState.Normal;
        if (main.WindowState != WindowState.FullScreen || !main.ShowActivated)
            throw new InvalidDataException("Login restore lost fullscreen.");
        autoStart.IsChecked = false;
        minimize.IsChecked = false;
        if (!registrations.SequenceEqual([true, false]) || AppSettings.Load(directory).AutoStart)
            throw new InvalidDataException("Wrong startup registrations.");
        Editor<ToggleSwitch>("display.show_fps").IsChecked = true;
        if (!main.FindControl<TextBlock>("FpsText")!.IsVisible || !AppSettings.Load(directory).ShowFps)
            throw new InvalidDataException("FPS did not reload. " + status.Text);
        categories.SelectedIndex = 2;
        var enabled = Editor<ToggleSwitch>("location.enabled");
        enabled.IsChecked = true;
        Editor<TextBox>("location.latitude").Text = "35";
        Editor<TextBox>("location.longitude").Text = "140";
        WaitForSave();
        if (map.Site?.Location is not { Latitude: 35, Longitude: 140 })
            throw new InvalidDataException("Location did not reload. " + status.Text);
        Editor<ComboBox>("location.strong_shindo").SelectedIndex = 8;
        if (map.Site.Location.StrongShindo != 8)
            throw new InvalidDataException("Shindo selection did not reload.");
        enabled.IsChecked = false;
        if (map.Site is not null || AppSettings.Load(directory).Location is not null ||
            Editor<TextBox>("location.latitude").Text != "35")
            throw new InvalidDataException("Disabling location did not retain the coordinates.");
        enabled.IsChecked = true;
        if (map.Site?.Location is not { Latitude: 35, Longitude: 140 })
            throw new InvalidDataException("Location not restored.");
        var pick = dialog.FindControl<Button>("PickLocation")!;
        var hint = main.FindControl<Border>("PickHint")!;
        pick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!hint.IsVisible)
            throw new InvalidDataException("Map picking did not start.");
        main.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        if (hint.IsVisible || map.Site.Location.Latitude != 35)
            throw new InvalidDataException("Cancelled location changed.");
        pick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var sizeOnMap = new Size(1280, 720);
        main.ApplyTemplate();
        main.Presenter?.UpdateChild();
        map.Measure(sizeOnMap);
        map.Arrange(new Rect(sizeOnMap));
        using var target = new RenderTargetBitmap(new PixelSize(1280, 720));
        void RenderMap()
        {
            using var context = target.CreateDrawingContext();
            map.Render(context);
        }
        RenderMap();
        var point = map.WorldToScreen(139.75, 35.68);
        var pointer = new Pointer(1, PointerType.Mouse, true);
        Point RootPoint(Point p) => map.TranslatePoint(p, main)!.Value;
        var down = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        void Press(Point p) => map.RaiseEvent(new PointerPressedEventArgs(map, pointer, main, RootPoint(p), 0,
            down, KeyModifiers.None));
        void Release(Point p) => map.RaiseEvent(new PointerReleasedEventArgs(map, pointer, main, RootPoint(p), 0,
            new PointerPointProperties(), KeyModifiers.None, MouseButton.Left));
        void Zoom() => map.RaiseEvent(new PointerWheelEventArgs(map, pointer, main, RootPoint(point), 0,
            new PointerPointProperties(), KeyModifiers.None, new Vector(0, 3)));
        var other = map.WorldToScreen(140, 35.68);
        Zoom();
        RenderMap();
        if (Point.Distance(point, map.WorldToScreen(139.75, 35.68)) > 0.01 ||
            Point.Distance(point, map.WorldToScreen(140, 35.68)) <= Point.Distance(point, other))
            throw new InvalidDataException("Zoom did not keep the cursor anchored.");
        var moved = new Point(point.X - 120, point.Y + 60);
        Press(point);
        map.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, map, pointer, main, RootPoint(moved),
            0, down, KeyModifiers.None));
        Release(moved);
        RenderMap();
        if (!hint.IsVisible || Point.Distance(moved, map.WorldToScreen(139.75, 35.68)) > 0.01)
            throw new InvalidDataException("Dragging selected a point or failed to move the map.");
        Press(moved);
        Release(moved);
        RenderMap();
        if (Point.Distance(other, map.WorldToScreen(140, 35.68)) > 0.01)
            throw new InvalidDataException("Pick camera was not restored after selecting.");
        pick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Zoom();
        RenderMap();
        main.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        RenderMap();
        if (Point.Distance(other, map.WorldToScreen(140, 35.68)) > 0.01)
            throw new InvalidDataException("Pick camera was not restored after Escape.");
        if (hint.IsVisible || map.Site.Location is not { Latitude: 35.68, Longitude: 139.75 } ||
            AppSettings.Load(directory).Location != map.Site.Location || Editor<TextBox>("location.longitude").Text != "139.75")
            throw new InvalidDataException($"Map location was not saved at {point}. Picking={hint.IsVisible}, site={map.Site.Location}, saved={AppSettings.Load(directory).Location}. {status.Text}");
        enabled.IsChecked = false;
        dialog.SetPickedLocation(23.45, 120.6);
        if (map.Site is not null || AppSettings.Load(directory).Location is not null)
            throw new InvalidDataException("Map picking incorrectly enabled local alerts.");
        enabled.IsChecked = true;
        if (map.Site?.Location is not { Latitude: 23.45, Longitude: 120.6 })
            throw new InvalidDataException("Map selection was not retained while disabled.");
        categories.SelectedIndex = 4;
        var legend = main.FindControl<StackPanel>("IntensityLegend")!;
        var controls = Editor<StackPanel>("colors.shindo_7").Children;
        var color = controls.OfType<TextBox>().Single();
        var picker = controls.OfType<ColorPicker>().Single();
        color.Text = "CC1254";
        WaitForSave();
        var stripe = legend.GetVisualDescendants().OfType<Border>().First();
        if ((stripe.Background as ISolidColorBrush)?.Color != Color.Parse("#CC1254") || picker.Color != Color.Parse("#CC1254"))
            throw new InvalidDataException("Legend did not update. " + status.Text);
        picker.Color = Color.Parse("#AA334455");
        WaitForSave();
        if (color.Text != "#AA334455" || AppSettings.Load(directory).Shindo7 != picker.Color)
            throw new InvalidDataException("Picker color did not save.");
        categories.SelectedIndex = Array.FindIndex(Setting.Groups, g => g.Title == "声音");
        foreach (var sound in Enum.GetValues<EarthquakeSound>())
        {
            var key = Path.GetFileNameWithoutExtension(EarthquakeAudioService.GetFileName(sound));
            var toggle = Editor<ToggleSwitch>("sounds." + key);
            toggle.IsChecked = false;
            if (!AppSettings.Load(directory).MutedSounds.SetEquals([sound]) || restart.IsVisible)
                throw new InvalidDataException("Sound switch did not isolate " + key);
            toggle.IsChecked = true;
        }
        categories.SelectedIndex = Setting.Groups.Length - 1;
        if (!dialog.FindControl<Border>("AdvancedWarning")!.IsVisible)
            throw new InvalidDataException("Missing advanced warning.");
        if (Editor<ToggleSwitch>("wolfx.replay").IsEffectivelyEnabled)
            throw new InvalidDataException("Advanced controls enabled before confirmation.");
        dialog.FindControl<Button>("ConfirmRisk")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!Editor<ToggleSwitch>("wolfx.replay").IsEffectivelyEnabled)
            throw new InvalidDataException("Risk confirmation did not unlock.");
        Editor<ToggleSwitch>("wolfx.replay").IsChecked = true;
        if (!restart.IsVisible || !AppSettings.Load(directory).WolfxReplay)
            throw new InvalidDataException("No restart prompt. " + status.Text);
        dialog.Close();
        dialog = main.CreateSettingsWindow();
        restart = dialog.FindControl<Button>("Restart")!;
        rows = dialog.FindControl<StackPanel>("Rows")!;
        if (!restart.IsVisible)
            throw new InvalidDataException("Restart lost on reopen.");
        dialog.FindControl<TextBox>("Search")!.Text = "wolfx.replay";
        Dispatcher.UIThread.RunJobs();
        if (!dialog.FindControl<Border>("AdvancedWarning")!.IsVisible)
            throw new InvalidDataException("Search bypassed the advanced warning.");
        if (Editor<ToggleSwitch>("wolfx.replay").IsEffectivelyEnabled)
            throw new InvalidDataException("Search bypassed the advanced lock.");
        dialog.FindControl<Button>("ConfirmRisk")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Editor<ToggleSwitch>("wolfx.replay").IsChecked = false;
        if (restart.IsVisible)
            throw new InvalidDataException("Restart flag after revert.");
        dialog.FindControl<TextBox>("Search")!.Text = "history_slide_in_ms";
        Dispatcher.UIThread.RunJobs();
        Editor<TextBox>("display.history_slide_in_ms").Text = "127";
        dialog.Close();
        if (AppSettings.Load(directory).HistorySlideInMs != 127)
            throw new InvalidDataException("Close did not save last edit.");
        var command = MainWindow.RestartCommand();
        var dotnet = Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        if (command.FileName != Environment.ProcessPath || command.UseShellExecute ||
            command.ArgumentList.Count != (dotnet ? 2 : 1) || command.ArgumentList[^1] != "settings" ||
            (dotnet && Path.GetFullPath(command.ArgumentList[0]) != typeof(SettingsChecks).Assembly.Location))
            throw new InvalidDataException("Wrong restart executable or arguments.");
        main.Close();
    }
}
