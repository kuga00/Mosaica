using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Control.Tests;

public sealed class MapInputInteractionTests
{
    [Theory]
    [InlineData(320, 200, 1, 4, false)]
    [InlineData(1280, 800, 1.5, 14.25, false)]
    [InlineData(640, 375, 2, 17, true)]
    public void DragPreservesTheWorldPointUnderThePointer(
        double width, double height, double dpi, double zoom, bool subtractBeforeAdding)
    {
        var camera = new MapCamera(new LngLat(139.767, 35.681), zoom);
        var viewport = new MapViewport(width, height, dpi);
        var before = new ScreenPoint(100.25, 80.5);
        var after = new ScreenPoint(145.75, 104.25);
        var input = ToViewport(camera, viewport);
        var world = new ScreenProjector(input).Unproject(before);
        var center = MapInputInteraction.DragCenter(input, before, after, subtractBeforeAdding);
        AssertAt(new MapCamera(center, zoom), viewport, world, after);
    }

    [Fact]
    public void PanEpochAdvancesBeforeActivationAndSurvivesEnding()
    {
        var interaction = new MapInputInteraction();
        var initial = interaction.Epoch;
        Assert.False(interaction.IsPanning);
        interaction.EndPan();
        Assert.Same(initial, interaction.Epoch);
        for (var press = 0; press < 2; press++)
        {
            var previous = interaction.Epoch;
            interaction.AdvancePanEpoch();
            var current = interaction.Epoch;
            Assert.NotSame(previous, current);
            Assert.False(interaction.IsPanning);
            interaction.ActivatePan();
            Assert.True(interaction.IsPanning);
            Assert.Same(current, interaction.Epoch);
            interaction.EndPan();
            Assert.False(interaction.IsPanning);
            Assert.Same(current, interaction.Epoch);
        }
    }

    [Theory]
    [InlineData(60, 2, 2.25)]
    [InlineData(240, 2, 2.25)]
    [InlineData(-360, 2, 1.75)]
    [InlineData(-60, 0.125, 0)]
    [InlineData(240, 29.875, 30)]
    public void SignBasedWheelKeepsTheAnchorAndClamps(int delta, double zoom, double expected)
    {
        var viewport = new MapViewport(320, 200, 1.5);
        var initial = new MapCamera(new LngLat(12.5, 4), zoom);
        var resolution = new AttributionResolution(AttributionComplianceState.Resolved, [], [], []);
        var snapshot = MapSnapshot.Create(0, false, initial, viewport, null, [], new AttributionSnapshot(0, resolution), []);
        var anchor = new ScreenPoint(220.25, 46.5);
        var world = new ScreenProjector(ToViewport(initial, viewport)).Unproject(anchor);
        var camera = MapInputInteraction.SignBasedWheelCamera(snapshot, anchor, delta);
        Assert.Equal(expected, camera.Zoom);
        AssertAt(camera, viewport, world, anchor);
    }

    private static ViewportSnapshot ToViewport(MapCamera camera, MapViewport viewport) => new(
        new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale));

    private static void AssertAt(MapCamera camera, MapViewport viewport, WorldXY world, ScreenPoint expected)
    {
        var actual = new ScreenProjector(ToViewport(camera, viewport)).Project(new RenderInputPoint.World(world));
        // The lon/lat round trip can move the projected point by about a millionth
        // of a logical pixel at maximum zoom.
        Assert.InRange(Math.Abs(actual.X - expected.X), 0, 0.00001);
        Assert.InRange(Math.Abs(actual.Y - expected.Y), 0, 0.00001);
    }
}
