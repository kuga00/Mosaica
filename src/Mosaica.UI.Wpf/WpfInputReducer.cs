using System.Windows;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.UI.Wpf;

/// <summary>
/// Pure input-to-request reducer.  It contains no WPF event wiring, mouse
/// capture, or adapter calls; the bridge supplies normalized event values and
/// receives value objects to submit.
/// </summary>
internal sealed class WpfInputReducer
{
    private bool _dragging;
    private Point _lastPointer;

    internal bool IsDragging => _dragging;

    internal bool BeginDrag(Point pointer)
    {
        _dragging = true;
        _lastPointer = pointer;
        return true;
    }

    internal void EndDrag() => _dragging = false;

    internal bool TryReduceDrag(MapSnapshot snapshot, Point current, out MapCamera camera)
    {
        camera = default;
        if (!_dragging || current == _lastPointer) return false;
        var viewport = ToViewport(snapshot);
        var projector = new ScreenProjector(viewport);
        var before = projector.Unproject(new ScreenPoint(_lastPointer.X, _lastPointer.Y));
        var after = projector.Unproject(new ScreenPoint(current.X, current.Y));
        var world = projector.Viewport.Camera.CenterWorld;
        var center = new WorldXY(
            world.X + (before.X - after.X),
            world.Y + (before.Y - after.Y));
        camera = new MapCamera(WebMercator.Unproject(center), snapshot.Camera.Zoom);
        _lastPointer = current;
        return true;
    }

    internal bool TryReduceWheel(
        MapSnapshot snapshot,
        Point pointer,
        int delta,
        out MapCamera camera)
    {
        camera = default;
        if (delta == 0) return false;
        var viewport = ToViewport(snapshot);
        var projector = new ScreenProjector(viewport);
        var world = projector.Unproject(new ScreenPoint(pointer.X, pointer.Y));
        var zoom = WheelZoom(snapshot.Camera.Zoom, delta);
        var metrics = viewport.Metrics;
        var scale = RenderMath.ComputeWorldPixelsPerMeter(zoom);
        var padding = viewport.Camera.PaddingLogical;
        var anchorX = (metrics.LogicalSize.Width + padding.Left - padding.Right) / 2;
        var anchorY = (metrics.LogicalSize.Height + padding.Top - padding.Bottom) / 2;
        var center = new WorldXY(
            world.X - (pointer.X - anchorX) / scale,
            world.Y + (pointer.Y - anchorY) / scale);
        camera = new MapCamera(WebMercator.Unproject(center), zoom);
        return true;
    }

    internal static double WheelZoom(double currentZoom, int delta) =>
        Math.Clamp(currentZoom + Math.Sign(delta) * 0.25, 0, TileId.MaxZoomLevel);

    private static ViewportSnapshot ToViewport(MapSnapshot snapshot) => new(
        new CameraState(WebMercator.Project(snapshot.Camera.Center), snapshot.Camera.Zoom, 0, Insets.Zero),
        new ViewportMetrics(
            new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height),
            snapshot.Viewport.DeviceScale));
}
