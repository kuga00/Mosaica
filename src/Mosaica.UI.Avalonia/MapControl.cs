using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.VisualTree;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Style;
using Avalonia.Threading;

namespace Mosaica.UI.Avalonia;

/// <summary>Avalonia map control for the Stage1 camera and display adapter.</summary>
public sealed class MapControl : Control
{
    private readonly MapController _controller;
    private bool _cameraBatch;
    private bool _disposed;
    private int _invalidateRequestCount;
    private int _renderPassCount;

    static MapControl()
    {
        AffectsRender<MapControl>(CenterProperty, ZoomProperty, StyleProperty, SourceProperty);
        CenterProperty.Changed.AddClassHandler<MapControl>(static (control, args) => control.OnCenterChanged(args));
        ZoomProperty.Changed.AddClassHandler<MapControl>(static (control, args) => control.OnZoomChanged(args));
        StyleProperty.Changed.AddClassHandler<MapControl>(static (control, args) => control.OnStyleChanged(args));
        SourceProperty.Changed.AddClassHandler<MapControl>(static (control, args) => control.OnSourceChanged(args));
    }

    public MapControl()
    {
        var camera = new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero);
        _controller = new MapController(
            new ViewportSnapshot(camera, new ViewportMetrics(new SizeD(0, 0), 1)),
            renderer: null,
            coordinatorOptions: null,
            readyNotification: OnReadyNotification);
        Focusable = true;
    }

    public static readonly StyledProperty<LngLat> CenterProperty =
        AvaloniaProperty.Register<MapControl, LngLat>(
            nameof(Center), coerce: static (control, value) => ((MapControl)control).CoerceCenter(value));

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<MapControl, double>(
            nameof(Zoom), defaultValue: 0, coerce: static (control, value) => ((MapControl)control).CoerceZoom(value));

    public static readonly StyledProperty<CompiledStyle?> StyleProperty =
        AvaloniaProperty.Register<MapControl, CompiledStyle?>(nameof(Style));

    public static readonly StyledProperty<IMvtTileSource?> SourceProperty =
        AvaloniaProperty.Register<MapControl, IMvtTileSource?>(nameof(Source));

    public LngLat Center
    {
        get => GetValue(CenterProperty);
        set
        {
            EnsureUiThread();
            SetValue(CenterProperty, value);
        }
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set
        {
            EnsureUiThread();
            SetValue(ZoomProperty, value);
        }
    }

    public CompiledStyle? Style
    {
        get => GetValue(StyleProperty);
        set
        {
            EnsureUiThread();
            SetValue(StyleProperty, value);
        }
    }

    public IMvtTileSource? Source
    {
        get => GetValue(SourceProperty);
        set
        {
            EnsureUiThread();
            SetValue(SourceProperty, value);
        }
    }

    public event EventHandler<MapCameraChangedEventArgs>? CameraChanged;

    internal MapController Controller => _controller;
    internal ViewportSnapshot Viewport => _controller.Viewport;
    internal IReadOnlyList<TilePlacement> Placements => _controller.Placements;
    internal long Epoch => _controller.Epoch;
    internal long SubmitCount => _controller.SubmitCount;
    internal int InvalidateRequestCount => Volatile.Read(ref _invalidateRequestCount);
    internal int RenderPassCountForTesting => Volatile.Read(ref _renderPassCount);

    /// <summary>Sets Center and Zoom as one camera transaction.</summary>
    internal void SetCamera(LngLat center, double zoom)
    {
        EnsureUiThread();
        ApplyCamera(center, zoom);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        EnsureUiThread();
        var arranged = base.ArrangeOverride(finalSize);
        UpdateViewportMetrics(new SizeD(arranged.Width, arranged.Height), GetRenderScaling());
        return arranged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EnsureUiThread();
        base.OnAttachedToVisualTree(e);
        _controller.Attach();
        UpdateViewportMetrics(
            new SizeD(Bounds.Width, Bounds.Height),
            GetRenderScaling());
        RequestInvalidate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EnsureUiThread();
        _controller.Detach();
        RequestInvalidate();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        EnsureUiThread();
        Interlocked.Increment(ref _renderPassCount);
        UpdateViewportMetrics(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling());
        base.Render(context);
        // Drawing a background also keeps the control hit-testable in headless
        // and desktop composition paths.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        var plan = _controller.TryCreateFramePlan();
        if (plan is null)
        {
            return;
        }

        FrameDrawOwnership.Transfer(
            plan.Operation,
            context.Custom,
            plan.DisposeLeases);
    }

    internal async ValueTask DisposeAsync()
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _controller.DisposeAsync().ConfigureAwait(false);
    }

    private void OnReadyNotification(MapController.ReadyNotification notification)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyReadyNotification(notification);
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyReadyNotification(notification));
    }

    private void ApplyReadyNotification(MapController.ReadyNotification notification)
    {
        if (_disposed || !_controller.IsCurrentReadyNotification(notification))
        {
            return;
        }

        RequestInvalidate();
    }

    private void OnCenterChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_cameraBatch)
        {
            return;
        }

        CommitCamera();
    }

    private void OnZoomChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_cameraBatch)
        {
            return;
        }

        CommitCamera();
    }

    private void OnStyleChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        _controller.SetStyle(args.GetNewValue<CompiledStyle?>());
        RequestInvalidate();
    }

    private void OnSourceChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        var source = args.GetNewValue<IMvtTileSource?>();

        // Re-coerce an existing zoom when a source introduces a tighter native
        // range. This is deliberately a camera transaction so observers see one
        // committed state rather than a transient invalid zoom.
        var zoomChanged = false;
        if (source is not null)
        {
            var clampedZoom = Math.Clamp(
                Zoom,
                source.Descriptor.Pyramid.MinZoom,
                source.Descriptor.Pyramid.MaxZoom);
            zoomChanged = clampedZoom != Zoom;
            _controller.SetSource(source, refresh: !zoomChanged);
            if (zoomChanged) ApplyCamera(Center, clampedZoom);
        }
        else
        {
            _controller.SetSource(null);
        }

        RequestInvalidate();
    }

    private void CommitCamera()
    {
        var oldCamera = _controller.Viewport.Camera;
        var newCamera = CreateCamera(Center, Zoom);
        if (oldCamera == newCamera)
        {
            return;
        }

        _controller.SetCamera(newCamera);
        RequestInvalidate();
        CameraChanged?.Invoke(
            this,
            new MapCameraChangedEventArgs(
                WebMercator.Unproject(oldCamera.CenterWorld),
                oldCamera.Zoom,
                Center,
                Zoom));
    }

    private void ApplyCamera(LngLat center, double zoom)
    {
        var coercedCenter = CoerceCenter(center);
        var coercedZoom = CoerceZoom(zoom);
        var oldCamera = _controller.Viewport.Camera;
        var newCamera = CreateCamera(coercedCenter, coercedZoom);
        if (oldCamera == newCamera)
        {
            return;
        }

        _cameraBatch = true;
        try
        {
            SetValue(CenterProperty, coercedCenter);
            SetValue(ZoomProperty, coercedZoom);
        }
        finally
        {
            _cameraBatch = false;
        }

        // Property callbacks are intentionally suppressed during the batch;
        // commit side effects and event delivery happen exactly once here.
        CommitCamera();
    }

    private void UpdateViewportMetrics(SizeD logicalSize, double deviceScale)
    {
        var old = _controller.Viewport.Metrics;
        var metrics = new ViewportMetrics(logicalSize, deviceScale);
        if (old == metrics)
        {
            return;
        }

        _controller.SetViewportMetrics(metrics);
        RequestInvalidate();
    }

    private double GetRenderScaling()
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        return double.IsFinite(scale) && scale > 0 ? scale : 1.0;
    }

    private LngLat CoerceCenter(LngLat value)
    {
        _ = WebMercator.Project(value); // validates finite/projectable longitude
        return new LngLat(
            value.Longitude,
            Math.Clamp(value.Latitude, -WebMercator.MaxLatitudeDegrees, WebMercator.MaxLatitudeDegrees));
    }

    private double CoerceZoom(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException($"Zoom must be finite, but was {value}.", nameof(value));
        }

        if (Source is { } source)
        {
            return Math.Clamp(value, source.Descriptor.Pyramid.MinZoom, source.Descriptor.Pyramid.MaxZoom);
        }

        return value;
    }

    private static CameraState CreateCamera(LngLat center, double zoom) =>
        new(WebMercator.Project(center), zoom, 0, Insets.Zero);

    private void RequestInvalidate()
    {
        Interlocked.Increment(ref _invalidateRequestCount);
        InvalidateVisual();
    }

    private static void EnsureUiThread()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException("MapControl properties and lifecycle must be used on the UI thread.");
        }
    }
}
