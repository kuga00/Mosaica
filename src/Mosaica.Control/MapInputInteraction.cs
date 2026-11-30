using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Control;

/// <summary>Logical pan state and camera math; capture and presentation belong to the caller.</summary>
internal sealed class MapInputInteraction
{
    private const double WheelStep = 0.25;

    internal object Epoch { get; private set; } = new();
    internal bool IsPanning { get; private set; }

    internal void AdvancePanEpoch() => Epoch = new object();
    internal void ActivatePan() => IsPanning = true;
    internal void EndPan() => IsPanning = false;

    internal static LngLat DragCenter(
        ViewportSnapshot viewport, ScreenPoint previous, ScreenPoint current, bool subtractBeforeAdding)
    {
        var projector = new ScreenProjector(viewport);
        var before = projector.Unproject(previous);
        var after = projector.Unproject(current);
        var center = viewport.Camera.CenterWorld;
        // Keep the original floating-point evaluation order of both adapters.
        return WebMercator.Unproject(subtractBeforeAdding
            ? new WorldXY(center.X + (before.X - after.X), center.Y + (before.Y - after.Y))
            : new WorldXY(center.X + before.X - after.X, center.Y + before.Y - after.Y));
    }

    internal static double RelativeWheelDelta(double delta) => delta * WheelStep;

    internal static double SignBasedWheelZoom(double zoom, int delta) =>
        Math.Clamp(zoom + Math.Sign(delta) * WheelStep, 0, TileId.MaxZoomLevel);

    internal static MapCamera SignBasedWheelCamera(MapSnapshot snapshot, ScreenPoint anchor, int delta)
    {
        var viewport = SnapshotViewport(snapshot);
        var world = new ScreenProjector(viewport).Unproject(anchor);
        var zoom = SignBasedWheelZoom(snapshot.Camera.Zoom, delta);
        var metrics = viewport.Metrics;
        var scale = RenderMath.ComputeWorldPixelsPerMeter(zoom);
        var padding = viewport.Camera.PaddingLogical;
        var anchorX = (metrics.LogicalSize.Width + padding.Left - padding.Right) / 2;
        var anchorY = (metrics.LogicalSize.Height + padding.Top - padding.Bottom) / 2;
        var center = new WorldXY(
            world.X - (anchor.X - anchorX) / scale,
            world.Y + (anchor.Y - anchorY) / scale);
        return new MapCamera(WebMercator.Unproject(center), zoom);
    }

    internal static ViewportSnapshot SnapshotViewport(MapSnapshot snapshot) => new(
        new CameraState(WebMercator.Project(snapshot.Camera.Center), snapshot.Camera.Zoom, 0, Insets.Zero),
        new ViewportMetrics(
            new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height), snapshot.Viewport.DeviceScale));
}
