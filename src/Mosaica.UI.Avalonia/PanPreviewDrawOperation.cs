using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

/// <summary>
/// Separates a temporary candidate's right to be displayed from ownership of
/// its captured pixels. Queued compositor operations can keep the image alive
/// while this lease prevents a stale candidate from being drawn.
/// </summary>
internal sealed class PanPreviewDisplayEligibility(InertiaPresentationHandoff? handoff = null)
{
    private readonly object _gate = new();
    private bool _eligible = true;
    private bool _revokedForHandoff;
    internal InertiaPresentationHandoff? Handoff { get; } = handoff;
    internal bool RevokedForHandoff => Volatile.Read(ref _revokedForHandoff);

    internal bool IsEligible
    {
        get { lock (_gate) return _eligible; }
    }

    internal bool TryDraw(Action draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        lock (_gate)
        {
            if (!_eligible) return false;
            draw();
            return true;
        }
    }

    internal void Invalidate(Action? beforeRevocation = null)
    {
        lock (_gate)
        {
            beforeRevocation?.Invoke();
            _eligible = false;
        }
    }

    internal void InvalidateForHandoff(Func<PresentationPacket?> lastDrawn)
    {
        lock (_gate)
        {
            if (!_eligible) return;
            _eligible = false;
            if (Handoff is { } handoff)
            {
                handoff.Hold(this, lastDrawn());
                // The compositor must not take the eligibility lock from inside the handoff.
                Volatile.Write(ref _revokedForHandoff, true);
            }
        }
    }
}

/// <summary>
/// A raster of the last accepted map and overlays. The control owns one reference;
/// each queued compositor operation owns another, so replacement cannot dispose
/// pixels before Avalonia has rendered or discarded that operation.
/// </summary>
internal sealed class PanPreviewImage : IDisposable
{
    private static readonly byte[] IdentityLookup = Enumerable.Range(0, 256)
        .Select(static value => (byte)value).ToArray();
    private static readonly byte[] CoveredLookup = Enumerable.Range(0, 256)
        .Select(static value => value == 0 ? (byte)0 : (byte)255).ToArray();
    private readonly object _gate = new();
    private SKImage? _image;
    private int _references = 1;
    private readonly PanPreviewDisplayEligibility? _displayEligibility;
    private readonly PanPreviewImage? _pixelOwner;
    private RetainedImageBudget.Reservation? _imageReservation;
    // Budget affiliation survives pixel-owner retirement and progress composition.
    private RetainedImageBudget? _imageBudget;

    private PanPreviewImage(
        SKImage image,
        ViewportSnapshot viewport,
        FrameTraceContext? traceContext,
        PanPreviewDisplayEligibility? displayEligibility = null,
        PanPreviewImage? pixelOwner = null,
        RetainedImageBudget.Reservation? imageReservation = null,
        Rect? rasterBounds = null, MapSnapshot? inputSnapshot = null)
    {
        _image = image;
        Viewport = viewport;
        InputSnapshot = inputSnapshot;
        TraceContext = traceContext;
        _displayEligibility = displayEligibility;
        _pixelOwner = pixelOwner;
        _imageReservation = imageReservation;
        _imageBudget = imageReservation?.Budget ?? pixelOwner?._imageBudget;
        RasterBounds = rasterBounds ?? new Rect(0, 0, viewport.Metrics.LogicalSize.Width, viewport.Metrics.LogicalSize.Height);
    }

    internal static PanPreviewImage CreateForTesting(SKImage image, ViewportSnapshot viewport) =>
        new(image, viewport, traceContext: null);

