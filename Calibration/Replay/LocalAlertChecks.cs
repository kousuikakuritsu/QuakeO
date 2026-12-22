using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;
using QuakeO.Services;
using QuakeO.Views;
using SkiaSharp;

internal static class LocalAlertChecks
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    internal static void CheckTray()
    {
        AppBuilder.Configure<QuakeO.App>().UsePlatformDetect().SetupWithoutStarting();
        var settings = Settings("[wolfx]\nenabled = false\n[kyoshin_monitor]\nenabled = false\n[jma_flash]\nenabled = false");
        foreach (var shortcut in new[] { false, true })
        {
            var window = new MainWindow(settings)
            {
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowState = WindowState.Normal,
                Opacity = 0
            };
            var closed = false;
            window.Closed += (_, _) => closed = true;
            var app = (QuakeO.App)Application.Current!;
            app.RegisterTray(window);
            var tray = TrayIcon.GetIcons(app)?.Single();
            if (tray is not { IsVisible: true, Icon: not null, Menu.Items.Count: 3 } ||
                (OperatingSystem.IsWindows() && tray.NativeMenuExporter is null))
                throw new InvalidDataException("Tray icon was not attached to the application.");
            window.Show();
            for (var i = 0; i < 2; i++)
            {
                window.Close();
                if (closed || window.IsVisible)
                    throw new InvalidDataException("Ordinary close did not hide the window.");
                if (i == 0 || shortcut)
                    window.RestoreFromTray();
                if (i == 0 && !window.IsVisible)
                    throw new InvalidDataException("Tray restore failed.");
            }
            if (shortcut)
                window.RaiseEvent(new Avalonia.Input.KeyEventArgs
                {
                    RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                    Key = Avalonia.Input.Key.F4,
                    KeyModifiers = Avalonia.Input.KeyModifiers.Alt
                });
            else
                window.ExitApplication();
            if (!closed)
                throw new InvalidDataException("Tray exit or Alt+F4 left the window alive.");
            TrayIcon.SetIcons(app, null);
        }
        Console.WriteLine("Verified repeated hide/restore, exit while hidden and Alt+F4.");
    }

    public static void Run()
    {
        AppBuilder.Configure<QuakeO.App>().UsePlatformDetect().SetupWithoutStarting();
        CheckTiming();
        CheckPopups();
        var settings = Settings("latitude = 35.6812\nlongitude = 139.7671\nstrong_shindo = \"5+\"");
        CheckSites(settings);
        CheckDrawing(settings);
        CheckPeakAlignment(settings);
        CheckDigits(settings);
        CheckClockIndicators(settings);
        Console.WriteLine("Verified local scales, thresholds, S timing, sounds, alert handoff, marker and card.");
    }

    private static void CheckClockIndicators(AppSettings settings)
    {
        var window = new MainWindow(settings);
        var clock = window.FindControl<TextBlock>("ClockText")!;
        var message = window.FindControl<TextBlock>("JmaOfflineText")!;
        try
        {
            Check(false, true, false, Colors.Yellow);
            Check(true, true, true, Colors.Red);
            Check(false, true, true, Colors.Yellow);
            Check(false, false, true, Colors.White);
            Check(false, false, false, Colors.White);
            Console.WriteLine("Verified station, Wolfx and JMA clock warnings and recovery.");
        }
        finally
        {
            window.Close();
        }

        void Check(bool wolfx, bool stations, bool jma, Color expected)
        {
            window.UpdateClockIndicators(wolfx, stations, jma);
            if ((clock.Foreground as ISolidColorBrush)?.Color != expected ||
                message.IsVisible != jma || message.Text != "无法连接到JMA官方" ||
                (message.Foreground as ISolidColorBrush)?.Color != Colors.Yellow)
                throw new InvalidDataException("Incorrect clock status.");
        }
    }

    private static AppSettings Settings(string location)
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "config.toml");
        try
        {
            var data = Path.Combine(AppContext.BaseDirectory, "Data");
            File.WriteAllText(path, $"""
                [map]
                geojson_directory = '{data}'
                center_latitude = 35.6812
                center_longitude = 139.7671
                [location]
                {location}
                """);
            return AppSettings.Load(dir.FullName);
        }
        finally
        {
            File.Delete(path);
            dir.Delete();
        }
    }

    private static void CheckSites(AppSettings settings)
    {
        if (settings.Location?.StrongShindo != 6 || Settings("latitude = 0").Location != null ||
            Settings("latitude = nan\nlongitude = 120").Location != null)
            throw new InvalidDataException("Invalid location or shindo configuration.");
        var jp = new IntensityRegionLayer(GeoJsonLoader.LoadSeismicRegions(settings.IntensityRegionsGeoJsonPath), settings);
        var tw = new IntensityRegionLayer(GeoJsonLoader.LoadTaiwanRegions(settings.TaiwanRegionsGeoJsonPath),
            settings, IntensityRegionScale.TaiwanCwa);
        foreach (var (config, scale) in new[]
                 {
                     (settings, IntensityRegionScale.JapanShindo),
                     (Settings("latitude = 25.033\nlongitude = 121.5654"), IntensityRegionScale.TaiwanCwa),
                     (Settings("latitude = 24.44\nlongitude = 118.32"), IntensityRegionScale.ChinaMacroseismic),
                     (Settings("latitude = 0\nlongitude = 0"), IntensityRegionScale.ChinaMacroseismic)
                 })
        {
            var site = LocalSite.Resolve(config, [jp, tw])!;
            var p = site.Location;
            var quake = new Earthquake("test", 7.5, 10, p.Latitude + 0.5, p.Longitude, Now, "", IsWarning: false);
            var forecast = site.Estimate(quake);
            var seconds = WaveTravel.For(quake, false).Arrival(Math.PI * 6371.0088 / 360);
            if (forecast is not { } local || local.Scale != scale ||
                Math.Abs((local.Arrival - Now).TotalSeconds - seconds) > 1e-5 ||
                site.Estimate(quake with { Magnitude = 0 }) != null)
                throw new InvalidDataException($"Wrong local forecast for {scale}: {forecast}");
            var band = local.Band;
            var equal = new LocationSettings(p.Latitude, p.Longitude, band, band, band, band);
            var model = scale switch
            {
                IntensityRegionScale.JapanShindo => jp,
                IntensityRegionScale.TaiwanCwa => tw,
                _ => new IntensityRegionLayer([], settings, scale)
            };
            var index = model.FindContainingRegion(p.Latitude, p.Longitude);
            var felt = equal with { StrongIntensity = band + 1, StrongShindo = band + 1 };
            var below = felt with { FeltIntensity = band + 1, FeltShindo = band + 1 };
            if (new LocalSite(equal, model, index).Estimate(quake) is not { Strong: true } ||
                new LocalSite(felt, model, index).Estimate(quake) is not { Strong: false } ||
                new LocalSite(below, model, index).Estimate(quake) != null)
                throw new InvalidDataException("Both thresholds must include equality.");
        }
    }

    private static void CheckPopups()
    {
        var felt = new LocalForecast(IntensityRegionScale.JapanShindo, 2, false, Now, 30);
        var strong = felt with { Strong = true, Band = 5 };
        if (LocalAlerts.ForecastSound(null, felt) != EarthquakeSound.ShakeAlert ||
            LocalAlerts.ForecastSound(null, strong) != EarthquakeSound.StrongShakeAlert ||
            LocalAlerts.ForecastSound(felt, strong) != EarthquakeSound.StrongShakeAlert ||
            LocalAlerts.ForecastSound(felt, felt with { Band = 3 }) != null ||
            LocalAlerts.ForecastSound(strong, strong) != null ||
            LocalAlerts.ForecastSound(strong, felt) != null ||
            LocalAlerts.ForecastSound(felt, null) != null ||
            LocalAlerts.ForecastSound(null, null) != null)
            throw new InvalidDataException("Wrong local shaking forecast sound.");
        var defaults = Settings("");
        if (defaults.PopupOnLocalFelt || defaults.PopupOnLocalStrong ||
            !LocalAlerts.ShouldPopup(defaults, true, null, null))
            throw new InvalidDataException("Unexpected popup defaults.");
        foreach (var mode in new[] { "felt", "strong" })
        {
            var settings = Settings($"[alerts]\npopup_on_earthquake_warning = false\npopup_on_local_{mode} = true");
            if (LocalAlerts.ShouldPopup(settings, false, null, felt) != (mode == "felt") ||
                LocalAlerts.ShouldPopup(settings, false, null, strong) != (mode == "strong") ||
                LocalAlerts.ShouldPopup(settings, false, felt, strong) != (mode == "strong") ||
                LocalAlerts.ShouldPopup(settings, true, null, null) ||
                LocalAlerts.ShouldPopup(settings, false, strong, felt) ||
                LocalAlerts.ShouldPopup(settings, false, felt, felt) ||
                LocalAlerts.ShouldPopup(settings, false, strong, strong))
                throw new InvalidDataException($"Wrong local popup behavior: {mode}");
        }
    }

    private static void CheckTiming()
    {
        var early = new LocalForecast(IntensityRegionScale.JapanShindo, 4, false, Now.AddSeconds(12), 30);
        var late = early with { Arrival = Now.AddSeconds(25), Strong = true, Band = 7 };
        var a = new EarthquakeLifecycle(0);
        var b = new EarthquakeLifecycle(0);
        a.UpdateLocal(early);
        b.UpdateLocal(late);
        EarthquakeLifecycle[] events = [b, a];
        var sounds = new List<EarthquakeSound>();
        for (var i = 0; i <= 300; i++)
        {
            var time = Now.AddMilliseconds(100 * i);
            if (i == 75)
                a.UpdateLocal(early);
            var (card, sound) = LocalAlerts.Advance(events, time);
            if (card != (i < 120 ? early : late))
                throw new InvalidDataException("Wrong local alert priority.");
            if (sound.HasValue)
                sounds.Add(sound.Value);
        }
        var ticks = Enumerable.Repeat(EarthquakeSound.Countdown, 10);
        if (!sounds.SequenceEqual([.. ticks, EarthquakeSound.Arrived, .. ticks, EarthquakeSound.ArrivedStrong]) ||
            LocalAlerts.Advance(events, Now.AddSeconds(10)).Sound != null ||
            LocalAlerts.Advance([], Now).Forecast != null)
            throw new InvalidDataException("Incorrect countdown, replay or arrival sound.");
        b.UpdateLocal(null);
        if (LocalAlerts.Advance(events, Now.AddSeconds(40)).Forecast != early)
            throw new InvalidDataException("Expired warning did not restore the last arrived alert.");
        var distant = new EarthquakeLifecycle(0);
        distant.UpdateLocal(late);
        var quake = new Earthquake("test", 7, 0, 0, 0, Now, "");
        if (distant.HasExpired(quake, Now.AddSeconds(10), 5) ||
            !distant.HasExpired(quake, late.Arrival.AddSeconds(5), 5))
            throw new InvalidDataException("Local arrival and destruction timer disagree.");
        if (LocalAlerts.Advance([distant], Now.AddSeconds(60)).Sound != null)
            throw new InvalidDataException("Late report emitted a stale arrival.");
    }

    private static SKBitmap Render(Control control, int width, int height)
    {
        // Detached controls have no window layout pass to service child changes.
        foreach (var child in control.GetVisualDescendants().OfType<Control>())
            child.InvalidateMeasure();
        control.InvalidateMeasure();
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        using var target = new RenderTargetBitmap(new PixelSize(width, height));
        target.Render(control);
        using var stream = new MemoryStream();
        target.Save(stream, PngBitmapEncoderOptions.Default);
        return SKBitmap.Decode(stream.ToArray());
    }

    private static void CheckDrawing(AppSettings settings)
    {
        using var map = new MapCanvas(settings);
        using var idle = Render(map, 640, 360);
        // Sample both sides of the old white ring, excluding the antialiased outer edge.
        if (Enumerable.Range(314, 12).Any(x => idle.GetPixel(x, 180) != new SKColor(22, 139, 255)))
            throw new InvalidDataException("Location marker should be solid blue through the former white ring.");
        CheckCamera(map);
        var card = new LocalAlertCard();
        var host = new Window { Content = card };
        var local = new LocalForecast(IntensityRegionScale.JapanShindo, 7, true, Now.AddSeconds(20), 30);
        card.Update(settings, local with { Band = 1, Strong = false }, Now.AddSeconds(7));
        using var one = Render(card, 144, 176);
        var stem = Enumerable.Range(12, 120).Where(x => one.GetPixel(x, 100).Red < 100).ToArray();
        if (stem.Length == 0 || Math.Abs(stem.Average() - 71.5) > 1.5)
            throw new InvalidDataException($"Misaligned local intensity 1: {string.Join(',', stem)}");
        card.Update(settings, local, Now);
        using var red = Render(card, 144, 176);
        if (card.FindControl<Avalonia.Controls.Shapes.Path>("Number")?.RenderTransform is not null)
            throw new InvalidDataException("The optical offset for 1 leaked into another digit.");
        card.Update(settings, local with { Scale = IntensityRegionScale.ChinaMacroseismic, Band = 4, Strong = false }, Now.AddSeconds(11));
        using var yellow = Render(card, 144, 176);
        if (red.GetPixel(5, 10) != SKColors.Red || red.GetPixel(135, 10) == SKColors.Red ||
            yellow.GetPixel(5, 10) != SKColors.Yellow)
            throw new InvalidDataException($"Wrong countdown bar: {red.GetPixel(5, 10)}, {yellow.GetPixel(5, 10)}");
        card.Update(settings, local with { Band = 8 }, local.Arrival);
        using var arrived = Render(card, 144, 176);
        if (card.FindControl<TextBlock>("Countdown")?.Text != "已抵达" ||
            arrived.GetPixel(5, 10) == SKColors.Red ||
            card.FindControl<Border>("Plus") is not { IsVisible: true, Bounds.Height: > 0 })
            throw new InvalidDataException("Arrival state missing.");
        card.Update(settings, null, Now);
        if (card.IsVisible)
            throw new InvalidDataException("Card visible after removal.");
        host.Close();
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void CheckDigits(AppSettings settings)
    {
        var peak = new EarthquakeCard();
        var local = new LocalAlertCard();
        var a = new Window { Content = peak };
        var b = new Window { Content = local };
        double[] levels = [1, 2, 3, 4, 5, 5.5, 6, 6.5, 7];
        (double Peak, double Local) weak = default;
        foreach (var jp in new[] { true, false })
        {
            for (var band = 1; band <= (jp ? levels.Length : 12); band++)
            {
                var source = jp ? EarthquakeSource.Jma : EarthquakeSource.Cenc;
                var value = jp ? levels[band - 1] : band;
                peak.ShowAlert(settings, new Earthquake("test", 4, 10, 35, 139, Now, "", value, Source: source), null);
                local.Update(settings, new LocalForecast(jp ? IntensityRegionScale.JapanShindo :
                    IntensityRegionScale.ChinaMacroseismic, band, false, Now.AddSeconds(10), 30), Now);
                using var top = Render(peak, 514, 258);
                using var bottom = Render(local, 144, 176);
                if (band == 1) continue; // The stem is checked separately.
                var signed = jp && band is >= 5 and <= 8;
                var x = Center(top, 206, 65, 220);
                var y = Center(bottom, 144, 52, 150);
                if (Math.Abs(x - (signed ? 110 : 103)) > 2 || Math.Abs(y - (signed ? 77 : 72)) > 2)
                    throw new InvalidDataException($"Misaligned {source} band {band}: {x}, {y}");
                if (signed && band is 5 or 7)
                    weak = (x, y);
                else if (signed && weak != (x, y))
                    throw new InvalidDataException("Switching signs shifted the number row.");
            }
        }

        static double Center(SKBitmap image, int width, int start, int end)
        {
            var background = image.GetPixel(10, (start + end) / 2);
            int left = width, right = 0;
            for (var y = start; y < end; y++)
            {
                for (var x = 10; x < width - 10; x++)
                {
                    var p = image.GetPixel(x, y);
                    if (p.Alpha < 240) continue;
                    if (Math.Abs(p.Red - background.Red) + Math.Abs(p.Green - background.Green) +
                        Math.Abs(p.Blue - background.Blue) < 120) continue;
                    left = Math.Min(x, left);
                    right = Math.Max(x, right);
                }
            }
            return (left + right + 1) / 2d;
        }
        a.Close();
        b.Close();
    }

    private static void CheckPeakAlignment(AppSettings settings)
    {
        var card = new EarthquakeCard();
        var host = new Window { Content = card };
        foreach (var source in new[] { EarthquakeSource.Jma, EarthquakeSource.Cenc })
        {
            var quake = new Earthquake("test", 4, 10, 35, 139, Now, "", 1, Source: source);
            card.ShowAlert(settings, quake, null);
            CheckStem();
            card.ShowInformation(settings, new EarthquakeInformation("test", "test", "test", "4", "10",
                "1", null, 35, 139, Now, Now, source));
            CheckStem();
            card.ShowAlert(settings, quake with { EstimatedMaximumIntensity = 2 }, null);
            if (card.FindControl<Avalonia.Controls.Shapes.Path>("PeakNumber")?.RenderTransform is not null)
                throw new InvalidDataException("Peak offset persisted after switching digits.");
        }
        host.Close();

        void CheckStem()
        {
            using var image = Render(card, 514, 258);
            var background = image.GetPixel(10, 132).Red;
            var stem = Enumerable.Range(10, 186)
                .Where(x => Math.Abs(image.GetPixel(x, 132).Red - background) > 50).ToArray();
            if (stem.Length == 0 || Math.Abs(stem.Average() - 102.5) > 1.5)
                throw new InvalidDataException($"Misaligned peak 1: {string.Join(',', stem)}");
        }
    }

    private static void CheckCamera(MapCanvas map)
    {
        var quake = new Earthquake("test", 9, 15, 38.5, 142, Now, "", IsWarning: false);
        map.EventClock = new FixedClock();
        var point = map.Site!.Location;
        var forecast = map.Site.Estimate(quake) ?? throw new InvalidDataException("Expected felt shaking.");
        map.SetEarthquake(quake);
        using var original = Render(map, 1280, 720);
        Point Epicenter() => map.WorldToScreen(quake.Longitude, quake.Latitude);
        var centerDelta = Epicenter() - new Point(640, 360);
        if (point.FitStrongAlert || Math.Abs(centerDelta.X) > 1 || Math.Abs(centerDelta.Y) > 1)
            throw new InvalidDataException("Default camera changed.");

        var threshold = new[] { "0", "1", "2", "3", "4", "5-", "5+", "6-", "6+", "7" }[forecast.Band];
        map.ConfigureLocation(Settings($"latitude = 35.6812\nlongitude = 139.7671\nfit_strong_alert = true\nstrong_shindo = \"{threshold}\""));
        Rect[] panels = [new(32, 32, 514, 258), new(32, 380, 266, 278), new(768, 32, 480, 622)];
        map.SetCameraPanels(panels);
        using var adjusted = Render(map, 1280, 720);
        var site = map.WorldToScreen(point.Longitude, point.Latitude);
        CheckVisible(Epicenter(), site, map.Bounds.Size, panels);
        if (adjusted.GetPixel((int)site.X, (int)site.Y) != new SKColor(22, 139, 255))
            throw new InvalidDataException("Adjusted marker is not at the projected point.");

        map.SetEarthquake(quake with { Magnitude = 1, IsWarning = true });
        using var weak = Render(map, 1280, 720);
        if (Math.Abs(Epicenter().X - 640) > 1 || Math.Abs(Epicenter().Y - 360) > 1)
            throw new InvalidDataException("Weak local shaking still used the strong camera.");

        var size = new Size(800, 480);
        Rect[] small = [new(32, 32, 355, 177), new(32, 220, 180, 192), new(410, 32, 358, 362)];
        foreach (var lon in new[] { -179d, 179d, 176d })
        {
            var crossing = quake with { Longitude = 179 };
            var location = point with { Longitude = lon };
            var fit = LocalCamera.Fit(crossing, location, size, 30, small);
            foreach (var zoom in new[] { 30d, 15, 3, 0.8 })
            {
                var target = fit.Target(size.Width, zoom);
                Point Project(double lat, double lng) => new(
                    size.Width / 2 + Math.IEEERemainder(lng - target.Longitude, 360) / 360 * size.Width * target.Zoom,
                    size.Height / 2 + (MapCanvas.GetWorldPixelY(lat, 1) - MapCanvas.GetWorldPixelY(target.Latitude, 1))
                    * size.Width * target.Zoom);
                CheckVisible(Project(crossing.Latitude, crossing.Longitude),
                    Project(location.Latitude, location.Longitude), size, small);
            }
        }
        Console.WriteLine("Verified opt-in strong camera, inclusive threshold, marker, panel clearance and date line.");
    }

    private static void CheckVisible(Point epicenter, Point site, Size size, Rect[] panels)
    {
        foreach (var point in new[] { epicenter, site })
            if (!new Rect(size).Deflate(30).Contains(point) || panels.Any(p => p.Inflate(30).Contains(point)))
                throw new InvalidDataException($"Marker hidden at {point} in {size}.");
    }
}
