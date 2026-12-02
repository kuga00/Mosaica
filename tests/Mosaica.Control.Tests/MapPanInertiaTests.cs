using Mosaica.Rendering;

namespace Mosaica.Control.Tests;

public sealed class MapPanInertiaTests
{
    [Fact]
    public void InertiaTakesTwoMovesAtTheWindowBoundaryAndIgnoresStationaryEvents()
    {
        var samples = new PanInertiaSamples();
        samples.Record(TimeSpan.FromMilliseconds(10), new(10, 0));
        samples.Record(TimeSpan.FromMilliseconds(30), new(10, 0));
        samples.Record(TimeSpan.FromMilliseconds(165), default);
        var path = Assert.IsType<MapPanInertia>(samples.AtRelease(TimeSpan.FromMilliseconds(170)));
        Assert.Equal(0.4, path.Duration.TotalSeconds, 6);
        Assert.Equal(new ScreenPoint(60, 0), path.Displacement);
        Assert.Equal(default(ScreenPoint), path.At(TimeSpan.Zero));
        Assert.InRange(path.At(TimeSpan.FromMilliseconds(100)).X, 0.001, 59.999);
        Assert.True(path.At(TimeSpan.FromMilliseconds(300)).X > path.At(TimeSpan.FromMilliseconds(200)).X);
        Assert.Equal(path.Displacement, path.At(path.Duration));
        Assert.Equal(path.Displacement, path.At(TimeSpan.FromSeconds(2)));
        Assert.Null(samples.AtRelease(TimeSpan.FromMilliseconds(171)));
        Assert.Null(samples.AtRelease(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public void InertiaClampsVectorSpeedWithoutChangingDirection()
    {
        var path = Assert.IsType<MapPanInertia>(MapPanInertia.TryCreate(new(300, -400), 0.01));
        Assert.Equal(1400.0 / 750, path.Duration.TotalSeconds, 6);
        var length = double.Hypot(path.Displacement.X, path.Displacement.Y);
        Assert.Equal(1400 * (1400.0 / 750) / 2, length, 3);
        Assert.Equal(-4.0 / 3.0, path.Displacement.Y / path.Displacement.X, 8);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InertiaDoesNotStartForCoincidentOrCancellingMoves(bool coincident)
    {
        var samples = new PanInertiaSamples();
        samples.Record(TimeSpan.Zero, new(10, 0));
        Assert.Null(samples.AtRelease(TimeSpan.Zero));
        samples.Record(coincident ? TimeSpan.Zero : TimeSpan.FromMilliseconds(10),
            new(coincident ? 10 : -10, 0));
        Assert.Null(samples.AtRelease(TimeSpan.FromMilliseconds(20)));
    }
}
