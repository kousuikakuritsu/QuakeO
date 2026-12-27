namespace QuakeO.Maps;

// Offline exercise grid in the same Mercator coordinates as the map. Only
// geometry is shared between events. No bathymetry is bundled with QuakeO.
internal sealed class VirtualOcean
{
    private const int Width = 800, Height = 800;
    private const double Cell = 6000;
    private const double West = 116 * VectorTileCache.HalfWorld / 180;
    private static readonly double North = Y(51);
    private readonly VectorTileCache _tiles;
    private readonly double[] _km = new double[Height];
    private readonly float[] _secondsPerKm = new float[Width * Height];
    private readonly List<(string Code, string Name, int[] Cells)> _zones = [];

    internal readonly record struct Route(string Code, string Name, double Seconds, double Km, double DetourKm);

    private static double X(double lon) => lon * VectorTileCache.HalfWorld / 180;
    private static double Y(double lat) => VectorTileCache.HalfWorld - MapCanvas.GetWorldPixelY(lat, VectorTileCache.WorldWidth);
    private static int Index(double x, double y) => (int)((North - y) / Cell) * Width + (int)((x - West) / Cell);

    internal VirtualOcean(VectorTileCache tiles, string path)
    {
        _tiles = tiles;
        var mask = tiles.LandMask(West, North, Cell, Width, Height);
        // Model a slower coastal shelf in the first few cells. The effective
        // depths here are exercise parameters, not surveyed water depths.
        var queue = new Queue<int>();
        var distance = new byte[mask.Length];
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0)
                queue.Enqueue(i);
            else
                distance[i] = 8;
        }
        ReadOnlySpan<int> adjacent = [-Width, -1, 1, Width];
        while (queue.TryDequeue(out var i))
        {
            if (distance[i] >= 7 || i < Width || i >= mask.Length - Width || i % Width is 0 or Width - 1)
                continue;
            foreach (var d in adjacent)
            {
                if (distance[i + d] <= distance[i] + 1)
                    continue;
                distance[i + d] = (byte)(distance[i] + 1);
                queue.Enqueue(i + d);
            }
        }
        for (var y = 0; y < Height; y++)
            _km[y] = Cell / 1000 / Math.Cosh((North - (y + 0.5) * Cell) / 6378137);
        for (var i = 0; i < mask.Length; i++)
        {
            if (distance[i] == 0 || i < Width || i >= mask.Length - Width || i % Width is 0 or Width - 1)
                continue;
            var depth = Math.Min(4000, 100 * distance[i] * distance[i]);
            _secondsPerKm[i] = (float)(1000 / Math.Sqrt(9.81 * depth));
        }

        var names = new Dictionary<string, string>();
        foreach (var (code, lines) in GeoJsonLoader.LoadTsunamiLines(path, names))
        {
            var cells = new HashSet<int>();
            foreach (var line in lines)
                foreach (var (lon, lat) in line)
                    if (WaterAt(X(lon), Y(lat)) is int cell)
                        cells.Add(cell);
            if (cells.Count > 0)
                _zones.Add((code, names[code], cells.ToArray()));
        }
    }

    // A point on the shoreline can round to a land cell.
    private int? WaterAt(double x, double y)
    {
        if (x < West + Cell || x >= West + (Width - 1) * Cell ||
            y > North - Cell || y <= North - (Height - 1) * Cell)
            return null;
        var center = Index(x, y);
        int? best = null;
        var nearest = double.PositiveInfinity;
        for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var i = center + dx + dy * Width;
                if (_secondsPerKm[i] == 0)
                    continue;
                var sx = (x - West) / Cell - (i % Width + 0.5);
                var sy = (North - y) / Cell - (i / Width + 0.5);
                var r = sx * sx + sy * sy;
                if (r < nearest)
                    (nearest, best) = (r, i);
            }
        return best;
    }

    internal List<Route> Routes(double lat, double lon, double maximumSeconds, CancellationToken token)
    {
        var x = X(lon);
        var y = Y(lat);
        if (WaterAt(x, y) is not int start || _tiles.ContainsLand(x, y))
            return [];
        var times = new float[_secondsPerKm.Length];
        var lengths = new float[times.Length];
        Array.Fill(times, float.PositiveInfinity);
        var queue = new PriorityQueue<int, float>();
        times[start] = 0;
        queue.Enqueue(start, 0);
        ReadOnlySpan<int> offsets = [-1, 1, -Width, Width, -Width - 1, -Width + 1, Width - 1, Width + 1];
        var count = 0;
        while (queue.TryDequeue(out var i, out var time))
        {
            if (time > times[i])
                continue;
            if ((count++ & 1023) == 0)
                token.ThrowIfCancellationRequested();
            var km = _km[i / Width];
            foreach (var offset in offsets)
            {
                var next = i + offset;
                if (_secondsPerKm[next] == 0 || times[next] <= time)
                    continue;
                var diagonal = Math.Abs(offset) is not (1 or Width);
                if (diagonal && (_secondsPerKm[i + Math.Sign(offset) * Width] == 0 ||
                                 _secondsPerKm[next - Math.Sign(offset) * Width] == 0))
                    continue;
                var step = (float)(diagonal ? km * Math.Sqrt(2) : km);
                var arrival = time + step * (_secondsPerKm[i] + _secondsPerKm[next]) / 2;
                if (arrival >= times[next] || arrival > maximumSeconds)
                    continue;
                times[next] = arrival;
                lengths[next] = lengths[i] + step;
                queue.Enqueue(next, arrival);
            }
        }
        var routes = new List<Route>();
        foreach (var (code, name, cells) in _zones)
        {
            var first = cells.MinBy(i => times[i]);
            if (!float.IsFinite(times[first]))
                continue;
            var dx = first % Width - start % Width;
            var dy = first / Width - start / Width;
            var direct = Math.Sqrt(dx * dx + dy * dy) * _km[(first / Width + start / Width) / 2];
            routes.Add(new Route(code, name, times[first], lengths[first], Math.Max(0, lengths[first] - 1.08 * direct)));
        }
        return routes;
    }
}
