using System.Runtime.ExceptionServices;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

internal static class SkiaOverlayRenderer
{
    private static readonly AsyncLocal<SkiaOverlayRendererTestHooks?> TestHooks = new();
    private static readonly AsyncLocal<Action<SkiaOverlayProjectionDiagnosticsSnapshot>?>
        ProjectionDiagnosticsObserver = new();

    internal static SkiaOverlayRendererTestHooks? HooksForTesting
    {
        get => TestHooks.Value;
        set => TestHooks.Value = value;
    }

    internal static Action<SkiaOverlayProjectionDiagnosticsSnapshot>? ProjectionDiagnosticsForTesting
    {
        get => ProjectionDiagnosticsObserver.Value;
        set
        {
            ProjectionDiagnosticsObserver.Value = value;
            ProjectedOverlayPlan.DiagnosticsObserverForTesting = value is null
                ? null
                : snapshot => value(new SkiaOverlayProjectionDiagnosticsSnapshot(
                    snapshot.Succeeded,
                    snapshot.ProjectedItemCount,
                    snapshot.MarkerProjectionCount,
                    snapshot.LineProjectionCount,
                    snapshot.PolygonProjectionCount,
                    snapshot.ReusedItemCount,
                    snapshot.OmittedItemCount,
                    snapshot.Failure));
        }
    }

    internal static ProjectedOverlayPlan CreatePlan(MapSnapshot snapshot) =>
        ProjectedOverlayPlan.Create(snapshot ?? throw new ArgumentNullException(nameof(snapshot)));

    internal static void Render(SkiaRenderSurface surface, ViewportSnapshot viewport, MapSnapshot snapshot) =>
        Render(surface, viewport, CreatePlan(snapshot), snapshot.Overlays);

    /// <summary>Projects overlays into a capture raster, without changing the accepted snapshot or canvas matrix.</summary>
    internal static void RenderAtViewport(SkiaRenderSurface surface, ViewportSnapshot viewport, MapSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (viewport.Camera.BearingDegrees != 0 || !viewport.Camera.PaddingLogical.Equals(Insets.Zero))
            throw new ArgumentException("Overlay capture requires a north-up viewport without padding.", nameof(viewport));
        // Project(MaxLatitude) can exceed the mathematical extent by a few nanometres.
        // Permit only that round-off, not Unproject's otherwise silent latitude clamp.
        if (Math.Abs(viewport.Camera.CenterWorld.Y) > WebMercator.WorldExtentMeters + 1e-7)
            throw new ArgumentOutOfRangeException(nameof(viewport), "Overlay capture center is outside the Mercator latitude range.");
        var center = WebMercator.Unproject(viewport.Camera.CenterWorld);
        // At the validated latitude boundary, inverse projection can round a
        // few ulps beyond MapCamera's canonical degrees range.
        center = new LngLat(center.Longitude, Math.Clamp(center.Latitude,
            -WebMercator.MaxLatitudeDegrees, WebMercator.MaxLatitudeDegrees));
        var projectedSnapshot = MapSnapshot.Create(snapshot.Revision, snapshot.IsRunning,
            new MapCamera(center, viewport.Camera.Zoom),
            new MapViewport(viewport.Metrics.LogicalSize.Width, viewport.Metrics.LogicalSize.Height,
                viewport.Metrics.DeviceScale), snapshot.Content, snapshot.VisibleSourceIds, snapshot.Attribution,
            snapshot.Overlays, snapshot.InputOriginSequence);
        Render(surface, viewport, CreatePlan(projectedSnapshot), snapshot.Overlays);
    }

    internal static void Render(
        SkiaRenderSurface surface,
        ViewportSnapshot viewport,
        ProjectedOverlayPlan plan,
        IReadOnlyList<MapOverlay>? capturedOverlays = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(plan);
        if (capturedOverlays is not null)
            HooksForTesting?.CapturedOverlaysObserved?.Invoke(capturedOverlays);
        if (plan.Items.Count == 0)
        {
            HooksForTesting?.StageObserved?.Invoke("Empty");
            return;
        }

        using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);
        if (frame.IsNoOp) return;

        var hooks = HooksForTesting;
        SkiaOverlayDrawResourceScope? resources = null;
        ExceptionDispatchInfo? bodyException = null;
        Exception? cleanupException = null;
        try
        {
            resources = new SkiaOverlayDrawResourceScope(hooks);
            hooks?.StageObserved?.Invoke("Overlay");
            foreach (var item in plan.Items)
            {
                if (!item.Source.IsVisible) continue;
                switch (item)
                {
                    case ProjectedMarker marker:
                        DrawMarker(frame, marker, resources);
                        break;
                    case ProjectedLine line:
                        DrawLine(frame, line, resources);
                        break;
                    case ProjectedPolygon polygon:
                        DrawPolygon(frame, polygon, resources);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown projected overlay type.");
                }
            }
        }
        catch (Exception exception)
        {
            bodyException = ExceptionDispatchInfo.Capture(exception);
        }
        finally
        {
            cleanupException = resources?.DisposeAndCapture();
            try
            {
                hooks?.ResourceDiagnosticsObserved?.Invoke(resources?.Diagnostics ?? default);
            }
            catch
            {
                // Diagnostics are observational only and must never affect rendering.
            }
        }

