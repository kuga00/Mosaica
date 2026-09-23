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

    private PanPreviewImage(SKImage image, ViewportSnapshot viewport)
    {
        _image = image;
        Viewport = viewport;
    }

    internal ViewportSnapshot Viewport { get; }

    internal static PanPreviewImage Capture(AcceptedFrameLifetime lifetime, MapSnapshot? snapshot)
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
        using var raster = SKSurface.Create(new SKImageInfo(
            Math.Max(1, (int)Math.Ceiling(size.Width)),
            Math.Max(1, (int)Math.Ceiling(size.Height)),
            SKColorType.Rgba8888,
            SKAlphaType.Premul)) ?? throw new InvalidOperationException("Pan preview surface could not be created.");
        raster.Canvas.Scale((float)viewport.Metrics.DeviceScale);
        raster.Canvas.DrawImage(
            reference.GetBufferedImage(),
            SKRect.Create(0, 0, (float)viewport.Metrics.LogicalSize.Width,
                (float)viewport.Metrics.LogicalSize.Height));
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

        return new PanPreviewImage(
            raster.Snapshot(),
            viewport);
    }

    internal static PanPreviewImage CaptureProgress(
        AcceptedFrameLifetime lifetime,
        PanPreviewImage previous,
        Point previousOffset)
    {
        ArgumentNullException.ThrowIfNull(previous);
        using var reference = lifetime.TryAcquirePresentationReference()
            ?? throw new InvalidOperationException("The frame was retired before pan progress capture.");
        var viewport = reference.Frame.Viewport;
        if (viewport.Metrics != previous.Viewport.Metrics)
            throw new ArgumentException("Pan progress requires matching viewport metrics.", nameof(previous));
        var size = viewport.Metrics.PhysicalSize;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height)
            || size.Width < 1 || size.Height < 1
            || size.Width * size.Height > 64_000_000)
            throw new ArgumentOutOfRangeException(nameof(viewport), "Pan progress backing is too large.");
        using var raster = SKSurface.Create(new SKImageInfo(
            checked((int)Math.Ceiling(size.Width)),
            checked((int)Math.Ceiling(size.Height)),
            SKColorType.Rgba8888,
            SKAlphaType.Premul)) ?? throw new InvalidOperationException("Pan progress surface could not be created.");
        raster.Canvas.Scale((float)viewport.Metrics.DeviceScale);
        var width = (float)viewport.Metrics.LogicalSize.Width;
        var height = (float)viewport.Metrics.LogicalSize.Height;
        CompositeProgress(raster.Canvas, previous.Image, reference.GetBufferedImage(),
            SKRect.Create((float)previousOffset.X, (float)previousOffset.Y, width, height),
            SKRect.Create(0, 0, width, height));
        raster.Canvas.Flush();
        return new PanPreviewImage(raster.Snapshot(), viewport);
    }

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
        image?.Dispose();
    }
}

/// <summary>A lightweight translation of a captured frame during pointer panning.</summary>
internal sealed class PanPreviewDrawOperation : ICustomDrawOperation
{
    private readonly object _gate = new();
    private readonly PanPreviewImage _preview;
    private readonly Point _offset;
    private int _disposed;

    internal PanPreviewDrawOperation(PanPreviewImage preview, Point offset, Size visibleSize)
    {
        _preview = preview ?? throw new ArgumentNullException(nameof(preview));
        if (!preview.TryAcquire()) throw new ObjectDisposedException(nameof(preview));
        _offset = offset;
        Bounds = new Rect(0, 0, visibleSize.Width, visibleSize.Height);
    }

    public Rect Bounds { get; }

    public bool HitTest(Point p) => Bounds.Contains(p);
    public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

    public void Render(ImmediateDrawingContext context)
    {
        lock (_gate)
        {
            if (_disposed != 0) return;
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            var save = canvas.Save();
            try
            {
                canvas.ClipRect(SKRect.Create(0, 0, (float)Bounds.Width, (float)Bounds.Height));
                canvas.DrawImage(
                    _preview.Image,
                    SKRect.Create(
                        (float)(_offset.X - (_preview.Viewport.Metrics.LogicalSize.Width - Bounds.Width) / 2),
                        (float)(_offset.Y - (_preview.Viewport.Metrics.LogicalSize.Height - Bounds.Height) / 2),
                        (float)_preview.Viewport.Metrics.LogicalSize.Width,
                        (float)_preview.Viewport.Metrics.LogicalSize.Height));
            }
            finally
            {
                canvas.RestoreToCount(save);
            }
        }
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
