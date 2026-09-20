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

        try
        {
            HooksForTesting?.StageObserved?.Invoke("Overlay");
            foreach (var item in plan.Items)
            {
                if (!item.Source.IsVisible) continue;
                switch (item)
                {
                    case ProjectedMarker marker:
                        DrawMarker(frame, marker);
                        break;
                    case ProjectedLine line:
                        DrawLine(frame, line);
                        break;
                    case ProjectedPolygon polygon:
                        DrawPolygon(frame, polygon);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown projected overlay type.");
                }
            }
        }
        catch (Exception exception)
        {
            HooksForTesting?.FaultObserved?.Invoke(exception);
            throw;
        }
    }

    private static void DrawMarker(SkiaRenderFrame frame, ProjectedMarker projected)
    {
        var marker = (MapMarker)projected.Source;
        var path = NewPath("MarkerPath");
        try
        {
            path.AddCircle(ToFloat(projected.Center.X), ToFloat(projected.Center.Y),
                ToFloat(marker.Diameter / 2));
            DrawWithPaint(frame, path, marker.FillColor, 1, SKPaintStyle.Fill, 0,
                SKStrokeCap.Butt, SKStrokeJoin.Miter, "MarkerFill");
            if (marker.StrokeColor is { } stroke)
            {
                DrawWithPaint(frame, path, stroke, 1, SKPaintStyle.Stroke, marker.StrokeWidth,
                    SKStrokeCap.Butt, SKStrokeJoin.Miter, "MarkerStroke");
            }
        }
        finally
        {
            path.Dispose();
            HooksForTesting?.NativeDisposed?.Invoke("MarkerPath", path);
        }
    }

    private static void DrawLine(SkiaRenderFrame frame, ProjectedLine projected)
    {
        var line = (MapPolyline)projected.Source;
        var path = NewPath("PolylinePath");
        try
        {
            AddOpenPath(path, projected.Points);
            DrawWithPaint(frame, path, line.Color, line.Opacity, SKPaintStyle.Stroke, line.Width,
                Cap(line.LineCap), Join(line.LineJoin), "PolylineStroke");
        }
        finally
        {
            path.Dispose();
            HooksForTesting?.NativeDisposed?.Invoke("PolylinePath", path);
        }
    }

    private static void DrawPolygon(SkiaRenderFrame frame, ProjectedPolygon projected)
    {
        var polygon = (MapPolygon)projected.Source;
        var path = NewPath("PolygonPath");
        try
        {
            path.FillType = SKPathFillType.EvenOdd;
            AddRing(path, projected.Exterior);
            foreach (var hole in projected.Holes) AddRing(path, hole);
            DrawWithPaint(frame, path, polygon.FillColor, polygon.FillOpacity, SKPaintStyle.Fill, 0,
                SKStrokeCap.Butt, SKStrokeJoin.Miter, "PolygonFill");
            if (polygon.OutlineColor is { } outline)
            {
                DrawWithPaint(frame, path, outline, polygon.OutlineOpacity, SKPaintStyle.Stroke,
                    polygon.OutlineWidth, SKStrokeCap.Butt, Join(polygon.OutlineJoin), "PolygonOutline");
            }
        }
        finally
        {
            path.Dispose();
            HooksForTesting?.NativeDisposed?.Invoke("PolygonPath", path);
        }
    }

    private static SKPath NewPath(string stage)
    {
        var path = new SKPath();
        HooksForTesting?.NativeCreated?.Invoke(stage, path);
        return path;
    }

    private static SKPaint NewPaint(MapOverlayColor color, double opacity, SKPaintStyle style,
        double width, SKStrokeCap cap, SKStrokeJoin join, string stage)
    {
        var paint = new SKPaint
        {
            IsAntialias = true,
            Style = style,
            Color = new SKColor(color.Red, color.Green, color.Blue, MultipliedAlpha(color.Alpha, opacity)),
            StrokeWidth = style == SKPaintStyle.Stroke ? ToFloat(width) : 0,
            StrokeCap = cap,
            StrokeJoin = join,
        };
        HooksForTesting?.NativeCreated?.Invoke(stage, paint);
        return paint;
    }

    private static void DrawWithPaint(SkiaRenderFrame frame, SKPath path,
        MapOverlayColor color, double opacity, SKPaintStyle style, double width,
        SKStrokeCap cap, SKStrokeJoin join, string stage)
    {
        var paint = NewPaint(color, opacity, style, width, cap, join, stage);
        try
        {
            Draw(frame, path, paint, stage);
        }
        finally
        {
            paint.Dispose();
            HooksForTesting?.NativeDisposed?.Invoke(stage, paint);
        }
    }

    private static void Draw(SkiaRenderFrame frame, SKPath path, SKPaint paint, string stage)
    {
        HooksForTesting?.BeforeDraw?.Invoke(stage, path, paint);
        frame.Surface.Adapter.DrawPath(path, paint);
        HooksForTesting?.AfterDraw?.Invoke(stage, path, paint);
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

    private static byte MultipliedAlpha(byte alpha, double opacity) =>
        checked((byte)Math.Round(alpha * opacity, MidpointRounding.AwayFromZero));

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