        var finalException = bodyException?.SourceException ?? cleanupException;
        if (finalException is null) return;

        try
        {
            hooks?.FaultObserved?.Invoke(finalException);
        }
        catch
        {
            // Fault reporting must not replace the original body/cleanup exception.
        }

        ExceptionDispatchInfo.Capture(finalException).Throw();
    }

    private static void DrawMarker(
        SkiaRenderFrame frame,
        ProjectedMarker projected,
        SkiaOverlayDrawResourceScope resources)
    {
        var marker = (MapMarker)projected.Source;
        var path = resources.BeginItem();
        path.AddCircle(ToFloat(projected.Center.X), ToFloat(projected.Center.Y),
            ToFloat(marker.Diameter / 2));
        var fill = resources.GetPaint(marker.FillColor, 1, SKPaintStyle.Fill, 0,
            SKStrokeCap.Butt, SKStrokeJoin.Miter, "MarkerFill");
        resources.Draw(frame, path, fill, "MarkerFill");
        if (marker.StrokeColor is { } stroke)
        {
            var outline = resources.GetPaint(stroke, 1, SKPaintStyle.Stroke, marker.StrokeWidth,
                SKStrokeCap.Butt, SKStrokeJoin.Miter, "MarkerStroke");
            resources.Draw(frame, path, outline, "MarkerStroke");
        }
    }

    private static void DrawLine(
        SkiaRenderFrame frame,
        ProjectedLine projected,
        SkiaOverlayDrawResourceScope resources)
    {
        var line = (MapPolyline)projected.Source;
        var path = resources.BeginItem();
        AddOpenPath(path, projected.Points);
        var paint = resources.GetPaint(line.Color, line.Opacity, SKPaintStyle.Stroke, line.Width,
            Cap(line.LineCap), Join(line.LineJoin), "PolylineStroke");
        resources.Draw(frame, path, paint, "PolylineStroke");
    }

    private static void DrawPolygon(
        SkiaRenderFrame frame,
        ProjectedPolygon projected,
        SkiaOverlayDrawResourceScope resources)
    {
        var polygon = (MapPolygon)projected.Source;
        var path = resources.BeginItem();
        path.FillType = SKPathFillType.EvenOdd;
        AddRing(path, projected.Exterior);
        foreach (var hole in projected.Holes) AddRing(path, hole);
        var fill = resources.GetPaint(polygon.FillColor, polygon.FillOpacity, SKPaintStyle.Fill, 0,
            SKStrokeCap.Butt, SKStrokeJoin.Miter, "PolygonFill");
        resources.Draw(frame, path, fill, "PolygonFill");
        if (polygon.OutlineColor is { } outline)
        {
            var paint = resources.GetPaint(outline, polygon.OutlineOpacity, SKPaintStyle.Stroke,
                polygon.OutlineWidth, SKStrokeCap.Butt, Join(polygon.OutlineJoin), "PolygonOutline");
            resources.Draw(frame, path, paint, "PolygonOutline");
        }
    }

    private static void AddOpenPath(SKPath path, IReadOnlyList<ScreenPoint> points)
    {
        path.MoveTo(ToFloat(points[0].X), ToFloat(points[0].Y));
        for (var i = 1; i < points.Count; i++)
            path.LineTo(ToFloat(points[i].X), ToFloat(points[i].Y));
    }

    private static void AddRing(SKPath path, IReadOnlyList<ScreenPoint> points)
    {
        AddOpenPath(path, points);
        path.Close();
    }

    private static float ToFloat(double value)
    {
        var result = (float)value;
        if (!float.IsFinite(result)) throw new InvalidOperationException("Projected overlay coordinate is not finite.");
        return result;
    }

    private static SKStrokeCap Cap(MapOverlayLineCap value) => value switch
    {
        MapOverlayLineCap.Butt => SKStrokeCap.Butt,
        MapOverlayLineCap.Round => SKStrokeCap.Round,
        MapOverlayLineCap.Square => SKStrokeCap.Square,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    private static SKStrokeJoin Join(MapOverlayLineJoin value) => value switch
    {
        MapOverlayLineJoin.Miter => SKStrokeJoin.Miter,
        MapOverlayLineJoin.Round => SKStrokeJoin.Round,
        MapOverlayLineJoin.Bevel => SKStrokeJoin.Bevel,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

}

internal sealed class SkiaOverlayRendererTestHooks
{
    internal Action<string>? StageObserved { get; set; }
    internal Action<IReadOnlyList<MapOverlay>>? CapturedOverlaysObserved { get; set; }
    internal Action<string, SKObject>? NativeCreated { get; set; }
    internal Action<string, SKObject>? NativeDisposed { get; set; }
    internal Action<string, SKPath, SKPaint>? BeforeDraw { get; set; }
    internal Action<string, SKPath, SKPaint>? AfterDraw { get; set; }
    internal Action<SkiaOverlayResourceDiagnosticsSnapshot>? ResourceDiagnosticsObserved { get; set; }
    internal Action<Exception>? FaultObserved { get; set; }
}

internal readonly record struct SkiaOverlayProjectionDiagnosticsSnapshot(
    bool Succeeded,
    int ProjectedItemCount,
    int MarkerProjectionCount,
    int LineProjectionCount,
    int PolygonProjectionCount,
    int ReusedItemCount,
    int OmittedItemCount,
    Exception? Failure);