    internal ViewportSnapshot Viewport { get; }
    internal MapSnapshot? InputSnapshot { get; }
    internal Rect RasterBounds { get; }
    internal FrameTraceContext? TraceContext { get; }
    internal bool HasImage { get { lock (_gate) return _image is not null; } }
    internal RetainedImageBudget.Reservation? ImageReservation => _imageReservation ?? _pixelOwner?.ImageReservation;
    internal bool TryAccountSharedPixels(RetainedImageBudget budget)
    {
        if (_pixelOwner is { } owner) return owner.TryAccountSharedPixels(budget);
        lock (_gate)
        {
            if (_image is not { } image) return false;
            var pixels = (long)image.Width * image.Height;
            if (pixels > RetainedImageBudget.MaxImagePixels) return false;
            if (_imageReservation is { } existing) return ReferenceEquals(existing.Budget, budget);
            if (budget.TryReserve(pixels) is not { } reservation) return false;
            _imageReservation = reservation;
            _imageBudget = budget;
            return true;
        }
    }
    internal bool IsDisplayEligible => _displayEligibility?.IsEligible ?? true;
    internal PanPreviewDisplayEligibility? DisplayEligibility => _displayEligibility;

    internal bool TryDrawIfEligible(Action draw) =>
        _displayEligibility?.TryDraw(draw) ?? DrawWithoutEligibility(draw);

    private static bool DrawWithoutEligibility(Action draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        draw();
        return true;
    }

    internal void InvalidateDisplayEligibility() => _displayEligibility?.Invalidate();

    // Hold already captured pixels independently of the candidate that made
    // them. A new wrapper holds a reference to the pixel owner; old queued operations
    // still use the old, revocable display eligibility.
    internal PanPreviewImage RetainPixels(PanPreviewDisplayEligibility eligibility)
    {
        lock (_gate)
        {
            var image = _image ?? throw new ObjectDisposedException(nameof(PanPreviewImage));
            var retained = new PanPreviewImage(image, Viewport, TraceContext, eligibility, this,
                rasterBounds: RasterBounds, inputSnapshot: InputSnapshot);
            checked { _references++; }
            return retained;
        }
    }

    internal static PanPreviewImage Capture(
        AcceptedFrameLifetime lifetime,
        MapSnapshot? snapshot,
        FrameTraceContext? traceContext = null,
        PanPreviewDisplayEligibility? displayEligibility = null, Func<bool>? isObsolete = null,
        RetainedImageBudget? sharedBudget = null, RetainedImageBudget.Reservation? reserved = null)
    {
        using var reference = lifetime.TryAcquirePresentationReference()
            ?? throw new InvalidOperationException("The accepted frame was retired before pan capture.");
        return CaptureCore(reference, snapshot, traceContext, displayEligibility, isObsolete: isObsolete,
            sharedBudget: sharedBudget, reserved: reserved);
    }

    // The caller keeps this reference alive through the entire copy. All images
    // are borrowed; a miss returns before allocating any raster or rendering.
    internal static PanPreviewImage? TryCaptureReady(AcceptedFrameReference reference,
        MapSnapshot? snapshot, FrameTraceContext? traceContext = null)
    {
        if (!reference.TryGetReadyImages(out var geometry, out var labels)) return null;
        return CaptureCore(reference, snapshot, traceContext, null, geometry, labels);
    }

