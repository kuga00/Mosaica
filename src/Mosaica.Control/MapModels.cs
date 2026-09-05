using Mosaica.Core;

namespace Mosaica.Control;

public readonly record struct MapCamera
{
    public MapCamera(LngLat center, double zoom)
    {
        var value = new MapCamera(center, zoom, skipValidation: true);
        Validate(value);
        Center = center;
        Zoom = zoom;
    }

    private MapCamera(LngLat center, double zoom, bool skipValidation)
    {
        Center = center;
        Zoom = zoom;
    }

    internal static void Validate(MapCamera value)
    {
        if (!double.IsFinite(value.Center.Longitude)
            || !double.IsFinite(value.Center.Latitude)
            || value.Center.Latitude < -WebMercator.MaxLatitudeDegrees
            || value.Center.Latitude > WebMercator.MaxLatitudeDegrees)
            throw new ArgumentOutOfRangeException(nameof(value), "Map camera center is outside the canonical range.");
        try { _ = WebMercator.Project(value.Center); }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException or OverflowException)
        { throw new ArgumentOutOfRangeException(nameof(value), "Map camera center is not projectable."); }
        if (!double.IsFinite(value.Zoom) || value.Zoom < 0 || value.Zoom > TileId.MaxZoomLevel)
            throw new ArgumentOutOfRangeException(nameof(value), "Map camera zoom is outside the canonical range.");
    }

    public LngLat Center { get; }
    public double Zoom { get; }
}

public readonly record struct MapViewport
{
    public MapViewport(double width, double height, double deviceScale)
    {
        Width = width;
        Height = height;
        DeviceScale = deviceScale;
        Validate(this);
    }

    internal static void Validate(MapViewport value)
    {
        if (!double.IsFinite(value.Width) || value.Width < 0) throw new ArgumentOutOfRangeException(nameof(value), "Map viewport width is invalid.");
        if (!double.IsFinite(value.Height) || value.Height < 0) throw new ArgumentOutOfRangeException(nameof(value), "Map viewport height is invalid.");
        if (!double.IsFinite(value.DeviceScale) || value.DeviceScale <= 0) throw new ArgumentOutOfRangeException(nameof(value), "Map viewport device scale is invalid.");
    }

    public double Width { get; }
    public double Height { get; }
    public double DeviceScale { get; }
}

public sealed class AttributionSnapshot
{
    internal AttributionSnapshot(ulong revision, AttributionResolution resolution)
    {
        Revision = revision;
        ComplianceState = resolution.ComplianceState;
        Entries = resolution.Entries;
        Issues = resolution.Issues;
        CoveredResources = resolution.CoveredResources;
    }

    public ulong Revision { get; }
    public AttributionComplianceState ComplianceState { get; }
    public IReadOnlyList<AttributionEntry> Entries { get; }
    public IReadOnlyList<AttributionIssue> Issues { get; }
    public IReadOnlyList<AttributionResourceKey> CoveredResources { get; }
}

public sealed class MapSnapshot
{
    internal MapSnapshot(ulong revision, bool isRunning, MapCamera camera, MapViewport viewport,
        MapContent? content, IReadOnlyList<string> visibleSourceIds, AttributionSnapshot attribution)
    {
        Revision = revision;
        IsRunning = isRunning;
        Camera = camera;
        Viewport = viewport;
        Content = content;
        VisibleSourceIds = AttributionValidation.Snapshot(visibleSourceIds, nameof(visibleSourceIds));
        Attribution = attribution;
        Overlays = Array.AsReadOnly(Array.Empty<MapOverlay>());
    }

    internal static MapSnapshot Create(ulong revision, bool isRunning, MapCamera camera, MapViewport viewport,
        MapContent? content, IReadOnlyList<string> visibleSourceIds, AttributionSnapshot attribution,
        IReadOnlyList<MapOverlay> overlays) =>
        new(revision, isRunning, camera, viewport, content, visibleSourceIds, attribution)
        { Overlays = overlays ?? throw new ArgumentNullException(nameof(overlays)) };

    public ulong Revision { get; }
    public bool IsRunning { get; }
    public MapCamera Camera { get; }
    public MapViewport Viewport { get; }
    public MapContent? Content { get; }
    public IReadOnlyList<string> VisibleSourceIds { get; }
    public AttributionSnapshot Attribution { get; }
    public IReadOnlyList<MapOverlay> Overlays { get; private init; }

    public MapOverlay? HitTest(Mosaica.Rendering.ScreenPoint point, double tolerance = 0)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) throw new ArgumentOutOfRangeException(nameof(point));
        if (!double.IsFinite(tolerance) || tolerance < 0 || tolerance > 512) throw new ArgumentOutOfRangeException(nameof(tolerance));
        return ProjectedOverlayPlan.Create(this).HitTest(point, tolerance);
    }
}

public sealed class MapSnapshotChangedEventArgs : EventArgs
{
    internal MapSnapshotChangedEventArgs(MapSnapshot previous, MapSnapshot current) { Previous = previous; Current = current; }
    public MapSnapshot Previous { get; }
    public MapSnapshot Current { get; }
}

public sealed class MapFrameInvalidatedEventArgs : EventArgs
{
    public MapFrameInvalidatedEventArgs(ulong revision, ulong sequence) { Revision = revision; Sequence = sequence; }
    public ulong Revision { get; }
    public ulong Sequence { get; }
}

public sealed class MapPresentationFaultedEventArgs : EventArgs
{
    internal MapPresentationFaultedEventArgs(ulong revision, Exception exception) { Revision = revision; Exception = exception ?? throw new ArgumentNullException(nameof(exception)); }
    public ulong Revision { get; }
    public Exception Exception { get; }
}

public sealed class MapCameraRequestedEventArgs : EventArgs
{
    public MapCameraRequestedEventArgs(MapCamera camera, ulong inputSequence) { Camera = camera; InputSequence = inputSequence; }
    public MapCamera Camera { get; }
    public ulong InputSequence { get; }
}

public sealed class MapViewportRequestedEventArgs : EventArgs
{
    public MapViewportRequestedEventArgs(MapViewport viewport, ulong inputSequence) { Viewport = viewport; InputSequence = inputSequence; }
    public MapViewport Viewport { get; }
    public ulong InputSequence { get; }
}

public interface IMapPresentationAdapter : IAsyncDisposable
{
    event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated;
    event EventHandler<MapCameraRequestedEventArgs>? CameraRequested;
    event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested;
    ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken);
    ValueTask StopAsync(CancellationToken cancellationToken);
}
