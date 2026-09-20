using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Control;

internal readonly record struct ProjectedOverlayPlanDiagnosticsSnapshot(
    bool Succeeded,
    int ProjectedItemCount,
    int MarkerProjectionCount,
    int LineProjectionCount,
    int PolygonProjectionCount,
    int ReusedItemCount,
    int OmittedItemCount,
    Exception? Failure)
{
    internal static ProjectedOverlayPlanDiagnosticsSnapshot Failed(Exception exception) =>
        new(false, 0, 0, 0, 0, 0, 0, exception);
}

internal sealed class ProjectedOverlayPlan
{
    private const double SafeCoordinate = 16777216;
    private static readonly AsyncLocal<Action<ProjectedOverlayPlanDiagnosticsSnapshot>?>
        DiagnosticsObserver = new();
    private readonly ProjectedOverlay[] _items;
    private readonly IReadOnlyList<ProjectedOverlay> _view;
    private readonly MapCamera _camera;
    private readonly MapViewport _viewport;

    private ProjectedOverlayPlan(
        ProjectedOverlay[] items,
        MapCamera camera,
        MapViewport viewport,
        ProjectedOverlayPlanDiagnosticsSnapshot diagnostics)
    {
        _items = items;
        _view = Array.AsReadOnly(items);
        _camera = camera;
        _viewport = viewport;
        Diagnostics = diagnostics;
    }

    internal IReadOnlyList<ProjectedOverlay> Items => _view;
    internal ProjectedOverlayPlanDiagnosticsSnapshot Diagnostics { get; }

    internal static Action<ProjectedOverlayPlanDiagnosticsSnapshot>? DiagnosticsObserverForTesting
    {
        get => DiagnosticsObserver.Value;
        set => DiagnosticsObserver.Value = value;
    }

    private static readonly AsyncLocal<Action?> BuildStartedObserver = new();

    internal static Action? BuildStartedForTesting
    {
        get => BuildStartedObserver.Value;
        set => BuildStartedObserver.Value = value;
    }

    internal static ProjectedOverlayPlan Create(MapSnapshot snapshot) =>
        (snapshot ?? throw new ArgumentNullException(nameof(snapshot))).GetOverlayPlan();

    internal static ProjectedOverlayPlan Build(MapSnapshot snapshot, ProjectedOverlayPlan? previous)
    {
        BuildStartedObserver.Value?.Invoke();
        if (!TryCreateProjector(snapshot, out var projector))
        {
            return new ProjectedOverlayPlan(
                Array.Empty<ProjectedOverlay>(),
                snapshot.Camera,
                snapshot.Viewport,
                new ProjectedOverlayPlanDiagnosticsSnapshot(
                    true,
                    0,
                    0,
                    0,
                    0,
                    0,
                    snapshot.Overlays.Count,
                    null));
        }

        var ordered = snapshot.Overlays.Select((overlay, index) => (overlay, index))
            .OrderBy(item => item.overlay.ZIndex).ThenBy(item => item.index);
        var projected = new List<ProjectedOverlay>();
        var reused = 0;
        var markerCount = 0;
        var lineCount = 0;
        var polygonCount = 0;
        var omitted = 0;
        var canReuse = previous is not null
            && previous._camera.Equals(snapshot.Camera)
            && previous._viewport.Equals(snapshot.Viewport);
        foreach (var (overlay, index) in ordered)
        {
            if (canReuse
                && RuntimeKindMatches(overlay)
                && previous!.TryGetItem(index, out var candidate)
                && ReferenceEquals(candidate.Source, overlay)
                && candidate.Source.GetType() == overlay.GetType()
                && candidate.Source.Kind == overlay.Kind)
            {
                projected.Add(candidate);
                reused++;
                continue;
            }

            var item = Project(overlay, index, projector!);
            switch (overlay)
            {
                case MapMarker:
                    markerCount++;
                    break;
                case MapPolyline:
                    lineCount++;
                    break;
                case MapPolygon:
                    polygonCount++;
                    break;
            }

            if (item is not null) projected.Add(item);
            else omitted++;
        }
        return new ProjectedOverlayPlan(
            projected.ToArray(),
            snapshot.Camera,
            snapshot.Viewport,
            new ProjectedOverlayPlanDiagnosticsSnapshot(
                true,
                projected.Count,
                markerCount,
                lineCount,
                polygonCount,
                reused,
                omitted,
                null));
    }

