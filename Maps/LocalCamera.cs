using Avalonia;
using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Maps;

// Accumulated once per event forecast, never from the merged multi-alert overlay.
internal struct LandFocus
{
    private Vector _moment;
    private double _weight;

    public void Add(Vector meters, double area, int rank, double groundScale)
    {
        if (area <= 0)
            return;
        // Stronger, nearby land should outweigh distant weakly shaded regions.
        const double halfWeightMeters = 150_000;
        var delta = new Vector(Math.IEEERemainder(meters.X, VectorTileCache.WorldWidth), -meters.Y);
        var distance = delta * (groundScale / halfWeightMeters);
        var weight = area * rank * rank / (1 + distance.X * distance.X + distance.Y * distance.Y);
        _moment += delta * weight;
        _weight += weight;
    }

    public void Merge(LandFocus other)
    {
        _moment += other._moment;
        _weight += other._weight;
    }

    public readonly Vector Offset => _weight > 0 ? _moment / (_weight * VectorTileCache.WorldWidth) : default;
}

// Keep a fixed screen anchor for the projected midpoint as the waves zoom out.
internal readonly record struct LocalCamera(Point Midpoint, Vector Offset, double MaxScale)
{
    public static LocalCamera Fit(Earthquake quake, LocationSettings? site, Size viewport,
        double maxZoom, ReadOnlySpan<Rect> panels, Vector landOffset = default)
    {
        var origin = new Point((quake.Longitude + 180) / 360, MapCanvas.GetWorldPixelY(quake.Latitude, 1));
        var local = site is null ? default : new Vector(Math.IEEERemainder(site.Longitude - quake.Longitude, 360) / 360,
            MapCanvas.GetWorldPixelY(site.Latitude, 1) - origin.Y);
        // Frame the epicenter and a point just beyond the weighted land center.
        // This places the camera 60% of the way inland. Include the local marker
        // in the same safe rectangle when strong-alert framing is enabled.
        var land = landOffset * 1.2;
        var min = new Vector(Math.Min(0, Math.Min(local.X, land.X)), Math.Min(0, Math.Min(local.Y, land.Y)));
        var max = new Vector(Math.Max(0, Math.Max(local.X, land.X)), Math.Max(0, Math.Max(local.Y, land.Y)));
        var delta = max - min;
        var midpoint = origin + (min + max) / 2;
        var screen = new Rect(viewport);
        var bestScore = -1d;
        var best = new LocalCamera(midpoint, default, VectorTileCache.TileSize);

        void Consider(Rect area)
        {
            // Include the cross, surface-arrival bars and a little breathing room.
            const double padding = 40;
            var w = area.Width - 2 * padding;
            var h = area.Height - 2 * padding;
            if (w <= 0 || h <= 0)
                return;
            var scale = Math.Min(Math.Max(VectorTileCache.TileSize, maxZoom * viewport.Width),
                Math.Min(w / Math.Abs(delta.X), h / Math.Abs(delta.Y)));
            if (scale < VectorTileCache.TileSize)
                return;
            var dx = Math.Max(0, w - Math.Abs(delta.X) * scale) / 2;
            var dy = Math.Max(0, h - Math.Abs(delta.Y) * scale) / 2;
            var anchor = new Point(Math.Clamp(screen.Center.X, area.Center.X - dx, area.Center.X + dx),
                Math.Clamp(screen.Center.Y, area.Center.Y - dy, area.Center.Y + dy));
            Vector offset = anchor - screen.Center;
            var score = scale / (1 + offset.Length / Math.Max(viewport.Width, viewport.Height));
            if (score > bestScore)
            {
                bestScore = score;
                best = new LocalCamera(midpoint, offset, scale);
            }
        }

        // Every maximal free rectangle has its sides on panel or viewport edges.
        // For each horizontal span, sweep the panels from top to bottom once.
        Span<Rect> sorted = stackalloc Rect[panels.Length];
        for (var i = 0; i < panels.Length; i++)
            sorted[i] = panels[i].Intersect(screen);
        sorted.Sort(static (a, b) => a.Top.CompareTo(b.Top));
        for (var i = -1; i < sorted.Length; i++)
        {
            var left = i < 0 ? 0 : sorted[i].Right;
            for (var j = -1; j < sorted.Length; j++)
            {
                var right = j < 0 ? viewport.Width : sorted[j].Left;
                if (right <= left)
                    continue;
                var top = 0d;
                foreach (var panel in sorted)
                {
                    if (panel.Right <= left || panel.Left >= right)
                        continue;
                    if (panel.Top > top)
                        Consider(new Rect(left, top, right - left, panel.Top - top));
                    top = Math.Max(top, panel.Bottom);
                }
                if (top < viewport.Height)
                    Consider(new Rect(left, top, right - left, viewport.Height - top));
            }
        }

        if (bestScore < 0)
            Consider(screen);
        return best;
    }

    public (double Latitude, double Longitude, double Zoom) Target(double width, double waveZoom)
    {
        var scale = Math.Clamp(width * waveZoom, VectorTileCache.TileSize, MaxScale);
        var center = Midpoint - Offset / scale;
        var latitude = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * center.Y))) * 180 / Math.PI;
        return (latitude, center.X * 360 - 180, scale / width);
    }
}
