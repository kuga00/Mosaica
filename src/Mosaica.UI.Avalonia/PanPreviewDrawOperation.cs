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
internal sealed class PanPreviewDisplayEligibility
{
    private readonly object _gate = new();
    private bool _eligible = true;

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

    internal void Invalidate()
    {
        lock (_gate) _eligible = false;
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
    private readonly RetainedImageBudget.Reservation? _imageReservation;

    private PanPreviewImage(
        SKImage image,
        ViewportSnapshot viewport,
        FrameTraceContext? traceContext,
        PanPreviewDisplayEligibility? displayEligibility = null,
        PanPreviewImage? pixelOwner = null,
        RetainedImageBudget.Reservation? imageReservation = null)
    {
        _image = image;
        Viewport = viewport;
        TraceContext = traceContext;
        _displayEligibility = displayEligibility;
        _pixelOwner = pixelOwner;
        _imageReservation = imageReservation;
    }

    internal static PanPreviewImage CreateForTesting(SKImage image, ViewportSnapshot viewport) =>
        new(image, viewport, traceContext: null);

    internal ViewportSnapshot Viewport { get; }
    internal FrameTraceContext? TraceContext { get; }
    internal bool HasImage { get { lock (_gate) return _image is not null; } }
    internal bool IsDisplayEligible => _displayEligibility?.IsEligible ?? true;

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
            var retained = new PanPreviewImage(image, Viewport, TraceContext, eligibility, this);
            checked { _references++; }
            return retained;
        }
    }

    internal static PanPreviewImage Capture(
        AcceptedFrameLifetime lifetime,
        MapSnapshot? snapshot,
        FrameTraceContext? traceContext = null,
        PanPreviewDisplayEligibility? displayEligibility = null)
    {
        using var reference = lifetime.TryAcquirePresentationReference()
            ?? throw new InvalidOperationException("The accepted frame was retired before pan capture.");
        var viewport = reference.Frame.Viewport;
        var size = viewport.Metrics.PhysicalSize;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height)
            || size.Width < 1 || size.Height < 1
            || size.Width > int.MaxValue || size.Height > int.MaxValue
            || size.Width * size.Height > 64_000_000)
            throw new ArgumentOutOfRangeException(nameof(viewport), "Pan preview backing is too large.");
        var pixels = checked((long)Math.Ceiling(size.Width) * (long)Math.Ceiling(size.Height));
        var reservation = lifetime.ReservePanCapture(pixels);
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
        if (reference.IsSeparated)
            reference.DrawBuffered(raster.Canvas,
                SKRect.Create(0, 0, (float)size.Width, (float)size.Height), destination);
        else
            // Preserve the single-image mapping: the owned raster includes the
            // ceil physical extent, unlike the pair's raw-physical crop contract.
            raster.Canvas.DrawImage(reference.GetBufferedImage(), destination);
        using var surface = SkiaRenderSurface.Borrow(
            raster.Canvas,
            size,
            new PhysicalPoint(0, 0),
            canvasHasDeviceScale: true);
        if (snapshot is { Overlays.Count: > 0 })
        {
            SkiaOverlayRenderer.Render(surface, viewport, snapshot);
        }
        raster.Canvas.Flush();
        result = raster.Snapshot();
        }
        reservation?.ReduceTo(pixels);
        var preview = new PanPreviewImage(
            result,
            viewport,
            traceContext,
            displayEligibility,
            imageReservation: reservation);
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

    internal static PanPreviewImage CaptureProgress(
        AcceptedFrameLifetime lifetime,
        PanPreviewImage previous,
        ViewportSnapshot outputViewport,
        Point previousOffset,
        Point candidateOffset,
        FrameTraceContext? traceContext = null)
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
        using var raster = SKSurface.Create(new SKImageInfo(
            checked((int)Math.Ceiling(size.Width)),
            checked((int)Math.Ceiling(size.Height)),
            SKColorType.Rgba8888,
            SKAlphaType.Premul)) ?? throw new InvalidOperationException("Pan progress surface could not be created.");
        raster.Canvas.Scale((float)outputViewport.Metrics.DeviceScale);
        var width = (float)outputViewport.Metrics.LogicalSize.Width;
        var height = (float)outputViewport.Metrics.LogicalSize.Height;
        CompositeProgress(raster.Canvas, previous.Image, reference.GetBufferedImage(),
            SKRect.Create((float)previousOffset.X, (float)previousOffset.Y, width, height),
            SKRect.Create((float)candidateOffset.X, (float)candidateOffset.Y, width, height));
        raster.Canvas.Flush();
        return new PanPreviewImage(raster.Snapshot(), outputViewport, traceContext);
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
        Action<FrameTraceRecord>? trace = null)
    {
        _preview = preview ?? throw new ArgumentNullException(nameof(preview));
        if (!preview.TryAcquire()) throw new ObjectDisposedException(nameof(preview));
        _offset = offset;
        _traceContext = traceContext;
        _trace = trace;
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
                var featureLookup = FeatureLookupForTesting;
                var feature = featureLookup is null
                    ? context.TryGetFeature<ISkiaSharpApiLeaseFeature>()
                    : featureLookup(context);
                if (feature is null)
                {
                    Trace(FrameTraceStage.Skip, FrameTraceReason.MissingSkia);
                    return;
                }
                using var lease = feature.Lease();
                var canvas = lease.SkCanvas;
                var save = canvas.Save();
                var drawn = false;
                try
                {
                    canvas.ClipRect(SKRect.Create(0, 0, (float)Bounds.Width, (float)Bounds.Height));
                    drawn = _preview.TryDrawIfEligible(() =>
                    {
                        Trace(FrameTraceStage.Draw, FrameTraceReason.Drawn);
                        canvas.DrawImage(
                            _preview.Image,
                            SKRect.Create(
                                (float)(_offset.X - (_preview.Viewport.Metrics.LogicalSize.Width - Bounds.Width) / 2),
                                (float)(_offset.Y - (_preview.Viewport.Metrics.LogicalSize.Height - Bounds.Height) / 2),
                                (float)_preview.Viewport.Metrics.LogicalSize.Width,
                                (float)_preview.Viewport.Metrics.LogicalSize.Height));
                    });
                    if (!drawn) Trace(FrameTraceStage.Skip, FrameTraceReason.Stale);
                }
                finally
                {
                    canvas.RestoreToCount(save);
                }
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
        var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (feature is null) return;
        using var lease = feature.Lease();
        var canvas = lease.SkCanvas;
        var save = canvas.Save();
        try
        {
            canvas.ClipRect(SKRect.Create(0, 0, (float)Bounds.Width, (float)Bounds.Height));
            var imageRect = ImageRect(_preview, _offset, Bounds.Size);
            _preview.TryDrawIfEligible(() => canvas.DrawImage(
                    _preview.Image,
                    SKRect.Create(
                        (float)imageRect.X,
                        (float)imageRect.Y,
                        (float)imageRect.Width,
                        (float)imageRect.Height)));
        }
        finally
        {
            canvas.RestoreToCount(save);
        }
    }

    internal static Rect ImageRect(PanPreviewImage preview, Point offset, Size visibleSize) =>
        new(
            offset.X - (preview.Viewport.Metrics.LogicalSize.Width - visibleSize.Width) / 2,
            offset.Y - (preview.Viewport.Metrics.LogicalSize.Height - visibleSize.Height) / 2,
            preview.Viewport.Metrics.LogicalSize.Width,
            preview.Viewport.Metrics.LogicalSize.Height);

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
