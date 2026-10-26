using System.Runtime.CompilerServices;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// Short-lived, single-threaded image owner for the matching integer zoom / DPI 1 experiment.
/// Bounded retained pixel bytes with explicit working-set retirement, not automatic eviction.
/// Not suitable for an unbounded production session.
/// </summary>
internal sealed class SkiaTileLayerImages : IDisposable
{
    internal const long ImagePixelBytes = 512L * 512 * 4;
    private readonly long _maxRetainedPixelBytes;
    private readonly SkiaTileRenderer _renderer;
    private readonly SKColorType _colorType;
    private readonly SkiaRenderSurfaceDiagnostics? _diagnostics;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private readonly object? _serializationGate;
    private readonly Dictionary<Key, SharedTileImage> _images = new(new KeyComparer());
    private HashSet<Key>? _boundedSelection;
    // Newest prepared working set first; canonical order breaks ties. No clock/counter wrap.
    private List<Key> _recency = [];
    private bool _disposed;

    internal SkiaTileLayerImages(SkiaTileRenderer renderer, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null, long maxRetainedPixelBytes = 64L * 1024 * 1024)
        : this(renderer, colorType, diagnostics, maxRetainedPixelBytes, null) { }

    // The caller must hold this same gate throughout drawing borrowed images, retirement and disposal.
    // CPU raster use only; this does not authorize GPU context migration between threads.
    internal static SkiaTileLayerImages CreateForSerializedAccess(SkiaTileRenderer renderer,
        SKColorType colorType, object gate, long maxRetainedPixelBytes)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return new(renderer, colorType, null, maxRetainedPixelBytes, gate);
    }

    private SkiaTileLayerImages(SkiaTileRenderer renderer, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics, long maxRetainedPixelBytes, object? serializationGate)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetainedPixelBytes);
        if (colorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888))
            throw new ArgumentOutOfRangeException(nameof(colorType));
        _renderer = renderer;
        _colorType = colorType;
        _diagnostics = diagnostics;
        _maxRetainedPixelBytes = maxRetainedPixelBytes;
        _serializationGate = serializationGate;
    }

    internal int GeneratedImageCount { get; private set; }
    internal int TemporaryImageCount { get; private set; }

    // Independently owned by the caller, never registered in the retained dictionary.
    internal SKImage CreateTemporary(PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement, int documentLayerIndex)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var image = SkiaTileLayerRaster.Create(_renderer, lease, placement, documentLayerIndex,
            placement.Tile.Z, 1, _colorType, _diagnostics);
        TemporaryImageCount++;
        return image;
    }
    // Fixed-format image pixels only; excludes prepared references, native overhead and temporary surfaces.
    internal long RetainedPixelBytes { get; private set; }

    // Borrowed until this image is explicitly retired or the owner is disposed; never Dispose it.
    internal SKImage GetOrCreate(PreparedTileLease<SkiaPreparedTile> lease, TilePlacement placement, int documentLayerIndex)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(lease);
        using var pin = lease.AcquireDrawPin();
        return GetOrCreate(pin.Raw, placement, documentLayerIndex);
    }

    // Borrowed image: valid only until explicit retirement of this image or owner disposal.
    // Callers must not Dispose it.
    // The prepared object remains caller-owned and must be alive throughout this call.
    internal SKImage GetOrCreate(SkiaPreparedTile prepared, TilePlacement placement, int documentLayerIndex)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(prepared);
        prepared.ThrowIfDisposed();
        var key = new Key(prepared, placement, documentLayerIndex);
        if (_images.TryGetValue(key, out var retained)) return retained.Image;
        if (_maxRetainedPixelBytes - RetainedPixelBytes < ImagePixelBytes)
            throw new InvalidOperationException("The retained tile-layer pixel budget is exhausted.");
        var image = SkiaTileLayerRaster.Create(_renderer, prepared, placement, documentLayerIndex,
            placement.Tile.Z, 1, _colorType, _diagnostics);
        try
        {
            _images.Add(key, new SharedTileImage(image));
        }
        catch
        {
            image.Dispose();
            throw;
        }
        GeneratedImageCount++;
        RetainedPixelBytes += ImagePixelBytes;
        if (!_recency.Contains(key, new KeyComparer())) _recency.Add(key);
        return image;
    }

    // Synchronous, creation-thread-only (or serialized-gate-held) operation, never during a draw. Retired borrowed images
    // immediately become invalid. Input validation completes before any existing image is changed.
    internal void RetainOnly(IReadOnlyList<SkiaTileLayerLeasePresentationItem> items)
    {
        SetWorkingSet(items, bounded: false, null);
    }

    // Cache gate/creation thread only. Never creates pixels or changes the working set.
    internal SkiaTileImageScene? TryAcquireScene(IReadOnlyList<SkiaTileLayerLeasePresentationItem> items,
        TileSceneBudget budget)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(budget);
        var keys = new List<Key>();
        var seen = new HashSet<Key>(new KeyComparer());
        var previousLayer = -1;
        foreach (var item in items)
        {
            if (item.DocumentLayerIndex < previousLayer) throw new ArgumentException("Items must be in document order.", nameof(items));
            previousLayer = item.DocumentLayerIndex;
            using var pin = item.Lease.AcquireDrawPin();
            var key = new Key(pin.Raw, item.Placement, item.DocumentLayerIndex);
            if (item.Placement.Tile != pin.Raw.Key.Tile) throw new ArgumentException("Placement must match prepared tile.", nameof(items));
            if (!SkiaTileLayerRaster.HasDrawWork(pin.Raw, item.Placement, item.DocumentLayerIndex)) continue;
            if (seen.Add(key)) keys.Add(key);
        }
        if (keys.Count == 0) return null;
        var reservation = budget.TryReserve(checked(keys.Count * ImagePixelBytes));
        if (reservation is null) return null;
        var acquired = new List<SkiaTileImageScene.Item>();
        try
        {
            foreach (var key in keys)
            {
                if (!_images.TryGetValue(key, out var cached)) return null;
                var reference = cached.Acquire();
                try { acquired.Add(new(reference, key.Placement, key.Layer)); }
                catch { reference.Dispose(); throw; }
            }
            var scene = new SkiaTileImageScene(acquired.ToArray(), reservation);
            acquired.Clear();
            reservation = null;
            return scene;
        }
        finally
        {
            foreach (var item in acquired) item.Reference.Dispose();
            reservation?.Dispose();
        }
    }

    // Selection is fixed before drawing. Validate every input before changing
    // either retained images or membership, including budget-excluded inputs.
    internal void PrepareBoundedWorkingSet(IReadOnlyList<SkiaTileLayerLeasePresentationItem> items,
        Action? checkCurrent = null, bool retainOffscreen = false)
        => SetWorkingSet(items, bounded: true, checkCurrent, retainOffscreen);

    private void SetWorkingSet(IReadOnlyList<SkiaTileLayerLeasePresentationItem> items,
        bool bounded, Action? checkCurrent, bool retainOffscreen = false)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(items);
        var required = new HashSet<Key>(new KeyComparer());
        var currentOrder = new List<Key>();
        var capacity = _maxRetainedPixelBytes / ImagePixelBytes;
        foreach (var item in items)
        {
            checkCurrent?.Invoke();
            ArgumentNullException.ThrowIfNull(item.Lease);
            using var pin = item.Lease.AcquireDrawPin();
            var prepared = pin.Raw;
            prepared.ThrowIfDisposed();
            if (item.Placement.Tile != prepared.Key.Tile)
                throw new ArgumentException("Placement must match the prepared tile.", nameof(items));
            if (!prepared.TypedDrawables.Any(d => d.Layer.DocumentLayerIndex == item.DocumentLayerIndex))
                throw new ArgumentException("The required layer must have a drawable.", nameof(items));
            if (!SkiaTileLayerRaster.HasDrawWork(prepared, item.Placement, item.DocumentLayerIndex)) continue;
            if (!bounded || required.Count < capacity)
            {
                var key = new Key(prepared, item.Placement, item.DocumentLayerIndex);
                if (required.Add(key)) currentOrder.Add(key);
            }
        }
        var retained = new HashSet<Key>(required, new KeyComparer());
        var nextRecency = new List<Key>(currentOrder);
        if (bounded && retainOffscreen)
            foreach (var key in _recency)
            {
                if (retained.Count >= capacity) break;
                if (_images.ContainsKey(key) && retained.Add(key)) nextRecency.Add(key);
            }
        checkCurrent?.Invoke();
        var retired = _images.Keys.Where(key => !retained.Contains(key)).ToArray();
        foreach (var key in retired)
        {
            _images[key].Dispose();
            _images.Remove(key);
            RetainedPixelBytes -= ImagePixelBytes;
        }
        _boundedSelection = bounded ? required : null;
        // Successful preparation counts as use even if the subsequent draw fails.
        _recency = bounded ? nextRecency : nextRecency.Where(_images.ContainsKey).ToList();
    }

    internal bool TryGetOrCreateSelected(PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement, int documentLayerIndex, out SKImage? image)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(lease);
        using var pin = lease.AcquireDrawPin();
        var prepared = pin.Raw;
        prepared.ThrowIfDisposed();
        if (placement.Tile != prepared.Key.Tile)
            throw new ArgumentException("Placement must match the prepared tile.", nameof(placement));
        if (!prepared.TypedDrawables.Any(d => d.Layer.DocumentLayerIndex == documentLayerIndex))
            throw new ArgumentException("The required layer must have a drawable.", nameof(documentLayerIndex));
        if (_boundedSelection is null)
            throw new InvalidOperationException("Prepare a bounded working set before drawing it.");
        image = null;
        if (!_boundedSelection.Contains(new Key(prepared, placement, documentLayerIndex))) return false;
        image = GetOrCreate(prepared, placement, documentLayerIndex);
        return true;
    }

    public void Dispose()
    {
        VerifyThread();
        if (_disposed) return;
        _disposed = true;
        foreach (var image in _images.Values) image.Dispose();
        _images.Clear(); // Release managed prepared references; never Dispose the prepared objects.
        _boundedSelection = null;
        _recency.Clear();
        RetainedPixelBytes = 0;
    }

    private void VerifyThread()
    {
        if (_serializationGate is not null)
        {
            if (!Monitor.IsEntered(_serializationGate))
                throw new InvalidOperationException("The tile-layer owner requires its serialization gate.");
            return;
        }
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
