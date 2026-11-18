using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

// Single-thread CPU cache. Its byte budget covers cache-owned references only,
// not in-flight candidates or references still borrowed after retirement.
internal sealed class SkiaTileSubregionImages : IDisposable
{
    private readonly SkiaTileRenderer _renderer;
    private readonly SKColorType _colorType;
    private readonly long _budget;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private readonly object? _serializationGate;
    private readonly Dictionary<Key, LinkedListNode<Entry>> _images = new(new KeyComparer());
    private readonly LinkedList<Entry> _recency = new();
    private readonly TileSubregionScratch _scratch = new();
    private bool _disposed;

    internal long RetainedPixelBytes { get; private set; }
    internal int Count => _images.Count;
    internal int GeneratedImageCount { get; private set; }

    internal SkiaTileSubregionImages(SkiaTileRenderer renderer, SKColorType colorType, long maxRetainedPixelBytes)
        : this(renderer, colorType, maxRetainedPixelBytes, null) { }

    internal static SkiaTileSubregionImages CreateForSerializedAccess(SkiaTileRenderer renderer,
        SKColorType colorType, object gate, long maxRetainedPixelBytes)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return new(renderer, colorType, maxRetainedPixelBytes, gate);
    }

    private SkiaTileSubregionImages(SkiaTileRenderer renderer, SKColorType colorType,
        long maxRetainedPixelBytes, object? serializationGate)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetainedPixelBytes);
        if (colorType is not (SKColorType.Rgba8888 or SKColorType.Bgra8888))
            throw new ArgumentOutOfRangeException(nameof(colorType));
        _renderer = renderer;
        _colorType = colorType;
        _budget = maxRetainedPixelBytes;
        _serializationGate = serializationGate;
    }

    internal SharedTileImage.Reference Acquire(PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement, IReadOnlyList<int> documentLayers, TileSubregionLayout layout,
        SkiaTileRasterTestHooks? hooks = null)
        => AcquireCore(lease, placement, documentLayers, layout, false, hooks)!;

    internal SharedTileImage.Reference? TryAcquireCached(PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement, IReadOnlyList<int> documentLayers, TileSubregionLayout layout)
        => AcquireCore(lease, placement, documentLayers, layout, true, null);

    private SharedTileImage.Reference? AcquireCore(PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement, IReadOnlyList<int> documentLayers, TileSubregionLayout layout,
        bool cachedOnly, SkiaTileRasterTestHooks? hooks)
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(documentLayers);
        ArgumentNullException.ThrowIfNull(layout);
        // A pin acquisition callback cannot mutate the key's ordered layers.
        var layers = documentLayers.ToArray();
        var pin = lease.AcquireDrawPin();
        SharedTileImage? candidate = null;
        SharedTileImage.Reference? reference = null;
        LinkedListNode<Entry>? hit = null;
        Key key = default;
        ExceptionDispatchInfo? fault = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var prepared = pin.Raw;
            prepared.ThrowIfDisposed();
            if (lease.Key != prepared.Key || prepared.Key.Tile != placement.Tile || layout.DataZoom != placement.Tile.Z)
                throw new ArgumentException("Lease, placement and layout must match the prepared tile.");
            if (layers.Length == 0) throw new ArgumentException("At least one layer is required.", nameof(documentLayers));
            for (var i = 0; i < layers.Length; i++)
            {
                if (layers[i] < 0 || (i > 0 && layers[i] <= layers[i - 1]))
                    throw new ArgumentException("Layers must be nonnegative and strictly increasing.", nameof(documentLayers));
                var matching = prepared.TypedDrawables.Where(d => d.Layer.DocumentLayerIndex == layers[i]).ToArray();
                if (matching.Length == 0 || matching.Any(d => d.Layer.Type == StyleLayerType.Symbol))
                    throw new ArgumentException("Each geometry layer must exist.", nameof(documentLayers));
            }
            key = new Key(prepared, placement, layers, layout.Zoom, layout.DataZoom,
                layout.DeviceScale, layout.Column, layout.Row);
            if (_images.TryGetValue(key, out hit)) reference = hit.Value.Image.Acquire();
            else if (!cachedOnly)
            {
                var image = SkiaTileLayerRaster.CreateSubregionGroup(_renderer, prepared, placement,
                    layers, layout, _colorType, hooks: hooks, scratch: _scratch);
                try { candidate = new SharedTileImage(image); }
                catch { image.Dispose(); throw; }
                GeneratedImageCount++;
                reference = candidate.Acquire();
            }
        }
        catch (Exception error) { fault = ExceptionDispatchInfo.Capture(error); }
        Cleanup(ref fault, pin.Dispose);
        // Pin acquisition/release and raster hooks can synchronously dispose this owner.
        // Treat that as a failed handoff; never resurrect a disposed cache.
        if (_disposed)
            fault ??= ExceptionDispatchInfo.Capture(new ObjectDisposedException(nameof(SkiaTileSubregionImages)));
        if (fault is not null)
        {
            if (reference is not null) Cleanup(ref fault, reference.Dispose);
            if (candidate is not null) Cleanup(ref fault, candidate.Dispose);
            fault!.Throw();
        }

        // No cache mutation or handoff until the pin has been successfully released.
        if (cachedOnly) return reference;
        try
        {
            if (hit is not null)
            {
                _recency.Remove(hit);
                _recency.AddFirst(hit);
            }
            else if (layout.PixelBytes <= _budget)
            {
                var node = new LinkedListNode<Entry>(new Entry(key, candidate!, layout.PixelBytes));
                _images.EnsureCapacity(_images.Count + 1);
                while (RetainedPixelBytes > _budget - layout.PixelBytes) Retire(_recency.Last!);
                _images.Add(key, node);
                _recency.AddFirst(node);
                RetainedPixelBytes += layout.PixelBytes;
                candidate = null; // Cache now owns the initial SharedTileImage reference.
            }
            else
            {
                candidate!.Dispose(); // Oversize: only the caller's reference survives.
                candidate = null;
            }
            return reference!;
        }
        catch (Exception error)
        {
            fault = ExceptionDispatchInfo.Capture(error);
            Cleanup(ref fault, reference!.Dispose);
            if (candidate is not null) Cleanup(ref fault, candidate.Dispose);
            fault!.Throw();
            throw;
        }
    }

    public void Dispose()
    {
        VerifyThread();
        if (_disposed) return;
        _disposed = true;
        _scratch.Dispose();
        while (_recency.Last is { } node) Retire(node);
    }

    private void Retire(LinkedListNode<Entry> node)
    {
        _images.Remove(node.Value.Key);
        _recency.Remove(node);
        RetainedPixelBytes -= node.Value.Bytes;
        node.Value.Image.Dispose();
    }

    private void VerifyThread()
    {
        if (_serializationGate is not null)
        {
            if (!Monitor.IsEntered(_serializationGate))
                throw new InvalidOperationException("Subregion images require their serialization gate.");
            return;
        }
        if (_thread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Subregion images are bound to their creation thread.");
    }

    private static void Cleanup(ref ExceptionDispatchInfo? fault, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception error) { fault ??= ExceptionDispatchInfo.Capture(error); }
    }

    private readonly record struct Key(SkiaPreparedTile Prepared, TilePlacement Placement, int[] Layers,
        double Zoom, int DataZoom, double Dpi, int Column, int Row);
    private sealed record Entry(Key Key, SharedTileImage Image, long Bytes);
    private sealed class KeyComparer : IEqualityComparer<Key>
    {
        public bool Equals(Key x, Key y) => ReferenceEquals(x.Prepared, y.Prepared) && x.Placement == y.Placement
            && x.Zoom == y.Zoom && x.DataZoom == y.DataZoom && x.Dpi == y.Dpi && x.Column == y.Column
            && x.Row == y.Row && x.Layers.AsSpan().SequenceEqual(y.Layers);
        public int GetHashCode(Key key)
        {
            var hash = new HashCode();
            hash.Add(RuntimeHelpers.GetHashCode(key.Prepared)); hash.Add(key.Placement);
            hash.Add(key.Zoom); hash.Add(key.DataZoom); hash.Add(key.Dpi); hash.Add(key.Column); hash.Add(key.Row);
            foreach (var layer in key.Layers) hash.Add(layer);
            return hash.ToHashCode();
        }
    }
}
