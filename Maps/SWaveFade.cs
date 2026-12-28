using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace QuakeO.Maps;

// Both edges always follow the projected geodesics. Only the interpolation
// between them can use a two-center gradient when projection distortion is small.
internal sealed class SWaveFade(int segments, bool split = false)
{
    private readonly SKPoint[] _outer = new SKPoint[segments];
    private readonly SKPoint[] _inner = new SKPoint[segments];
    private SKPoint[]? _strip;
    private SKColor[]? _colors;
    public int Segments => segments;

    public void SetPair(int index, Point outer, Point inner)
    {
        _outer[index] = new SKPoint((float)outer.X, (float)outer.Y);
        _inner[index] = new SKPoint((float)inner.X, (float)inner.Y);
    }

    public ICustomDrawOperation CreateDrawOperation(Rect bounds, Color color, double centerOpacity,
        double pixelsPerMeter, GradientCache cache)
    {
        // Keep the intensity layer legible beneath the solid leading stroke.
        var front = new SKColor(color.R, color.G, color.B, (byte)Math.Round(color.A * 0.48));
        var back = front.WithAlpha((byte)Math.Round(front.Alpha * centerOpacity));
        var (outer, radius) = Circle(_outer);
        var (inner, start) = Circle(_inner);
        var width = radius - start - Math.Abs(outer.Y - inner.Y);
        if (!split && start >= 0 && width > 0 && outer.X == inner.X &&
            Fits(_outer, outer, radius, width * 0.01f) && Fits(_inner, inner, start, width * 0.01f))
        {
            using var builder = new SKPathBuilder();
            builder.FillType = SKPathFillType.EvenOdd;
            builder.AddPoly(_outer, true);
            if (start > 0)
                builder.AddPoly(_inner, true);
            // Keep narrow bands and small on-screen footprints on the analytic path.
            var shader = width >= radius * 0.2f && radius * pixelsPerMeter >= 128
                ? cache.Get(inner, start, outer, radius, width, back, front)
                : null;
            shader ??= SKShader.CreateTwoPointConicalGradient(inner, start, outer, radius,
                [back, front], SKShaderTileMode.Clamp);
            if (shader is not null)
                return new GradientDraw(bounds, builder.Detach(), shader);
        }

        // Large or highly distorted fronts need per-vertex interpolation.
        var points = _strip ??= new SKPoint[(segments + 1) * 2];
        var colors = _colors ??= new SKColor[points.Length];
        for (var i = 0; i <= segments; i++)
        {
            // Repeat the last and next vertices at the cut. The connecting
            // triangles have zero area, so neither half paints over the map.
            if (split && i == segments / 2)
            {
                points[2 * i] = _inner[i - 1];
                points[2 * i + 1] = _outer[i];
                continue;
            }
            var j = i == segments ? 0 : i;
            if (split && i > segments / 2)
                j = i - 1;
            points[2 * i] = _outer[j];
            points[2 * i + 1] = _inner[j];
            colors[2 * i] = front;
            colors[2 * i + 1] = back;
        }
        var vertices = SKVertices.CreateCopy(SKVertexMode.TriangleStrip, points, colors);
        return new DrawOperation(bounds, vertices);
    }

    private static (SKPoint Center, float Radius) Circle(SKPoint[] ring)
    {
        var north = ring[0];
        var south = ring[ring.Length / 2];
        return (new SKPoint(north.X, (north.Y + south.Y) * 0.5f), (north.Y - south.Y) * 0.5f);
    }

    private static bool Fits(SKPoint[] points, SKPoint center, float radius, float tolerance)
    {
        var min = Math.Max(0, radius - tolerance);
        var max = radius + tolerance;
        foreach (var point in points)
        {
            var dx = point.X - center.X;
            var dy = point.Y - center.Y;
            var d2 = dx * dx + dy * dy;
            if (d2 < min * min || d2 > max * max)
                return false;
        }
        return true;
    }

    // UI-thread cache of normalized color ramps only. Geometry and camera
    // transforms always come from the current frame. Each submitted shader
    // holds its own native image reference until the compositor releases it.
    internal sealed class GradientCache : IDisposable
    {
        private const int Size = 192;
        private const float Half = Size / 2f;
        private readonly Entry[] _entries = new Entry[12];
        private int _next;
        private readonly record struct Entry(float Start, float Offset, SKColor Back, SKColor Front, SKImage? Image);

        internal SKShader? Get(SKPoint inner, float start, SKPoint outer, float radius, float width,
            SKColor back, SKColor front)
        {
            // The centers share their X coordinate. Bound reuse error to
            // 1/256 of the thinnest part of the band (under one alpha step).
            var ratio = start / radius;
            var offset = (inner.Y - outer.Y) / radius;
            var tolerance = width / radius / 256;
            var step = radius / Half;
            var transform = SKMatrix.CreateScaleTranslation(step, step, outer.X - radius, outer.Y - radius);
            foreach (ref readonly var entry in _entries.AsSpan())
            {
                if (entry.Image != null && entry.Front == front && entry.Back == back &&
                    Math.Abs(entry.Start - ratio) + Math.Abs(entry.Offset - offset) <= tolerance)
                    return Sample(entry.Image, transform);
            }

            using var ramp = SKShader.CreateTwoPointConicalGradient(
                new SKPoint(Half, Half + Half * offset), Half * ratio, new SKPoint(Half, Half), Half,
                [back, front], SKShaderTileMode.Clamp);
            if (ramp is null)
                return null;
            using var surface = SKSurface.Create(new SKImageInfo(Size, Size, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (surface is null)
                return null;
            using var paint = new SKPaint();
            paint.Shader = ramp;
            paint.BlendMode = SKBlendMode.Src;
            surface.Canvas.DrawPaint(paint);
            var image = surface.Snapshot();
            _entries[_next].Image?.Dispose();
            _entries[_next] = new Entry(ratio, offset, back, front, image);
            _next = (_next + 1) % _entries.Length;
            return Sample(image, transform);
        }

        private static SKShader Sample(SKImage image, SKMatrix transform) =>
            image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                new SKSamplingOptions(SKFilterMode.Linear), transform);

        public void Dispose()
        {
            foreach (var entry in _entries)
                entry.Image?.Dispose();
            Array.Clear(_entries);
        }
    }

    private sealed class GradientDraw(Rect bounds, SKPath path, SKShader shader) : ICustomDrawOperation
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
            // The inner edge is transparent and the antialiased front stroke
            // covers the outer edge. No extra coverage pass is needed here.
            using var paint = new SKPaint();
            paint.Shader = shader;
            lease.SkCanvas.DrawPath(path, paint);
        }
    }

    private sealed class DrawOperation(Rect bounds, SKVertices vertices) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() => vertices.Dispose();

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } skia)
                return;
            using var lease = skia.Lease();
            using var paint = new SKPaint();
            paint.Color = SKColors.White;
            lease.SkCanvas.DrawVertices(vertices, SKBlendMode.Modulate, paint);
        }
    }
}
