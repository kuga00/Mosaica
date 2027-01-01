using Mosaica.Control;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class MapHitGeometryTests
{
    private static readonly SKRect Clip = SKRect.Create(100, 80);

    [Fact]
    public void HitsAreReturnedTopmostFirst()
    {
        DrawnOverlay[] drawn = [Marker("back", 40, 30), Marker("front", 40, 30)];

        Assert.Equal(["front", "back"], MapHitGeometry.HitTest(drawn, Clip, 40, 30, 0).Select(hit => hit.Id));
    }

    [Fact]
    public void ToleranceDoesNotHitOutsideTheVisibleClip()
    {
        DrawnOverlay[] drawn = [Marker("inside", 95, 30), Marker("outside", 106, 30)];

        Assert.Empty(MapHitGeometry.HitTest(drawn, Clip, 100, 30, 20));
        Assert.Equal("inside", Assert.Single(MapHitGeometry.HitTest(drawn, Clip, 99, 30, 20)).Id);
    }

    [Fact]
    public void TranslatedImageHitsOnlyAtItsDisplayedPosition()
    {
        DrawnOverlay[] drawn = [Marker("pin", 40, 30)];

        Assert.Empty(MapHitGeometry.HitTestTransformed(drawn, Clip, Clip, 1, 20, -10, 40, 30, 0));
        Assert.Equal("pin", Assert.Single(MapHitGeometry.HitTestTransformed(
            drawn, Clip, Clip, 1, 20, -10, 60, 20, 0)).Id);
        Assert.Empty(MapHitGeometry.HitTestTransformed(drawn, Clip, Clip, 1, 80, 0, 98, 30, 30));
    }

    [Theory]
    [InlineData(2, 45, 57, 61)]
    [InlineData(0.5, 45, 51, 52)]
    public void ScaledImageMeasuresToleranceInScreenUnits(double scale, double center, double hit, double miss)
    {
        DrawnOverlay[] drawn = [Marker("pin", 40, 30)];
        var offsetX = center - scale * 40;
        var offsetY = 30 - scale * 30;

        Assert.Single(MapHitGeometry.HitTestTransformed(drawn, Clip, Clip, scale, offsetX, offsetY, hit, 30, 4));
        Assert.Empty(MapHitGeometry.HitTestTransformed(drawn, Clip, Clip, scale, offsetX, offsetY, miss, 30, 4));
    }

    [Fact]
    public void AxisScaledOverlayExpandsItsClippedOutlineInScreenSpace()
    {
        DrawnOverlay[] drawn = [Marker("pin", 40, 30)];
        var clip = SKRect.Create(150, 80);

        Assert.Single(MapHitGeometry.HitTestTransformed(drawn, clip, 2, 1, 0, 0, 93.5, 30, 4));
        Assert.Empty(MapHitGeometry.HitTestTransformed(drawn, clip, 2, 1, 0, 0, 94.5, 30, 4));
        Assert.Single(MapHitGeometry.HitTestTransformed(drawn, clip, 2, 1, 0, 0, 80, 38.5, 4));
        Assert.Empty(MapHitGeometry.HitTestTransformed(drawn, clip, 2, 1, 0, 0, 80, 39.5, 4));
        Assert.Empty(MapHitGeometry.HitTestTransformed(drawn, clip, 2, 1, -91, 0, 1, 30, 4));
    }

    private static DrawnOverlay Marker(string id, double x, double y) =>
        new(new ProjectedMarker(new MapMarker(id, default, new MapOverlayColor(20, 40, 60, 255), 10),
            0, new(x, y), 5), null, null);
}