    private bool TryGetItem(int snapshotIndex, out ProjectedOverlay item)
    {
        foreach (var candidate in _items)
        {
            if (candidate.SnapshotIndex == snapshotIndex)
            {
                item = candidate;
                return true;
            }
        }

        item = null!;
        return false;
    }

    private static bool RuntimeKindMatches(MapOverlay overlay) => overlay switch
    {
        MapMarker marker => marker.Kind == MapOverlayKind.Marker,
        MapPolyline line => line.Kind == MapOverlayKind.Polyline,
        MapPolygon polygon => polygon.Kind == MapOverlayKind.Polygon,
        _ => false,
    };

    internal MapOverlay? HitTest(ScreenPoint point, double tolerance)
    {
        for (var i = _items.Length - 1; i >= 0; i--)
            if (_items[i].Source.IsVisible && _items[i].Hits(point, tolerance)) return _items[i].Source;
        return null;
    }

    private static ProjectedOverlay? Project(MapOverlay overlay, int index, ScreenProjector projector) => overlay switch
    {
        MapMarker marker when marker.Kind == MapOverlayKind.Marker => ProjectMarker(marker, index, projector),
        MapPolyline line when line.Kind == MapOverlayKind.Polyline => ProjectedLine.TryCreate(line, index, Project(line.Points, projector)),
        MapPolygon polygon when polygon.Kind == MapOverlayKind.Polygon => ProjectedPolygon.TryCreate(polygon, index,
            Project(polygon.Exterior, projector), polygon.Holes.Select(ring => Project(ring, projector)).ToArray()),
        MapMarker or MapPolyline or MapPolygon => throw new InvalidOperationException("Overlay kind does not match its runtime type."),
        _ => throw new InvalidOperationException("Unknown overlay runtime type."),
    };

    private static ProjectedMarker? ProjectMarker(MapMarker marker, int index, ScreenProjector projector)
    {
        if (!TryProject(marker.Position, projector, out var point)) return null;
        var radius = marker.Diameter / 2 + (marker.StrokeColor is null ? 0 : marker.StrokeWidth / 2);
        var (dx, dy) = marker.Anchor switch
        {
            MapMarkerAnchor.Center => (0d, 0d),
            MapMarkerAnchor.Top => (0d, radius),
            MapMarkerAnchor.TopRight => (-radius, radius),
            MapMarkerAnchor.Right => (-radius, 0d),
            MapMarkerAnchor.BottomRight => (-radius, -radius),
            MapMarkerAnchor.Bottom => (0d, -radius),
            MapMarkerAnchor.BottomLeft => (radius, -radius),
            MapMarkerAnchor.Left => (radius, 0d),
            MapMarkerAnchor.TopLeft => (radius, radius),
            _ => throw new ArgumentOutOfRangeException(nameof(marker)),
        };
        var center = new ScreenPoint(point.X + dx, point.Y + dy);
        return InEnvelope(center.X - radius, center.Y - radius) && InEnvelope(center.X + radius, center.Y + radius)
            ? new ProjectedMarker(marker, index, center, radius) : null;
    }

    private static ScreenPoint[]? Project(IReadOnlyList<LngLat> points, ScreenProjector projector)
    {
        var result = new ScreenPoint[points.Count];
        for (var i = 0; i < result.Length; i++)
        {
            if (!TryProject(points[i], projector, out result[i])) return null;
        }
        return result;
    }

    private static bool TryCreateProjector(MapSnapshot snapshot, out ScreenProjector? projector)
    {
        try
        {
            var camera = new CameraState(WebMercator.Project(snapshot.Camera.Center), snapshot.Camera.Zoom, 0, Insets.Zero);
            var metrics = new ViewportMetrics(new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height), snapshot.Viewport.DeviceScale);
            projector = new ScreenProjector(new ViewportSnapshot(camera, metrics));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException or OverflowException)
        {
            projector = null;
            return false;
        }
    }

    private static bool TryProject(LngLat point, ScreenProjector projector, out ScreenPoint screen)
    {
        try
        {
            screen = projector.Project(new RenderInputPoint.World(WebMercator.Project(point)));
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException or OverflowException)
        {
            screen = default;
            return false;
        }
        return InEnvelope(screen.X, screen.Y);
    }

    private static bool InEnvelope(double x, double y) =>
        double.IsFinite(x) && double.IsFinite(y) && Math.Abs(x) <= SafeCoordinate && Math.Abs(y) <= SafeCoordinate;
}

