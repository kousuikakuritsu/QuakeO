using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using QuakeO.Configuration;
using QuakeO.Models;
using SkiaSharp;

namespace QuakeO.Maps;

public sealed class VectorTileCache : IDisposable
{
    public const int TileSize = 256;
    public const double HalfWorld = 20037508.342789244;
    public const double WorldWidth = HalfWorld * 2;
    internal const int MaximumCachedBitmaps = 256;
    private const double MaximumMercatorLatitude = 85.0511287798066;

    private readonly string _cacheRoot;
    private readonly ProjectedFeature[] _features;
    private readonly SKColor _ocean;
    private readonly SKColor _land;
    private readonly SKColor _boundary;
    private readonly Action _tileReady;
    private readonly Action<string> _tileFailed;
    private readonly object _bitmapLock = new();
    private readonly Dictionary<TileKey, LinkedListNode<CachedBitmap>> _bitmaps = new();
    private readonly LinkedList<CachedBitmap> _leastRecentlyUsed = new();
    private readonly HashSet<TileKey> _pending = new();
    private readonly SemaphoreSlim _workers = new(2);
    private long _retryDiskWriteAt;
    private bool _disposed;

    public VectorTileCache(
        IReadOnlyList<MapFeature> features,
        string cacheDirectory,
        IReadOnlyList<string> sourceFiles,
        Avalonia.Media.Color ocean,
        Avalonia.Media.Color land,
        Avalonia.Media.Color boundary,
        Action tileReady,
        Action<string> tileFailed)
    {
        _ocean = ToSkColor(ocean);
        _land = ToSkColor(land);
        _boundary = ToSkColor(boundary);
        _tileReady = tileReady;
        _tileFailed = tileFailed;
        _features = features.Select(ProjectFeature).Where(feature => feature is not null).Cast<ProjectedFeature>().ToArray();
        _cacheRoot = Path.Combine(
            cacheDirectory,
            CreateCacheVersion(sourceFiles, ocean, land, boundary));
    }

    public Bitmap? GetTile(int zoom, int x, int y, bool cacheOnly = false)
    {
        var matrixSize = 1 << zoom;
        if (y < 0 || y >= matrixSize)
        {
            return null;
        }

        var key = new TileKey(zoom, Modulo(x, matrixSize), y);
        lock (_bitmapLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_bitmaps.TryGetValue(key, out var cached))
            {
                _leastRecentlyUsed.Remove(cached);
                _leastRecentlyUsed.AddLast(cached);
                return cached.Value.Bitmap;
            }

            if (!cacheOnly && _pending.Add(key))
            {
                _ = LoadTileAsync(key);
            }
        }

