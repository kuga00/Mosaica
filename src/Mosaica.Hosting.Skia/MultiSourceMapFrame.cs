using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;

namespace Mosaica.Hosting.Skia;

internal sealed class MultiSourceMapFrame : IDisposable
{
    private readonly object _gate = new();
    private readonly SkiaTileRenderer _renderer;
    private readonly SourceLayerFrameItem<SkiaPreparedTile>[] _items;
    private readonly PreparedTileLease<SkiaPreparedTile>[] _leases;
    private int _disposed;
    private int _disposeCount;

    internal MultiSourceMapFrame(
        long generation,
        long submissionRevision,
        long invalidationSequence,
        bool isComplete,
        ViewportSnapshot viewport,
        SkiaTileRenderer renderer,
        IReadOnlyList<SourceLayerFrameItem<SkiaPreparedTile>> items,
        IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> leases)
    {
        Generation = generation;
        SubmissionRevision = submissionRevision;
        InvalidationSequence = invalidationSequence;
        IsComplete = isComplete;
        Viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _items = items?.ToArray() ?? throw new ArgumentNullException(nameof(items));
        _leases = leases?.ToArray() ?? throw new ArgumentNullException(nameof(leases));
    }

    internal long Generation { get; }
    internal long SubmissionRevision { get; }
    internal long InvalidationSequence { get; }
    internal bool IsComplete { get; }
    internal ViewportSnapshot Viewport { get; }
    internal IReadOnlyList<SourceLayerFrameItem<SkiaPreparedTile>> Items => _items;
    internal int DisposeCountForTesting => Volatile.Read(ref _disposeCount);
    internal int LeaseCountForTesting => _leases.Length;

    internal void Render(SkiaRenderSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            using var frame = _renderer.BeginFrame(surface, Viewport);
            if (frame.IsNoOp) return;
            foreach (var item in _items)
            {
                _renderer.DrawTileLayerSlice(
                    frame,
                    item.Lease,
                    item.Placement,
                    item.DocumentLayerIndex);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Increment(ref _disposeCount);
        lock (_gate)
        {
            using var category = PreparedTileLease<SkiaPreparedTile>.BeginReleaseCategoryForTesting(
                PreparedTileLeaseReleaseCategory.FrameOwnership);
            ExceptionDispatchInfo? first = null;
            for (var index = _leases.Length - 1; index >= 0; index--)
            {
                try { _leases[index].Dispose(); }
                catch (Exception exception) { first ??= ExceptionDispatchInfo.Capture(exception); }
            }
            first?.Throw();
        }
    }
}