    private static PanPreviewImage CaptureCore(AcceptedFrameReference reference, MapSnapshot? snapshot,
        FrameTraceContext? traceContext, PanPreviewDisplayEligibility? displayEligibility,
        SKImage? readyGeometry = null, SKImage? readyLabels = null, Func<bool>? isObsolete = null,
        RetainedImageBudget? sharedBudget = null, RetainedImageBudget.Reservation? reserved = null)
    {
        var lifetime = reference.Lifetime;
        var viewport = reference.Frame.Viewport;
        var size = viewport.Metrics.PhysicalSize;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height)
            || size.Width < 1 || size.Height < 1
            || size.Width > int.MaxValue || size.Height > int.MaxValue
            || size.Width * size.Height > 64_000_000)
            throw new ArgumentOutOfRangeException(nameof(viewport), "Pan preview backing is too large.");
        var pixels = checked((long)Math.Ceiling(size.Width) * (long)Math.Ceiling(size.Height));
        // The independent pan worker can also hold a buffered frame while
        // it snapshots the output. Reserve before any of these allocations.
        var reservation = sharedBudget is null ? reserved ?? lifetime.ReservePanCapture(pixels)
            : pixels <= RetainedImageBudget.MaxImagePixels ? sharedBudget.TryReserveForPresentation(checked(3 * pixels)) : null;
        if (sharedBudget is not null && reservation is null) throw new PanResumeCapacityException();
        SKImage? result = null;
        try
        {
        using (var raster = SKSurface.Create(new SKImageInfo(
            Math.Max(1, (int)Math.Ceiling(size.Width)),
            Math.Max(1, (int)Math.Ceiling(size.Height)),
            SKColorType.Rgba8888,
            SKAlphaType.Premul)) ?? throw new InvalidOperationException("Pan preview surface could not be created."))
        {
        raster.Canvas.Scale((float)viewport.Metrics.DeviceScale);
        var destination = SKRect.Create(0, 0, (float)viewport.Metrics.LogicalSize.Width,
            (float)viewport.Metrics.LogicalSize.Height);
        if (readyGeometry is not null)
        {
            if (reference.IsSeparated)
            {
                var source = SKRect.Create(0, 0, (float)size.Width, (float)size.Height);
                raster.Canvas.DrawImage(readyGeometry, source, destination);
                raster.Canvas.DrawImage(readyLabels!, source, destination);
            }
            else raster.Canvas.DrawImage(readyGeometry, destination);
        }
        else if (reference.IsSeparated)
            reference.DrawBuffered(raster.Canvas,
                SKRect.Create(0, 0, (float)size.Width, (float)size.Height), destination);
        else
            // Preserve the single-image mapping: the owned raster includes the
            // ceil physical extent, unlike the pair's raw-physical crop contract.
            raster.Canvas.DrawImage(reference.GetBufferedImage(isObsolete), destination);
        using var surface = SkiaRenderSurface.Borrow(
            raster.Canvas,
            size,
            new PhysicalPoint(0, 0),
            canvasHasDeviceScale: true);
        if (snapshot is { Overlays.Count: > 0 })
        {
            SkiaOverlayRenderer.RenderAtViewport(surface, viewport, snapshot);
        }
        raster.Canvas.Flush();
        result = raster.Snapshot();
        }
        if (sharedBudget is null && reserved is null) reservation?.ReduceTo(pixels);
        var preview = new PanPreviewImage(
            result,
            viewport,
            traceContext,
            displayEligibility,
            imageReservation: reservation, inputSnapshot: snapshot);
        result = null;
        reservation = null;
        return preview;
        }
        finally
        {
            try { result?.Dispose(); }
            finally { reservation?.Dispose(); }
        }
    }

    internal static PanPreviewImage CaptureDisplayed(ReadyImageDisplay display, FrameTraceContext? traceContext)
    {
        var source = display.Source.Frame.Viewport;
        var output = new ViewportSnapshot(display.Target.Camera, source.Metrics);
        if (!RetainedImageTransform.TryCreate(source, output, out var transform, allowExtendedZoom: true))
            throw new InvalidOperationException("The displayed image cannot be captured at its target camera.");
        var size = output.Metrics.LogicalSize;
        if (!RetainedImageBudget.TryCountPixels(size.Width, size.Height, output.Metrics.DeviceScale, out var pixels)
            || pixels > 64_000_000)
            throw new InvalidOperationException("Displayed pan preview backing is too large.");
        var reservation = display.Source.ReservePanCapture(pixels);
        var dpi = output.Metrics.DeviceScale;
        var marginX = (size.Width - display.Target.Metrics.LogicalSize.Width) / 2;
        var marginY = (size.Height - display.Target.Metrics.LogicalSize.Height) / 2;
        var rasterBounds = new Rect(marginX - Math.Floor(marginX * dpi) / dpi,
            marginY - Math.Floor(marginY * dpi) / dpi,
            Math.Ceiling(size.Width * dpi) / dpi, Math.Ceiling(size.Height * dpi) / dpi);
        SKImage? image = null;
        try
        {
            using (var raster = SKSurface.Create(new SKImageInfo(
                (int)Math.Ceiling(output.Metrics.PhysicalSize.Width), (int)Math.Ceiling(output.Metrics.PhysicalSize.Height),
                SKColorType.Rgba8888, SKAlphaType.Premul))
                ?? throw new InvalidOperationException("Displayed pan preview allocation failed."))
            {
                raster.Canvas.Clear(SKColors.Transparent);
                raster.Canvas.Scale((float)output.Metrics.DeviceScale);
                raster.Canvas.Translate((float)-rasterBounds.X, (float)-rasterBounds.Y);
                if (!display.Eligibility.TryDraw(() =>
                {
                    var rect = transform.Destination;
                    var destination = SKRect.Create((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height);
                    raster.Canvas.DrawImage(display.Geometry, destination);
                    if (display.Labels is not null) raster.Canvas.DrawImage(display.Labels, destination);
                })) throw new InvalidOperationException("The displayed image was revoked during capture.");
                raster.Canvas.Flush();
                image = raster.Snapshot();
            }
            if (!display.Eligibility.IsEligible) throw new InvalidOperationException("The displayed image was revoked after capture.");
            reservation?.ReduceTo(pixels);
            var result = new PanPreviewImage(image, output, traceContext, imageReservation: reservation,
                rasterBounds: rasterBounds, inputSnapshot: display.Snapshot);
            image = null; reservation = null;
            return result;
        }
        finally { try { image?.Dispose(); } finally { reservation?.Dispose(); } }
    }

    internal PanPreviewImage CaptureTransformed(ReadyPreviewDisplay display, FrameTraceContext? traceContext)
    {
        var output = new ViewportSnapshot(display.Target.Camera, Viewport.Metrics);
        var dpi = output.Metrics.DeviceScale;
        var size = output.Metrics.LogicalSize;
        if (!RetainedImageBudget.TryCountPixels(size.Width, size.Height, dpi, out var pixels) || pixels > 64_000_000)
            throw new InvalidOperationException("Transformed preview backing is too large.");
        var reservation = ReserveCapture(pixels);
        var marginX = (size.Width - display.Target.Metrics.LogicalSize.Width) / 2;
        var marginY = (size.Height - display.Target.Metrics.LogicalSize.Height) / 2;
        var bounds = new Rect(marginX - Math.Floor(marginX * dpi) / dpi,
            marginY - Math.Floor(marginY * dpi) / dpi,
            Math.Ceiling(size.Width * dpi) / dpi, Math.Ceiling(size.Height * dpi) / dpi);
        SKImage? image = null;
        try
        {
            using (var raster = SKSurface.Create(new SKImageInfo((int)Math.Ceiling(size.Width * dpi),
                (int)Math.Ceiling(size.Height * dpi), SKColorType.Rgba8888, SKAlphaType.Premul))
                ?? throw new InvalidOperationException("Transformed preview allocation failed."))
            {
                raster.Canvas.Clear(SKColors.Transparent);
                raster.Canvas.Scale((float)dpi);
                var rect = display.Destination;
                if (!display.Eligibility.TryDraw(() =>
                    TryDrawIfEligible(() => raster.Canvas.DrawImage(Image, SKRect.Create(
                        (float)(rect.X + marginX - bounds.X), (float)(rect.Y + marginY - bounds.Y),
                        (float)rect.Width, (float)rect.Height)))))
                    throw new InvalidOperationException("Transformed preview was revoked.");
                image = raster.Snapshot();
            }
            if (!display.Eligibility.IsEligible || !IsDisplayEligible)
                throw new InvalidOperationException("Transformed preview was revoked after capture.");
            reservation?.ReduceTo(pixels);
            var captured = new PanPreviewImage(image, output, traceContext, imageReservation: reservation,
                rasterBounds: bounds, inputSnapshot: InputSnapshot);
            image = null; reservation = null;
            return captured;
        }
        finally { try { image?.Dispose(); } finally { reservation?.Dispose(); } }
    }

    private RetainedImageBudget.Reservation? ReserveCapture(long pixels) =>
        _imageBudget is null ? null : _imageBudget.TryReserveForPresentation(checked(2 * pixels))
            ?? throw new InvalidOperationException("Pan capture capacity is unavailable.");

    internal static PanPreviewImage CaptureProgress(
        AcceptedFrameLifetime lifetime,
        PanPreviewImage previous,
        ViewportSnapshot outputViewport,
        Point previousOffset,
        Point candidateOffset,
        FrameTraceContext? traceContext = null, Func<bool>? isObsolete = null)
    {
        ArgumentNullException.ThrowIfNull(previous);
        using var reference = lifetime.TryAcquirePresentationReference()
            ?? throw new InvalidOperationException("The frame was retired before pan progress capture.");
        var candidateViewport = reference.Frame.Viewport;
        if (!CanCompositeProgress(previous.Viewport, outputViewport)
            || !CanCompositeProgress(candidateViewport, outputViewport))
            throw new ArgumentException("Pan progress requires compatible viewport scale and metrics.", nameof(previous));
        var size = outputViewport.Metrics.PhysicalSize;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height)
            || size.Width < 1 || size.Height < 1
            || size.Width * size.Height > 64_000_000)
            throw new ArgumentOutOfRangeException(nameof(outputViewport), "Pan progress backing is too large.");
        var pixels = checked((long)Math.Ceiling(size.Width) * (long)Math.Ceiling(size.Height));
        var reservation = previous.ReserveCapture(pixels) ?? lifetime.ReservePanCapture(pixels);
        SKImage? image = null;
        try
        {
        var layout = previous.RasterBounds;
        using (var raster = SKSurface.Create(new SKImageInfo(
            checked((int)Math.Ceiling(size.Width)),
            checked((int)Math.Ceiling(size.Height)),
            SKColorType.Rgba8888,
            SKAlphaType.Premul)) ?? throw new InvalidOperationException("Pan progress surface could not be created."))
        {
        raster.Canvas.Scale((float)outputViewport.Metrics.DeviceScale);
        raster.Canvas.Translate((float)-layout.X, (float)-layout.Y);
        var width = (float)outputViewport.Metrics.LogicalSize.Width;
        var height = (float)outputViewport.Metrics.LogicalSize.Height;
        CompositeProgress(raster.Canvas, previous.Image, reference.GetBufferedImage(isObsolete),
            SKRect.Create((float)(previousOffset.X + layout.X), (float)(previousOffset.Y + layout.Y),
                (float)layout.Width, (float)layout.Height),
            SKRect.Create((float)candidateOffset.X, (float)candidateOffset.Y, width, height));
        raster.Canvas.Flush();
        image = raster.Snapshot();
        }
        reservation?.ReduceTo(pixels);
        var result = new PanPreviewImage(image, outputViewport, traceContext, imageReservation: reservation,
            rasterBounds: layout, inputSnapshot: previous.InputSnapshot);
        image = null; reservation = null;
        return result;
        }
        finally { try { image?.Dispose(); } finally { reservation?.Dispose(); } }
    }

    internal static bool CanCompositeProgress(ViewportSnapshot previous, ViewportSnapshot candidate) =>
        previous.Metrics == candidate.Metrics
        && previous.Camera.Zoom == candidate.Camera.Zoom
        && previous.Camera.BearingDegrees == candidate.Camera.BearingDegrees
        && previous.Camera.PaddingLogical == candidate.Camera.PaddingLogical;

    internal static void CompositeProgress(
        SKCanvas canvas, SKImage previous, SKImage candidate, SKRect previousRect, SKRect candidateRect)
    {
        // Preserve every previously visible pixel, including translucent fills.
        // DstOver would blend a new translucent fill underneath an old one and
        // make it briefly darker before the complete frame replaces both.
        canvas.DrawImage(candidate, candidateRect);
        using var coverage = SKColorFilter.CreateTable(
            CoveredLookup, IdentityLookup, IdentityLookup, IdentityLookup)
            ?? throw new InvalidOperationException("Pan coverage filter could not be created.");
        using var clearCovered = new SKPaint { BlendMode = SKBlendMode.DstOut, ColorFilter = coverage };
        canvas.DrawImage(previous, previousRect, clearCovered);
        canvas.DrawImage(previous, previousRect);
    }

    internal bool TryAcquire()
    {
        lock (_gate)
        {
            if (_image is null) return false;
            checked { _references++; }
            return true;
        }
    }

    internal SKImage Image
    {
        get
        {
            lock (_gate)
            {
                return _image ?? throw new ObjectDisposedException(nameof(PanPreviewImage));
            }
        }
    }

    public void Dispose()
    {
        SKImage? image = null;
        lock (_gate)
        {
            if (_references == 0) return;
            if (--_references == 0)
            {
                image = _image;
                _image = null;
            }
        }
        if (image is not null)
        {
            if (_pixelOwner is { } owner) owner.Dispose();
            else
            {
                try { image.Dispose(); }
                finally { _imageReservation?.Dispose(); }
            }
        }
    }
}

