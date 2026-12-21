using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using QuakeO.Configuration;
using QuakeO.Services;
using SkiaSharp;

namespace QuakeO.Maps;

internal sealed class KyoshinLayer
{
    // Group 0 is missing. Groups 1 to 21 correspond to levels 0 to 20, strongest drawn last.
    // https://github.com/Lipomoea/kanameishi/blob/14422114c3f84f20b6118e75db3d1a1395a8c2f2/src/features/stations/StationColors.js
    private readonly uint[] _colors;

    public KyoshinLayer(StationStyle style = StationStyle.Mix)
    {
        uint[] low = style switch
        {
            StationStyle.Nied => [0xffcfcfcf, 0xff0003cf, 0xff0014da, 0xff0037f0, 0xff006cdc, 0xff00b3a2, 0xff12dc72],
            StationStyle.Srev => [0, 0, 0x11ffffff, 0x33ffffff, 0x66ffffff, 0xaaffffff, 0xffffffff],
            _ => [0, 0, 0x110014da, 0x330037f0, 0x66006cdc, 0xaa00b3a2, 0xff12dc72]
        };
        _colors =
        [
            .. low,
            0xff31f049, 0xff64fb2a, 0xff9dfe17, 0xffccff09, 0xffebff03, 0xfffff500,
            0xffffe500, 0xffffca00, 0xffffa600, 0xffff7e00, 0xffff5900, 0xfffd3500,
            0xfff81100, 0xffe50000, 0xffbd0000
        ];
    }

    private static int Group(byte level) => level == KyoshinFrame.Missing ? 0 : level + 1;

    private KyoshinStation[]? _sites;
    private SKPoint[] _positions = [];
    private SKPoint[][]? _groups;
    private Rect _extent;

    public void Update(KyoshinFrame? frame)
    {
        if (frame is null)
        {
            _groups = null;
            return;
        }
        if (!ReferenceEquals(frame.Stations, _sites))
        {
            _sites = frame.Stations;
            _positions = new SKPoint[_sites.Length];
            double left = 1, right = 0, top = 1, bottom = 0;
            for (var i = 0; i < _sites.Length; i++)
            {
                var x = (_sites[i].Longitude + 180) / 360;
                var y = MapCanvas.GetWorldPixelY(_sites[i].Latitude, 1);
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
        for (var level = 0; level < groups.Length; level++)
            groups[level] = _colors[level] != 0 && counts[level] > 0 ? new SKPoint[counts[level]] : [];
        for (var i = 0; i < frame.Levels.Length; i++)
        {
            var level = Group(frame.Levels[i]);
            if (_colors[level] != 0)
                groups[level][--counts[level]] = _positions[i];
        }
        _groups = groups;
    }

    public void Draw(DrawingContext context, Size viewport, double centerX, double centerY, double scale)
    {
        if (_groups is not { } groups)
            return;
        var zoom = Math.Clamp(Math.Log2(scale / VectorTileCache.TileSize), 4, 10);
        var radius = 2.5 * Math.Pow(1.8, zoom / 2 - 3);
        var offset = new Vector(viewport.Width / 2 + (Math.Round(centerX - _extent.Center.X) - centerX) * scale,
            viewport.Height / 2 - centerY * scale);
        var bounds = new Rect(_extent.X * scale + offset.X, _extent.Y * scale + offset.Y,
            _extent.Width * scale, _extent.Height * scale).Inflate(radius + 1);
        if (bounds.Intersects(new Rect(viewport)))
            context.Custom(new StationDraw(bounds, _colors, groups, offset, (float)scale, (float)radius));
    }

    private sealed class StationDraw(Rect bounds, uint[] colors, SKPoint[][] groups, Vector offset, float scale, float radius)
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
            canvas.Translate((float)offset.X, (float)offset.Y);
            canvas.Scale(scale);
            using var paint = new SKPaint
            {
                IsAntialias = true,
                StrokeCap = SKStrokeCap.Round,
                StrokeWidth = 2 * radius / scale
            };
            for (var i = 0; i < groups.Length; i++)
            {
                if (groups[i].Length == 0)
                    continue;
                paint.Color = new SKColor(colors[i]);
                canvas.DrawPoints(SKPointMode.Points, groups[i], paint);
            }
        }
    }
}
