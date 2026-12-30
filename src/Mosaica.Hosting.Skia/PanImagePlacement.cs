using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Hosting.Skia;

internal static class PanImagePlacement
{
    internal static (double Scale, double X, double Y) Scaled(
        ViewportSnapshot source, ViewportSnapshot destination)
    {
        var ratio = Math.Pow(2, destination.Camera.Zoom - source.Camera.Zoom);
        var screen = ProjectNearestCenter(source.Camera.CenterWorld, destination);
        return (ratio,
            screen.X - ratio * source.Metrics.LogicalSize.Width / 2,
            screen.Y - ratio * source.Metrics.LogicalSize.Height / 2);
    }

    internal static ScreenPoint Translation(ViewportSnapshot source, LngLat desired)
    {
        var target = new ViewportSnapshot(
            new CameraState(WebMercator.Project(desired), source.Camera.Zoom, 0, Insets.Zero), source.Metrics);
        var oldCenter = source.Camera.CenterWorld;
        var original = new ScreenProjector(source).Project(new RenderInputPoint.World(oldCenter));
        var moved = ProjectNearestCenter(oldCenter, target);
        return new ScreenPoint(moved.X - original.X, moved.Y - original.Y);
    }

    // Use the actual image rectangle in viewport coordinates.
    internal static bool OverlapsViewport(double x, double y, double width, double height, SizeD viewport) =>
        x < viewport.Width && y < viewport.Height && x + width > 0 && y + height > 0;

    internal static double ViewportCoverage(double x, double y, double width, double height, SizeD viewport)
    {
        if (!(viewport.Width > 0 && viewport.Height > 0)) return 0;
        var overlapWidth = Math.Max(0, Math.Min(x + width, viewport.Width) - Math.Max(x, 0));
        var overlapHeight = Math.Max(0, Math.Min(y + height, viewport.Height) - Math.Max(y, 0));
        return (overlapWidth / viewport.Width) * (overlapHeight / viewport.Height);
    }

    private static ScreenPoint ProjectNearestCenter(WorldXY center, ViewportSnapshot target)
    {
        var projector = new ScreenProjector(target);
        var worldWidth = 2 * WebMercator.WorldExtentMeters;
        var turns = Math.Round((target.Camera.CenterWorld.X - center.X) / worldWidth);
        return projector.Project(new RenderInputPoint.World(
            new WorldXY(center.X + worldWidth * turns, center.Y)));
    }
}
