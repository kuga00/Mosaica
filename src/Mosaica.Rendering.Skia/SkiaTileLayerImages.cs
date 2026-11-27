using System.Runtime.CompilerServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal readonly record struct SkiaTileGroupLeaseItem(
    PreparedTileLease<SkiaPreparedTile> Lease, TilePlacement Placement, int FirstLayer, int LastLayer);

/// <summary>
/// Serialized image owner for matching integer zoom and explicit raster DPI.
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
    private double _deviceScale = 1;
    private double? _cameraZoom;

    internal void SetRasterViewport(double zoom, double deviceScale)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!double.IsFinite(zoom) || zoom < 0 || zoom > 30
            || !double.IsFinite(deviceScale) || deviceScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(zoom));
        _cameraZoom = zoom;
        _deviceScale = deviceScale;
    }

    // Selection and the complete draw are serialized by the caller's existing gate.
    internal void SetRasterScale(double deviceScale)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = new TileRasterLayout(0, 0, deviceScale);
        _cameraZoom = null;
        _deviceScale = deviceScale;
    }

    private Key MakeKey(SkiaPreparedTile prepared, TilePlacement placement, int layer, int? last = null)
        => new(prepared, placement, layer, last ?? layer, new TileRasterLayout(
            _cameraZoom ?? placement.Tile.Z, placement.Tile.Z, _deviceScale));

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
            _cameraZoom ?? placement.Tile.Z, _deviceScale, _colorType, _diagnostics);
        TemporaryImageCount++;
        return image;
    }
    // Actual allocated image pixels only; excludes native overhead and temporary surfaces.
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
        var key = MakeKey(prepared, placement, documentLayerIndex);
        return GetOrCreateCore(key);
    }

    // Borrowed cache image. A singleton range shares the existing single-layer key.
    internal SKImage GetOrCreateGroup(PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement, int firstLayer, int lastLayer)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (key, layers, _) = ValidateGroup(lease, placement, firstLayer, lastLayer);
        return GetOrCreateCore(key, lease, layers);
    }

    // Independently owned; never registered or charged as retained cache pixels.
    internal SKImage CreateTemporaryGroup(PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement, int firstLayer, int lastLayer)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (key, layers, _) = ValidateGroup(lease, placement, firstLayer, lastLayer);
        var image = SkiaTileLayerRaster.CreateGroup(_renderer, lease, placement, layers,
            key.Layout.Zoom, key.Layout.DeviceScale, _colorType, _diagnostics);
        TemporaryImageCount++;
        return image;
    }

    internal bool TryGetOrCreateSelectedGroup(PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement, int firstLayer, int lastLayer, out SKImage? image)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (key, layers, _) = ValidateGroup(lease, placement, firstLayer, lastLayer);
        if (_boundedSelection is null)
            throw new InvalidOperationException("Prepare a bounded working set before drawing it.");
        image = null;
        if (!_boundedSelection.Contains(key)) return false;
        image = GetOrCreateCore(key, lease, layers);
        return true;
    }

    private SKImage GetOrCreateCore(Key key, PreparedTileLease<SkiaPreparedTile>? lease = null, int[]? layers = null)
    {
        if (_images.TryGetValue(key, out var retained)) return retained.Image;
        if (_maxRetainedPixelBytes - RetainedPixelBytes < key.Layout.PixelBytes)
            throw new InvalidOperationException("The retained tile-layer pixel budget is exhausted.");
        var image = lease is null
            ? SkiaTileLayerRaster.Create(_renderer, key.Prepared, key.Placement, key.Layer,
                key.Layout.Zoom, key.Layout.DeviceScale, _colorType, _diagnostics)
            : SkiaTileLayerRaster.CreateGroup(_renderer, lease, key.Placement, layers!,
                key.Layout.Zoom, key.Layout.DeviceScale, _colorType, _diagnostics);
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
        RetainedPixelBytes += key.Layout.PixelBytes;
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
        TileSceneBudget budget, IReadOnlyList<BackgroundPaint>? backgrounds = null)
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
            var key = MakeKey(pin.Raw, item.Placement, item.DocumentLayerIndex);
            if (item.Placement.Tile != pin.Raw.Key.Tile) throw new ArgumentException("Placement must match prepared tile.", nameof(items));
            if (!SkiaTileLayerRaster.HasDrawWork(pin.Raw, item.Placement, item.DocumentLayerIndex, key.Layout.Zoom)) continue;
            if (seen.Add(key)) keys.Add(key);
        }
        return AcquireScene(keys, budget, backgrounds);
    }

    internal bool GroupHasDrawWork(SkiaTileGroupLeaseItem item)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ValidateGroup(item.Lease, item.Placement, item.FirstLayer, item.LastLayer).Work;
    }

    internal SkiaTileImageScene? TryAcquireGroupScene(IReadOnlyList<SkiaTileGroupLeaseItem> items,
        TileSceneBudget budget, IReadOnlyList<BackgroundPaint>? backgrounds = null)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(budget);
        var keys = new List<Key>();
        var seen = new HashSet<Key>(new KeyComparer());
        var previousFirst = -1;
        var previousLast = -1;
        foreach (var item in items)
        {
            if (item.FirstLayer < previousFirst || (item.FirstLayer <= previousLast
                && (item.FirstLayer != previousFirst || item.LastLayer != previousLast)))
                throw new ArgumentException("Groups must be in nonoverlapping document ranges.", nameof(items));
            previousFirst = item.FirstLayer;
            previousLast = item.LastLayer;
            var (key, _, work) = ValidateGroup(item.Lease, item.Placement, item.FirstLayer, item.LastLayer);
            if (work && seen.Add(key)) keys.Add(key);
        }
        return AcquireScene(keys, budget, backgrounds);
    }

    private SkiaTileImageScene? AcquireScene(List<Key> keys, TileSceneBudget budget, IReadOnlyList<BackgroundPaint>? backgrounds)
    {
        if (keys.Count == 0) return null;
        var reservation = budget.TryReserve(keys.Sum(key => key.Layout.PixelBytes));
        if (reservation is null) return null;
        var acquired = new List<SkiaTileImageScene.Item>();
        try
        {
            foreach (var key in keys)
            {
                if (!_images.TryGetValue(key, out var cached)) return null;
                var reference = cached.Acquire();
                try { acquired.Add(new(reference, key.Placement, key.Layer, key.Layout)); }
                catch { reference.Dispose(); throw; }
            }
            var scene = new SkiaTileImageScene(acquired.ToArray(), reservation, backgrounds);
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
        var keys = new List<Key>();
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
            if (!SkiaTileLayerRaster.HasDrawWork(prepared, item.Placement, item.DocumentLayerIndex,
                _cameraZoom ?? item.Placement.Tile.Z)) continue;
            keys.Add(MakeKey(prepared, item.Placement, item.DocumentLayerIndex));
        }
        ApplyWorkingSet(keys, bounded, checkCurrent, retainOffscreen);
    }

    // May mix singleton and multi-layer ranges in one common budget/recency selection.
    internal void PrepareBoundedGroupWorkingSet(IReadOnlyList<SkiaTileGroupLeaseItem> items,
        Action? checkCurrent = null, bool retainOffscreen = false)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(items);
        var keys = new List<Key>();
        foreach (var item in items)
        {
            checkCurrent?.Invoke();
            var (key, _, work) = ValidateGroup(item.Lease, item.Placement, item.FirstLayer, item.LastLayer);
            if (work) keys.Add(key);
        }
        ApplyWorkingSet(keys, bounded: true, checkCurrent, retainOffscreen);
    }

    private void ApplyWorkingSet(List<Key> keys, bool bounded, Action? checkCurrent, bool retainOffscreen)
    {
        var required = new HashSet<Key>(new KeyComparer());
        var currentOrder = new List<Key>();
        long reserved = 0;
        foreach (var key in keys)
        {
            if (key.Prepared.IsDisposed) continue;
            if (required.Contains(key)) continue;
            if (bounded && key.Layout.PixelBytes > _maxRetainedPixelBytes - reserved) continue;
            required.Add(key); currentOrder.Add(key);
            reserved = checked(reserved + key.Layout.PixelBytes);
        }
        var retained = new HashSet<Key>(required, new KeyComparer());
        var nextRecency = new List<Key>(currentOrder);
        if (bounded && retainOffscreen)
            foreach (var key in _recency)
            {
                if (key.Prepared.IsDisposed) continue;
                if (key.Layout.PixelBytes > _maxRetainedPixelBytes - reserved) continue;
                if (_images.ContainsKey(key) && retained.Add(key))
                {
                    reserved += key.Layout.PixelBytes;
                    nextRecency.Add(key);
                }
            }
        checkCurrent?.Invoke();
        var retired = _images.Keys.Where(key => !retained.Contains(key)).ToArray();
        foreach (var key in retired)
        {
            _images[key].Dispose();
            _images.Remove(key);
            RetainedPixelBytes -= key.Layout.PixelBytes;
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
        if (!_boundedSelection.Contains(MakeKey(prepared, placement, documentLayerIndex))) return false;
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

    private (Key Key, int[] Layers, bool Work) ValidateGroup(
        PreparedTileLease<SkiaPreparedTile> lease, TilePlacement placement, int first, int last)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (first < 0 || last < first) throw new ArgumentOutOfRangeException(nameof(first));
        using var pin = lease.AcquireDrawPin();
        var prepared = pin.Raw;
        prepared.ThrowIfDisposed();
        if (placement.Tile != prepared.Key.Tile)
            throw new ArgumentException("Placement must match prepared tile.", nameof(placement));
        // Compare against existing indices before any range-sized allocation/iteration.
        var count = checked((long)last - first + 1);
        var matching = prepared.TypedDrawables.Where(d => d.Layer.DocumentLayerIndex >= first
            && d.Layer.DocumentLayerIndex <= last).ToArray();
        if (matching.Any(d => d.Layer.Type == StyleLayerType.Symbol))
            throw new ArgumentException("A geometry cache group cannot contain symbols.", nameof(last));
        var layers = matching.Select(d => d.Layer.DocumentLayerIndex).Distinct().Order().ToArray();
        if (layers.LongLength != count)
            throw new ArgumentException("Every document layer in the range must have a drawable.", nameof(last));
        var work = false;
        foreach (var layer in layers)
            work |= SkiaTileLayerRaster.HasDrawWork(prepared, placement, layer, _cameraZoom ?? placement.Tile.Z);
        return (MakeKey(prepared, placement, first, last), layers, work);
    }

    private readonly record struct Key(SkiaPreparedTile Prepared, TilePlacement Placement, int Layer, int LastLayer, TileRasterLayout Layout);

    private sealed class KeyComparer : IEqualityComparer<Key>
    {
        public bool Equals(Key x, Key y) => ReferenceEquals(x.Prepared, y.Prepared)
            && x.Placement == y.Placement && x.Layer == y.Layer && x.LastLayer == y.LastLayer && x.Layout == y.Layout;

        public int GetHashCode(Key key) => HashCode.Combine(
            RuntimeHelpers.GetHashCode(key.Prepared), key.Placement, key.Layer, key.LastLayer, key.Layout);
    }
}
