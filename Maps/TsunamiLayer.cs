using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using QuakeO.Models;

namespace QuakeO.Maps;

internal sealed class TsunamiLayer : IDisposable
{
    private const double World = 65536;
    private sealed record Coast(StreamGeometry Geometry, Rect[] Sections)
    {
        public Rect Bounds => Geometry.Bounds;
    }

    private readonly Dictionary<string, Coast> _coasts = [];
    public Dictionary<string, string> Names { get; } = [];
    private readonly Pen _halo = new(Brushes.Black, 1, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private readonly Dictionary<TsunamiLevel, Pen> _pens = Enum.GetValues<TsunamiLevel>()
        .ToDictionary(level => level, level => new Pen(BrushFor(level), 1,
            lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));
    private TsunamiArea[] _lastAreas = [];
    private (Coast Coast, TsunamiLevel Level)[] _active = [];
    private RenderTargetBitmap? _image;
    private Rect _coverage;
    private double _imageScale;
    private double _imageDpi;
    private readonly List<Rect> _strips = [];
    public Rect? ActiveBounds { get; private set; }

    public static SolidColorBrush BrushFor(TsunamiLevel level) => new(Color.Parse(level switch
    {
        TsunamiLevel.MajorWarning => "#DF55FF",
        TsunamiLevel.Warning => "#FF4949",
        TsunamiLevel.Advisory => "#FFDF33",
        _ => "#49D6FF"
    }));

    private readonly List<(string Code, IReadOnlyList<(double Longitude, double Latitude)> Line)> _lines = [];
    private (double Latitude, double Longitude, LocalSite? Site, string? Code)? _nearest;

    // Match against every coast, never just the ones currently under warning.
    internal string? NearestCode(double latitude, double longitude, LocalSite? site = null)
    {
        if (_nearest is { } last && last.Latitude == latitude && last.Longitude == longitude && last.Site == site)
            return last.Code;
        var scale = Math.Cos(latitude * Math.PI / 180);
        var best = double.PositiveInfinity;
        string? nearest = null;
        foreach (var (code, line) in _lines)
        {
            if (line.Count < 2)
                continue;
            var touches = site == null || site.MatchesCoast(line[0].Latitude, line[0].Longitude);
            for (var i = 1; i < line.Count; i++)
            {
                var a = line[i - 1];
                var b = line[i];
                var previousTouches = touches;
                touches = site == null || site.MatchesCoast(b.Latitude, b.Longitude);
                if (!previousTouches && !touches)
                    continue;
                var x = (a.Longitude - longitude) * scale;
                var y = a.Latitude - latitude;
                var dx = (b.Longitude - a.Longitude) * scale;
                var dy = b.Latitude - a.Latitude;
                var length2 = dx * dx + dy * dy;
                var t = length2 == 0 ? 0 : Math.Clamp(-(x * dx + y * dy) / length2, 0, 1);
                x += t * dx;
                y += t * dy;
                var d = x * x + y * y;
                if (d >= best)
                    continue;
                best = d;
                nearest = code;
            }
        }
        _nearest = (latitude, longitude, site, nearest);
        return nearest;
    }

    public TsunamiLayer(string path)
    {
        foreach (var (code, lines) in GeoJsonLoader.LoadTsunamiLines(path, Names))
        {
            var geometry = new StreamGeometry();
            var sections = new List<Rect>();
            using var writer = geometry.Open();
            foreach (var line in lines)
            {
                _lines.Add((code, line));
                var section = default(Rect);
                for (var i = 0; i < line.Count; i++)
                {
                    var (lon, lat) = line[i];
                    var point = new Point((lon + 180) / 360 * World, MapCanvas.GetWorldPixelY(lat, World));
                    if (i == 0)
                    {
                        writer.BeginFigure(point, false);
                        section = new Rect(point, point);
                    }
                    else
                    {
                        writer.LineTo(point);
                        section = new Rect(new Point(Math.Min(section.Left, point.X), Math.Min(section.Top, point.Y)),
                            new Point(Math.Max(section.Right, point.X), Math.Max(section.Bottom, point.Y)));
                        if (i % 12 == 0 || i == line.Count - 1)
                        {
                            sections.Add(section);
                            section = new Rect(point, point);
                        }
                    }
                }
                writer.EndFigure(false);
            }
            _coasts.Add(code, new Coast(geometry, sections.ToArray()));
        }
    }

    public int SetAreas(TsunamiArea[] areas) => SetAreas(areas, out _);

    internal int SetAreas(TsunamiArea[] areas, out bool changed)
    {
        changed = false;
        if (TsunamiOrder.SameLevels(_lastAreas, areas))
            return areas.Length - _active.Length;

        _lastAreas = (TsunamiArea[])areas.Clone();
        var active = areas.Where(a => _coasts.ContainsKey(a.Code)).OrderBy(a => a.Level)
            .Select(a => (_coasts[a.Code], a.Level)).ToArray();
        if (_active.AsSpan().SequenceEqual(active))
            return areas.Length - active.Length;

        changed = true;
        ClearImage();
        _active = active;
        ActiveBounds = null;
        foreach (var (coast, _) in _active)
            ActiveBounds = ActiveBounds?.Union(coast.Bounds) ?? coast.Bounds;
        return areas.Length - _active.Length;
    }

    internal static (double Latitude, double Longitude, double Zoom) GetFocus(Rect coast, Size viewport)
    {
        // Fit the projected coastline between the two upper information panels.
        var width = Math.Max(viewport.Width * 0.35, viewport.Width - 2 * 452);
        var height = viewport.Height * 0.78;
        var scale = Math.Min(width / Math.Max(1, coast.Width), height / Math.Max(1, coast.Height));
        var zoom = Math.Min(120, scale * World / viewport.Width);
        var longitude = coast.Center.X / World * 360 - 180;
        var latitude = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * coast.Center.Y / World))) * 180 / Math.PI;
        return (latitude, longitude, zoom);
    }

    public void Render(DrawingContext context, Size bounds, double centerX, double centerY, double worldPixels, double dpi)
    {
        if (ActiveBounds is not { } active)
            return;

        // Place the nearest copy of the Japanese archipelago, including across the date line.
        var wrap = Math.Round(centerX - (140 + 180) / 360d);
        var scale = worldPixels / World;
        var center = new Point((centerX - wrap) * World, centerY * World);
        var viewport = new Rect(center, center).CenterRect(new Rect(bounds / scale));
        var margin = 5 / scale;
        if (!active.Inflate(margin).Intersects(viewport))
            return;

        // Only a newly visible coastline needs more coverage. Moving over empty sea
        // within the archipelago's bounding rectangle must not rebuild the cache.
        var visible = VisibleCoasts(viewport, margin);
        if (visible is null)
            return;

        // Keep the two stroke passes together. Flashing changes only the opacity of the
        // result. Pan and zoom always project the cached world coordinates with this frame's camera.
        if (_image is null || _imageDpi != dpi || scale / _imageScale is < 0.92 or > 1.08 ||
            !_coverage.Contains(visible.Value))
        {
            var area = viewport.Inflate(new Thickness(viewport.Width * 0.2, viewport.Height * 0.2))
                .Intersect(active.Inflate(6 / scale));
            var density = Math.Min(dpi, Math.Sqrt(4_000_000 / (area.Width * area.Height)) / scale);
            var pixels = PixelSize.FromSize(area.Size, scale * density);
            ClearImage();
            _image = new RenderTargetBitmap(pixels, new Vector(96 * density, 96 * density));
            _coverage = new Rect(area.Position, _image.Size / scale);
            _imageScale = scale;
            _imageDpi = dpi;
            BuildStrips(pixels, scale * density);
            using var target = _image.CreateDrawingContext();
            DrawCoasts(target, scale);
        }

        using var filter = context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.LowQuality });
        var offset = (_coverage.Position - viewport.Position) * scale;
        var factor = scale * _coverage.Width / _image.PixelSize.Width;
        var screen = new Rect(bounds);
        foreach (var source in _strips)
        {
            var destination = new Rect(offset.X + source.X * factor, offset.Y + source.Y * factor,
                source.Width * factor, source.Height * factor);
            if (screen.Intersects(destination))
                context.DrawImage(_image, source, destination);
        }
    }

    private Rect? VisibleCoasts(Rect viewport, double margin)
    {
        Rect? visible = null;
        foreach (var (coast, _) in _active)
        {
            var area = coast.Bounds.Inflate(margin);
            if (area.Intersects(viewport))
            {
                var part = viewport.Intersect(area);
                visible = visible?.Union(part) ?? part;
            }
        }
        return visible;
    }

    // Skip transparent ocean between the islands. Merge adjacent blocks into
    // non-overlapping strips so each pixel participates in the fade only once.
    private void BuildStrips(PixelSize size, double pixelsPerUnit)
    {
        const int block = 64;
        var columns = (size.Width + block - 1) / block;
        var rows = (size.Height + block - 1) / block;
        var occupied = new bool[rows, columns];
        foreach (var (coast, _) in _active)
        {
            foreach (var section in coast.Sections)
            {
                var bounds = section.Inflate(5 / _imageScale);
                var left = Math.Max(0, (int)Math.Floor((bounds.Left - _coverage.Left) * pixelsPerUnit / block));
                var top = Math.Max(0, (int)Math.Floor((bounds.Top - _coverage.Top) * pixelsPerUnit / block));
                var right = Math.Min(columns, (int)Math.Ceiling((bounds.Right - _coverage.Left) * pixelsPerUnit / block));
                var bottom = Math.Min(rows, (int)Math.Ceiling((bounds.Bottom - _coverage.Top) * pixelsPerUnit / block));
                for (var y = top; y < bottom; y++)
                    for (var x = left; x < right; x++)
                        occupied[y, x] = true;
            }
        }
        _strips.Clear();
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < columns; x++)
            {
                if (!occupied[y, x])
                    continue;
                var left = x * block;
                while (x + 1 < columns && occupied[y, x + 1])
                    x++;
                _strips.Add(new Rect(left, y * block, Math.Min(size.Width, (x + 1) * block) - left,
                    Math.Min(block, size.Height - y * block)));
            }
        }
    }

    private void DrawCoasts(DrawingContext context, double scale)
    {
        var clip = _coverage.Inflate(4 / scale);
        using var transform = context.PushTransform(new Matrix(scale, 0, 0, scale,
            -_coverage.X * scale, -_coverage.Y * scale));
        _halo.Thickness = 7 / scale;
        foreach (var (coast, _) in _active)
            if (coast.Bounds.Intersects(clip))
                context.DrawGeometry(null, _halo, coast.Geometry);
        foreach (var (coast, level) in _active)
        {
            if (!coast.Bounds.Intersects(clip))
                continue;
            var pen = _pens[level];
            pen.Thickness = (level == TsunamiLevel.Forecast ? 3 : 4.5) / scale;
            context.DrawGeometry(null, pen, coast.Geometry);
        }
    }

    private void ClearImage()
    {
        _image?.Dispose();
        _image = null;
    }

    public void Dispose() => ClearImage();
}
