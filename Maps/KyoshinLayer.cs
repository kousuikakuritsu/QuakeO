using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using QuakeO.Configuration;
using QuakeO.Models;
using QuakeO.Services;
using SkiaSharp;

namespace QuakeO.Maps;

internal sealed class KyoshinLayer
{
    // Group 0 is missing. Draw valid levels in ascending order so the strongest are on top.
    // https://github.com/Lipomoea/kanameishi/blob/14422114c3f84f20b6118e75db3d1a1395a8c2f2/src/features/stations/StationColors.js
    private readonly uint[] _colors;
    private readonly AppSettings _settings;
    private readonly bool _mainland;
    private SKImage[]? _icons;
    private bool _hasNumbers;

    public KyoshinLayer(AppSettings settings, bool mainland = false)
    {
        _settings = settings;
        _mainland = mainland;
        uint[] low = settings.KyoshinStyle switch
        {
            StationStyle.Nied => [0xffcfcfcf, 0xff0003cf, 0xff0014da, 0xff0037f0, 0xff006cdc, 0xff00b3a2, 0xff12dc72],
            StationStyle.Srev => [0, 0, 0x11ffffff, 0x33ffffff, 0x66ffffff, 0xaaffffff, 0xffffffff],
            _ => [0, 0, 0x110014da, 0x330037f0, 0x66006cdc, 0xaa00b3a2, 0xff12dc72]
        };
        uint[] palette =
        [
            .. low,
            0xff31f049, 0xff64fb2a, 0xff9dfe17, 0xffccff09, 0xffebff03, 0xfffff500,
            0xffffe500, 0xffffca00, 0xffffa600, 0xffff7e00, 0xffff5900, 0xfffd3500,
            0xfff81100, 0xffe50000, 0xffbd0000
        ];
        if (!mainland)
        {
            _colors = palette;
            return;
        }

        // Sample the same dot palette in shared legend order. The frame and
        // numbered markers retain mainland intensities, including 10, 11 and 12.
        ReadOnlySpan<byte> dotLevels =
            [KyoshinFrame.Missing, KyoshinFrame.SimulatedQuiet, 6, 8, 9, 10, 12, 14, 16, 17, 18, 20, 20, 20];
        _colors = new uint[dotLevels.Length];
        for (var i = 0; i < dotLevels.Length; i++)
            _colors[i] = palette[Group(dotLevels[i])];
    }

    private static int FirstNumberGroup(bool mainland) => mainland ? Group(1) : Group(8);

    private static int Group(byte level) => level == KyoshinFrame.Missing ? 0 : level + 1;

    internal KyoshinFrame? Frame { get; private set; }
    private SKPoint[] _positions = [];
    private SKPoint[][]? _groups;
    private Rect _extent;

    public void Update(KyoshinFrame? frame)
    {
        if (frame is null)
        {
            Frame = null;
            _groups = null;
            return;
        }
        if (!ReferenceEquals(frame.Stations, Frame?.Stations))
        {
            _positions = new SKPoint[frame.Stations.Length];
            double left = 1, right = 0, top = 1, bottom = 0;
            for (var i = 0; i < frame.Stations.Length; i++)
            {
                var x = (frame.Stations[i].Longitude + 180) / 360;
                var y = MapCanvas.GetWorldPixelY(frame.Stations[i].Latitude, 1);
                _positions[i] = new SKPoint((float)x, (float)y);
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
            }
            _extent = new Rect(left, top, right - left, bottom - top);
        }

        // Batch once per data update. The compositor may still be drawing the previous arrays.
        Span<int> counts = stackalloc int[_colors.Length];
        counts.Clear();
        foreach (var level in frame.Levels)
            counts[Group(level)]++;
        var groups = new SKPoint[_colors.Length][];
        _hasNumbers = false;
        for (var level = 0; level < groups.Length; level++)
        {
            groups[level] = _colors[level] != 0 && counts[level] > 0 ? new SKPoint[counts[level]] : [];
            if (_settings.KyoshinShowShindo && level >= FirstNumberGroup(_mainland) && counts[level] > 0)
                _hasNumbers = true;
        }
        for (var i = 0; i < frame.Levels.Length; i++)
        {
            var level = Group(frame.Levels[i]);
            if (_colors[level] != 0)
                groups[level][--counts[level]] = _positions[i];
        }
        Frame = frame;
        _groups = groups;
    }

    public void Draw(DrawingContext context, Size viewport, double centerX, double centerY, double scale)
    {
        if (_groups is not { } groups)
            return;
        var zoom = Math.Log2(scale / VectorTileCache.TileSize);
        var radius = 2.5 * Math.Pow(1.8, Math.Clamp(zoom, 4, 10) / 2 - 3);
        var iconRadius = _hasNumbers && zoom >= 4 ? 8 * Math.Pow(1.5, Math.Clamp(zoom, 6, 10) / 2 - 3) : 0;
        var offset = new Vector(viewport.Width / 2 + (Math.Round(centerX - _extent.Center.X) - centerX) * scale,
            viewport.Height / 2 - centerY * scale);
        var bounds = new Rect(_extent.X * scale + offset.X, _extent.Y * scale + offset.Y,
            _extent.Width * scale, _extent.Height * scale).Inflate(Math.Max(radius, iconRadius) + 1);
        if (bounds.Intersects(new Rect(viewport)))
        {
            var icons = iconRadius > 0 ? _icons ??= CreateIcons() : null;
            context.Custom(new StationDraw(bounds, _colors, groups, offset, (float)scale, (float)radius,
                icons, (float)iconRadius, _mainland, viewport));
        }
    }

