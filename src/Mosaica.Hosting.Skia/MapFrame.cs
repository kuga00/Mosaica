using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia;

/// <summary>
/// An immutable, caller-owned snapshot of ready tile leases and a resolved
/// label plan.  It has no session lifecycle dependency and may outlive its
/// creating <see cref="MapSession"/>.
/// </summary>
internal sealed class MapFrame : IDisposable
{
    internal static Action<string>? RenderStageObserverForTesting { get; set; }
    internal static Action? ConstructorObserverForTesting { get; set; }
    private readonly object _gate = new();
    private readonly SkiaTileRenderer _renderer;
    private readonly BackgroundPaint[] _backgrounds;
    private readonly FrameItem[] _items;
    private readonly PreparedTileLease<SkiaPreparedTile>[] _leases;
    private readonly ResolvedLabelFramePlan<SkiaPreparedTile>? _labelPlan;
    private readonly LabelPathPresentationLease? _presentationLease;
    private LabelPathPresentationScope? _presentationScope;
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
        IReadOnlyList<MapPresentationOrigin>? labelOrigins = null,
        HostingFrameId? hostingFrame = null,
        LabelPathDiagnosticCollector? diagnostics = null,
        LabelPathPresentationLease? presentationLease = null,
        LabelPathPresentationScope? presentationScope = null,
        R0SubmissionCapture? requestCorrelation = null,
        IReadOnlyList<BackgroundPaint>? backgrounds = null)
    {
        ConstructorObserverForTesting?.Invoke();
        Generation = generation;
        SubmissionRevision = submissionRevision;
        Viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _backgrounds = backgrounds?.ToArray() ?? [];
        _items = items?.ToArray() ?? throw new ArgumentNullException(nameof(items));
        _leases = leases?.ToArray() ?? throw new ArgumentNullException(nameof(leases));
        _labelPlan = labelPlan;
        LabelPlanViewportForTesting = labelPlanViewport;
        LabelOriginsForTesting = labelOrigins?.ToArray() ?? Array.Empty<MapPresentationOrigin>();
        HostingFrame = hostingFrame;
        LabelPathDiagnostics = diagnostics;
        _presentationLease = presentationLease;
        _presentationScope = presentationScope;
        RequestCorrelationForTesting = requestCorrelation;
    }

    public long Generation { get; }
    public long SubmissionRevision { get; }
    public ViewportSnapshot Viewport { get; }

    internal bool HasResolvedLabelPlanForTesting => _labelPlan is not null;
    internal ViewportSnapshot? LabelPlanViewportForTesting { get; }
    internal IReadOnlyList<MapPresentationOrigin> LabelOriginsForTesting { get; }
    internal HostingFrameId? HostingFrame { get; }
    internal R0SubmissionCapture? RequestCorrelationForTesting { get; }
    internal LabelPathDiagnosticCollector? LabelPathDiagnostics { get; }
    internal LabelPathPresentationLease? PresentationLeaseForTesting => _presentationLease;
    internal long PresentationRevisionForTesting => HostingFrame?.PresentationRevision ?? -1;
    internal IReadOnlyList<MapPresentationOrigin> OriginsForTesting =>
        _items.Select(static item => item.Origin).ToArray();
    internal int DisposeCountForTesting => Volatile.Read(ref _disposeCount);

    internal void AdoptPresentationLifetime(LabelPathPresentationTerminalCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        lock (_gate)
        {
            if (_presentationScope is not null)
            {
                throw new InvalidOperationException("Presentation lifetime was already adopted.");
            }

            if (!ReferenceEquals(capability.Lease, _presentationLease))
            {
                throw new InvalidOperationException("Presentation lease does not match the captured frame lifetime.");
            }

            var adopted = capability.AdoptPresentationLifetime();
            if (adopted is null)
            {
                throw new InvalidOperationException("Presentation lifetime was already moved.");
            }

            _presentationScope = adopted;
        }
    }

    /// <summary>Renders the already-resolved snapshot on the caller's surface.</summary>
    public void Render(SkiaRenderSurface surface)
    {
        if (surface is null)
        {
            _presentationScope?.AbortPresentation(
                LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels);
            throw new ArgumentNullException(nameof(surface));
        }
        lock (_gate)
        {
            ThrowIfDisposed();
            RecordDrawEvent(R0InternalEventKind.SkiaDrawStarted);
            SkiaRenderFrame? renderFrame = null;
            ExceptionDispatchInfo? primary = null;
            ExceptionDispatchInfo? presentationFailure = null;
            var labelsStarted = false;
            var terminal = LabelPresentationTerminalReason.None;
            try
            {
                RenderStageObserverForTesting?.Invoke("BeginFrame");
                renderFrame = _renderer.BeginFrame(surface, Viewport);
                if (!renderFrame.IsNoOp)
                {
                    SkiaBackgroundRenderer.Draw(renderFrame, _backgrounds);
                    foreach (var item in _items)
                    {
                        RenderStageObserverForTesting?.Invoke("DrawTile");
                        _renderer.DrawTile(renderFrame, item.Lease, item.Placement);
                    }

                    if (_labelPlan is not null)
                    {
                        labelsStarted = true;
                        RenderStageObserverForTesting?.Invoke("DrawLabels");
                        if (_presentationLease is { } presentationLease)
                        {
                            LabelPathDiagnostics?.RecordFrame(
                                presentationLease,
                                LabelDiagnosticOutcome.Reached,
                                LabelDiagnosticReason.CommandBuilt,
                                count: _labelPlan.Placements.Count,
                                detail: "label plan handed to Skia");
                        }

                        _renderer.DrawLabels(
                            renderFrame,
                            _labelPlan,
                            LabelPathDiagnostics,
                            _presentationLease);
                    }

                    terminal = _labelPlan is null
                        ? LabelPresentationTerminalReason.NoLabelPlan
                        : _labelPlan.Placements.Count == 0
                            ? LabelPresentationTerminalReason.NoLabelPlacements
                            : LabelPresentationTerminalReason.RenderCompleted;

                    // D9 is recorded inside SkiaTileRenderer.DrawLabels at
                    // the actual clip/alpha/native draw sites.  MapFrame only
                    // owns the D8 handoff and must not manufacture a
                    // frame-wide D9 substitute.
                }
                else
                {
                    // A no-op surface has no native draw site.  Do not call
                    // the label renderer (which would manufacture D9 empty
                    // payload events); close the presentation as control-only.
                    terminal = LabelPresentationTerminalReason.NoOpSurface;
                }
            }
            catch (Exception exception)
            {
                primary = ExceptionDispatchInfo.Capture(exception);
                terminal = labelsStarted
                    ? LabelPresentationTerminalReason.LabelDrawFailed
                    : LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels;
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

                if (terminal != LabelPresentationTerminalReason.None)
                {
                    try
                    {
                        if (terminal is LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels
                            or LabelPresentationTerminalReason.LabelDrawFailed)
                        {
                            _presentationScope?.AbortPresentation(terminal);
                        }
                        else
                        {
                            _presentationScope?.CompletePresentation(terminal);
                        }
                    }
                    catch (Exception exception)
                    {
                        presentationFailure = ExceptionDispatchInfo.Capture(exception);
                    }
                }
            }

            RecordDrawEvent(primary is null && presentationFailure is null
                ? R0InternalEventKind.SkiaDrawCompleted
                : R0InternalEventKind.DrawFault);
            presentationFailure?.Throw();
            primary?.Throw();
        }
    }

    private void RecordDrawEvent(R0InternalEventKind kind)
    {
        if (RequestCorrelationForTesting is not { } correlation
            || HostingFrame is not { } hostingFrame)
            return;

        R0InternalEvent.TryWriteIfEnabled(
            correlation.EventQueue,
            kind,
            correlation.RequestKey,
            correlation.Generation,
            correlation.SubmissionRevision,
            hostingFrame.PresentationRevision,
            hostingFrame);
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

            _presentationScope?.CompletePresentation(
                LabelPresentationTerminalReason.DisposedBeforeExecution);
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
