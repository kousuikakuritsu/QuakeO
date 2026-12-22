using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;
using QuakeO.Services;
using QuakeO.Views;

internal static class HistoryChecks
{
    public static async Task RunLiveAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var sources = new HashSet<EarthquakeSource>();
        var client = new WolfxEewClient("wss://ws-api.wolfx.jp/all_eew", true, 300, true,
            new ReplayClock(false), _ => { }, _ => { }, _ => { }, Console.WriteLine, onHistory: items =>
            {
                Console.WriteLine($"{items[0].Source}: {items.Length} events, {items[0].Location} {items[0].MaximumIntensity}");
                sources.Add(items[0].Source);
                if (sources.Count == 2)
                    stop.Cancel();
            });
        await client.RunAsync(stop.Token);
        if (sources.Count != 2)
            throw new InvalidDataException("Did not receive both earthquake lists.");
    }

    public static void Run()
    {
        QuakeO.Program.BuildAvaloniaApp().SetupWithoutStarting();
        var settings = new AppSettings();
        var window = new MainWindow(settings);
        var history = window.FindControl<EarthquakeHistory>("History")!;
        var tsunami = window.FindControl<TsunamiCard>("TsunamiPanel")!;
        var now = DateTimeOffset.UtcNow;
        var root = (Control)window.Content!;
        void Layout()
        {
            var size = new Size(1366, 768);
            foreach (var child in root.GetVisualDescendants().OfType<Control>())
                child.InvalidateMeasure();
            root.InvalidateMeasure();
            root.Measure(size);
            root.Arrange(new Rect(size));
            Dispatcher.UIThread.RunJobs();
        }
        Layout();
        var pointer = new Pointer(1, PointerType.Mouse, true);
        void Wheel(Control source, double delta)
        {
            var e = new PointerWheelEventArgs(source, pointer, root, default, 0, new PointerPointProperties(),
                KeyModifiers.None, new Vector(0, delta));
            source.RaiseEvent(e);
            if (!e.Handled)
                throw new InvalidDataException("Unconsumed wheel event.");
        }
        void Tap(Control source)
        {
            var up = new PointerReleasedEventArgs(source, pointer, root, default, 0,
                new PointerPointProperties(), KeyModifiers.None, MouseButton.Left);
            var tap = new TappedEventArgs(InputElement.TappedEvent, up);
            source.RaiseEvent(tap);
            if (!tap.Handled)
                throw new InvalidDataException("Tap was ignored.");
        }
        var batches = 0;
        var focused = 0;
        var client = new WolfxEewClient("ws://localhost", false, 300, true, new ReplayClock(false),
            _ => { }, _ => focused++, _ => { }, _ => { }, onHistory: items =>
            {
                batches++;
                history.Record(settings, items);
            });
        using var japan = JsonDocument.Parse("""
            {"No1":{"EventID":"1","time":"2020/12/20 05:42:59","latitude":38,"longitude":142,
              "location":"岩手県沖","magnitude":"4.2","depth":"8km","shindo":"6-"},
             "No2":{"EventID":"2","time":"2020/12/20 04:43:00","latitude":36,"longitude":140,
              "location":"千葉県北東部","magnitude":"5.1","depth":"50","shindo":"5+",
              "Body":{"Intensity":{"Observation":{"Pref":{"Area":{"Code":"340","MaxInt":"5+"}}}}}}}
            """);
        using var china = JsonDocument.Parse("""
            {"No1":{"EventID":"1","time":"2020-12-20 04:00:00","latitude":32,"longitude":102,
              "location":"四川阿坝州马尔康市","magnitude":"5.4","depth":"10","intensity":"6"},
             "No2":{"EventID":"2","time":"2020-12-20 03:00:00","latitude":36,"longitude":110,
              "location":"新疆克孜勒苏州阿图什市","magnitude":"3.9","depth":"12"}}
            """);
        if (history.RenderTransform!.Value.M31 != history.Bounds.Width || history.IsHitTestVisible)
            throw new InvalidDataException("Empty history did not start offscreen.");
        client.ProcessEarthquakeInformation(japan.RootElement, false);
        Layout();
        CheckAnimation(history, 0);
        client.ProcessEarthquakeInformation(china.RootElement, true);
        client.ProcessEarthquakeInformation(china.RootElement, true);
        if (batches != 2 || focused != 0 || history.Entries.Count != 4 ||
            history.Entries[0].EventId != "JMA:INFO:1" || history.Entries[1].EventId != "CENC:INFO:1")
            throw new InvalidDataException("Wrong snapshot count, sound/focus or time zone ordering.");
        var first = history.Entries[0];
        CheckLocationLayout(settings, first, history.Entries[1]);
        var delayed = new EarthquakeHistory();
        delayed.Record(settings, [first]);
        if (delayed.IsHitTestVisible)
            throw new InvalidDataException("Entry began before the first layout.");
        delayed.SetAlertActive(true, settings);
        delayed.Measure(new Size(396, 768));
        delayed.Arrange(new Rect(0, 0, 396, 768));
        if (delayed.IsHitTestVisible || delayed.RenderTransform!.Value.M31 != 396)
            throw new InvalidDataException("History appeared during an alert.");
        delayed.SetAlertActive(false, settings);
        CheckAnimation(delayed, 0);
        history.Record(settings, Enumerable.Range(1, 96).Select(i => first with
        {
            EventId = $"test{i}",
            OriginTimeUtc = first.OriginTimeUtc.AddHours(-i - 3),
            MaximumIntensity = (i % 4) switch { 1 => "6+", 2 => "3", 3 => "1", _ => "5-" },
            Location = i % 2 == 0 ? "北海道東方沖" : "沖縄本島近海"
        }).ToArray());
        Layout();
        if (history.Bounds.Height != 768 || history.Children.Count is < 7 or > 10)
            throw new InvalidDataException("Incorrect history viewport or row virtualization.");
        var newest = history.Children[0].Bounds;
        var second = history.Children[1].Bounds;
        if (Math.Abs(newest.Width - 475.2) > 1 || second.Width != 396 || newest.Right != second.Right ||
            Math.Abs(newest.Height - second.Height * 1.2) > 1 || Math.Abs(second.Top - 127.2) > 1)
            throw new InvalidDataException($"Incorrect latest event size or alignment: {newest}, {second}");
        using var preview = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(history.Bounds.Width), 768));
        preview.Render(history);
        preview.Save(Path.Combine(AppContext.BaseDirectory, "history.png"), PngBitmapEncoderOptions.Default);
        Wheel(history.Children[0], -1);
        Layout();
        if (Math.Abs(history.ScrollOffset - 127.2) > 0.01 || history.Children[1].Bounds.Top != 0 || history.Children[1].Bounds.Width != 396)
            throw new InvalidDataException("Wheel did not move one row.");
        foreach (var (input, expected) in new[] { ("1", 1.0), ("1.5", 1.5), ("0.5", 0.5), ("nan", 1.2) })
        {
            var table = AppSettings.ReadTable($"[display]\nhistory_latest_scale = {input}");
            var resized = AppSettings.FromTable(settings.BaseDirectory, table, settings.ConfigPath);
            history.ApplySettings(resized, refreshContent: false);
            Layout();
            if (resized.HistoryLatestScale != expected || history.Children[1].Bounds.Top != 0 ||
                Math.Abs(history.ScrollOffset - 106 * expected) > 0.01)
                throw new InvalidDataException($"Scale {input} changed the reading position.");
            Wheel(history, 1);
            Layout();
            if (Math.Abs(history.Children[0].Bounds.Width - 396 * expected) > 1 ||
                history.Children[0].Bounds.Right != history.Children[1].Bounds.Right)
                throw new InvalidDataException($"Scale {input} did not resize the newest row.");
            Wheel(history, -1);
        }
        var map = window.FindControl<MapCanvas>("Map")!;
        var panel = window.FindControl<Viewbox>("EarthquakePanel")!;
        var status = window.FindControl<TextBlock>("ObservationStatus")!;
        var detail = window.FindControl<EarthquakeCard>("EventCard")!;
        Tap(history.Children[1]);
        if (!panel.IsVisible || !map.ShowingInformationEstimate || status.Text != "模型估算" ||
            detail.FindControl<TextBlock>("Magnitude")!.Text != "M5.4" || !map.IsCameraTransitioning)
            throw new InvalidDataException($"History tap did not display regional estimates. {map.MapStatus}");
        Tap(history.Children[2]);
        if (map.ShowingInformationEstimate || status.Text != "日本 実測" ||
            detail.FindControl<TextBlock>("Magnitude")!.Text != "M5.1")
            throw new InvalidDataException("Embedded JMA observations did not replace the preceding estimate.");
        Tap(history.Children[1]);
        if (!map.ShowingInformationEstimate || map.ShowObservations(history.Entries[2], history.Entries[2].Observations!))
            throw new InvalidDataException("Late JMA results replaced the selected CENC estimate.");
        Tap(detail);
        if (panel.IsVisible || map.ShowingInformationEstimate || status.IsVisible || Math.Abs(history.ScrollOffset - 127.2) > 0.01)
            throw new InvalidDataException("Dismissal left the estimate visible or moved history.");
        history.Record(settings, [first with { EventId = "later", OriginTimeUtc = first.OriginTimeUtc.AddMinutes(1) }]);
        history.Record(settings, [first with { Magnitude = "4.8" }]);
        if (Math.Abs(history.ScrollOffset - 233.2) > 0.01 || history.Entries.Count != 101 || history.Entries[1].Magnitude != "4.8")
            throw new InvalidDataException("Lost reading position or duplicated a revision.");
        Wheel(history, -200);
        Layout();
        var visible = history.Children.Where(c => c.IsVisible).ToArray();
        if (visible.Any(c => c.Bounds.Width != 396) || visible.Max(c => c.Bounds.Bottom) != 767)
            throw new InvalidDataException("Recycled rows retained the latest size or clipped the last entry.");
        Wheel(history, 200);
        Layout();
        if (history.ScrollOffset != 0 || history.Children[0].Bounds.Width != newest.Width ||
            history.Children[0].Tag is not EarthquakeInformation { EventId: "later" })
            throw new InvalidDataException("Scroll past top.");
        history.SetAlertActive(true, settings);
        history.SetAlertActive(true, settings);
        if (history.IsHitTestVisible)
            throw new InvalidDataException("Hidden history intercepted the map.");
        CheckAnimation(history, history.Bounds.Width);
        history.SetAlertActive(false, settings);
        CheckAnimation(history, 0);
        CheckSlideSettings(history);

        var areas = Enumerable.Range(1, 14).Select(i => new TsunamiArea(i.ToString(), "岩手県",
            TsunamiLevel.Warning, "到達か", "3m")).ToArray();
        var report = new TsunamiReport(TsunamiStatus.Active, now, null, null, areas, [], "test");
        tsunami.Update(settings, report, report.Status, areas, 0, false, now);
        Layout();
        if (history.Margin.Top <= tsunami.ReservedHeight || history.Bounds.Height >= 768)
            throw new InvalidDataException("History overlaps tsunami.");
        var reserved = history.Margin.Top;
        Wheel(tsunami.VisibleTable, -1);
        Layout();
        if (reserved != history.Margin.Top)
            throw new InvalidDataException("Page turn moved history.");
        var local = window.FindControl<LocalAlertCard>("LocalCard")!;
        local.Update(settings, new LocalForecast(IntensityRegionScale.JapanShindo, 7, true, now.AddSeconds(20), 30), now);
        Layout();
        var bounds = new Rect(local.Bounds.Size).TransformToAABB(local.TransformToVisual(root)!.Value);
        if (!local.IsEffectivelyVisible || bounds != new Rect(1366 - 32 - 180, 768 - 32 - 220, 180, 220) ||
            tsunami.TranslatePoint(new Point(0, tsunami.ReservedHeight), root)!.Value.Y >= bounds.Top)
            throw new InvalidDataException($"Incorrect local card layout: {bounds}.");
        local.Update(settings, null, now);
        tsunami.Clear();
        Layout();
        if (history.Margin.Top != 0)
            throw new InvalidDataException("History did not reclaim the screen.");
        var replay = new WolfxEewClient("ws://localhost", false, 300, false, new ReplayClock(true),
            _ => { }, _ => { }, _ => { }, _ => { }, onHistory: items =>
            {
                if (items.Length != 2)
                    throw new InvalidDataException("Incomplete replay snapshot.");
                batches++;
            });
        replay.ProcessEarthquakeInformation(japan.RootElement, false);
        if (batches != 3)
            throw new InvalidDataException("Replay history not received.");
        window.Close();
        Console.WriteLine("Verified history, replay, scrolling, selection, estimates, observations, dismissal, revisions, animation and tsunami reservation.");
    }

    private static void CheckSlideSettings(EarthquakeHistory history)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "config.toml");
        AppSettings Load(int enter, int exit)
        {
            File.WriteAllText(path, $"[display]\nhistory_slide_in_ms = {enter}\nhistory_slide_out_ms = {exit}");
            return AppSettings.Load(folder.FullName);
        }
        try
        {
            var instant = Load(0, 0);
            var slide = Load(150, 600);
            double Position() => history.RenderTransform!.Value.M31;
            history.SetAlertActive(true, instant);
            if (Position() != history.Bounds.Width)
                throw new InvalidDataException("Zero-duration exit did not finish immediately.");
            history.SetAlertActive(false, instant);
            if (Position() != 0)
                throw new InvalidDataException("Zero-duration entry did not finish immediately.");
            history.SetAlertActive(true, slide);
            var frame = new DispatcherFrame();
            DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromMilliseconds(160));
            Dispatcher.UIThread.PushFrame(frame);
            var before = Position();
            history.SetAlertActive(false, slide);
            if (before <= 0 || before >= history.Bounds.Width / 4 || Math.Abs(Position() - before) > 2)
                throw new InvalidDataException($"Unexpected eased exit or reversal: {before} -> {Position()}.");
            CheckAnimation(history, 0);
            var instantEntry = Load(0, 600);
            history.SetAlertActive(true, instantEntry);
            history.SetAlertActive(false, instantEntry);
            if (Position() != 0)
                throw new InvalidDataException("Instant entry failed to cancel the running exit.");
            var instantExit = Load(150, 0);
            history.SetAlertActive(true, instantExit);
            if (Position() != history.Bounds.Width)
                throw new InvalidDataException("Instant exit failed.");
            history.SetAlertActive(false, instantExit);
            CheckAnimation(history, 0);
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
    }

    private static void CheckLocationLayout(AppSettings settings, EarthquakeInformation japan, EarthquakeInformation china)
    {
        var card = new EarthquakeCard();
        var row = EarthquakeCard.CreateHistoryCard();
        var host = new Window { Content = new StackPanel { Children = { card, row } } };
        void Check(EarthquakeCard view, string name, string file)
        {
            var size = new Size(view.Width, view.Height);
            foreach (var child in view.GetVisualDescendants().OfType<Control>())
                child.InvalidateMeasure();
            view.InvalidateMeasure();
            view.Measure(size);
            view.Arrange(new Rect(size));
            var box = view.FindControl<LocationViewbox>("Location")!;
            var label = (TextBlock)box.Child!;
            using var target = new RenderTargetBitmap(new PixelSize((int)size.Width, (int)size.Height));
            target.Render(view);
            target.Save(Path.Combine(AppContext.BaseDirectory, file + ".png"), PngBitmapEncoderOptions.Default);
            var lines = label.TextLayout.TextLines;
            if (label.Text?.Replace("\n", "") != name || label.Bounds.Height <= 0 ||
                lines.Sum(line => line.Height) + lines[^1].OverhangAfter > label.Bounds.Height + 0.5)
                throw new InvalidDataException($"Clipped or missing location in {file}: {name}");
        }
        card.ShowAlert(settings, japan.CreateIntensityEstimate()! with { IsWarning = true, Serial = 3, EstimatedMaximumIntensity = 5 }, null);
        Check(card, japan.Location, "location-alert");
        card.ShowInformation(settings, japan with { AdditionalInformation = "この地震による津波の心配はありません。" });
        Check(card, japan.Location, "location-note");
        card.ShowInformation(settings, china);
        Check(card, china.Location, "location-info");
        row.ShowHistory(settings, japan);
        Check(row, japan.Location, "location-short");
        row.ShowHistory(settings, china);
        Check(row, china.Location, "location-long");
        var longName = "新疆维吾尔自治区克孜勒苏柯尔克孜自治州阿图什市";
        card.ShowInformation(settings, china with { Location = longName });
        Check(card, longName, "location-multiline");
        host.Close();
    }

    private static void CheckAnimation(EarthquakeHistory history, double target)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
        var samples = new List<double>();
        timer.Tick += (_, _) =>
        {
            samples.Add(history.RenderTransform!.Value.M31);
            if (samples.Count >= 10)
                frame.Continue = false;
        };
        timer.Start();
        Dispatcher.UIThread.PushFrame(frame);
        timer.Stop();
        if (samples[^1] != target || !samples.Any(x => x > 0 && x < history.Bounds.Width))
            throw new InvalidDataException($"History did not slide to {target}: {string.Join(", ", samples)}");
    }
}
