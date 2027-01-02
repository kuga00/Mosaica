using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Mosaica.Core;
using Mosaica.Control;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private readonly object _tilePreviewGate = new();
    private SkiaTileImageScene? _tilePreviewScene;
    private PanBufferWork? _tilePreviewWork;
    private RetainedTileDisplayState? _tilePreviewEligibility;
    private MapContent? _tilePreviewContent;
    private AvaloniaMapPresentationAdapter? _tilePreviewAdapter;
    internal int RetainedTilePreviewDrawsForTesting;
    internal ViewportSnapshot? RetainedTilePreviewViewportForTesting;
    internal Action<RetainedTileDrawOperation>? RetainedTileSinkForTesting { get; set; }

    private void InvalidateTilePreviewDisplay()
    {
        lock (_tilePreviewGate)
        {
            _tilePreviewEligibility?.Invalidate();
            _tilePreviewEligibility = null;
            _tilePreviewContent = null;
            _tilePreviewAdapter = null;
            RetainedTilePreviewViewportForTesting = null;
        }
    }

    private void UpdateTilePreviewPosition()
    {
        var viewport = GetInputViewport();
        lock (_tilePreviewGate) _tilePreviewEligibility?.Update(viewport);
    }

    private bool CanKeepTilePreviewDisplay(PanBufferWork work, ViewportSnapshot target)
        => ReferenceEquals(_tilePreviewContent, work.Candidate.Snapshot.Content)
            && ReferenceEquals(_tilePreviewAdapter, work.Adapter)
            && _tilePreviewEligibility?.IsCompatible(target) == true;

    private void RetireTilePreview(bool invalidateDisplay = true)
    {
        SkiaTileImageScene? retired;
        lock (_tilePreviewGate)
        {
            if (invalidateDisplay) InvalidateTilePreviewDisplay();
            retired = _tilePreviewScene;
            _tilePreviewScene = null;
            _tilePreviewWork = null;
        }
        retired?.Dispose();
        if (invalidateDisplay && retired is not null && ReferenceEquals(retired, _compositionResourceIdentity))
            InvalidateCompositionSelection(PresentationInvalidation.Input);
    }

    // Only a captured-pointer pan uses this temporary display. Its live target is
    // exactly GetInputViewport, so pointer deltas and wheel anchors use the same
    // world-to-screen mapping; release invalidates it before emitting new input.
    private bool TryRenderRetainedTilePreview(DrawingContext context)
    {
        var work = _panBufferWork;
        if (!_isPanning || _panPreviewMovementDisabled
            || work is null || !work.IsValid || _presentationAdapter is not { } adapter
            || !ReferenceEquals(work.Adapter, adapter) || !work.Candidate.Identity.IsComplete)
            return false;
        var snapshot = work.Candidate.Snapshot;
        if (snapshot.Content is not { } content || content.Sources.Count != 1
            || DirectAdapterFramesForTesting && CurrentPreviewOverlay(snapshot) is { Overlays.Count: > 0 }
            || content.Style.Style.Layers.Any(layer => layer.Type == StyleLayerType.Symbol)
            || !adapter.IsPanRasterCurrent(work.Candidate)) return false;
        using var frameReference = work.Lifetime.TryAcquirePresentationReference();
        if (frameReference is null) return false;
        var target = GetInputViewport();
        var source = frameReference.Frame.Viewport;
        if (target.Camera.Zoom != source.Camera.Zoom || target.Metrics.DeviceScale != source.Metrics.DeviceScale
            || target.Camera.BearingDegrees != 0 || target.Camera.PaddingLogical != Insets.Zero
            || !RetainedImageTransform.TryCreate(source, target, out var transform)
            || !transform.Destination.Contains(new Rect(Bounds.Size))) return false;

        SkiaTileImageScene? acquired = null;
        SkiaTileImageScene? retired = null;
        SkiaTileImageScene? displayedScene = null;
        RetainedTileDrawOperation? operation = null;
        try
        {
            bool needsScene;
            lock (_tilePreviewGate) needsScene = !ReferenceEquals(work, _tilePreviewWork) || _tilePreviewScene is null;
            if (needsScene)
            {
                acquired = adapter.SessionForTesting.TileLayerContextForTesting?.TryAcquireCompleteScene(frameReference.Frame);
                if (acquired is null) return false;
            }
            if (!work.IsValid || !ReferenceEquals(work, _panBufferWork)
                || !adapter.IsPanRasterCurrent(work.Candidate)) return false;
            lock (_tilePreviewGate)
            {
                if (acquired is not null)
                {
                    if (!CanKeepTilePreviewDisplay(work, target)) InvalidateTilePreviewDisplay();
                    retired = _tilePreviewScene;
                    _tilePreviewScene = acquired;
                    acquired = null;
                    _tilePreviewWork = work;
                }
                var eligibility = _tilePreviewEligibility ??= new RetainedTileDisplayState(target);
                _tilePreviewContent = content;
                _tilePreviewAdapter = adapter;
                eligibility.Update(target);
                if (!HasCompositionPresentationForTesting || DirectAdapterFramesForTesting)
                {
                    operation = new RetainedTileDrawOperation(_tilePreviewScene!.AcquireReference(),
                        Bounds.Size, eligibility, drawnViewport =>
                    {
                        if (!eligibility.IsEligible) return;
                        Interlocked.Increment(ref RetainedTilePreviewDrawsForTesting);
                        RetainedTilePreviewViewportForTesting = drawnViewport;
                    }, GetInertiaPacketEligibility());
                }
                displayedScene = _tilePreviewScene;
            }
            if (!work.IsValid || !adapter.IsPanRasterCurrent(work.Candidate))
            {
                InvalidateTilePreviewDisplay();
                return false;
            }
            if (HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting)
            {
                SendCompositionScene(displayedScene!, target, snapshot);
            }
            else (RetainedTileSinkForTesting ?? context.Custom)(operation!);
            operation = null;
            return true;
        }
        catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
        {
            adapter.RecordRenderStageFault(error);
            return true; // Never overlay old geometry after a possibly accepted handoff.
        }
        finally { operation?.Dispose(); acquired?.Dispose(); retired?.Dispose(); }
    }

    private void KeepInertiaTileBasis(PanInertiaRun run)
    {
        lock (_tilePreviewGate)
        {
            if (_tilePreviewScene is not { } scene || _tilePreviewWork is not { IsValid: true } work
                || !ReferenceEquals(scene, _compositionResourceIdentity)
                    && (!DirectAdapterFramesForTesting || RetainedTilePreviewViewportForTesting is null)
                || !CanKeepTilePreviewDisplay(work, GetInputViewport())) return;
            // Move the already visible scene out of the finishing drag worker.
            // That worker may drain without replacing the visible basis.
            run.TileBasis = (scene, work.Candidate.Frame.Viewport);
            _tilePreviewScene = null;
            _tilePreviewWork = null;
        }
    }

    private static void ReleaseInertiaTileBasis(PanInertiaRun run)
    {
        var basis = run.TileBasis;
        run.TileBasis = null;
        basis?.Scene.Dispose();
    }

    private bool RenderInertiaTileBasis(DrawingContext context, PanInertiaRun run)
    {
        if (run.TileBasis is not { } basis) return false;
        if (DirectAdapterFramesForTesting && CurrentPreviewOverlay(run.Snapshot) is { Overlays.Count: > 0 })
            return RenderPanPreview(context);
        var target = GetInputViewport();
        if (!RetainedImageTransform.TryCreate(basis.Source, target, out var transform)
            || !transform.Intersects(Bounds.Size)) return false;
        var rect = transform.Destination;
        var coverage = new PresentationRect(rect.X, rect.Y, rect.Width, rect.Height);
        if (HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting)
            return SendCompositionScene(basis.Scene, target, run.Snapshot, coverage);
        var operation = new RetainedTileDrawOperation(basis.Scene.AcquireReference(), Bounds.Size,
            new RetainedTileDisplayState(target), _ => { }, GetInertiaPacketEligibility(), run.Background, coverage,
            (drawn, scene) => run.RecordDirect(WebMercator.Unproject(drawn.Camera.CenterWorld), drawn,
                PresentationImages.FromSceneReference(scene.Duplicate()), sceneCoverage: coverage));
        try { (RetainedTileSinkForTesting ?? context.Custom)(operation); }
        catch { operation.Dispose(); throw; }
        return true;
    }
}

