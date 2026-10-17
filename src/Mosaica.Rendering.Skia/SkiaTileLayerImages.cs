using System.Runtime.CompilerServices;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// Short-lived, single-threaded image owner for the matching integer zoom / DPI 1 experiment.
/// No eviction: not suitable for an unbounded production session.
/// </summary>
internal sealed class SkiaTileLayerImages : IDisposable
{
    private readonly SkiaTileRenderer _renderer;
    private readonly SKColorType _colorType;
    private readonly SkiaRenderSurfaceDiagnostics? _diagnostics;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private readonly Dictionary<Key, SKImage> _images = new(new KeyComparer());
    private bool _disposed;

    internal SkiaTileLayerImages(SkiaTileRenderer renderer, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (colorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888))
            throw new ArgumentOutOfRangeException(nameof(colorType));
        _renderer = renderer;
        _colorType = colorType;
        _diagnostics = diagnostics;
    }

    internal int GeneratedImageCount { get; private set; }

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
        return image;
    }

    public void Dispose()
    {
        VerifyThread();
        if (_disposed) return;
        _disposed = true;
        foreach (var image in _images.Values) image.Dispose();
        _images.Clear(); // Release managed prepared references; never Dispose the prepared objects.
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
