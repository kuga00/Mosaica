using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Control;

internal readonly record struct TouchCameraBasis(ulong Run, MapSnapshot Snapshot);
internal readonly record struct TouchCameraRequest(TouchCameraBasis Expected, ScreenPoint From, ScreenPoint To, double ZoomDelta);
internal readonly record struct TouchCameraResult(ConditionalCameraOutcome Outcome, TouchCameraBasis Basis);

internal interface IMapTouchCameraInputAdapter
{
    MapTouchCameraInput TouchCameraInput { get; }
}

internal sealed class MapTouchCameraInput
{
    private sealed record Connection(Func<TouchCameraBasis?> Read, Func<ulong, TouchCameraRequest, TouchCameraResult> Send);
    private Connection? _connection;
    internal void Bind(Func<TouchCameraBasis?> read, Func<ulong, TouchCameraRequest, TouchCameraResult> send) =>
        Volatile.Write(ref _connection, new(read, send));
    internal void Unbind() => Volatile.Write(ref _connection, null);
    internal TouchCameraBasis? Read() => Volatile.Read(ref _connection)?.Read();
    internal TouchCameraResult? Submit(ulong sequence, TouchCameraRequest request) =>
        Volatile.Read(ref _connection)?.Send(sequence, request);
}

internal static class MapTouchCamera
{
    internal static MapCamera Apply(MapCamera camera, MapViewport viewport, ScreenPoint from, ScreenPoint to, double zoomDelta,
        MapZoomRange range)
    {
        if (!double.IsFinite(from.X) || !double.IsFinite(from.Y) || !double.IsFinite(to.X)
            || !double.IsFinite(to.Y) || !double.IsFinite(zoomDelta))
            throw new ArgumentOutOfRangeException(nameof(zoomDelta), "The touch anchors and zoom delta must be finite.");
        var zoom = range.Clamp(camera.Zoom + zoomDelta);
        if (from == to) return MapWheelStepCamera.AtZoom(camera, viewport, zoom, from);
        var metrics = new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
        var center = WebMercator.Project(camera.Center);
        var before = new ScreenProjector(new ViewportSnapshot(new CameraState(center, camera.Zoom, 0, Insets.Zero), metrics));
        var after = new ScreenProjector(new ViewportSnapshot(new CameraState(center, zoom, 0, Insets.Zero), metrics));
        var a = before.Unproject(from);
        var b = after.Unproject(to);
        return new(WebMercator.Unproject(new WorldXY(center.X + (a.X - b.X), center.Y + (a.Y - b.Y))), zoom);
    }
}
