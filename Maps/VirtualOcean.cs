using System.Buffers;

namespace QuakeO.Maps;

// Offline exercise grid in the same Mercator coordinates as the map. Only
// geometry is shared between events. No bathymetry is bundled with QuakeO.
internal sealed class VirtualOcean
{
    private const int Width = 800, Height = 800;
    private const double Cell = 6000;
    private const double West = 116 * VectorTileCache.HalfWorld / 180;
    private static readonly double North = Y(51);
    private const double WorldCell = VectorTileCache.WorldWidth / Width;
    private static readonly float DeepSecondsPerKm = (float)(1000 / Math.Sqrt(9.81 * 4000));
    private readonly VectorTileCache _tiles;
    private readonly Grid _regional = new(West, North, Cell);
    private readonly Lazy<Grid> _world;
    private readonly List<(string Code, string Name, int[] Cells)> _zones = [];

    internal readonly record struct Route(string Code, string Name, double Seconds, double Km, double DetourKm,
        double WaterFraction);

    // Shared synthetic attenuation for coastal peaks and the exercise overlay.
    internal static double HeightAt(double amplitude, double km, double detourKm)
    {
        var near = Math.Min(km, 600);
        var far = km - near;
        return amplitude * Math.Pow(65 / (65 + near), 0.85) * Math.Sqrt((65 + near) / (65 + km))
            * Math.Exp(-near / 1100 - far / 24000 - detourKm / 105);
    }

    private static double X(double lon) => lon * VectorTileCache.HalfWorld / 180;
    private static double Y(double lat) => VectorTileCache.HalfWorld - MapCanvas.GetWorldPixelY(lat, VectorTileCache.WorldWidth);

    internal VirtualOcean(VectorTileCache tiles, string path)
    {
        _tiles = tiles;
        _world = new Lazy<Grid>(CreateWorld);
        _regional.SetCoasts(tiles.LandMask(West, North, Cell, Width, Height));

        var names = new Dictionary<string, string>();
        foreach (var (code, lines) in GeoJsonLoader.LoadTsunamiLines(path, names))
        {
            var cells = new HashSet<int>();
            foreach (var line in lines)
                foreach (var (lon, lat) in line)
                    if (_regional.WaterAt(X(lon), Y(lat)) is int cell)
                        cells.Add(cell);
            if (cells.Count > 0)
                _zones.Add((code, names[code], cells.ToArray()));
        }
    }

    // The coarse grid stops at the regional boundary. Only the original coastal
    // grid can carry waves through straits or around the Japanese islands.
    private Grid CreateWorld()
    {
        const double west = -VectorTileCache.HalfWorld, north = VectorTileCache.HalfWorld;
        var grid = new Grid(west, north, WorldCell, wrap: true);
        grid.SetCoasts(_tiles.LandMask(west, north, WorldCell, Width, Height));
        for (var i = Width; i < Width * (Height - 1); i++)
        {
            var x = west + (i % Width + 0.5) * WorldCell;
            var y = north - (i / Width + 0.5) * WorldCell;
            if (x > West + WorldCell && x < West + Width * Cell - WorldCell &&
                y < North - WorldCell && y > North - Height * Cell + WorldCell)
                grid.SecondsPerKm[i] = 0;
        }
        return grid;
    }

    private sealed class Grid(double west, double north, double cell, bool wrap = false)
    {
        internal readonly float[] SecondsPerKm = new float[Width * Height];
        internal readonly double[] Km = Enumerable.Range(0, Height)
            .Select(y => cell / 1000 / Math.Cosh((north - (y + 0.5) * cell) / 6378137)).ToArray();
        private readonly double[] _latitudes = Enumerable.Range(0, Height)
            .Select(y => Math.Atan(Math.Sinh((north - (y + 0.5) * cell) / 6378137)) * 180 / Math.PI).ToArray();

        internal (double Latitude, double Longitude) Coordinates(int i) =>
            (_latitudes[i / Width], (west + (i % Width + 0.5) * cell) * 180 / VectorTileCache.HalfWorld);