/// <summary>A lightweight translation of a captured frame during pointer panning.</summary>
internal sealed class PanPreviewDrawOperation : ICustomDrawOperation
{
    private static Func<ImmediateDrawingContext, ISkiaSharpApiLeaseFeature?>? FeatureLookupObserver;
    private readonly object _gate = new();
    private readonly PanPreviewImage _preview;
    private readonly Point _offset;
    private readonly ReadyPreviewDisplay? _display;
    private readonly PreviewRenderMapping? _mapping;
    private readonly PanPreviewDisplayEligibility? _motionEligibility;
    private readonly Action? _recordInertiaDrawn;
    private readonly Action<SKCanvas, SizeD>? _inertiaBackground;
    private Action? _drawSucceeded;
    private readonly FrameTraceContext? _traceContext;
    private readonly Action<FrameTraceRecord>? _trace;
    private int _disposed;

    internal static Func<ImmediateDrawingContext, ISkiaSharpApiLeaseFeature?>? FeatureLookupForTesting
    {
        get => Volatile.Read(ref FeatureLookupObserver);
        set => Volatile.Write(ref FeatureLookupObserver, value);
    }

    internal PanPreviewDrawOperation(
        PanPreviewImage preview,
        Point offset,
        Size visibleSize,
        FrameTraceContext? traceContext = null,
        Action<FrameTraceRecord>? trace = null,
        ReadyPreviewDisplay? display = null,
        PreviewRenderMapping? mapping = null,
        PanPreviewDisplayEligibility? motionEligibility = null, Action? recordInertiaDrawn = null,
        Action<SKCanvas, SizeD>? inertiaBackground = null)
    {
        _preview = preview ?? throw new ArgumentNullException(nameof(preview));
        if (!preview.TryAcquire()) throw new ObjectDisposedException(nameof(preview));
        _offset = offset;
        _traceContext = traceContext;
        _trace = trace;
        _display = display;
        _mapping = mapping;
        _motionEligibility = motionEligibility;
        _recordInertiaDrawn = recordInertiaDrawn;
        _inertiaBackground = inertiaBackground;
        _drawSucceeded = mapping?.DrawSucceeded;
        Bounds = new Rect(0, 0, visibleSize.Width, visibleSize.Height);
    }

