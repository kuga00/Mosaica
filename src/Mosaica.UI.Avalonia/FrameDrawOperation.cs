using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

/// <summary>A draw item for one placement. The item references, but does not own, its lease.</summary>
internal readonly record struct FrameDrawItem(
    TilePlacement Placement,
    PreparedTileLease<SkiaPreparedTile> Lease);

/// <summary>
/// Immutable Avalonia custom operation. It owns one lease per canonical TileId
/// and serializes Render and Dispose so Avalonia may call either concurrently.
/// </summary>
internal sealed class FrameDrawOperation : ICustomDrawOperation
{
    private readonly object _gate = new();
    private readonly ViewportSnapshot _viewport;
    private readonly FrameDrawItem[] _items;
    private readonly PreparedTileLease<SkiaPreparedTile>[] _leases;
    private readonly SkiaTileRenderer _renderer;
    private readonly SizeD _backingSize;
    private readonly PhysicalPoint _viewportOriginPhysical;
    private bool _disposed;

    public FrameDrawOperation(
        ViewportSnapshot viewport,
        IEnumerable<FrameDrawItem> items,
        IEnumerable<PreparedTileLease<SkiaPreparedTile>> leases)
        : this(
            viewport,
            items,
            leases,
            new SkiaTileRenderer(),
            new SizeD(
                Math.Max(1.0, viewport.Metrics.PhysicalSize.Width),
                Math.Max(1.0, viewport.Metrics.PhysicalSize.Height)),
            new PhysicalPoint(0, 0))
    {
    }

    internal FrameDrawOperation(
        ViewportSnapshot viewport,
        IEnumerable<FrameDrawItem> items,
        IEnumerable<PreparedTileLease<SkiaPreparedTile>> leases,
        SkiaTileRenderer renderer,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(leases);
        ArgumentNullException.ThrowIfNull(renderer);
        _viewport = viewport;
        _items = items.ToArray();
        var uniqueLeases = new List<PreparedTileLease<SkiaPreparedTile>>();
        var seenLeases = new HashSet<PreparedTileLease<SkiaPreparedTile>>(ReferenceEqualityComparer.Instance);
        foreach (var lease in leases)
        {
            if (seenLeases.Add(lease))
            {
                uniqueLeases.Add(lease);
            }
        }

        _leases = uniqueLeases.ToArray();
        _renderer = renderer;
        _backingSize = backingSize;
        _viewportOriginPhysical = viewportOriginPhysical;
        Bounds = new Rect(
            0,
            0,
            viewport.Metrics.LogicalSize.Width,
            viewport.Metrics.LogicalSize.Height);
    }

    public Rect Bounds { get; }

    internal IReadOnlyList<FrameDrawItem> ItemsForTesting => _items;
    internal IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> LeasesForTesting => _leases;

    public bool HitTest(Point p) => Bounds.Contains(p);

    public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

    public void Render(global::Avalonia.Media.ImmediateDrawingContext context)
    {
        lock (_gate)
        {
            RunRenderBodyLocked(() =>
            {
            ArgumentNullException.ThrowIfNull(context);

            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null)
            {
                return;
            }

            using var apiLease = feature.Lease();
            CanvasMatrixForTesting?.Invoke(
                apiLease.SkCanvas.TotalMatrix,
                apiLease.SkCanvas.DeviceClipBounds,
                false);
            using var surface = SkiaRenderSurface.Borrow(
                apiLease.SkCanvas,
                _backingSize,
                _viewportOriginPhysical,
                canvasHasDeviceScale: true);
            using var frame = _renderer.BeginFrame(surface, _viewport);
            CanvasMatrixForTesting?.Invoke(
                apiLease.SkCanvas.TotalMatrix,
                apiLease.SkCanvas.DeviceClipBounds,
                true);
            if (frame.IsNoOp)
            {
                return;
            }

            foreach (var item in _items)
            {
                _renderer.DrawTile(frame, item.Lease, item.Placement);
            }
            });
        }
    }

    /// <summary>
    /// Executes an observable canvas body through the exact same disposed/gate
    /// guard as Render. This is an internal deterministic seam for asserting
    /// that a disposed operation performs zero canvas work.
    /// </summary>
    internal void RenderForTesting(Action canvasBody)
    {
        ArgumentNullException.ThrowIfNull(canvasBody);
        lock (_gate)
        {
            RunRenderBodyLocked(canvasBody);
        }
    }

    /// <summary>
    /// Test-only barrier invoked while the same gate used by Render is held.
    /// It lets the race contract be exercised without manufacturing an
    /// Avalonia ImmediateDrawingContext.
    /// </summary>
    internal Action? BeforeRenderForTesting { get; set; }

    /// <summary>
    /// Test-only observation of the leased canvas matrix and device clip immediately before
    /// borrowing it and immediately after <see cref="SkiaTileRenderer.BeginFrame"/>.
    /// The boolean argument is <see langword="true"/> for the latter observation.
    /// </summary>
    internal static Action<SKMatrix, SKRectI, bool>? CanvasMatrixForTesting { get; set; }

    /// <summary>Test-only notification emitted before Dispose waits on _gate.</summary>
    internal Action? BeforeDisposeLockForTesting { get; set; }

    public void Dispose()
    {
        BeforeDisposeLockForTesting?.Invoke();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ExceptionDispatchInfo? fatal = null;
            foreach (var lease in _leases)
            {
                try
                {
                    lease.Dispose();
                }
                catch (Exception exception) when (!IsProcessFatal(exception))
                {
                    Debug.WriteLine($"Prepared tile lease disposal failed: {exception}");
                }
                catch (Exception exception)
                {
                    fatal ??= ExceptionDispatchInfo.Capture(exception);
                }
            }

            fatal?.Throw();
        }
    }

    private void RunRenderBodyLocked(Action body)
    {
        if (_disposed)
        {
            return;
        }

        BeforeRenderForTesting?.Invoke();
        body();
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or BadImageFormatException;
}

