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
    private readonly SKImage? _geometry;
    internal SKImage Geometry => _geometry ?? throw new InvalidOperationException("A tile scene has no whole-frame image.");
    internal SKImage? Labels { get; }
    internal SkiaTileImageScene.Reference? Scene { get; }
    internal bool IsBackgroundOnly => _geometry is null && Scene is null;

    private PresentationImages() { }

    internal static PresentationImages CreateBackground() => new();

    private PresentationImages(IDisposable reference, SKImage geometry, SKImage? labels)
    { _reference = reference; _geometry = geometry; Labels = labels; }

    private PresentationImages(SkiaTileImageScene.Reference scene, IDisposable? owner = null)
    { _reference = owner ?? scene; Scene = scene; }

    internal static PresentationImages Create(SkiaTileImageScene scene) => new(scene.AcquireReference());
    internal static PresentationImages FromSceneReference(SkiaTileImageScene.Reference reference) => new(reference);

    internal static PresentationImages Borrow(PresentationLifetime<PresentationImages>.Lease lease)
    {
        if (lease.Value.IsBackgroundOnly) { lease.Dispose(); return CreateBackground(); }
        if (lease.Value.Scene is { } scene) return new(scene, lease);
        return new(lease, lease.Value.Geometry, lease.Value.Labels);
    }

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
    internal bool ShowLabels { get; init; } = true;
    internal MapSnapshot? InputSnapshot { get; init; }
    internal LngLat? InputVisualCenter { get; init; }
    internal ProjectedOverlayPlan? OverlayPlan { get; init; }
    internal PanPreviewDisplayEligibility? DrawEligibility { get; init; }
    internal Action<PresentationPacket, PresentationLifetime<PresentationImages>.Lease>? RecordInertiaDrawn { get; init; }
    internal Action<SKCanvas, SizeD>? InertiaBackground { get; init; }
    internal PresentationRect? InertiaSceneCoverage { get; init; }

    internal static ProjectedOverlayPlan? PrepareOverlay(MapSnapshot? snapshot, ViewportSnapshot viewport)
    {
        if (snapshot is null) return null;
        var camera = new MapCamera(WebMercator.Unproject(viewport.Camera.CenterWorld), viewport.Camera.Zoom);
        var metrics = viewport.Metrics;
        var mapViewport = new MapViewport(metrics.LogicalSize.Width, metrics.LogicalSize.Height, metrics.DeviceScale);
        var projected = snapshot.Camera == camera && snapshot.Viewport == mapViewport ? snapshot
            : MapSnapshot.Create(snapshot.Revision, snapshot.IsRunning, camera, mapViewport,
                snapshot.Content, snapshot.VisibleSourceIds, snapshot.Attribution, snapshot.Overlays, snapshot.InputOriginSequence);
        return SkiaOverlayRenderer.CreatePlan(projected);
    }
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
            var plan = PrepareOverlay(overlay, viewport);
            return new(stamp, new(images), source, destination, viewport, overlay, overlay.Attribution, position)
            { OverlayPlan = plan };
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
    internal static Action? BeforeLabelsForTesting { get; set; }
    internal static void Render(PresentationPacket packet,
        PresentationLifetime<PresentationImages>.Lease lease, SKCanvas canvas)
    {
        var save = canvas.Save();
        try
        {
            var size = packet.Position.LogicalSize;
            canvas.ClipRect(SKRect.Create(0, 0, (float)size.Width, (float)size.Height));
            if (lease.Value.IsBackgroundOnly)
            {
                SkiaBackgroundRenderer.DrawOutside(canvas, size, null, packet.InertiaBackground);
                return;
            }
            if (lease.Value.Scene is { } scene)
            {
                var coverage = packet.InertiaSceneCoverage?.ToSkia();
                if (coverage is not null)
                    SkiaBackgroundRenderer.DrawOutside(canvas, size, coverage, packet.InertiaBackground);
                var sceneSave = canvas.Save();
                try
                {
                    // Avalonia already supplies logical→physical DPI; scene.Draw
                    // projects physical coordinates, exactly as the former scene operation.
                    if (coverage is { } area) canvas.ClipRect(area);
                    canvas.Scale((float)(1 / packet.Viewport.Metrics.DeviceScale));
                    scene.Draw(canvas, packet.Viewport);
                }
                finally { canvas.RestoreToCount(sceneSave); }
            }
            else
            {
                SkiaBackgroundRenderer.DrawOutside(canvas, size, packet.Destination.ToSkia(), packet.InertiaBackground);
                canvas.DrawImage(lease.Value.Geometry, packet.Source.ToSkia(), packet.Destination.ToSkia());
                if (packet.ShowLabels && lease.Value.Labels is { } labels)
                {
                    BeforeLabelsForTesting?.Invoke();
                    canvas.DrawImage(labels, packet.Source.ToSkia(), packet.Destination.ToSkia());
                }
            }
            AfterMapForTesting?.Invoke();
            if (packet.Overlay is { } overlay)
            {
                using var surface = SkiaRenderSurface.Borrow(canvas,
                    new SizeD(size.Width * packet.Position.DeviceScale, size.Height * packet.Position.DeviceScale),
                    new PhysicalPoint(0, 0), canvasHasDeviceScale: true);
                if (packet.OverlayPlan is { } plan)
                    SkiaOverlayRenderer.Render(surface, packet.Viewport, plan, overlay.Overlays);
                else SkiaOverlayRenderer.Render(surface, packet.Viewport, overlay);
            }
        }
        finally { canvas.RestoreToCount(save); }
    }
}
