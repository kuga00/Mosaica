using Mosaica.Rendering;
using Mosaica.Core;

namespace Mosaica.Rendering.Tests;

public class RenderMathTests
{
    [Fact]
    public void Scale2Pow_AvoidsIntermediateOverflow()
    {
        var result = RenderMath.Scale2Pow(512.0 / (2.0 * Mosaica.Core.WebMercator.WorldExtentMeters), 1024);
        Assert.True(double.IsFinite(result));
        Assert.True(result > 0);
    }

    [Fact]
    public void Scale2Pow_DoesNotOverflowFiniteMaxBaseBeforeNegativeFraction()
    {
        var result = RenderMath.Scale2Pow(double.MaxValue, -0.5);
        var expected = double.MaxValue / Math.Sqrt(2.0);

        Assert.True(double.IsFinite(result));
        Assert.InRange(result / expected, 0.999999999999, 1.000000000001);
    }

    [Fact]
    public void Scale2Pow_RejectsUnderflow()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RenderMath.Scale2Pow(512.0 / (2.0 * Mosaica.Core.WebMercator.WorldExtentMeters), -1060));
    }

    [Fact]
    public void ScreenProjector_BearingPlusNinetyTurnsNorthToScreenLeft()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 90, Insets.Zero),
            new ViewportMetrics(new SizeD(100, 100), 1));
        var point = new ScreenProjector(viewport).Project(new RenderInputPoint.World(new WorldXY(0, 1)));

        Assert.True(point.X < 50);
        Assert.Equal(50, point.Y, precision: 10);
    }

    [Fact]
    public void ScreenProjector_UsesAsymmetricPaddingForAnchor()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, new Insets(10, 0, 0, 0)),
            new ViewportMetrics(new SizeD(100, 100), 1));

        var point = new ScreenProjector(viewport).Project(new RenderInputPoint.World(new WorldXY(0, 0)));

        Assert.Equal(55, point.X, precision: 10);
        Assert.Equal(50, point.Y, precision: 10);
    }

    [Fact]
    public void ScreenProjector_TileLocalAndWorldInputsAgree()
    {
        var placement = new TilePlacement(new TileId(2, 1, 2), 1);
        var context = new TileGeometryContext(placement, 4096);
        var local = new TileLocalPoint(1200, 2000);
        var world = TileGrid.TileLocalToWorld(local, context);
        var viewport = new ViewportSnapshot(
            new CameraState(world, 2.5, 17, Insets.Zero),
            new ViewportMetrics(new SizeD(800, 600), 1.5));
        var projector = new ScreenProjector(viewport);

        var fromLocal = projector.Project(new RenderInputPoint.TileLocal(local, context));
        var fromWorld = projector.Project(new RenderInputPoint.World(world));

        Assert.Equal(fromWorld.X, fromLocal.X, precision: 10);
        Assert.Equal(fromWorld.Y, fromLocal.Y, precision: 10);
    }

    [Fact]
    public void ScreenProjector_WrapCopiesHaveKnownWorldPixelOffsets()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(100, 100), 1));
        var projector = new ScreenProjector(viewport);
        var local = new TileLocalPoint(256, 256);
        var points = new[] { -1, 0, 1 }
            .Select(wrap => new TileGeometryContext(
                new TilePlacement(new TileId(0, 0, 0), wrap),
                512))
            .Select(context => projector.Project(new RenderInputPoint.TileLocal(local, context)))
            .ToArray();

        Assert.Equal(512, points[1].X - points[0].X, precision: 10);
        Assert.Equal(512, points[2].X - points[1].X, precision: 10);
        Assert.Equal(points[0].Y, points[1].Y, precision: 10);
    }

    [Fact]
    public void U1_ScreenProjector_UnprojectRoundTripsWorldPoint()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(120, -80), 3.25, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(800, 600), 1));
        var projector = new ScreenProjector(viewport);
        var world = new WorldXY(12.5, 34.75);

        var roundTrip = projector.Unproject(projector.Project(new RenderInputPoint.World(world)));

        Assert.Equal(world.X, roundTrip.X, precision: 8);
        Assert.Equal(world.Y, roundTrip.Y, precision: 8);
    }

    [Fact]
    public void U2_ScreenProjector_UnprojectRoundTripsWithPadding()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(120, -80), 3.25, 0, new Insets(20, 30, 40, 50)),
            new ViewportMetrics(new SizeD(800, 600), 1));
        var projector = new ScreenProjector(viewport);
        var world = new WorldXY(12.5, 34.75);

        var roundTrip = projector.Unproject(projector.Project(new RenderInputPoint.World(world)));

        Assert.Equal(world.X, roundTrip.X, precision: 8);
        Assert.Equal(world.Y, roundTrip.Y, precision: 8);
    }

    [Fact]
    public void U3_ScreenProjector_UnprojectRoundTripsWithBearing()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(120, -80), 3.25, 37, Insets.Zero),
            new ViewportMetrics(new SizeD(800, 600), 1));
        var projector = new ScreenProjector(viewport);
        var world = new WorldXY(12.5, 34.75);

        var roundTrip = projector.Unproject(projector.Project(new RenderInputPoint.World(world)));

        Assert.Equal(world.X, roundTrip.X, precision: 8);
        Assert.Equal(world.Y, roundTrip.Y, precision: 8);
    }

    [Fact]
    public void U4_ScreenProjector_UnprojectPreservesUnwrappedWrapWorld()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), 1));
        var projector = new ScreenProjector(viewport);
        var context = new TileGeometryContext(
            new TilePlacement(new TileId(0, 0, 0), 1),
            512);
        var world = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256), context);

        var roundTrip = projector.Unproject(projector.Project(new RenderInputPoint.World(world)));

        Assert.Equal(world.X, roundTrip.X, precision: 10);
        Assert.Equal(world.Y, roundTrip.Y, precision: 10);
        Assert.True(roundTrip.X > WebMercator.WorldExtentMeters / 2);
    }
}
