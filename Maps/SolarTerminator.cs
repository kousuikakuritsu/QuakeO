using Avalonia;
using Avalonia.Media;
using QuakeO.Configuration;

namespace QuakeO.Maps;

// Unit Web Mercator coordinates, with local solar noon at the left and right edges.
internal sealed class SolarTerminator
{
    private static readonly DateTimeOffset Epoch = new(2000, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly SolidColorBrush _night = new(Colors.Black);
    private readonly Pen _pen = new();
    private double _width;
    private StreamGeometry? _shade;
    private StreamGeometry? _line;
    private DateTimeOffset _shapeTime;
    private DateTimeOffset _drawTime;
    private (double SinDeclination, double EquationOfTimeDays) _sun;
    private double _refreshSeconds;
    private int _copies;

    internal SolarTerminator(AppSettings settings) => ApplySettings(settings);

    internal void ApplySettings(AppSettings settings)
    {
        _pen.Brush = new SolidColorBrush(settings.TerminatorColor);
        _width = settings.TerminatorColor.A == 0 ? 0 : settings.TerminatorWidth;
        _night.Opacity = settings.NightOverlayOpacity;
    }

    private bool Visible => _width > 0 || _night.Opacity > 0;

    // Only wake an idle map after roughly one pixel of motion, at least every 30 seconds.
    internal bool NeedsRedraw(DateTimeOffset now) =>
        Visible && Math.Abs((now - _drawTime).TotalSeconds) >= _refreshSeconds;

    internal void Draw(DrawingContext context, Size size, DateTimeOffset now,
        double centerX, double centerY, double world)
    {
        if (!Visible)
            return;

        if (_refreshSeconds == 0 || Math.Abs((now - _shapeTime).TotalSeconds) >= 30)
        {
            _sun = SolarPosition(now);
            _shapeTime = now;
            _copies = 0;
        }
        _drawTime = now;
        _refreshSeconds = Math.Clamp(86400 / world, 1, 30);

        var noonX = 1 - now.UtcDateTime.TimeOfDay.TotalDays - _sun.EquationOfTimeDays;
        var top = size.Height / 2 - centerY * world;
        using var clip = context.PushClip(new Rect(0, top, size.Width, world));

        // Mercator stretches distances, so the projected half-diagonal bounds
        // the change in solar altitude across the view. Allow for the stroke.
        var radius = Math.PI * (Math.Sqrt(size.Width * size.Width + size.Height * size.Height) + _width + 2) / world;
        if (radius < 1)
        {
            var y = (0.5 - centerY) * Math.Tau;
            var decl = _sun.SinDeclination;
            var altitudeSin = decl * Math.Tanh(y) + Math.Sqrt(1 - decl * decl) *
                Math.Cos((centerX - noonX) * Math.Tau) / Math.Cosh(y);
            if (Math.Abs(altitudeSin) > radius)
            {
                if (altitudeSin < 0 && _night.Opacity > 0)
                    context.DrawRectangle(_night, null, new Rect(size));
                return;
            }
        }

        // Wrap with the map tiles, including views wider than one world.
        var copies = 1 + (int)Math.Ceiling(size.Width / world);
        if (copies > _copies)
        {
            _copies = copies;
            BuildGeometry(_sun.SinDeclination);
        }
        var left = centerX - size.Width / (2 * world);
        var x = noonX + Math.Floor(left - noonX);
        using var transform = context.PushTransform(new Matrix(world, 0, 0, world, (x - left) * world, top));
        if (_night.Opacity > 0)
            context.DrawGeometry(_night, null, _shade!);
        if (_width > 0)
        {
            _pen.Thickness = _width / world;
            context.DrawGeometry(null, _pen, _line!);
        }
    }

    // US Naval Observatory, https://aa.usno.navy.mil/faq/sun_approx
    internal static (double SinDeclination, double EquationOfTimeDays) SolarPosition(DateTimeOffset now)
    {
        const double radians = Math.PI / 180;
        var days = (now - Epoch).TotalDays;
        var anomaly = (357.529 + 0.98560028 * days) * radians;
        var mean = (280.459 + 0.98564736 * days) * radians;
        var longitude = mean + (1.915 * Math.Sin(anomaly) + 0.020 * Math.Sin(2 * anomaly)) * radians;
        var (sin, cos) = Math.SinCos(longitude);
        var obliquity = (23.439 - 0.00000036 * days) * radians;
        var rightAscension = Math.Atan2(Math.Cos(obliquity) * sin, cos);
        return (Math.Sin(obliquity) * sin, Math.IEEERemainder(mean - rightAscension, Math.Tau) / Math.Tau);
    }

    private void BuildGeometry(double sinDeclination)
    {
        // Parameterize the great circle perpendicular to the Sun instead of dividing
        // by tan(declination), which becomes singular at the equinoxes.
        const int segments = 1440;
        var cosDeclination = Math.Sqrt(1 - sinDeclination * sinDeclination);
        var southIsDark = sinDeclination >= 0;
        var nightEdge = southIsDark ? 1 : 0;
        var limit = Math.Tanh(Math.PI + 0.1); // Join polar arcs outside the map clip.
        Span<Point> arc = stackalloc Point[segments + 1];
        for (var i = 0; i <= segments / 2; i++)
        {
            var (sin, cos) = Math.SinCos((i - segments / 2) * (Math.Tau / segments));
            var x = i == 0 ? 0 : 0.5 + Math.Atan2(sin, Math.Abs(sinDeclination) * cos) / Math.Tau;
            var z = Math.Clamp(cosDeclination * cos, -limit, limit);
            var y = 0.5 - Math.Atanh(southIsDark ? z : -z) / Math.Tau;
            arc[i] = new Point(x, y);
            arc[segments - i] = new Point(1 - x, y);
        }

        // A single fill avoids antialiased seams where adjacent worlds meet.
        _line = new StreamGeometry();
        _shade = new StreamGeometry();
        using var line = _line.Open();
        using var shade = _shade.Open();
        line.BeginFigure(arc[0], false);
        shade.BeginFigure(new Point(0, nightEdge), true);
        shade.LineTo(arc[0]);
        for (var copy = 0; copy < _copies; copy++)
        {
            for (var i = 1; i <= segments; i++)
            {
                var point = new Point(copy + arc[i].X, arc[i].Y);
                line.LineTo(point);
                shade.LineTo(point);
            }
        }
        line.EndFigure(false);
        shade.LineTo(new Point(_copies, nightEdge));
        shade.EndFigure(true);
    }
}
