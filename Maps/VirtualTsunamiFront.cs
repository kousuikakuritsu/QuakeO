using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace QuakeO.Maps;

// A visual snapshot of the hidden source's travel times and local peaks, independent of the
// seismic solutions, published forecasts and individual gauge timing errors.
internal sealed class VirtualTsunamiFront(DateTimeOffset origin, double longitude, double amplitude)
{
    internal double Amplitude => amplitude;
    private const double World = 65536;
    private const int BlockSize = 8;
    private const ushort Dry = ushort.MaxValue;
    private readonly record struct Block(int X, int Y, ushort Min, ushort Max);
    private sealed record Field(int Width, int Height, double Left, double Top, double Step,
        bool Wrap, ushort[] Times, byte[] Levels, Block[] Blocks)
    {
        internal SKPath? Path;
        private SKImage? _colors;

        internal SKShader Shader()
        {
            // Texel centers coincide with travel-time samples, including the
            // wrapped last-to-first cell. Linear sampling colors each dash
            // continuously, without restarting its pattern at grid edges.
            if (_colors is null)
            {
                using var bitmap = new SKBitmap(Width, Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                var pixels = MemoryMarshal.Cast<byte, SKColor>(bitmap.GetPixelSpan());
                for (var i = 0; i < Levels.Length; i++)
                    pixels[i] = Palette[Levels[i]];
                bitmap.SetImmutable();
                _colors = SKImage.FromBitmap(bitmap);
            }
            var matrix = SKMatrix.CreateScaleTranslation((float)Step, (float)Step,
                (float)(Left - Step / 2), (float)(Top - Step / 2));
            return _colors.ToShader(Wrap ? SKShaderTileMode.Repeat : SKShaderTileMode.Clamp,
                SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear), matrix);
        }

        internal void ReleaseDrawing()
        {
            Path?.Dispose();
            Path = null;
            _colors?.Dispose();
            _colors = null;
        }
    }

    // Fixed metre scale across events and frames. Give small offshore waves
    // enough color range to remain distinguishable as they approach land.
    private static readonly (double Meters, SKColor Color)[] Stops =
    [
        (0, new(65, 123, 255)), (0.05, new(0, 198, 255)), (0.2, new(0, 255, 212)),
        (0.5, new(124, 246, 71)), (1, new(255, 225, 38)), (2, new(255, 139, 29)),
        (3, new(255, 52, 60)), (5, new(255, 50, 162)), (10, new(213, 116, 255))
    ];
    private static readonly int Shades = byte.MaxValue / (Stops.Length - 1);
    private static readonly SKColor[] Palette = CreatePalette();

    private static SKColor[] CreatePalette()
    {
        var palette = new SKColor[(Stops.Length - 1) * Shades + 1];
        for (var i = 1; i < Stops.Length; i++)
        {
            var a = Stops[i - 1].Color;
            var b = Stops[i].Color;
            for (var j = 0; j <= Shades; j++)
            {
                byte Mix(byte from, byte to) => (byte)(from + (to - from) * j / Shades);
                palette[(i - 1) * Shades + j] = new SKColor(Mix(a.Red, b.Red), Mix(a.Green, b.Green), Mix(a.Blue, b.Blue));
            }
        }
        return palette;
    }

    private static byte Level(double meters)
    {
        for (var i = 1; i < Stops.Length; i++)
            if (meters < Stops[i].Meters)
            {
                var low = Stops[i - 1].Meters;
                return (byte)((i - 1) * Shades + Math.Round(Shades * (meters - low) / (Stops[i].Meters - low)));
            }
        return (byte)(Palette.Length - 1);
    }

    private readonly List<Field> _fields = [];
    private readonly Dictionary<int, (int First, int Second)> _links = [];
    private Rect? _bounds;
    private long _frame = -1;

