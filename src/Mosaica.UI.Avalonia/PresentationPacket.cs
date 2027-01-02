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

internal readonly record struct WheelOverlayTransform(ulong Input, float ScaleX, float ScaleY, float X, float Y)
{
    internal MapSnapshot? Target { get; init; }
    internal PanPreviewDisplayEligibility? Eligibility { get; init; }

    internal static WheelOverlayTransform? TryCreate(PresentationPacket basis, PresentationRect source,
        PresentationRect destination, ulong input)
    {
        var s0 = basis.Source;
        var d0 = basis.Destination;
        if (s0.Width <= 0 || s0.Height <= 0 || d0.Width <= 0 || d0.Height <= 0
            || source.Width <= 0 || source.Height <= 0 || destination.Width <= 0 || destination.Height <= 0)
            return null;
        var dx = destination.Width / source.Width;
        var dy = destination.Height / source.Height;
        var sx = s0.Width / d0.Width * dx;
        var sy = s0.Height / d0.Height * dy;
        var x = (float)(destination.X + (s0.X - source.X) * dx - d0.X * sx);
        var y = (float)(destination.Y + (s0.Y - source.Y) * dy - d0.Y * sy);
        var fx = (float)sx;
        var fy = (float)sy;
        return float.IsFinite(fx) && float.IsFinite(fy) && fx > 0 && fy > 0
            && float.IsFinite(x) && float.IsFinite(y) ? new(input, fx, fy, x, y) : null;
    }
}

// Owns existing image references, not copies of their pixels. Images are borrowed
// only while the containing lifetime's owner or a render lease is alive.
internal sealed class PresentationImages : IDisposable
{
    private IDisposable? _reference;
    private readonly SKImage? _geometry;
    internal SKImage Geometry => _geometry ?? throw new InvalidOperationException("A tile scene has no whole-frame image.");
    internal SKImage? Labels { get; }
    internal PanPreviewImage? SourcePreview { get; private init; }
    private RetainedImageBudget.Reservation? FrameReservation { get; init; }
    internal RetainedImageBudget.Reservation? ImageReservation => SourcePreview?.ImageReservation ?? FrameReservation;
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
        return new(lease, lease.Value.Geometry, lease.Value.Labels)
        { SourcePreview = lease.Value.SourcePreview, FrameReservation = lease.Value.FrameReservation };
    }

    internal static PresentationImages? TryCreate(AcceptedFrameLifetime lifetime)
    {
        var reference = lifetime.TryAcquirePresentationReference();
        if (reference is null) return null;
        try
        {
            if (reference.TryGetReadyImages(out var geometry, out var labels))
                return new(reference, geometry!, labels) { FrameReservation = lifetime.ImageReservation };
        }
        catch { reference.Dispose(); throw; }
        reference.Dispose();
        return null;
    }

    internal static PresentationImages? TryCreate(PanPreviewImage preview)
    {
        if (!preview.TryAcquire()) return null;
        try { return new(preview, preview.Image, null) { SourcePreview = preview }; }
        catch { preview.Dispose(); throw; }
    }

    public void Dispose() => Interlocked.Exchange(ref _reference, null)?.Dispose();
}

