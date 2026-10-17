using System.Runtime.CompilerServices;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// Short-lived, single-threaded image owner for the matching integer zoom / DPI 1 experiment.
/// Bounded retained pixel bytes, no eviction: not suitable for an unbounded production session.
/// </summary>
internal sealed class SkiaTileLayerImages : IDisposable
{
    internal const long ImagePixelBytes = 512L * 512 * 4;
    private readonly long _maxRetainedPixelBytes;
    private readonly SkiaTileRenderer _renderer;
    private readonly SKColorType _colorType;
    private readonly SkiaRenderSurfaceDiagnostics? _diagnostics;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private readonly Dictionary<Key, SKImage> _images = new(new KeyComparer());
    private bool _disposed;

    internal SkiaTileLayerImages(SkiaTileRenderer renderer, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null, long maxRetainedPixelBytes = 64L * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetainedPixelBytes);
        if (colorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888))
            throw new ArgumentOutOfRangeException(nameof(colorType));
        _renderer = renderer;
        _colorType = colorType;
        _diagnostics = diagnostics;
        _maxRetainedPixelBytes = maxRetainedPixelBytes;
    }

    internal int GeneratedImageCount { get; private set; }
    // Fixed-format image pixels only; excludes prepared references, native overhead and temporary surfaces.
    internal long RetainedPixelBytes { get; private set; }

    internal SKImage GetOrCreate(PreparedTileLease<SkiaPreparedTile> lease, TilePlacement placement, int documentLayerIndex)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(lease);
        using var pin = lease.AcquireDrawPin();
        return GetOrCreate(pin.Raw, placement, documentLayerIndex);
    }

    // Borrowed image: callers must not Dispose it or use it after this owner is disposed.
    // The prepared object remains caller-owned and must be alive throughout this call.
    internal SKImage GetOrCreate(SkiaPreparedTile prepared, TilePlacement placement, int documentLayerIndex)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(prepared);
        prepared.ThrowIfDisposed();
        var key = new Key(prepared, placement, documentLayerIndex);
        if (_images.TryGetValue(key, out var retained)) return retained;
        if (_maxRetainedPixelBytes - RetainedPixelBytes < ImagePixelBytes)
            throw new InvalidOperationException("The retained tile-layer pixel budget is exhausted.");
        var image = SkiaTileLayerRaster.Create(_renderer, prepared, placement, documentLayerIndex,
            placement.Tile.Z, 1, _colorType, _diagnostics);
        try
        {
            _images.Add(key, image);
        }
        catch
        {
            image.Dispose();
            throw;
        }
        GeneratedImageCount++;
        RetainedPixelBytes += ImagePixelBytes;
        return image;
    }

    public void Dispose()
    {
        VerifyThread();
        if (_disposed) return;
        _disposed = true;
        foreach (var image in _images.Values) image.Dispose();
        _images.Clear(); // Release managed prepared references; never Dispose the prepared objects.
        RetainedPixelBytes = 0;
    }

    private void VerifyThread()
    {
        if (Environment.CurrentManagedThreadId != _threadId)
            throw new InvalidOperationException("The tile-layer image owner is bound to its creation thread.");
    }

    private readonly record struct Key(SkiaPreparedTile Prepared, TilePlacement Placement, int Layer);

    private sealed class KeyComparer : IEqualityComparer<Key>
    {
        public bool Equals(Key x, Key y) => ReferenceEquals(x.Prepared, y.Prepared)
            && x.Placement == y.Placement && x.Layer == y.Layer;

        public int GetHashCode(Key key) => HashCode.Combine(
            RuntimeHelpers.GetHashCode(key.Prepared), key.Placement, key.Layer);
    }
}