// Pointer positions are atomically replaceable without waiting for native draw.
// Draw/revoke share one gate so release cannot overtake an admitted native draw.
// No callback acquires the control/cache gate while this gate is held.
internal sealed class RetainedTileDisplayState(ViewportSnapshot viewport)
{
    private readonly object _gate = new();
    private bool _eligible = true;
    private readonly ViewportSnapshot _shape = viewport;
    private ViewportSnapshot _viewport = viewport;
    internal bool IsEligible { get { lock (_gate) return _eligible; } }
    internal bool IsCompatible(ViewportSnapshot next)
        => Volatile.Read(ref _eligible) && next.Camera.Zoom == _shape.Camera.Zoom
            && next.Metrics == _shape.Metrics
            && next.Camera.BearingDegrees == _shape.Camera.BearingDegrees
            && next.Camera.PaddingLogical == _shape.Camera.PaddingLogical;
    internal void Update(ViewportSnapshot next)
    {
        if (!Volatile.Read(ref _eligible)) return;
        if (!IsCompatible(next))
        { Invalidate(); return; }
        // A concurrent Invalidate can precede this write; no write can restore
        // eligibility. Each admitted draw reads the position exactly once.
        Volatile.Write(ref _viewport, next);
    }
    internal void Invalidate() { lock (_gate) Volatile.Write(ref _eligible, false); }
    internal bool TryDraw(Action<ViewportSnapshot> draw)
    {
        lock (_gate)
        {
            if (!_eligible) return false;
            draw(Volatile.Read(ref _viewport));
            return true;
        }
    }
}