    // Yahoo codes d–k are below shindo 1. Levels 8–15 use two steps per band,
    // followed by one each for 5-, 5+, 6-, 6+ and 7. The missing sentinel has no band.
    internal static int ShindoBand(int level) => level switch
    {
        >= 8 and <= 15 => (level - 8) / 2 + 1,
        >= 16 and <= 20 => level - 11,
        _ => 0
    };

    private SKImage[] CreateIcons()
    {
        // Cache the marks per palette, never once per station or camera frame.
        using var stream = AssetLoader.Open(new Uri("avares://QuakeO/Fonts/SpaceMono-Bold.ttf"));
        using var typeface = SKTypeface.FromStream(stream);
        using var font = new SKFont(typeface, 40);
        using var paint = new SKPaint { IsAntialias = true };
        using var surface = SKSurface.Create(new SKImageInfo(64, 64));
        var canvas = surface.Canvas;
        canvas.Scale(64f / 48);
        var icons = new SKImage[_mainland ? 12 : 9];
        for (var band = 1; band <= icons.Length; band++)
        {
            var color = _mainland ? _settings.GetChinaIntensityColor(band) : _settings.GetIntensityColor(band);
            canvas.Clear(SKColors.Transparent);
            paint.Color = new SKColor(color.R, color.G, color.B);
            paint.Style = SKPaintStyle.Fill;
            canvas.DrawCircle(24, 24, 24, paint);
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 2;
            paint.Color = new SKColor(255, 255, 255, 150);
            canvas.DrawCircle(24, 24, 23, paint);

            var label = _mainland ? _settings.FormatChinaIntensity(band) : Shindo.Labels[band];
            var split = !_mainland && label.Length == 2;
            font.Size = split ? 35 : label.Length == 2 ? 29 : 42;
            using var digit = font.GetTextPath(split ? label[..1] : label, SKPoint.Empty);
            var box = digit.TightBounds;
            paint.Style = SKPaintStyle.Fill;
            paint.Color = color.R * 299 + color.G * 587 + color.B * 114 >= 140000 ? SKColors.Black : SKColors.White;
            canvas.Save();
            canvas.Translate(split ? 17 : 24, 24);
            if (_mainland && _settings.RomanIntensity && box.Width > 36)
                canvas.Scale(36 / box.Width);
            canvas.Translate(-box.MidX, -box.MidY);
            canvas.DrawPath(digit, paint);
            canvas.Restore();
            if (split)
            {
                canvas.DrawRect(28, 15, 12, 4, paint);
                if (label[1] == '+')
                    canvas.DrawRect(32, 11, 4, 12, paint);
            }
            icons[band - 1] = surface.Snapshot();
        }
        return icons;
    }

    private sealed class StationDraw(Rect bounds, uint[] colors, SKPoint[][] groups, Vector offset, float scale,
        float radius, SKImage[]? icons, float iconRadius, bool mainland, Size viewport)
        : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } skia)
                return;
            using var lease = skia.Lease();
            var canvas = lease.SkCanvas;
            using var restore = new SKAutoCanvasRestore(canvas);
            canvas.Save();
            canvas.Translate((float)offset.X, (float)offset.Y);
            canvas.Scale(scale);
            using var paint = new SKPaint
            {
                IsAntialias = true,
                StrokeCap = SKStrokeCap.Round,
                StrokeWidth = 2 * radius / scale
            };
            var dotGroups = icons is null ? groups.Length : FirstNumberGroup(mainland);
            for (var i = 0; i < dotGroups; i++)
            {
                if (groups[i].Length == 0)
                    continue;
                paint.Color = new SKColor(colors[i]);
                canvas.DrawPoints(SKPointMode.Points, groups[i], paint);
            }
            canvas.Restore();
            if (icons is null)
                return;
            var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
            for (var i = dotGroups; i < groups.Length; i++)
            {
                var band = mainland ? i - 1 : ShindoBand(i - 1);
                var image = icons[band - 1];
                foreach (var point in groups[i])
                {
                    var x = (float)(point.X * (double)scale + offset.X);
                    var y = (float)(point.Y * (double)scale + offset.Y);
                    if (x < -iconRadius || y < -iconRadius ||
                        x > viewport.Width + iconRadius || y > viewport.Height + iconRadius)
                        continue;
                    canvas.DrawImage(image, new SKRect(x - iconRadius, y - iconRadius,
                        x + iconRadius, y + iconRadius), sampling);
                }
            }
        }
    }
}