internal abstract class ProjectedOverlay
{
    protected ProjectedOverlay(MapOverlay source, int snapshotIndex) { Source = source; SnapshotIndex = snapshotIndex; }
    internal MapOverlay Source { get; }
    internal int SnapshotIndex { get; }
    internal abstract bool Hits(ScreenPoint point, double tolerance);

    protected static double SegmentDistanceSquared(ScreenPoint p, ScreenPoint a, ScreenPoint b)
    {
        var dx = b.X - a.X; var dy = b.Y - a.Y;
        if (dx == 0 && dy == 0) return DistanceSquared(p, a);
        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / (dx * dx + dy * dy), 0, 1);
        return DistanceSquared(p, new ScreenPoint(a.X + t * dx, a.Y + t * dy));
    }

    protected static double DistanceSquared(ScreenPoint a, ScreenPoint b)
    { var x = a.X - b.X; var y = a.Y - b.Y; return x * x + y * y; }

    protected static bool BoundaryHit(ScreenPoint point, IReadOnlyList<ScreenPoint> ring, double width)
    {
        var limit = width * width;
        for (var i = 0; i < ring.Count; i++)
            if (SegmentDistanceSquared(point, ring[i], ring[(i + 1) % ring.Count]) <= limit) return true;
        return false;
    }
}

internal sealed class ProjectedMarker : ProjectedOverlay
{
    internal ProjectedMarker(MapMarker source, int index, ScreenPoint center, double radius) : base(source, index)
    { Center = center; Radius = radius; }
    internal ScreenPoint Center { get; }
    internal double Radius { get; }
    internal override bool Hits(ScreenPoint point, double tolerance) => DistanceSquared(point, Center) <= Math.Pow(Radius + tolerance, 2);
}

internal sealed class ProjectedLine : ProjectedOverlay
{
    private readonly ScreenPoint[] _points;
    private readonly IReadOnlyList<ScreenPoint> _view;
    private ProjectedLine(MapPolyline source, int index, ScreenPoint[] points) : base(source, index)
    { _points = points; _view = Array.AsReadOnly(points); }
    internal IReadOnlyList<ScreenPoint> Points => _view;
    internal static ProjectedLine? TryCreate(MapPolyline source, int index, ScreenPoint[]? points) => points is null ? null : new(source, index, points);
    internal override bool Hits(ScreenPoint point, double tolerance)
    {
        var limit = Math.Pow(((MapPolyline)Source).Width / 2 + tolerance, 2);
        for (var i = 1; i < _points.Length; i++) if (SegmentDistanceSquared(point, _points[i - 1], _points[i]) <= limit) return true;
        return false;
    }
}

internal sealed class ProjectedPolygon : ProjectedOverlay
{
    private readonly ScreenPoint[] _exterior;
    private readonly ScreenPoint[][] _holes;
    private readonly IReadOnlyList<ScreenPoint> _exteriorView;
    private readonly IReadOnlyList<IReadOnlyList<ScreenPoint>> _holesView;
    private ProjectedPolygon(MapPolygon source, int index, ScreenPoint[] exterior, ScreenPoint[][] holes) : base(source, index)
    {
        _exterior = exterior;
        _holes = holes;
        _exteriorView = Array.AsReadOnly(exterior);
        _holesView = Array.AsReadOnly(holes.Select(ring => (IReadOnlyList<ScreenPoint>)Array.AsReadOnly(ring)).ToArray());
    }
    internal IReadOnlyList<ScreenPoint> Exterior => _exteriorView;
    internal IReadOnlyList<IReadOnlyList<ScreenPoint>> Holes => _holesView;
    internal static ProjectedPolygon? TryCreate(MapPolygon source, int index, ScreenPoint[]? exterior, ScreenPoint[]?[] holes)
        => exterior is null || holes.Any(ring => ring is null) ? null : new(source, index, exterior, holes.Select(ring => ring!).ToArray());
    internal override bool Hits(ScreenPoint point, double tolerance)
    {
        var polygon = (MapPolygon)Source;
        var boundary = tolerance + (polygon.OutlineColor is null ? 0 : polygon.OutlineWidth / 2);
        if (BoundaryHit(point, _exterior, boundary) || _holes.Any(ring => BoundaryHit(point, ring, boundary))) return true;
        var inside = Contains(point, _exterior);
        foreach (var hole in _holes) if (Contains(point, hole)) inside = !inside;
        return inside;
    }

    private static bool Contains(ScreenPoint point, IReadOnlyList<ScreenPoint> ring)
    {
        var inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            var a = ring[i]; var b = ring[j];
            if ((a.Y > point.Y) != (b.Y > point.Y)
                && point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }
}