        // Approximate shelf depths only. Slow waves near land on both grids
        // so narrow straits do not transmit like unobstructed deep water.
        internal void SetCoasts(byte[] mask)
        {
            var limit = wrap ? 4 : 7;
            var queue = new Queue<int>();
            var distance = new byte[mask.Length];
            for (var i = 0; i < mask.Length; i++)
            {
                if (mask[i] != 0)
                    queue.Enqueue(i);
                else
                    distance[i] = byte.MaxValue;
            }

            ReadOnlySpan<int> adjacent = [-Width, -1, 1, Width];
            while (queue.TryDequeue(out var i))
            {
                if (distance[i] >= limit || i < Width || i >= mask.Length - Width ||
                    (!wrap && i % Width is 0 or Width - 1))
                    continue;
                foreach (var d in adjacent)
                {
                    var next = i + d;
                    if (d == -1 && i % Width == 0)
                        next += Width;
                    if (d == 1 && i % Width == Width - 1)
                        next -= Width;
                    if (distance[next] <= distance[i] + 1)
                        continue;
                    distance[next] = (byte)(distance[i] + 1);
                    queue.Enqueue(next);
                }
            }
            for (var i = Width; i < mask.Length - Width; i++)
            {
                if (distance[i] == 0 || (!wrap && i % Width is 0 or Width - 1))
                    continue;
                var depth = wrap ? 500 * distance[i] : 100 * distance[i] * distance[i];
                SecondsPerKm[i] = depth >= 4000 ? DeepSecondsPerKm : (float)(1000 / Math.Sqrt(9.81 * depth));
            }
        }

        // A point on the shoreline can round to a land cell.
        internal int? WaterAt(double x, double y, int radius = 1)
        {
            var col = (x - west) / cell;
            var row = (north - y) / cell;
            int? best = null;
            var nearest = double.PositiveInfinity;
            for (var sy = Math.Max(1, (int)row - radius); sy <= Math.Min(Height - 2, (int)row + radius); sy++)
                for (var sx = (int)col - radius; sx <= (int)col + radius; sx++)
                {
                    if (!wrap && (sx <= 0 || sx >= Width - 1))
                        continue;
                    var i = sy * Width + (sx + Width) % Width;
                    if (SecondsPerKm[i] == 0)
                        continue;
                    var dx = col - (sx + 0.5);
                    var dy = row - (sy + 0.5);
                    var r = dx * dx + dy * dy;
                    if (r < nearest)
                        (nearest, best) = (r, i);
                }
            return best;
        }
    }

    private sealed class Wave(Grid grid, bool trackEntry = false) : IDisposable
    {
        internal readonly float[] Times = ArrayPool<float>.Shared.Rent(Width * Height);
        internal readonly float[] Lengths = ArrayPool<float>.Shared.Rent(Width * Height);
        internal readonly int[]? Entries = trackEntry ? ArrayPool<int>.Shared.Rent(Width * Height) : null;
        private readonly PriorityQueue<int, float> _queue = new();

        public void Dispose()
        {
            ArrayPool<float>.Shared.Return(Times);
            ArrayPool<float>.Shared.Return(Lengths);
            if (Entries is not null)
                ArrayPool<int>.Shared.Return(Entries);
        }

        internal void Seed(int i, float seconds = 0, float km = 0)
        {
            if (_queue.Count == 0)
                Array.Fill(Times, float.PositiveInfinity, 0, Width * Height);
            Times[i] = seconds;
            Lengths[i] = km;
            if (Entries is not null)
                Entries[i] = i;
            _queue.Enqueue(i, seconds);
        }

        internal bool Spread(double maximumSeconds, CancellationToken token)
        {
            if (_queue.Count == 0)
                return false;
            var slowness = grid.SecondsPerKm;
            ReadOnlySpan<int> offsets = [-1, 1, -Width, Width, -Width - 1, -Width + 1, Width - 1, Width + 1];
            var count = 0;
            while (_queue.TryDequeue(out var i, out var time))
            {
                if (time > Times[i])
                    continue;
                if ((count++ & 1023) == 0)
                    token.ThrowIfCancellationRequested();
                var km = grid.Km[i / Width];
                var col = i % Width;
                foreach (var offset in offsets)
                {
                    var next = i + offset;
                    // Only the world grid has traversable cells on the date line.
                    if (col == 0 && (next + 1) % Width == 0)
                        next += Width;
                    else if (col == Width - 1 && next % Width == 0)
                        next -= Width;
                    if (slowness[next] == 0 || Times[next] <= time)
                        continue;
                    var diagonal = Math.Abs(offset) is not (1 or Width);
                    if (diagonal && (slowness[i + Math.Sign(offset) * Width] == 0 ||
                                     slowness[next - Math.Sign(offset) * Width] == 0))
                        continue;
                    var step = (float)(diagonal ? km * Math.Sqrt(2) : km);
                    var arrival = time + step * (slowness[i] + slowness[next]) / 2;
                    if (arrival >= Times[next] || arrival > maximumSeconds)
                        continue;
                    Times[next] = arrival;
                    Lengths[next] = Lengths[i] + step;
                    if (Entries is not null)
                        Entries[next] = Entries[i];
                    _queue.Enqueue(next, arrival);
                }
            }
            return true;
        }
    }

