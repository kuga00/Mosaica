using System.Reflection;
using Avalonia;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class PanImagePlacementTests
{
    [Theory]
    [InlineData(179.95, -179.92, 9, 9, 1.25, 801)]
    [InlineData(-179.95, 179.91, 9.25, 9.625, 1.5, 1201)]
    [InlineData(139.7, 139.95, 12.125, 11.875, 1.25, 401)]
    [InlineData(139.7, 139.7, 12.125, 12.125, 1.5, 905)]
    public Task TranslationMatchesCurrentAvaloniaPreview(
        double sourceLongitude, double targetLongitude, double sourceZoom, double targetZoom,
        double scale, double sourceWidth) => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var source = new ViewportSnapshot(
            new CameraState(WebMercator.Project(new LngLat(sourceLongitude, 35.7)), sourceZoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(sourceWidth, 607), scale));
        var desired = new LngLat(targetLongitude, 35.732);
        var control = new MapControl { Zoom = targetZoom };
        // Call the existing product method without exposing it on the control for testing.
        var offset = typeof(MapControl).GetMethod("PanPreviewOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ViewportSnapshot, LngLat, Point>>(control);

        var expected = offset(source, desired);
        var actual = PanImagePlacement.Translation(source, desired);

        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.X), BitConverter.DoubleToInt64Bits(actual.X));
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Y), BitConverter.DoubleToInt64Bits(actual.Y));
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(-10, 20, 40, 60, true)]
    [InlineData(10, 20, 40, 60, true)]
    [InlineData(-40, 20, 40, 60, false)]
    [InlineData(100, 20, 40, 60, false)]
    [InlineData(20, -60, 40, 60, false)]
    [InlineData(20, 100, 40, 60, false)]
    public void ActualImageOverlapMatchesAvaloniaPreview(double x, double y, double width, double height, bool overlaps)
    {
        var intersects = typeof(MapControl).GetMethod("PreviewIntersectsViewport", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<Rect, Size, bool>>();
        var expected = intersects(new Rect(x, y, width, height), new Size(100, 100));

        Assert.Equal(overlaps, expected);
        Assert.Equal(expected, PanImagePlacement.OverlapsViewport(x, y, width, height, new SizeD(100, 100)));
    }
}