// Raster pixels and the immutable overlay pass are published together.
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
    internal MapLoadDrawTicket? LoadTicket { get; init; }
    internal DisplayedHitTicket? HitTicket { get; init; }
    internal DisplayedRasterLocation? RasterLocation { get; init; }
    internal ViewportSnapshot? RasterViewport { get; init; }
    internal bool ShowLabels { get; init; } = true;
    internal bool VisualOnly { get; init; }
    internal ulong? CompleteFrameInput { get; init; }
    internal MapSnapshot? InputSnapshot { get; init; }
    internal LngLat? InputVisualCenter { get; init; }
    internal ProjectedOverlayPlan? OverlayPlan { get; init; }
    internal ScreenPoint OverlayOffset { get; init; }
    internal bool IsWheelPreview { get; init; }
    internal WheelOverlayTransform? WheelOverlay { get; init; }
    internal IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? MarkerImages { get; init; }
    internal PanPreviewDisplayEligibility? DrawEligibility { get; init; }
    internal Action<PresentationPacket, PresentationLifetime<PresentationImages>.Lease>? RecordInertiaDrawn { get; init; }
    internal Action<SKCanvas, SizeD>? InertiaBackground { get; init; }
    internal PresentationRect? InertiaSceneCoverage { get; init; }
    // Set only by the UI on a frame rendered for the confirmed camera of an
    // input hold generation. It is never evidence for hits or formal draws.
    internal PresentationHoldReplacement? HoldReplacement { get; init; }
    // The hold generation an existing wheel/pan/inertia path made this
    // provisional image for. It may show during that hold; never evidence.
    internal long? HoldProvisional { get; init; }
    // The revocable right of the existing path that proved this provisional
    // image (ready display, wheel, pan preview, inertia). Required with the mark.
    internal PanPreviewDisplayEligibility? HoldProvisionalEligibility { get; init; }
    // A provisional image of the wheel that stopped inertia (QUAL-08). It
    // shows only within its own hold generation: the next generation never
    // borrows it as the held map, unlike the other provisional images.
    internal bool HoldProvisionalStaysInGeneration { get; init; }

    internal bool IsFormalFrame => !VisualOnly && RasterViewport is not null && !IsWheelPreview && WheelOverlay is null;

    internal bool CoversMap(PresentationImages images)
    {
        if (images.IsBackgroundOnly) return false;
        var area = images.Scene is null ? Destination : InertiaSceneCoverage;
        return area is not { } rect || (rect.Width > 0 && rect.Height > 0
            && rect.X < Position.LogicalSize.Width && rect.X + rect.Width > 0
            && rect.Y < Position.LogicalSize.Height && rect.Y + rect.Height > 0);
    }

    // Both temporary handoffs use the same screen translation and world copy.
    // This copies presentation metadata only; the last actual draw is unchanged.
    internal PresentationPacket? MoveInertiaImage(WorldXY requestedCenter) =>
        WheelOverlay is not null ? null : Translate(requestedCenter);

    // A held map-only image: the overlay pass (including a wheel overlay) is
    // dropped, never moved with the raster.
    internal PresentationPacket? MoveMapOnly(WorldXY requestedCenter) =>
        (this with { Overlay = null, OverlayPlan = null, WheelOverlay = null }).Translate(requestedCenter);

    private PresentationPacket? Translate(WorldXY requestedCenter)
    {
        var source = Viewport;
        var worldWidth = 2 * WebMercator.WorldExtentMeters;
        var center = new WorldXY(requestedCenter.X - Math.Round((requestedCenter.X - source.Camera.CenterWorld.X) / worldWidth)
            * worldWidth, requestedCenter.Y);
        var camera = new CameraState(center, source.Camera.Zoom, source.Camera.BearingDegrees,
            source.Camera.PaddingLogical);
        var target = new ViewportSnapshot(camera, source.Metrics);
        if (!RetainedImageTransform.TryCreate(source, target, out var move)) return null;
        PresentationRect Shift(PresentationRect rect) =>
            rect with { X = rect.X + move.Destination.X, Y = rect.Y + move.Destination.Y };
        return this with
        {
            Viewport = target,
            Position = Position with { Center = center },
            Destination = Shift(Destination),
            OverlayOffset = new(OverlayOffset.X + move.Destination.X, OverlayOffset.Y + move.Destination.Y),
            InertiaSceneCoverage = InertiaSceneCoverage is { } area ? Shift(area) : null,
        };
    }

    internal PresentationPacket WithOverlay(MapSnapshot? snapshot) =>
        this with
        {
            Overlay = snapshot,
            OverlayOffset = default,
            OverlayPlan = PrepareOverlay(snapshot, Viewport, OverlayPlan),
            MarkerImages = ReferenceEquals(Overlay?.Overlays, snapshot?.Overlays)
                ? MarkerImages : SkiaMarkerAdornments.CaptureImages(snapshot?.Overlays),
        };

    internal static ProjectedOverlayPlan? PrepareOverlay(MapSnapshot? snapshot, ViewportSnapshot viewport,
        ProjectedOverlayPlan? previous = null)
    {
        if (snapshot is null) return null;
        var camera = new MapCamera(WebMercator.Unproject(viewport.Camera.CenterWorld), viewport.Camera.Zoom);
        var metrics = viewport.Metrics;
        var mapViewport = new MapViewport(metrics.LogicalSize.Width, metrics.LogicalSize.Height, metrics.DeviceScale);
        var projected = snapshot.Camera == camera && snapshot.Viewport == mapViewport ? snapshot
            : MapSnapshot.CreateWithReuseCandidate(snapshot.Revision, snapshot.IsRunning, camera, mapViewport,
                snapshot.Content, snapshot.VisibleSourceIds, snapshot.Attribution, snapshot.Overlays, previous, snapshot.ZoomRange);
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
            { OverlayPlan = plan, MarkerImages = SkiaMarkerAdornments.CaptureImages(overlay.Overlays) };
        }
        catch { images.Dispose(); throw; }
    }

    internal static PresentationPacket? TryCreate(PanPreviewImage preview, PresentationStamp stamp,
        PresentationRect source, PresentationRect destination, ViewportSnapshot viewport,
        AttributionSnapshot attribution, PresentationPosition position)
    {
        var images = PresentationImages.TryCreate(preview);
        return images is null ? null : new(stamp, new(images), source, destination,
            viewport, null, attribution, position);
    }
}