/// <summary>
/// Shared grouping/ownership path used by MapController and deterministic
/// failure-injection tests. A canonical tile is acquired at most once per
/// operation; every ready placement then references that one lease.
/// </summary>
internal static class FrameDrawPlanBuilder
{
    internal static FrameDrawPlan? Build(
        ViewportSnapshot viewport,
        IReadOnlyList<TilePlacement> placements,
        Func<TileId, TileAcquireResult<SkiaPreparedTile>> tryAcquire,
        SkiaTileRenderer renderer,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical,
        FrameDrawPlanBuildHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(placements);
        ArgumentNullException.ThrowIfNull(tryAcquire);
        ArgumentNullException.ThrowIfNull(renderer);

        var byTile = new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>>();
        List<TileVisibilityFrameObservation>? frameObservations =
            hooks?.ObserveFrame is not null ? new List<TileVisibilityFrameObservation>() : null;
        FrameDrawOperation? operation = null;
        try
        {
            var items = new List<FrameDrawItem>();
            var groups = hooks?.GroupPlacements is { } groupFactory
                ? groupFactory(placements)
                : placements.GroupBy(static placement => placement.Tile);
            foreach (var group in groups)
            {
                var result = tryAcquire(group.Key);
                if (frameObservations is not null)
                {
                    foreach (var placement in group)
                    {
                        frameObservations.Add(new TileVisibilityFrameObservation(
                            placement,
                            result.Outcome,
                            result.IsReady && result.Lease is not null));
                    }
                }

                if (!result.IsReady || result.Lease is null)
                {
                    continue;
                }

                var lease = result.Lease;
                try
                {
                    hooks?.BeforeDictionaryAdd?.Invoke(group.Key, lease);
                    byTile.Add(group.Key, lease);
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }

                foreach (var placement in group)
                {
                    items.Add(new FrameDrawItem(placement, lease));
                }
            }

            hooks?.ObserveFrame?.Invoke(frameObservations!);

            if (items.Count == 0)
            {
                return null;
            }

            operation = hooks?.CreateOperation is { } operationFactory
                ? operationFactory(
                    viewport,
                    items,
                    byTile.Values,
                    renderer,
                    backingSize,
                    viewportOriginPhysical)
                : new FrameDrawOperation(
                    viewport,
                    items,
                    byTile.Values,
                    renderer,
                    backingSize,
                    viewportOriginPhysical);
            return new FrameDrawPlan(operation, byTile.Values);
        }
        catch
        {
            if (operation is not null)
            {
                operation.Dispose();
            }
            else
            {
                foreach (var lease in byTile.Values)
                {
                    lease.Dispose();
                }
            }

            throw;
        }
    }
}

/// <summary>Deterministic failure-injection points for ownership tests.</summary>
internal sealed class FrameDrawPlanBuildHooks
{
    internal Func<IReadOnlyList<TilePlacement>, IEnumerable<IGrouping<TileId, TilePlacement>>>? GroupPlacements { get; init; }

    internal Action<TileId, PreparedTileLease<SkiaPreparedTile>>? BeforeDictionaryAdd { get; init; }

    internal Action<IReadOnlyList<TileVisibilityFrameObservation>>? ObserveFrame { get; init; }

    internal Func<
        ViewportSnapshot,
        IEnumerable<FrameDrawItem>,
        IEnumerable<PreparedTileLease<SkiaPreparedTile>>,
        SkiaTileRenderer,
        SizeD,
        PhysicalPoint,
        FrameDrawOperation>? CreateOperation { get; init; }
}

/// <summary>
/// Applies the Custom ownership-transfer rule used by MapControl.Render.
/// The transfer flag is set before disposing after a Custom failure so the
/// caller's fallback cleanup cannot release a lease twice.
/// </summary>
internal static class FrameDrawOwnership
{
    internal static void Transfer(
        FrameDrawOperation operation,
        Action<FrameDrawOperation> custom,
        Action disposeUntransferred)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(custom);
        ArgumentNullException.ThrowIfNull(disposeUntransferred);

        var transferred = false;
        try
        {
            custom(operation);
            transferred = true;
        }
        catch
        {
            transferred = true;
            operation.Dispose();
            throw;
        }
        finally
        {
            if (!transferred)
            {
                disposeUntransferred();
            }
        }
    }
}