        return null;
    }

    public void Dispose()
    {
        lock (_bitmapLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var cached in _leastRecentlyUsed)
            {
                cached.Bitmap.Dispose();
            }

            _leastRecentlyUsed.Clear();
            _bitmaps.Clear();
        }
    }

    private async Task LoadTileAsync(TileKey key)
    {
        await _workers.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_bitmapLock)
            {
                if (_disposed)
                {
                    return;
                }
            }

            var bitmap = await Task.Run(() => LoadOrGenerateTile(key)).ConfigureAwait(false);
            // Evict only on the UI thread, never between GetTile and DrawImage.
            Dispatcher.UIThread.Post(() =>
            {
                lock (_bitmapLock)
                {
                    _pending.Remove(key);
                    if (_disposed)
                    {
                        bitmap.Dispose();
                        return;
                    }

                    AddBitmap(key, bitmap);
                }
                _tileReady();
            });
        }
        catch (Exception exception)
        {
            lock (_bitmapLock)
            {
                _pending.Remove(key);
                if (_disposed)
                {
                    return;
                }
            }
            _tileFailed(exception.Message);
        }
        finally
        {
            _workers.Release();
        }
    }

    private Bitmap LoadOrGenerateTile(TileKey key)
    {
        var path = GetTilePath(key);
        if (File.Exists(path))
        {
            try
            {
                return new Bitmap(path);
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
            {
                // Replace unreadable tiles using the atomic write in GenerateTile.
            }
        }

        return GenerateTile(key);
    }

    private Bitmap GenerateTile(TileKey key)
    {
        var matrixSize = 1 << key.Zoom;
        var tileWorldSize = WorldWidth / matrixSize;
        var tileMinX = -HalfWorld + key.X * tileWorldSize;
        var tileMaxX = tileMinX + tileWorldSize;
        var tileMaxY = HalfWorld - key.Y * tileWorldSize;
        var tileMinY = tileMaxY - tileWorldSize;
        var canvasBounds = new SKRect(0, 0, TileSize, TileSize);

        using var bitmap = new SKBitmap(
            TileSize,
            TileSize,
            SKColorType.Rgba8888,
            _ocean.Alpha == byte.MaxValue ? SKAlphaType.Opaque : SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        using var fill = new SKPaint
        {
            Color = _land,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };
        using var stroke = new SKPaint
        {
            Color = _boundary,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 0.8f,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };

        canvas.Clear(_ocean.Alpha == byte.MaxValue ? _ocean : SKColors.Transparent);
        canvas.Save();
        canvas.ClipRect(canvasBounds);

        foreach (var feature in _features)
        {
            if (feature.MaxY < tileMinY || feature.MinY > tileMaxY)
            {
                continue;
            }

            var firstWorld = (int)Math.Ceiling((tileMinX - feature.MaxX) / WorldWidth);
            var lastWorld = (int)Math.Floor((tileMaxX - feature.MinX) / WorldWidth);
            for (var world = firstWorld; world <= lastWorld; world++)
            {
                var offsetX = world * WorldWidth;
                if (!feature.Intersects(tileMinX - offsetX, tileMinY, tileMaxX - offsetX, tileMaxY))
                {
                    continue;
                }

                using var path = CreateTilePath(feature, offsetX, tileMinX, tileMaxY, tileWorldSize);
                if (feature.IsArea)
                {
                    canvas.DrawPath(path, fill);
                }

                canvas.DrawPath(path, stroke);
            }
        }

        canvas.Restore();
        canvas.Flush();

        // Disk persistence is optional. Repeatedly failing the same visible
        // tile would keep both the current and prefetched snapshots incomplete.
        if (Environment.TickCount64 >= Volatile.Read(ref _retryDiskWriteAt))
        {
            try
            {
                SaveTile(key, bitmap);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref _retryDiskWriteAt, Environment.TickCount64 + 60_000);
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Avalonia copies the pixels, so the generated tile needs no PNG
        // read/decode before the compositor can use it.
        return new Bitmap(PixelFormat.Rgba8888,
            _ocean.Alpha == byte.MaxValue ? AlphaFormat.Opaque : AlphaFormat.Premul,
            bitmap.GetPixels(), new PixelSize(TileSize, TileSize), new Vector(96, 96), bitmap.RowBytes);
    }

    private void SaveTile(TileKey key, SKBitmap bitmap)
    {
        var pathName = GetTilePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(pathName)!);
        var temporaryPath = $"{pathName}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidDataException(string.Format(Strings.TileEncoding, key));
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoded.SaveTo(stream);
            }

            File.Move(temporaryPath, pathName, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    // Reuse the immutable base-map polygons, including islands and holes.
    // No UI bitmaps, borders, labels or tile cache lookups enter the sea mask.
    internal byte[] LandMask(double west, double north, double cell, int width, int height)
    {
        using var land = new SKBitmap(width, height, SKColorType.Alpha8, SKAlphaType.Premul);
        using var canvas = new SKCanvas(land);
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { Color = SKColors.White };
        foreach (var feature in _features)
        {
            if (!feature.IsArea || !feature.Intersects(west, north - cell * height, west + cell * width, north))
                continue;
            using var path = CreateTilePath(feature, 0, west, north, cell * TileSize);
            canvas.DrawPath(path, paint);
        }
        return land.Bytes;
    }

    internal bool ContainsLand(double x, double y)
    {
        foreach (var feature in _features)
        {
            if (!feature.IsArea || !feature.Intersects(x, y, x, y))
                continue;
            using var path = CreateTilePath(feature, 0, x, y, TileSize * 1000);
            if (path.Contains(0, 0))
                return true;
        }
        return false;
    }

    private static SKPath CreateTilePath(
        ProjectedFeature feature,
        double worldOffsetX,
        double tileMinX,
        double tileMaxY,
        double tileWorldSize)
    {
        using var builder = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        foreach (var ring in feature.Rings)
        {
            if (ring.X.Length < (feature.IsArea ? 3 : 2))
            {
                continue;
            }

            builder.MoveTo(
                (float)((ring.X[0] + worldOffsetX - tileMinX) / tileWorldSize * TileSize),
                (float)((tileMaxY - ring.Y[0]) / tileWorldSize * TileSize));

            for (var index = 1; index < ring.X.Length; index++)
            {
                builder.LineTo(
                    (float)((ring.X[index] + worldOffsetX - tileMinX) / tileWorldSize * TileSize),
                    (float)((tileMaxY - ring.Y[index]) / tileWorldSize * TileSize));
            }

            if (feature.IsArea)
            {
                builder.Close();
            }
        }

        return builder.Detach();
    }

    private static ProjectedFeature? ProjectFeature(MapFeature feature)
    {
        var rings = new List<ProjectedRing>();
        foreach (var ring in feature.Rings)
        {
            if (ring.Count < (feature.IsArea ? 3 : 2))
            {
                continue;
            }

            var xCoordinates = new double[ring.Count];
            var yCoordinates = new double[ring.Count];
            var previousX = double.NaN;
            for (var index = 0; index < ring.Count; index++)
            {
                var latitude = Math.Clamp(ring[index].Latitude, -MaximumMercatorLatitude, MaximumMercatorLatitude);
                var x = ring[index].Longitude * Math.PI / 180 * 6378137;
                if (double.IsFinite(previousX))
                {
                    while (x - previousX > HalfWorld)
                    {
                        x -= WorldWidth;
                    }

                    while (x - previousX < -HalfWorld)
                    {
                        x += WorldWidth;
                    }
                }

                xCoordinates[index] = x;
                yCoordinates[index] = 6378137 * Math.Log(Math.Tan(Math.PI / 4 + latitude * Math.PI / 360));
                previousX = x;
            }

            rings.Add(new ProjectedRing(xCoordinates, yCoordinates));
        }

        if (rings.Count == 0)
        {
            return null;
        }

        if (feature.IsArea && rings.Count > 1)
        {
            var outerCenterX = (rings[0].MinX + rings[0].MaxX) / 2;
            for (var index = 1; index < rings.Count; index++)
            {
                var ringCenterX = (rings[index].MinX + rings[index].MaxX) / 2;
                var shift = Math.Round((outerCenterX - ringCenterX) / WorldWidth) * WorldWidth;
                rings[index].ShiftX(shift);
            }
        }

        return new ProjectedFeature(rings.ToArray(), feature.IsArea);
    }

    private void AddBitmap(TileKey key, Bitmap bitmap)
    {
        var node = _leastRecentlyUsed.AddLast(new CachedBitmap(key, bitmap));
        _bitmaps.Add(key, node);

        while (_bitmaps.Count > MaximumCachedBitmaps)
        {
            var oldest = _leastRecentlyUsed.First!;
            _leastRecentlyUsed.RemoveFirst();
            _bitmaps.Remove(oldest.Value.Key);
            oldest.Value.Bitmap.Dispose();
        }
    }

    private string GetTilePath(TileKey key)
        => Path.Combine(_cacheRoot, key.Zoom.ToString(), key.X.ToString(), $"{key.Y}.png");

    private static string CreateCacheVersion(
        IReadOnlyList<string> sourceFiles,
        Avalonia.Media.Color ocean,
        Avalonia.Media.Color land,
        Avalonia.Media.Color boundary)
    {
        var sourceSignature = string.Join("|", sourceFiles.Select(path =>
        {
            var info = new FileInfo(path);
            return $"{info.FullName}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }));
        var styleSignature =
            $"{ocean.A:X2}{ocean.R:X2}{ocean.G:X2}{ocean.B:X2}:" +
            $"{land.A:X2}{land.R:X2}{land.G:X2}{land.B:X2}:" +
            $"{boundary.A:X2}{boundary.R:X2}{boundary.G:X2}{boundary.B:X2}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{sourceSignature}|{styleSignature}|tile-v4"));
        return Convert.ToHexString(bytes.AsSpan(0, 12));
    }

    private static SKColor ToSkColor(Avalonia.Media.Color color)
        => new(color.R, color.G, color.B, color.A);

    private static int Modulo(int value, int modulus)
        => (value % modulus + modulus) % modulus;

    private readonly record struct TileKey(int Zoom, int X, int Y);
    private sealed record CachedBitmap(TileKey Key, Bitmap Bitmap);

    private sealed class ProjectedFeature
    {
        public ProjectedFeature(ProjectedRing[] rings, bool isArea)
        {
            Rings = rings;
            IsArea = isArea;
            MinX = rings.Min(ring => ring.MinX);
            MaxX = rings.Max(ring => ring.MaxX);
            MinY = rings.Min(ring => ring.MinY);
            MaxY = rings.Max(ring => ring.MaxY);
        }

        public ProjectedRing[] Rings { get; }
        public bool IsArea { get; }
        public double MinX { get; }
        public double MaxX { get; }
        public double MinY { get; }
        public double MaxY { get; }

        public bool Intersects(double minX, double minY, double maxX, double maxY)
            => MaxX >= minX && MinX <= maxX && MaxY >= minY && MinY <= maxY;
    }

    private sealed class ProjectedRing
    {
        public ProjectedRing(double[] x, double[] y)
        {
            X = x;
            Y = y;
            MinX = x.Min();
            MaxX = x.Max();
            MinY = y.Min();
            MaxY = y.Max();
        }

        public double[] X { get; }
        public double[] Y { get; }
        public double MinX { get; private set; }
        public double MaxX { get; private set; }
        public double MinY { get; }
        public double MaxY { get; }

        public void ShiftX(double offset)
        {
            for (var index = 0; index < X.Length; index++)
            {
                X[index] += offset;
            }

            MinX += offset;
            MaxX += offset;
        }
    }
}