    // Runs once on the ocean worker, before its pooled buffers are returned.
    // Two-second units cover the full 36-hour search. Block ranges let the
    // renderer skip water that the front has already passed or has yet to reach.
    internal void Capture(float[] seconds, int width, int height, double west, double north, double cell, bool wrap,
        int? seed, Func<int, double> heightAt, CancellationToken token)
    {
        var times = new ushort[width * height];
        var levels = new byte[times.Length];
        // On open water the eight permitted grid directions turn a circular
        // front into an octagon. Smooth only that directional bias, retaining
        // the mean travel time and fading out for shelf delays and detours.
        var source = seed.GetValueOrDefault();
        var stepSeconds = cell / Math.Cosh((north - (source / width + 0.5) * cell) / 6378137) / Math.Sqrt(9.81 * 4000);
        // Both grids can be active for a distant event. Evaluate bands on
        // the worker pool once, never during an animation frame.
        Parallel.For(0, height, new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount)
        }, row =>
        {
            var dy = Math.Abs(row - source / width);
            for (var col = 0; col < width; col++)
            {
                var i = row * width + col;
                var time = (double)seconds[i];
                if (!double.IsFinite(time))
                {
                    times[i] = Dry;
                    continue;
                }
                levels[i] = Level(heightAt(i));
                if (seed.HasValue && time > 0 && dy < 192)
                {
                    var dx = Math.Abs(col - source % width);
                    if (wrap)
                        dx = Math.Min(dx, width - dx);
                    var direct = Math.Sqrt(dx * dx + dy * dy);
                    var octile = Math.Max(dx, dy) + (Math.Sqrt(2) - 1) * Math.Min(dx, dy);
                    var weight = Math.Clamp((stepSeconds * octile / time - 0.8) * 5, 0, 1);
                    weight *= Math.Clamp(2 - direct / 96, 0, 1);
                    time += weight * (1.055 * direct - octile) * stepSeconds;
                }
                times[i] = (ushort)Math.Clamp(Math.Round(time / 2), 0, Dry - 1);
            }
        });

        // Extend color one cell beyond the valid grid for bilinear filtering
        // at coastlines. Dry cells still never participate in tracing.
        for (var i = width; i < times.Length - width; i++)
        {
            if (times[i] != Dry)
                continue;
            var leftIndex = i % width == 0 && wrap ? i + width - 1 : i - 1;
            var rightIndex = i % width == width - 1 && wrap ? i - width + 1 : i + 1;
            if (times[i - width] != Dry) levels[i] = levels[i - width];
            else if (times[i + width] != Dry) levels[i] = levels[i + width];
            else if (times[leftIndex] != Dry) levels[i] = levels[leftIndex];
            else if (times[rightIndex] != Dry) levels[i] = levels[rightIndex];
        }

        var blocks = new List<Block>();
        var columns = wrap ? width : width - 1;
        for (var y = 0; y < height - 1; y += BlockSize)
            for (var x = 0; x < columns; x += BlockSize)
            {
                var min = Dry;
                ushort max = 0;
                for (var row = y; row <= Math.Min(height - 1, y + BlockSize); row++)
                    for (var col = x; col <= Math.Min(columns, x + BlockSize); col++)
                    {
                        var time = times[row * width + (col == width ? 0 : col)];
                        if (time == Dry)
                            continue;
                        min = Math.Min(min, time);
                        max = Math.Max(max, time);
                    }
                if (min < max)
                    blocks.Add(new Block(x, y, min, max));
            }

        var scale = World / VectorTileCache.WorldWidth;
        var left = (west + VectorTileCache.HalfWorld + cell / 2) * scale;
        if (!wrap)
        {
            var center = left + (width - 1) * cell * scale / 2;
            left += World * Math.Round((longitude + 180) / 360 - center / World);
        }
        _fields.Add(new Field(width, height, left, (VectorTileCache.HalfWorld - north + cell / 2) * scale,
            cell * scale, wrap, times, levels, blocks.ToArray()));
    }

    private long Frame(DateTimeOffset now)
    {
        var seconds = (now - origin).TotalSeconds;
        var step = seconds < 600 ? 1 : seconds < 3600 ? 2 : 5;
        return seconds <= 0 ? -1 : (long)Math.Floor(seconds / step) * step;
    }

    internal bool NeedsRedraw(DateTimeOffset now) => Frame(now) != _frame;

    internal void Prepare(DateTimeOffset now)
    {
        var frame = Frame(now);
        if (frame == _frame)
            return;
        _frame = frame;
        _bounds = null;
        foreach (var field in _fields)
        {
            field.Path?.Dispose();
            field.Path = null;
            if (frame <= 0)
                continue;
            using var builder = new SKPathBuilder();
            Trace(field, frame / 2d, builder);
            field.Path = builder.Detach();
            if (field.Path.IsEmpty)
                continue;
            var b = field.Path.Bounds;
            var bounds = new Rect(b.Left, b.Top, b.Width, b.Height);
            _bounds = _bounds?.Union(bounds) ?? bounds;
        }
    }

    internal void ReleaseDrawing()
    {
        foreach (var field in _fields)
            field.ReleaseDrawing();
        _bounds = null;
        _frame = -1;
    }

    // Marching squares. The two edges at each grid point have stable IDs:
    // 2*i goes east, 2*i+1 goes south. Stitching them into paths keeps dash
    // spacing continuous even when a grid cell is smaller than one dash.
    private void Trace(Field field, double time, SKPathBuilder path)
    {
        var width = field.Width;
        var times = field.Times;
        Span<int> cuts = stackalloc int[4];
        foreach (var block in field.Blocks)
        {
            if (time < block.Min || time >= block.Max)
                continue;
            var right = Math.Min(field.Wrap ? width : width - 1, block.X + BlockSize);
            var bottom = Math.Min(field.Height - 1, block.Y + BlockSize);
            for (var y = block.Y; y < bottom; y++)
                for (var x = block.X; x < right; x++)
                {
                    var a = y * width + x;
                    var b = x + 1 == width ? a + 1 - width : a + 1;
                    var c = b + width;
                    var d = a + width;
                    var count = 0;
                    if (Crosses(a, b)) cuts[count++] = 2 * a;
                    if (Crosses(b, c)) cuts[count++] = 2 * b + 1;
                    if (Crosses(d, c)) cuts[count++] = 2 * d;
                    if (Crosses(a, d)) cuts[count++] = 2 * a + 1;
                    if (count == 2)
                        Join(cuts[0], cuts[1]);
                    else if (count == 4)
                    {
                        var center = (times[a] + times[b] + times[c] + times[d]) / 4d;
                        var offset = (times[a] <= time) == (center <= time) ? 0 : 1;
                        Join(cuts[offset], cuts[offset + 1]);
                        Join(cuts[offset + 2], cuts[(offset + 3) % 4]);
                    }
                }
        }

        // Trace open coast-to-coast arcs first, then the remaining closed loops.
        foreach (var (edge, links) in _links)
            if (links.Second == -1)
                Follow(edge);
        foreach (var edge in _links.Keys)
            Follow(edge);

        bool Crosses(int i, int j) => times[i] != Dry && times[j] != Dry && (times[i] <= time) != (times[j] <= time);

        void Follow(int start)
        {
            var edge = start;
            var previous = -1;
            var lastX = (longitude + 180) / 360 * World;
            var first = default(Point);
            while (_links.Remove(edge, out var links))
            {
                var i = edge / 2;
                var vertical = (edge & 1) != 0;
                var j = vertical ? i + width : i % width == width - 1 ? i + 1 - width : i + 1;
                var fraction = (time - times[i]) / (times[j] - times[i]);
                var x = field.Left + (i % width + (vertical ? 0 : fraction)) * field.Step;
                var y = field.Top + (i / width + (vertical ? fraction : 0)) * field.Step;
                lastX = field.Wrap ? lastX + Math.IEEERemainder(x - lastX, World) : x;
                if (previous == -1)
                {
                    first = new Point(lastX, y);
                    path.MoveTo((float)lastX, (float)y);
                }
                else
                    path.LineTo((float)lastX, (float)y);
                (previous, edge) = (edge, links.First == previous ? links.Second : links.First);
            }
            // A loop winding around a pole ends one world away from its start.
            // Close it in the adjacent copy, never with a stroke across the map.
            if (edge == start)
                path.LineTo((float)(lastX + Math.IEEERemainder(first.X - lastX, World)), (float)first.Y);
        }
    }

    private void Join(int a, int b)
    {
        if (!_links.TryAdd(a, (b, -1)))
            _links[a] = (_links[a].First, b);
        if (!_links.TryAdd(b, (a, -1)))
            _links[b] = (_links[b].First, a);
    }

    internal (double X, double Y, double Zoom)? View(Size size)
    {
        if (_bounds is not { } bounds)
            return null;
        var extent = Math.Max(bounds.Width, bounds.Height * size.Width / size.Height);
        var zoom = Math.Clamp(0.78 * World / extent, 0.8, 80);
        return (bounds.Center.X / World, bounds.Center.Y / World, zoom);
    }

    internal void Draw(DrawingContext context, Size size, double centerX, double centerY, double pixels)
    {
        if (_bounds is not { } bounds)
            return;
        var scale = pixels / World;
        var width = (float)(2.4 / scale);
        var top = size.Height / 2 - centerY * pixels;
        var left = size.Width / 2 - centerX * pixels;
        var first = (int)Math.Ceiling((-left - bounds.Right * scale) / pixels);
        for (var x = left + first * pixels; x + bounds.Left * scale < size.Width; x += pixels)
        {
            using var transform = context.PushTransform(new Matrix(scale, 0, 0, scale, x, top));
            foreach (var field in _fields)
                if (field.Path is { IsEmpty: false } path)
                    context.Custom(new FrontDraw(bounds.Inflate(width), new SKPath(path), field.Shader(), width));
        }
    }

    // The compositor can still be drawing the previous frame after Prepare.
    // Each operation owns a lightweight copy of the immutable path and shader.
    private sealed class FrontDraw(Rect bounds, SKPath path, SKShader shader, float width) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

        public void Dispose()
        {
            path.Dispose();
            shader.Dispose();
        }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } skia)
                return;
            using var lease = skia.Lease();
            using var dashes = SKPathEffect.CreateDash([4 * width, 3 * width], 0);
            using var paint = new SKPaint
            {
                Shader = shader,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true,
                StrokeWidth = width,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round,
                PathEffect = dashes
            };
            lease.SkCanvas.DrawPath(path, paint);
        }
    }
}