    public Rect Bounds { get; }

    public bool HitTest(Point p) => Bounds.Contains(p);
    public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

    public void Render(ImmediateDrawingContext context)
    {
        lock (_gate)
        {
            if (_traceContext is null || _trace is null)
            {
                RenderUntracedLocked(context);
                return;
            }

            Trace(FrameTraceStage.RenderStart, FrameTraceReason.Started);
            var failed = false;
            var failureKind = FrameTraceErrorKind.None;
            try
            {
                if (_disposed != 0)
                {
                    Trace(FrameTraceStage.Skip, FrameTraceReason.OperationDisposed);
                    return;
                }
                if (!_preview.IsDisplayEligible)
                {
                    Trace(FrameTraceStage.Skip, FrameTraceReason.Stale);
                    return;
                }
                RenderPixelsLocked(context, tracing: true);
            }
            catch (Exception exception)
            {
                failed = true;
                failureKind = FrameTraceClassification.Classify(exception);
                Trace(
                    FrameTraceStage.RenderException,
                    FrameTraceReason.Failed,
                    failureKind);
                throw;
            }
            finally
            {
                Trace(
                    FrameTraceStage.RenderEnd,
                    failed ? FrameTraceReason.Failed : FrameTraceReason.Completed,
                    failureKind);
            }
        }
    }