    private void SeedBoundary(Wave regional, Wave world)
    {
        void Transfer(int i)
        {
            if (_regional.SecondsPerKm[i] == 0)
                return;
            var x = West + (i % Width + 0.5) * Cell;
            var y = North - (i / Width + 0.5) * Cell;
            if (_world.Value.WaterAt(x, y, 0) is int entry && float.IsFinite(world.Times[entry]))
                regional.Seed(i, world.Times[entry], world.Lengths[entry]);
        }

        for (var col = 1; col < Width - 1; col++)
        {
            Transfer(Width + col);
            Transfer((Height - 2) * Width + col);
        }
        for (var row = 2; row < Height - 2; row++)
        {
            Transfer(row * Width + 1);
            Transfer(row * Width + Width - 2);
        }
    }

    internal List<Route> Routes(double lat, double lon, double maximumSeconds, CancellationToken token,
        double sourceRadiusKm = 0, VirtualTsunamiFront? front = null)
    {
        token.ThrowIfCancellationRequested();
        var x = X(lon);
        var y = Y(lat);
        var fraction = 1d;
        var radius = sourceRadiusKm * 1000 / Math.Cos(lat * Math.PI / 180);
        if (_tiles.ContainsLand(x, y))
        {
            // An island epicenter can have a mostly submarine rupture. Sample
            // its footprint separately, even if the island is below grid scale.
            if (radius <= 0)
                return [];
            const int samples = 48;
            var mask = _tiles.LandMask(x - radius, y + radius, 2 * radius / samples, samples, samples);
            fraction = mask.Count(b => b == 0) / (double)mask.Length;
            if (fraction < 0.55)
                return [];
        }

        var local = x >= West + Cell && x < West + (Width - 1) * Cell &&
                    y <= North - Cell && y > North - (Height - 1) * Cell;
        var grid = local ? _regional : _world.Value;
        var search = fraction == 1 ? 1 : (int)Math.Ceiling(radius / (local ? Cell : WorldCell));
        if (grid.WaterAt(x, y, search) is not int start)
            return [];

        var previewAmplitude = (front?.Amplitude ?? 0) * fraction;
        using var wave = new Wave(_regional, trackEntry: !local);
        if (local)
            wave.Seed(start);
        else
        {
            using var world = new Wave(grid);
            world.Seed(start);
            world.Spread(maximumSeconds, token);
            SeedBoundary(wave, world);
            front?.Capture(world.Times, Width, Height, -VectorTileCache.HalfWorld, VectorTileCache.HalfWorld,
                WorldCell, wrap: true, start, i => CellHeight(world, grid, i), token);
        }
        if (!wave.Spread(maximumSeconds, token))
            return [];
        front?.Capture(wave.Times, Width, Height, West, North, Cell, wrap: false, local ? start : null,
            i => CellHeight(wave, _regional, i), token);

        var routes = new List<Route>();
        foreach (var (code, name, cells) in _zones)
        {
            var first = cells.MinBy(i => wave.Times[i]);
            if (!float.IsFinite(wave.Times[first]))
                continue;
            routes.Add(new Route(code, name, wave.Times[first], wave.Lengths[first],
                DetourKm(wave, _regional, first), fraction));
        }
        return routes;

        double CellHeight(Wave data, Grid ocean, int i)
        {
            // HeightAt estimates a coastal peak. Scale down in deeper water
            // using the same synthetic shelf as the travel-time solver.
            var shoaling = Math.Sqrt(ocean.SecondsPerKm[i] / (1000 / Math.Sqrt(9.81 * 100)));
            return HeightAt(previewAmplitude, data.Lengths[i], DetourKm(data, ocean, i)) * shoaling;
        }

        double DetourKm(Wave data, Grid ocean, int i)
        {
            var (cellLat, cellLon) = ocean.Coordinates(i);
            var direct = MapCanvas.DistanceKm(lat, lon, cellLat, cellLon);
            var km = data.Lengths[i];
            // The 8-neighbour grid adds up to ~8% path length on open water.
            // Apply that tolerance separately near Japan: an ocean crossing
            // must not hide the extra distance around Honshu or Hokkaido.
            var detour = Math.Max(0, km - 1.08 * direct);
            if (data.Entries is { } entries)
            {
                var entry = entries[i];
                var (entryLat, entryLon) = ocean.Coordinates(entry);
                var localKm = MapCanvas.DistanceKm(entryLat, entryLon, cellLat, cellLon);
                detour = Math.Max(detour, km - data.Lengths[entry] - 1.08 * localKm);
                var shelfDelayKm = data.Times[entry] / DeepSecondsPerKm - data.Lengths[entry];
                detour += Math.Max(0, shelfDelayKm) * 0.4;
            }
            return detour;
        }
    }
}
