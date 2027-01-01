using Mosaica.Control;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

// Only immutable screen geometry survives the draw. Native paths are temporary, built
// on demand to use the same cap, join, fill rule and clip as the actual draw.
internal readonly record struct DrawnOverlay(ProjectedOverlay Item, SKRect? Icon, SKRect? Text)
{
    internal bool Hits(float x, float y, double tolerance, SKRect clip, SKMatrix? screenTransform = null)
    {
        using var clipPath = new SKPath();
        clipPath.AddRect(clip);
        using var shape = new SKPath();
        switch (Item)
        {
            case ProjectedMarker marker:
                var options = (MapMarker)marker.Source;
                shape.AddCircle((float)marker.Center.X, (float)marker.Center.Y, (float)marker.Radius);
                if (options.FillColor.Alpha != 0 && Hit(shape)) return true;
                if (options.StrokeColor is { Alpha: > 0 } && HitStroke(options.StrokeWidth)) return true;
                return RectHit(Icon) || RectHit(Text);
            case ProjectedLine line:
                var style = (MapPolyline)line.Source;
                if (!Visible(style.Color, style.Opacity)) return false;
                SkiaOverlayRenderer.AddOpenPath(shape, line.Points);
                return HitStroke(style.Width, SkiaOverlayRenderer.Cap(style.LineCap), SkiaOverlayRenderer.Join(style.LineJoin));
            case ProjectedPolygon polygon:
                var paint = (MapPolygon)polygon.Source;
                shape.FillType = SKPathFillType.EvenOdd;
                SkiaOverlayRenderer.AddRing(shape, polygon.Exterior);
                foreach (var hole in polygon.Holes) SkiaOverlayRenderer.AddRing(shape, hole);
                return Visible(paint.FillColor, paint.FillOpacity) && Hit(shape)
                    || paint.OutlineColor is { } outline && Visible(outline, paint.OutlineOpacity)
                        && HitStroke(paint.OutlineWidth, join: SkiaOverlayRenderer.Join(paint.OutlineJoin));
            default: return false;
        }

        bool HitStroke(double width, SKStrokeCap cap = SKStrokeCap.Butt, SKStrokeJoin join = SKStrokeJoin.Miter)
        {
            using var pen = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = (float)width, StrokeCap = cap, StrokeJoin = join };
            using var stroke = pen.GetFillPath(shape);
            return Hit(stroke);
        }

        bool RectHit(SKRect? rect)
        {
            if (rect is not { } bounds) return false;
            using var path = new SKPath();
            path.AddRect(bounds);
            return Hit(path);
        }

        bool Hit(SKPath path)
        {
            if (!path.Bounds.IntersectsWith(clip)) return false;
            using var clipped = path.Op(clipPath, SKPathOp.Intersect);
            if (clipped is null || clipped.IsEmpty) return false;
            // Expand the clipped painted outline in screen space, after scaling the stroke.
            if (screenTransform is { } transform) clipped.Transform(transform);
            if (clipped.Contains(x, y)) return true;
            if (tolerance == 0) return false;
            using var edge = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = (float)(2 * tolerance),
                StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
            using var expanded = edge.GetFillPath(clipped);
            return expanded.Contains(x, y);
        }
    }

    private static bool Visible(MapOverlayColor color, double opacity) =>
        Math.Round(color.Alpha * opacity, MidpointRounding.AwayFromZero) > 0;
}
