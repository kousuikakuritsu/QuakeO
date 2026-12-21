using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace QuakeO.Maps;

// A single triangle strip between two projected geodesic circles. A screen-space
// radial brush would drift away from the S front at high latitudes and large radii.
internal sealed class SWaveFade(int segments)
{
    private readonly SKPoint[] _points = new SKPoint[(segments + 1) * 2];
    private readonly SKColor[] _colors = new SKColor[(segments + 1) * 2];
    public int Segments => segments;

    public void SetPair(int index, Point outer, Point inner)
    {
        _points[2 * index] = new SKPoint((float)outer.X, (float)outer.Y);
        _points[2 * index + 1] = new SKPoint((float)inner.X, (float)inner.Y);
    }

    public ICustomDrawOperation CreateDrawOperation(Rect bounds, Color color, double centerOpacity)
    {
        _points[^2] = _points[0];
        _points[^1] = _points[1];
        // Keep the intensity layer legible beneath the solid leading stroke.
        var front = new SKColor(color.R, color.G, color.B, (byte)Math.Round(color.A * 0.48));
        var back = front.WithAlpha((byte)Math.Round(front.Alpha * centerOpacity));
        for (var i = 0; i < _colors.Length; i += 2)
        {
            _colors[i] = front;
            _colors[i + 1] = back;
        }

        // The compositor can still be drawing while the UI builds the next frame.
        var vertices = SKVertices.CreateCopy(SKVertexMode.TriangleStrip, _points, _colors);
        return new DrawOperation(bounds, vertices);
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
            using var paint = new SKPaint { Color = SKColors.White };
            lease.SkCanvas.DrawVertices(vertices, SKBlendMode.Modulate, paint);
        }
    }
}
