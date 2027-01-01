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

    internal static void Render(SkiaRenderSurface surface, ViewportSnapshot viewport, MapSnapshot snapshot,
        IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? preparedImages = null) =>
        RenderCapturingDrawn(surface, viewport, CreatePlan(snapshot), snapshot.Overlays, preparedImages: preparedImages);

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
        SkiaRenderSurface surface, ViewportSnapshot viewport, ProjectedOverlayPlan plan,
        IReadOnlyList<MapOverlay>? capturedOverlays = null) =>
        RenderCapturingDrawn(surface, viewport, plan, capturedOverlays, null);

    internal static void RenderCapturingDrawn(
        SkiaRenderSurface surface,
        ViewportSnapshot viewport,
        ProjectedOverlayPlan plan,
        IReadOnlyList<MapOverlay>? capturedOverlays = null,
        List<DrawnOverlay>? drawn = null,
        IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? preparedImages = null)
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
        DrawItems(() => frame.Surface.Canvas, frame.Surface.Adapter.DrawPath, plan, drawn, preparedImages);
    }

    // The compositor already supplies a viewport clip and canvas transform.
    // Its dirty clip can cover a small part of an otherwise retained map.
    // This pass only paints overlay shapes; it does not start a tile frame
    // or claim a backing surface larger than the area it may write into.
    internal static void RenderCompositionOverlay(SKCanvas canvas, ProjectedOverlayPlan plan,
        IReadOnlyList<MapOverlay> capturedOverlays, List<DrawnOverlay>? drawn,
        IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? preparedImages)
        => RenderCompositionOverlayCore(canvas, plan, capturedOverlays, drawn, preparedImages, 1, 1, 0, 0);

    internal static void RenderWheelCompositionOverlay(SKCanvas canvas, ProjectedOverlayPlan plan,
        IReadOnlyList<MapOverlay> capturedOverlays, List<DrawnOverlay>? drawn,
        IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? preparedImages,
        float scaleX, float scaleY, float x, float y)
        => RenderCompositionOverlayCore(canvas, plan, capturedOverlays, drawn, preparedImages, scaleX, scaleY, x, y);

    private static void RenderCompositionOverlayCore(SKCanvas canvas, ProjectedOverlayPlan plan,
        IReadOnlyList<MapOverlay> capturedOverlays, List<DrawnOverlay>? drawn,
        IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? preparedImages,
        float scaleX, float scaleY, float x, float y)
    {
        HooksForTesting?.CapturedOverlaysObserved?.Invoke(capturedOverlays);
        if (plan.Items.Count == 0)
        {
            HooksForTesting?.StageObserved?.Invoke("Empty");
            return;
        }
        if (!SkiaTileRenderer.IsDeviceScaledStartMatrix(canvas.TotalMatrix))
            throw new InvalidOperationException("A composition overlay needs a finite positive uniform canvas scale and finite translation.");
        if (canvas.IsClipEmpty) return;
        var save = canvas.Save();
        try
        {
            if (!float.IsFinite(scaleX) || !float.IsFinite(scaleY) || scaleX <= 0 || scaleY <= 0
                || !float.IsFinite(x) || !float.IsFinite(y))
                throw new InvalidOperationException("Invalid wheel overlay transform.");
            canvas.Translate(x, y);
            canvas.Scale(scaleX, scaleY);
            DrawItems(() => canvas, canvas.DrawPath, plan, drawn, preparedImages);
        }
        finally { canvas.RestoreToCount(save); }
    }

    private static void DrawItems(Func<SKCanvas> getCanvas, Action<SKPath, SKPaint> drawPath, ProjectedOverlayPlan plan,
        List<DrawnOverlay>? drawn, IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? preparedImages)
    {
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
                SKRect? icon = null, text = null;
                switch (item)
                {
                    case ProjectedMarker marker:
                        DrawMarker(drawPath, marker, resources);
                        if (marker.Source is MapMarker { Icon: not null } or MapMarker { Text: not null })
                            SkiaMarkerAdornments.Draw(getCanvas(), marker, out icon, out text, preparedImages);
                        break;
                    case ProjectedLine line:
                        DrawLine(drawPath, line, resources);
                        break;
                    case ProjectedPolygon polygon:
                        DrawPolygon(drawPath, polygon, resources);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown projected overlay type.");
                }
                drawn?.Add(new(item, icon, text));
                hooks?.ItemDrawn?.Invoke(item.Source.Id);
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
        Action<SKPath, SKPaint> drawPath,
        ProjectedMarker projected,
        SkiaOverlayDrawResourceScope resources)
    {
        var marker = (MapMarker)projected.Source;
        var path = resources.BeginItem();
        path.AddCircle(ToFloat(projected.Center.X), ToFloat(projected.Center.Y),
            ToFloat(marker.Diameter / 2));
        var fill = resources.GetPaint(marker.FillColor, 1, SKPaintStyle.Fill, 0,
            SKStrokeCap.Butt, SKStrokeJoin.Miter, "MarkerFill");
        resources.Draw(drawPath, path, fill, "MarkerFill");
        if (marker.StrokeColor is { } stroke)
        {
            var outline = resources.GetPaint(stroke, 1, SKPaintStyle.Stroke, marker.StrokeWidth,
                SKStrokeCap.Butt, SKStrokeJoin.Miter, "MarkerStroke");
            resources.Draw(drawPath, path, outline, "MarkerStroke");
        }
    }

    private static void DrawLine(
        Action<SKPath, SKPaint> drawPath,
        ProjectedLine projected,
        SkiaOverlayDrawResourceScope resources)
    {
        var line = (MapPolyline)projected.Source;
        var path = resources.BeginItem();
        AddOpenPath(path, projected.Points);
        var paint = resources.GetPaint(line.Color, line.Opacity, SKPaintStyle.Stroke, line.Width,
            Cap(line.LineCap), Join(line.LineJoin), "PolylineStroke");
        resources.Draw(drawPath, path, paint, "PolylineStroke");
    }

    private static void DrawPolygon(
        Action<SKPath, SKPaint> drawPath,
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
        resources.Draw(drawPath, path, fill, "PolygonFill");
        if (polygon.OutlineColor is { } outline)
        {
            var paint = resources.GetPaint(outline, polygon.OutlineOpacity, SKPaintStyle.Stroke,
                polygon.OutlineWidth, SKStrokeCap.Butt, Join(polygon.OutlineJoin), "PolygonOutline");
            resources.Draw(drawPath, path, paint, "PolygonOutline");
        }
    }

    internal static void AddOpenPath(SKPath path, IReadOnlyList<ScreenPoint> points)
    {
        path.MoveTo(ToFloat(points[0].X), ToFloat(points[0].Y));
        for (var i = 1; i < points.Count; i++)
            path.LineTo(ToFloat(points[i].X), ToFloat(points[i].Y));
    }

    internal static void AddRing(SKPath path, IReadOnlyList<ScreenPoint> points)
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

    internal static SKStrokeCap Cap(MapOverlayLineCap value) => value switch
    {
        MapOverlayLineCap.Butt => SKStrokeCap.Butt,
        MapOverlayLineCap.Round => SKStrokeCap.Round,
        MapOverlayLineCap.Square => SKStrokeCap.Square,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    internal static SKStrokeJoin Join(MapOverlayLineJoin value) => value switch
    {
        MapOverlayLineJoin.Miter => SKStrokeJoin.Miter,
        MapOverlayLineJoin.Round => SKStrokeJoin.Round,
        MapOverlayLineJoin.Bevel => SKStrokeJoin.Bevel,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

}

internal sealed class SkiaOverlayRendererTestHooks
{
    internal Action<string>? ItemDrawn { get; set; }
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
