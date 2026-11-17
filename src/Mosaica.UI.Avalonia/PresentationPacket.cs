using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

internal readonly record struct PresentationRect(double X, double Y, double Width, double Height)
{
    internal SKRect ToSkia() => SKRect.Create((float)X, (float)Y, (float)Width, (float)Height);
}

// Owns existing image references, not copies of their pixels. Images are borrowed
// only while the containing lifetime's owner or a render lease is alive.
internal sealed class PresentationImages : IDisposable
{
    private IDisposable? _reference;
    internal SKImage Geometry { get; }
    internal SKImage? Labels { get; }

    private PresentationImages(IDisposable reference, SKImage geometry, SKImage? labels)
    { _reference = reference; Geometry = geometry; Labels = labels; }

    internal static PresentationImages? TryCreate(AcceptedFrameLifetime lifetime)
    {
        var reference = lifetime.TryAcquirePresentationReference();
        if (reference is null) return null;
        try
        {
            if (reference.TryGetReadyImages(out var geometry, out var labels))
                return new(reference, geometry!, labels);
        }
        catch { reference.Dispose(); throw; }
        reference.Dispose();
        return null;
    }

    internal static PresentationImages? TryCreate(PanPreviewImage preview)
    {
        if (!preview.TryAcquire()) return null;
        try { return new(preview, preview.Image, null); }
        catch { preview.Dispose(); throw; }
    }

    public void Dispose() => Interlocked.Exchange(ref _reference, null)?.Dispose();
}

// MapSnapshot is immutable. A preview with baked-in overlays must have null here:
// it must not draw a second overlay pass over the captured one.
internal sealed record PresentationPacket(
    PresentationStamp Stamp,
    PresentationLifetime<PresentationImages> Images,
    PresentationRect Source,
    PresentationRect Destination,
    ViewportSnapshot Viewport,
    MapSnapshot? Overlay,
    AttributionSnapshot Attribution,
    PresentationPosition Position)
{
    // Prepare overlays before publication. A preparation failure must not replace
    // the selected packet; the caller gets no candidate and retains the old one.
    internal static PresentationPacket? TryCreate(AcceptedFrameLifetime lifetime,
        PresentationStamp stamp, PresentationRect source, PresentationRect destination,
        ViewportSnapshot viewport, MapSnapshot overlay, PresentationPosition position)
    {
        var images = PresentationImages.TryCreate(lifetime);
        if (images is null) return null;
        try
        {
            _ = SkiaOverlayRenderer.CreatePlan(overlay);
            return new(stamp, new(images), source, destination, viewport, overlay, overlay.Attribution, position);
        }
        catch { images.Dispose(); throw; }
    }

    internal static PresentationPacket? TryCreate(PanPreviewImage preview, PresentationStamp stamp,
        PresentationRect source, PresentationRect destination, ViewportSnapshot viewport,
        AttributionSnapshot attribution, PresentationPosition position)
    {
        var images = PresentationImages.TryCreate(preview);
        return images is null ? null : new(stamp, new(images), source, destination,
            viewport, null, attribution, position); // captured preview already contains its overlays
    }
}

// This renderer deliberately knows nothing about Avalonia's drawing context.
internal static class PresentationRenderer
{
    internal static Action? AfterMapForTesting { get; set; }
    internal static void Render(PresentationPacket packet,
        PresentationLifetime<PresentationImages>.Lease lease, SKCanvas canvas)
    {
        var save = canvas.Save();
        try
        {
            var size = packet.Position.LogicalSize;
            canvas.ClipRect(SKRect.Create(0, 0, (float)size.Width, (float)size.Height));
            canvas.DrawImage(lease.Value.Geometry, packet.Source.ToSkia(), packet.Destination.ToSkia());
            if (lease.Value.Labels is { } labels)
                canvas.DrawImage(labels, packet.Source.ToSkia(), packet.Destination.ToSkia());
            AfterMapForTesting?.Invoke();
            if (packet.Overlay is { } overlay)
            {
                using var surface = SkiaRenderSurface.Borrow(canvas,
                    new SizeD(size.Width * packet.Position.DeviceScale, size.Height * packet.Position.DeviceScale),
                    new PhysicalPoint(0, 0), canvasHasDeviceScale: true);
                SkiaOverlayRenderer.Render(surface, packet.Viewport, overlay);
            }
        }
        finally { canvas.RestoreToCount(save); }
    }
}
