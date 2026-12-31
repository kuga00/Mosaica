using System.Reflection;
using Avalonia;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class PanImagePlacementTests
{
    private static readonly Func<Rect, Size, bool> IntersectsViewport =
        typeof(MapControl).GetMethod("PreviewIntersectsViewport", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<Rect, Size, bool>>();

    [Theory]
    [InlineData(179.95, -179.92, 9, 9, 1.25, 801, true)]
    [InlineData(-179.95, 179.91, 9.25, 9.625, 1.5, 1201, true)]
    [InlineData(139.7, 139.95, 12.125, 11.875, 1.25, 401, false)]
    [InlineData(139.7, 139.7, 12.125, 12.125, 1.5, 905, true)]
    public Task TranslationAndOverlapMatchOriginalAvaloniaPreview(
        double sourceLongitude, double targetLongitude, double sourceZoom, double targetZoom,
        double scale, double sourceWidth, bool overlaps) =>
        Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        const double sourceHeight = 607;
        var source = new ViewportSnapshot(
            new CameraState(WebMercator.Project(new LngLat(sourceLongitude, 35.7)), sourceZoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(sourceWidth, sourceHeight), scale));
        var desired = new LngLat(targetLongitude, 35.732);
        var control = new MapControl { Zoom = targetZoom };
        // Call the existing product method without exposing it on the control for testing.
        var offset = typeof(MapControl).GetMethod("PanPreviewOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ViewportSnapshot, LngLat, Point>>(control);

        var expected = OriginalPanPreviewOffset(source, desired);
        var actual = offset(source, desired);
        Assert.Equal(BitConverter.DoubleToUInt64Bits(expected.X), BitConverter.DoubleToUInt64Bits(actual.X));
        Assert.Equal(BitConverter.DoubleToUInt64Bits(expected.Y), BitConverter.DoubleToUInt64Bits(actual.Y));
        Assert.Equal(overlaps, IntersectsViewport(
            new Rect(actual.X, actual.Y, sourceWidth, sourceHeight), new Size(sourceWidth, sourceHeight)));
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(-10, 20, 40, 60, true)]
    [InlineData(10, 20, 40, 60, true)]
    [InlineData(-40, 20, 40, 60, false)]
    [InlineData(100, 20, 40, 60, false)]
    [InlineData(20, -60, 40, 60, false)]
    [InlineData(20, 100, 40, 60, false)]
    [InlineData(-39.99999999999999, 20, 40, 60, true)]
    [InlineData(-40.00000000000001, 20, 40, 60, false)]
    [InlineData(99.99999999999999, 20, 40, 60, true)]
    [InlineData(100.00000000000001, 20, 40, 60, false)]
    [InlineData(20, -59.99999999999999, 40, 60, true)]
    [InlineData(20, -60.00000000000001, 40, 60, false)]
    [InlineData(20, 99.99999999999999, 40, 60, true)]
    [InlineData(20, 100.00000000000001, 40, 60, false)]
    public Task ImageOverlapMatchesOriginalAvaloniaPreview(double x, double y, double width, double height, bool overlaps) =>
        Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        Assert.Equal(overlaps, IntersectsViewport(new Rect(x, y, width, height), new Size(100, 100)));
        return Task.CompletedTask;
    });

    // Copied from Avalonia's PanPreviewOffset before the replacement, with CreateCamera inlined.
    private static Point OriginalPanPreviewOffset(ViewportSnapshot source, LngLat desired)
    {
        var target = new ViewportSnapshot(
            new CameraState(WebMercator.Project(desired), source.Camera.Zoom, 0, Insets.Zero), source.Metrics);
        var sourceProjector = new ScreenProjector(source);
        var targetProjector = new ScreenProjector(target);
        var oldCenter = source.Camera.CenterWorld;
        var original = sourceProjector.Project(new RenderInputPoint.World(oldCenter));
        var worldWidth = 2.0 * WebMercator.WorldExtentMeters;
        var turns = Math.Round((target.Camera.CenterWorld.X - oldCenter.X) / worldWidth);
        var moved = targetProjector.Project(new RenderInputPoint.World(
            new WorldXY(oldCenter.X + turns * worldWidth, oldCenter.Y)));
        return new Point(moved.X - original.X, moved.Y - original.Y);
    }
}