    private void RenderUntracedLocked(ImmediateDrawingContext context)
    {
        if (_disposed != 0 || !_preview.IsDisplayEligible) return;
        RenderPixelsLocked(context, tracing: false);
    }

    private void RenderPixelsLocked(ImmediateDrawingContext context, bool tracing)
    {
        var feature = FeatureLookupForTesting is { } lookup ? lookup(context)
            : context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (feature is null)
        {
            if (tracing) Trace(FrameTraceStage.Skip, FrameTraceReason.MissingSkia);
            return;
        }
        bool drawn;
        using (var lease = feature.Lease())
        {
        var canvas = lease.SkCanvas;
        var save = canvas.Save();
        try
        {
            canvas.ClipRect(SKRect.Create(0, 0, (float)Bounds.Width, (float)Bounds.Height));
            var imageRect = _mapping?.Destination ?? _display?.Destination ?? ImageRect(_preview, _offset, Bounds.Size);
            drawn = TryDraw(() =>
            {
                if (tracing) Trace(FrameTraceStage.Draw, FrameTraceReason.Drawn);
                SkiaBackgroundRenderer.DrawOutside(canvas, new(Bounds.Width, Bounds.Height),
                    SKRect.Create((float)imageRect.X, (float)imageRect.Y, (float)imageRect.Width, (float)imageRect.Height),
                    _inertiaBackground);
                canvas.DrawImage(
                    _preview.Image,
                    SKRect.Create(
                        (float)imageRect.X,
                        (float)imageRect.Y,
                        (float)imageRect.Width,
                        (float)imageRect.Height));
                _recordInertiaDrawn?.Invoke();
            });
        }
        finally
        {
            canvas.RestoreToCount(save);
        }
        }
        if (drawn) Interlocked.Exchange(ref _drawSucceeded, null)?.Invoke();
        else if (tracing) Trace(FrameTraceStage.Skip, FrameTraceReason.Stale);
    }

