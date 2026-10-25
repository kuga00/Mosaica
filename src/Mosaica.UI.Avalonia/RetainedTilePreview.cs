using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Mosaica.Core;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private readonly object _tilePreviewGate = new();
    private SkiaTileImageScene? _tilePreviewScene;
    private PanBufferWork? _tilePreviewWork;
    private PanPreviewDisplayEligibility? _tilePreviewEligibility;
    internal int RetainedTilePreviewDrawsForTesting;
    internal ViewportSnapshot? RetainedTilePreviewViewportForTesting;
    internal Action<RetainedTileDrawOperation>? RetainedTileSinkForTesting { get; set; }

    private void InvalidateTilePreviewDisplay()
    {
        lock (_tilePreviewGate)
        {
            _tilePreviewEligibility?.Invalidate();
            _tilePreviewEligibility = null;
            RetainedTilePreviewViewportForTesting = null;
        }
    }

    private void RetireTilePreview()
    {
        lock (_tilePreviewGate)
        {
            InvalidateTilePreviewDisplay();
            _tilePreviewScene?.Dispose();
            _tilePreviewScene = null;
            _tilePreviewWork = null;
        }
    }

    // Only a captured-pointer pan uses this temporary display. Its target is
    // exactly GetInputViewport, so pointer deltas and wheel anchors use the same
    // world-to-screen mapping; release invalidates it before emitting new input.
    private bool TryRenderRetainedTilePreview(DrawingContext context)
    {
        var work = _panBufferWork;
        if (!RetainedTileExperiment || !_isPanning || _panPreviewMovementDisabled
            || work is null || !work.IsValid || _presentationAdapter is not { } adapter
            || !ReferenceEquals(work.Adapter, adapter) || !work.Candidate.Identity.IsComplete)
            return false;
        var snapshot = work.Candidate.Snapshot;
        if (snapshot.Content is not { } content || content.Sources.Count != 1
            || snapshot.Overlays.Count != 0
            || content.Style.Style.Layers.Any(layer => layer.Type == StyleLayerType.Symbol)
            || !ReferenceEquals(snapshot, adapter.SnapshotForTesting)
            || !adapter.IsFrameCurrent(work.Candidate.Identity)) return false;
        using var frameReference = work.Lifetime.TryAcquirePresentationReference();
        if (frameReference is null) return false;
        var target = GetInputViewport();
        var source = frameReference.Frame.Viewport;
        if (target.Camera.Zoom != source.Camera.Zoom || target.Metrics.DeviceScale != 1
            || target.Camera.BearingDegrees != 0 || target.Camera.PaddingLogical != Insets.Zero
            || !RetainedImageTransform.TryCreate(source, target, out var transform)
            || !transform.Destination.Contains(new Rect(Bounds.Size))) return false;

        SkiaTileImageScene? acquired = null;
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
                || !adapter.IsFrameCurrent(work.Candidate.Identity)) return false;
            lock (_tilePreviewGate)
            {
                if (acquired is not null)
                {
                    RetireTilePreview();
                    _tilePreviewScene = acquired;
                    acquired = null;
                    _tilePreviewWork = work;
                }
                var eligibility = _tilePreviewEligibility ??= new PanPreviewDisplayEligibility();
                operation = new RetainedTileDrawOperation(_tilePreviewScene!.AcquireReference(), target,
                    Bounds.Size, eligibility, () =>
                    {
                        if (!eligibility.IsEligible) return;
                        Interlocked.Increment(ref RetainedTilePreviewDrawsForTesting);
                        RetainedTilePreviewViewportForTesting = target;
                    });
            }
            if (!work.IsValid || !adapter.IsFrameCurrent(work.Candidate.Identity))
            {
                InvalidateTilePreviewDisplay();
                return false;
            }
            (RetainedTileSinkForTesting ?? context.Custom)(operation);
            operation = null;
            return true;
        }
        catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
        {
            adapter.RecordRenderStageFault(error);
            return true; // Never overlay old geometry after a possibly accepted handoff.
        }
        finally { operation?.Dispose(); acquired?.Dispose(); }
    }
}

internal sealed class RetainedTileDrawOperation(SkiaTileImageScene.Reference reference,
    ViewportSnapshot viewport, Size visible, PanPreviewDisplayEligibility eligibility,
    Action drawn) : ICustomDrawOperation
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
            var didDraw = eligibility.TryDraw(() =>
            {
                using var lease = feature.Lease();
                var canvas = lease.SkCanvas;
                var save = canvas.Save();
                try
                {
                    canvas.ClipRect(SkiaSharp.SKRect.Create(0, 0, (float)visible.Width, (float)visible.Height));
                    reference.Draw(canvas, viewport);
                }
                finally { canvas.RestoreToCount(save); }
            });
            if (didDraw) drawn();
        }
    }
    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; reference.Dispose(); }
    }
}
