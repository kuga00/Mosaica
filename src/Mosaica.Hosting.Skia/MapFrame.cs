using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;

namespace Mosaica.Hosting.Skia;

/// <summary>
/// An immutable, caller-owned snapshot of ready tile leases and a resolved
/// label plan.  It has no session lifecycle dependency and may outlive its
/// creating <see cref="MapSession"/>.
/// </summary>
public sealed class MapFrame : IDisposable
{
    internal static Action<string>? RenderStageObserverForTesting { get; set; }
    private readonly object _gate = new();
    private readonly SkiaTileRenderer _renderer;
    private readonly FrameItem[] _items;
    private readonly PreparedTileLease<SkiaPreparedTile>[] _leases;
    private readonly ResolvedLabelFramePlan<SkiaPreparedTile>? _labelPlan;
    private int _disposed;
    private int _disposeCount;

    internal MapFrame(
        long generation,
        long submissionRevision,
        ViewportSnapshot viewport,
        SkiaTileRenderer renderer,
        IReadOnlyList<FrameItem> items,
        IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> leases,
        ResolvedLabelFramePlan<SkiaPreparedTile>? labelPlan,
        ViewportSnapshot? labelPlanViewport = null,
        IReadOnlyList<MapPresentationOrigin>? labelOrigins = null)
    {
        Generation = generation;
        SubmissionRevision = submissionRevision;
        Viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _items = items?.ToArray() ?? throw new ArgumentNullException(nameof(items));
        _leases = leases?.ToArray() ?? throw new ArgumentNullException(nameof(leases));
        _labelPlan = labelPlan;
        LabelPlanViewportForTesting = labelPlanViewport;
        LabelOriginsForTesting = labelOrigins?.ToArray() ?? Array.Empty<MapPresentationOrigin>();
    }

    public long Generation { get; }
    public long SubmissionRevision { get; }
    public ViewportSnapshot Viewport { get; }

    internal bool HasResolvedLabelPlanForTesting => _labelPlan is not null;
    internal ViewportSnapshot? LabelPlanViewportForTesting { get; }
    internal IReadOnlyList<MapPresentationOrigin> LabelOriginsForTesting { get; }
    internal IReadOnlyList<MapPresentationOrigin> OriginsForTesting =>
        _items.Select(static item => item.Origin).ToArray();
    internal int DisposeCountForTesting => Volatile.Read(ref _disposeCount);

    /// <summary>Renders the already-resolved snapshot on the caller's surface.</summary>
    public void Render(SkiaRenderSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        lock (_gate)
        {
            ThrowIfDisposed();
            SkiaRenderFrame? renderFrame = null;
            ExceptionDispatchInfo? primary = null;
            try
            {
                RenderStageObserverForTesting?.Invoke("BeginFrame");
                renderFrame = _renderer.BeginFrame(surface, Viewport);
                if (!renderFrame.IsNoOp)
                {
                    foreach (var item in _items)
                    {
                        RenderStageObserverForTesting?.Invoke("DrawTile");
                        _renderer.DrawTile(renderFrame, item.Lease, item.Placement);
                    }

                    if (_labelPlan is not null)
                    {
                        RenderStageObserverForTesting?.Invoke("DrawLabels");
                        _renderer.DrawLabels(renderFrame, _labelPlan);
                    }
                }
            }
            catch (Exception exception)
            {
                primary = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                if (renderFrame is not null)
                {
                    try
                    {
                        renderFrame.Dispose();
                    }
                    catch (Exception exception)
                    {
                        primary ??= ExceptionDispatchInfo.Capture(exception);
                    }
                }
            }

            primary?.Throw();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _disposeCount);

        lock (_gate)
        {
            ExceptionDispatchInfo? first = null;
            if (_labelPlan is not null)
            {
                try { _labelPlan.Dispose(); }
                catch (Exception exception) { first = ExceptionDispatchInfo.Capture(exception); }
            }

            // lease disposal is intentionally reverse-ordered with respect to
            // the immutable frame's acquisition order.
            for (var index = _leases.Length - 1; index >= 0; index--)
            {
                try { _leases[index].Dispose(); }
                catch (Exception exception) { first ??= ExceptionDispatchInfo.Capture(exception); }
            }

            first?.Throw();
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(MapFrame));
        }
    }

    internal readonly record struct FrameItem(
        TilePlacement Placement,
        PreparedTileLease<SkiaPreparedTile> Lease,
        MapPresentationOrigin Origin = MapPresentationOrigin.Target);
}