    internal static Rect ImageRect(PanPreviewImage preview, Point offset, Size visibleSize) =>
        new(
            offset.X - (preview.Viewport.Metrics.LogicalSize.Width - visibleSize.Width) / 2 + preview.RasterBounds.X,
            offset.Y - (preview.Viewport.Metrics.LogicalSize.Height - visibleSize.Height) / 2 + preview.RasterBounds.Y,
            preview.RasterBounds.Width,
            preview.RasterBounds.Height);

    private bool TryDraw(Action draw)
    {
        if (_motionEligibility is not { } motion) return TryDrawPreview(draw);
        var drawn = false;
        motion.TryDraw(() => drawn = TryDrawPreview(draw));
        return drawn;
    }

    private bool TryDrawPreview(Action draw) => _mapping is { } mapping
        ? mapping.Eligibility.TryDraw(() => mapping.SourceEligibility.TryDraw(() => _preview.TryDrawIfEligible(draw)))
        : _display is { } display
        ? display.Eligibility.TryDraw(() => _preview.TryDrawIfEligible(draw))
        : _preview.TryDrawIfEligible(draw);

    private void Trace(
        FrameTraceStage stage,
        FrameTraceReason reason,
        FrameTraceErrorKind error = FrameTraceErrorKind.None)
    {
        if (_traceContext is not { } context || _trace is null) return;
        try { _trace(context.Event(stage, reason, _preview.HasImage, false, error)); }
        catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            _preview.Dispose();
        }
    }
}
