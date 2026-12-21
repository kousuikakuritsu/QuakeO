using Avalonia;
using Avalonia.Media.Imaging;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;
using SkiaSharp;

internal static class WaveRenderChecks
{
    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    public static void Run()
    {
        AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
        using var map = new MapCanvas(AppSettings.Load(AppContext.BaseDirectory)) { EventClock = new FixedClock() };
        // Open ocean, clear of land and intensity fills. Draw both alert colors with
        // the same origin and travel parameters to exercise path reuse on revision.
        var quake = new Earthquake("test", 7.4, 10, 35, 160, DateTimeOffset.UnixEpoch.AddSeconds(-80), "");
        foreach (var width in new[] { 960, 1440 })
            foreach (var (warning, magnitude) in new[] { (true, 7.4), (false, 7.4), (true, 9d) })
            {
                var current = quake with { IsWarning = warning, Magnitude = magnitude };
                map.SetEarthquakes([current]);
                map.SetEarthquake(current);
                var height = width / 2;
                map.Measure(new Size(width, height));
                map.Arrange(new Rect(0, 0, width, height));
                using var target = new RenderTargetBitmap(new PixelSize(width, height));
                using (var context = target.CreateDrawingContext())
                    map.Render(context);
                using var stream = new MemoryStream();
                target.Save(stream, PngBitmapEncoderOptions.Default);
                using var image = SKBitmap.Decode(stream.ToArray());
                SKColor At(int x) => image.GetPixel(width / 2 + x, height / 2);
                var edge = Enumerable.Range(24, width / 2 - 24).FirstOrDefault(x => At(x).Red > 230);
                if (edge < 40 || (At(edge).Green > 200) == warning)
                    throw new InvalidDataException($"Missing S stroke at {width}, warning={warning}: {map.MapStatus}");
                var inside = At(24);
                var near = At(edge - 4);
                var middle = At(edge - 12);
                if (near.Red <= middle.Red || middle.Red <= inside.Red || (inside.Red > 15) != (magnitude == 9) ||
                    (near.Green > inside.Green + 20) == warning || At(edge + 7).Red > 15)
                    throw new InvalidDataException($"Unexpected S fade at {width}: {inside}, {middle}, {near}, {At(edge + 7)}");
            }
        Console.WriteLine("Verified S-wave colors and magnitude revisions in offscreen map renders at two scales.");
    }
}
