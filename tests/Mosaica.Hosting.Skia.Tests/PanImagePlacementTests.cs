using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class PanImagePlacementTests
{
    [Theory]
    [InlineData(179.95, -179.92, 9, 9, 1.25, 801, 905)]
    [InlineData(-179.95, 179.91, 9.25, 9.625, 1.5, 1201, 905)]
    [InlineData(139.7, 139.95, 12.125, 11.875, 1.25, 401, 905)]
    [InlineData(139.7, 139.7, 12.125, 12.125, 1.5, 905, 905)]
    public void ScaledMatchesPriorWpfTransform(
        double sourceLongitude, double targetLongitude, double sourceZoom, double targetZoom,
        double scale, double sourceWidth, double targetWidth)
    {
        var source = Viewport(sourceLongitude, 35.7, sourceZoom, sourceWidth, 607, scale);
        var target = Viewport(targetLongitude, 35.732, targetZoom, targetWidth, 671, scale);

        // Keep the original WpfMapAdapter.ImageTransform arithmetic as the reference.
        var ratio = Math.Pow(2, target.Camera.Zoom - source.Camera.Zoom);
        var center = source.Camera.CenterWorld;
        var worldWidth = 2 * WebMercator.WorldExtentMeters;
        var nearestX = center.X + worldWidth * Math.Round((target.Camera.CenterWorld.X - center.X) / worldWidth);
        var screen = new ScreenProjector(target).Project(new RenderInputPoint.World(new WorldXY(nearestX, center.Y)));
        var expectedX = screen.X - ratio * source.Metrics.LogicalSize.Width / 2;
        var expectedY = screen.Y - ratio * source.Metrics.LogicalSize.Height / 2;

        var actual = PanImagePlacement.Scaled(source, target);

        Assert.Equal(BitConverter.DoubleToInt64Bits(ratio), BitConverter.DoubleToInt64Bits(actual.Scale));
        Assert.Equal(BitConverter.DoubleToInt64Bits(expectedX), BitConverter.DoubleToInt64Bits(actual.X));
        Assert.Equal(BitConverter.DoubleToInt64Bits(expectedY), BitConverter.DoubleToInt64Bits(actual.Y));
    }

    [Theory]
    [InlineData(-10, 20, 40, 60, 0.75, true)]
    [InlineData(10, 20, 40, 60, 1.5, true)]
    [InlineData(-60, 20, 40, 60, 1.5, false)]
    [InlineData(100, 20, 40, 60, 1.25, false)]
    [InlineData(20, -75, 40, 60, 1.25, false)]
    [InlineData(20, 100, 40, 60, 0.75, false)]
    public void ActualImageOverlapMatchesPriorWpfPredicate(double x, double y, double imageWidth,
        double imageHeight, double ratio, bool overlaps)
    {
        var viewport = new SizeD(100, 100);
        var expected = x < viewport.Width && y < viewport.Height
            && x + ratio * imageWidth > 0 && y + ratio * imageHeight > 0;

        Assert.Equal(overlaps, expected);
        Assert.Equal(expected, PanImagePlacement.OverlapsViewport(x, y,
            ratio * imageWidth, ratio * imageHeight, viewport));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(45, false)]
    [InlineData(135, true)]
    [InlineData(-135, true)]
    public void RedrawThresholdMeasuresFromTheSuppliedWpfReference(double longitude, bool expected)
    {
        var reference = Viewport(0, 0, 0, 400, 400, 1.25);
        var target = Viewport(longitude, 0, 0, 400, 400, 1.25);

        Assert.Equal(expected, PanBufferViewport.ReachedThreshold(reference, target, new SizeD(800, 800)));
    }

    [Theory]
    [InlineData(800, 100, 0, true)]
    [InlineData(800, 99.99999999999999, 0, false)]
    [InlineData(800, 0, -100, true)]
    [InlineData(400, 0, -100, false)]
    public void RedrawThresholdChecksHalfTheMarginOnBothAxes(
        double imageWidth, double x, double y, bool expected)
    {
        var image = new SizeD(imageWidth, 800);
        var visible = new SizeD(400, 400);

        Assert.Equal(expected, PanBufferViewport.ReachedThreshold(image, visible, x, y));
    }

    [Theory]
    [InlineData(400, 400, 0, 0, true)]
    [InlineData(400, 400, 10, -10, true)]
    [InlineData(400, 800, 0, 0, true)]
    [InlineData(800, 400, 0, 0, true)]
    [InlineData(800, 800, 99.99999999999999, 0, false)]
    [InlineData(800, 800, 100, 0, true)]
    [InlineData(800, 800, 100.00000000000001, 0, true)]
    [InlineData(800, 800, 0, -100, true)]
    public void RequestWhileMovingChecksForMissingMarginsAndHalfMargin(
        double imageWidth, double imageHeight, double x, double y, bool expected)
    {
        var image = new SizeD(imageWidth, imageHeight);
        var visible = new SizeD(400, 400);

        Assert.Equal(expected, PanBufferViewport.ShouldRequestWhileMoving(image, visible, x, y));
    }

    [Theory]
    [InlineData(400, 400, 0, true)]
    [InlineData(400, 400, 45, true)]
    [InlineData(800, 400, 0, true)]
    [InlineData(800, 800, 45, false)]
    [InlineData(800, 800, 135, true)]
    public void RequestWhileMovingOverloadsAgree(double imageWidth, double imageHeight, double longitude, bool expected)
    {
        var reference = Viewport(0, 0, 0, 400, 400, 1.25);
        var target = Viewport(longitude, 0, 0, 400, 400, 1.25);
        var image = new SizeD(imageWidth, imageHeight);
        var (_, x, y) = PanImagePlacement.Scaled(reference, target);

        Assert.Equal(expected, PanBufferViewport.ShouldRequestWhileMoving(reference, target, image));
        Assert.Equal(expected, PanBufferViewport.ShouldRequestWhileMoving(image, target.Metrics.LogicalSize, x, y));
    }

    [Theory]
    [InlineData(150, null)]
    [InlineData(150, 50)]
    [InlineData(450, 200)]
    public void PredictInertiaCenterMatchesPriorAvaloniaFormula(int elapsedMs, int? bufferMs)
    {
        var basis = Viewport(179.95, 35.7, 9.25, 905, 671, 1.5);
        var motion = new MapPanInertia(TimeSpan.FromMilliseconds(500), new ScreenPoint(-260, 190));
        var elapsed = TimeSpan.FromMilliseconds(elapsedMs);
        TimeSpan? bufferDuration = bufferMs is int ms ? TimeSpan.FromMilliseconds(ms) : null;
        var lookAhead = bufferDuration ?? TimeSpan.FromMilliseconds(200);
        var displacement = motion.At(elapsed + lookAhead);
        var expected = MapInputInteraction.DragCenter(basis, default, displacement, subtractBeforeAdding: false);

        var actual = PanBufferViewport.PredictInertiaCenter(basis, motion, elapsed, bufferDuration);

        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Longitude), BitConverter.DoubleToInt64Bits(actual.Longitude));
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Latitude), BitConverter.DoubleToInt64Bits(actual.Latitude));
    }

    [Theory]
    [InlineData(100, 0, 40, 80, 0)]
    [InlineData(-20, 25, 70, 100, 0.375)]
    [InlineData(-20, -15, 150, 150, 1)]
    public void CoveredViewportFraction(double x, double y, double width, double height, double expected)
    {
        Assert.Equal(expected, PanImagePlacement.ViewportCoverage(x, y, width, height, new SizeD(100, 100)));
    }

    private static ViewportSnapshot Viewport(double longitude, double latitude, double zoom,
        double width, double height, double scale) => new(
            new CameraState(WebMercator.Project(new LngLat(longitude, latitude)), zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(width, height), scale));
}
