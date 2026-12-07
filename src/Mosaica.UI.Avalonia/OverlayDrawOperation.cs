using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;

namespace Mosaica.UI.Avalonia;

/// <summary>
/// Immutable retained overlay pass for one accepted map snapshot. The pass
/// holds the prepared marker pixels; native Skia objects exist only in Render.
/// </summary>
internal sealed class OverlayDrawOperation : ICustomDrawOperation
{
    private readonly object _gate = new();
    private readonly ViewportSnapshot _viewport;
    private readonly MapSnapshot _snapshot;
    private readonly IReadOnlyList<MapOverlay> _overlays;
    private readonly SizeD _backingSize;
    private IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? _markerImages;
    private bool _disposed;
    private int _disposeCount;

    internal OverlayDrawOperation(MapSnapshot snapshot,
        IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? markerImages = null)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _overlays = snapshot.Overlays;
        _markerImages = markerImages;
        SnapshotRevision = snapshot.Revision;
        _viewport = new ViewportSnapshot(
            new CameraState(WebMercator.Project(snapshot.Camera.Center), snapshot.Camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(
                new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height),
                snapshot.Viewport.DeviceScale));
        _backingSize = new SizeD(
            Math.Max(1, _viewport.Metrics.PhysicalSize.Width),
            Math.Max(1, _viewport.Metrics.PhysicalSize.Height));
        Bounds = new Rect(0, 0, snapshot.Viewport.Width, snapshot.Viewport.Height);
    }

    public Rect Bounds { get; }
    internal ulong SnapshotRevision { get; }
    internal ViewportSnapshot ViewportForTesting => _viewport;
    internal IReadOnlyList<MapOverlay> CapturedOverlays => _overlays;
    internal int DisposeCountForTesting => Volatile.Read(ref _disposeCount);
    internal IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? MarkerImages
    {
        get { lock (_gate) return _markerImages; }
    }

    internal static Action<string>? RenderStageObserverForTesting { get; set; }
    internal static Action<SkiaSharp.SKMatrix, SkiaSharp.SKRectI>? CanvasMatrixForTesting { get; set; }
    internal static Action<string, SkiaSharp.SKPath, SkiaSharp.SKPaint>? BeforeDrawForTesting { get; set; }
    internal static Action<SkiaSharp.SKMatrix>? DrawCanvasMatrixForTesting { get; set; }
    private static Func<ImmediateDrawingContext, ISkiaSharpApiLeaseFeature?>? FeatureLookupObserver;

    internal static Func<ImmediateDrawingContext, ISkiaSharpApiLeaseFeature?>? FeatureLookupForTesting
    {
        get => Volatile.Read(ref FeatureLookupObserver);
        set => Volatile.Write(ref FeatureLookupObserver, value);
    }

    public bool HitTest(Point p) => Bounds.Contains(p);

    public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

    public void Render(ImmediateDrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_gate)
        {
            if (_disposed) return;
            var featureLookup = FeatureLookupForTesting;
            var feature = featureLookup is null
                ? context.TryGetFeature<ISkiaSharpApiLeaseFeature>()
                : featureLookup(context);
            if (feature is null) return;

            RenderStageObserverForTesting?.Invoke("overlay");
            using var lease = feature.Lease();
            RenderCore(lease.SkCanvas);
        }
    }

    internal void RenderRetainedPassForTesting(SkiaSharp.SKCanvas canvas)
    {
        lock (_gate)
            if (!_disposed) RenderCore(canvas);
    }

    private void RenderCore(SkiaSharp.SKCanvas canvas)
    {
        CanvasMatrixForTesting?.Invoke(canvas.TotalMatrix, canvas.DeviceClipBounds);
        using var surface = SkiaRenderSurface.Borrow(
            canvas,
            _backingSize,
            new PhysicalPoint(0, 0),
            canvasHasDeviceScale: true);
        var previousHooks = SkiaOverlayRenderer.HooksForTesting;
        if (BeforeDrawForTesting is { } beforeDraw)
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                BeforeDraw = (stage, path, paint) =>
                {
                    DrawCanvasMatrixForTesting?.Invoke(canvas.TotalMatrix);
                    beforeDraw(stage, path, paint);
                },
            };
        try { SkiaOverlayRenderer.Render(surface, _viewport, _snapshot, _markerImages); }
        finally { SkiaOverlayRenderer.HooksForTesting = previousHooks; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _markerImages = null;
            Interlocked.Increment(ref _disposeCount);
        }
    }
}