internal sealed class RetainedTileDrawOperation(SkiaTileImageScene.Reference reference,
    Size visible, RetainedTileDisplayState eligibility,
    Action<ViewportSnapshot> drawn, PanPreviewDisplayEligibility? motionEligibility = null,
    Action<SKCanvas, SizeD>? inertiaBackground = null, PresentationRect? inertiaCoverage = null,
    Action<ViewportSnapshot, SkiaTileImageScene.Reference>? inertiaDrawn = null) : ICustomDrawOperation
{
    private readonly object _gate = new();
    private bool _disposed;
    public Rect Bounds { get; } = new(visible);
    public bool HitTest(Point point) => Bounds.Contains(point);
    public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
    public void Render(ImmediateDrawingContext context)
        => RenderWithFeature(context.TryGetFeature<ISkiaSharpApiLeaseFeature>());

    internal void RenderForTesting(ISkiaSharpApiLeaseFeature feature) => RenderWithFeature(feature);

    private void RenderWithFeature(ISkiaSharpApiLeaseFeature? feature)
    {
        lock (_gate)
        {
            if (_disposed || !eligibility.IsEligible) return;
            if (feature is null) return;
            if (motionEligibility is null) DrawEligible();
            else motionEligibility.TryDraw(DrawEligible);

            void DrawEligible() => eligibility.TryDraw(viewport =>
            {
                using var lease = feature.Lease();
                var canvas = lease.SkCanvas;
                var save = canvas.Save();
                try
                {
                    canvas.ClipRect(SkiaSharp.SKRect.Create(0, 0, (float)visible.Width, (float)visible.Height));
                    if (inertiaCoverage is { } covered)
                    {
                        var area = covered.ToSkia();
                        SkiaBackgroundRenderer.DrawOutside(canvas, new(visible.Width, visible.Height), area, inertiaBackground);
                        canvas.ClipRect(area);
                    }
                    // Avalonia's canvas already has logical->physical DPI. Scene projection is physical.
                    canvas.Scale((float)(1 / viewport.Metrics.DeviceScale));
                    reference.Draw(canvas, viewport);
                }
                finally { canvas.RestoreToCount(save); }
                drawn(viewport);
                inertiaDrawn?.Invoke(viewport, reference);
            });
        }
    }
    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; reference.Dispose(); }
    }
}