// This renderer deliberately knows nothing about Avalonia's drawing context.
internal static class PresentationRenderer
{
    internal static Action? AfterMapForTesting { get; set; }
    internal static Action? BeforeLabelsForTesting { get; set; }
    internal static void Render(PresentationPacket packet,
        PresentationLifetime<PresentationImages>.Lease lease, SKCanvas canvas, List<DrawnOverlay>? drawnOverlays = null)
    {
        var save = canvas.Save();
        try
        {
            var size = packet.Position.LogicalSize;
            canvas.ClipRect(SKRect.Create(0, 0, (float)size.Width, (float)size.Height));
            if (lease.Value.IsBackgroundOnly)
            {
                SkiaBackgroundRenderer.DrawOutside(canvas, size, null, packet.InertiaBackground);
                canvas.Translate((float)packet.OverlayOffset.X, (float)packet.OverlayOffset.Y);
                RenderOverlay(packet.Overlay, packet.OverlayPlan, packet.MarkerImages, canvas, packet.WheelOverlay, drawnOverlays);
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
            canvas.Translate((float)packet.OverlayOffset.X, (float)packet.OverlayOffset.Y);
            RenderOverlay(packet.Overlay, packet.OverlayPlan, packet.MarkerImages, canvas, packet.WheelOverlay, drawnOverlays);
        }
        finally { canvas.RestoreToCount(save); }
    }

    internal static void RenderOverlay(MapSnapshot? overlay, ProjectedOverlayPlan? plan,
        IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? images, SKCanvas canvas,
        WheelOverlayTransform? transform = null, List<DrawnOverlay>? drawn = null)
    {
        if (overlay is null) return;
        if (transform is { } wheel && plan is not null)
            SkiaOverlayRenderer.RenderWheelCompositionOverlay(canvas, plan, overlay.Overlays,
                drawn, images, wheel.ScaleX, wheel.ScaleY, wheel.X, wheel.Y);
        else
            SkiaOverlayRenderer.RenderCompositionOverlay(canvas,
                plan ?? SkiaOverlayRenderer.CreatePlan(overlay), overlay.Overlays, drawn, images);
    }
}
