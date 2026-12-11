using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Control;

internal readonly record struct WheelCameraVersion(ulong Run, ulong Camera);
internal readonly record struct WheelSteps(int Count, double Remainder);
internal readonly record struct WheelStepRequest(WheelSteps Accumulated, WheelSteps Single,
    WheelCameraVersion? Version, ScreenPoint Anchor)
{
    internal int ExactZoomDelta { get; private init; }

    internal static WheelStepRequest ForDoubleClick(bool shift, ScreenPoint anchor) =>
        new(default, default, null, anchor) { ExactZoomDelta = shift ? -1 : 1 };
}
internal readonly record struct WheelStepResult(bool UsedAccumulated, WheelCameraVersion Version,
    bool Changed, ulong Revision, MapCamera Camera, MapViewport Viewport);

internal interface IMapWheelStepInputAdapter
{
    MapWheelStepInput WheelStepInput { get; }
}

// The handles are installed once by the model; both calls run outside adapter gates.
internal sealed class MapWheelStepInput
{
    private sealed record Connection(Func<WheelCameraVersion?> Read,
        Func<ulong, WheelStepRequest, WheelStepResult?> Send);
    private Connection? _connection;

    internal void Bind(Func<WheelCameraVersion?> read, Func<ulong, WheelStepRequest, WheelStepResult?> send) =>
        Volatile.Write(ref _connection, new Connection(read, send));
    internal void Unbind() => Volatile.Write(ref _connection, null);
    internal bool IsBound => Volatile.Read(ref _connection) is not null;
    internal WheelCameraVersion? ReadVersion() => Volatile.Read(ref _connection)?.Read();
    internal WheelStepResult? Submit(ulong sequence, WheelStepRequest request) =>
        Volatile.Read(ref _connection)?.Send(sequence, request);
}

internal static class MapWheelStepCamera
{
    internal static double Zoom(double current, int steps) => Zoom(current, steps, MapZoomRange.Physical);

    // A range edge off the 0.25 grid is reached exactly: the grid target is clamped to the edge.
    internal static double Zoom(double current, int steps, MapZoomRange range)
    {
        if (steps == 0) return current;
        var scaled = current * 4;
        var nearest = Math.Round(scaled);
        var target = Math.Abs(scaled - nearest) <= 1e-9 * Math.Max(1, scaled)
            ? nearest + steps
            : steps > 0 ? Math.Ceiling(scaled) + steps - 1 : Math.Floor(scaled) + steps + 1;
        return range.Clamp(target / 4);
    }

    internal static MapCamera Apply(MapCamera camera, MapViewport viewport, int steps, ScreenPoint anchor) =>
        Apply(camera, viewport, steps, anchor, MapZoomRange.Physical);

    internal static MapCamera Apply(MapCamera camera, MapViewport viewport, int steps, ScreenPoint anchor,
        MapZoomRange range) =>
        AtZoom(camera, viewport, Zoom(camera.Zoom, steps, range), anchor);

    internal static MapCamera Apply(MapCamera camera, MapViewport viewport, WheelStepRequest request, bool accumulated,
        MapZoomRange range) =>
        request.ExactZoomDelta != 0
            ? AtZoom(camera, viewport, range.Clamp(camera.Zoom + request.ExactZoomDelta), request.Anchor)
            : Apply(camera, viewport, accumulated ? request.Accumulated.Count : request.Single.Count, request.Anchor, range);

    internal static MapCamera AtZoom(MapCamera camera, MapViewport viewport, double zoom, ScreenPoint anchor)
    {
        if (zoom == camera.Zoom) return camera;
        var metrics = new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
        var center = WebMercator.Project(camera.Center);
        var before = new ScreenProjector(new ViewportSnapshot(
            new CameraState(center, camera.Zoom, 0, Insets.Zero), metrics));
        var after = new ScreenProjector(new ViewportSnapshot(
            new CameraState(center, zoom, 0, Insets.Zero), metrics));
        var a = before.Unproject(anchor);
        var b = after.Unproject(anchor);
        return new MapCamera(WebMercator.Unproject(new WorldXY(
            center.X + a.X - b.X, center.Y + a.Y - b.Y)), zoom);
    }
}
