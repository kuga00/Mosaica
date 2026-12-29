using Mosaica.Rendering;

namespace Mosaica.Control.Tests;

public sealed class MapPanDecayTests
{
    [Fact]
    public void StartsAtReleaseVelocityAndFinishesAtTheDistanceInTheSameDirection()
    {
        var decay = Assert.IsType<MapPanDecay>(MapPanDecay.TryCreate(new(900, -1200)));
        Assert.Equal((default(ScreenPoint), true), decay.At(TimeSpan.Zero));

        var first = decay.At(TimeSpan.FromTicks(1));
        Assert.True(first.Running);
        Assert.InRange(first.Offset.X * TimeSpan.TicksPerSecond, 899.999, 900);
        Assert.InRange(first.Offset.Y * TimeSpan.TicksPerSecond, -1200, -1199.999);

        var previous = default(ScreenPoint);
        for (var ms = 25; ms <= 475; ms += 25)
        {
            var step = decay.At(TimeSpan.FromMilliseconds(ms));
            Assert.True(step.Running);
            Assert.True(step.Offset.X > previous.X && step.Offset.Y < previous.Y);
            Assert.Equal(-4d / 3, step.Offset.Y / step.Offset.X, precision: 14);
            previous = step.Offset;
        }

        var end = decay.At(TimeSpan.FromMilliseconds(510));
        Assert.False(end.Running);
        Assert.Equal(new ScreenPoint(81, -108), end.Offset);
        Assert.Equal(end, decay.At(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void CapsTheDistanceWithoutCappingTheStartingVelocity()
    {
        var decay = Assert.IsType<MapPanDecay>(MapPanDecay.TryCreate(new(9000, 0)));
        var first = decay.At(TimeSpan.FromTicks(1));
        Assert.InRange(first.Offset.X * TimeSpan.TicksPerSecond, 8999.99, 9000);
        var end = decay.At(TimeSpan.FromSeconds(10));
        Assert.False(end.Running);
        var distance = 1400 * (1400d / 750) / 2;
        Assert.InRange(end.Offset.X, distance - 0.0001, distance);
        Assert.Equal(0, end.Offset.Y);
    }

    [Fact]
    public void SlowReleaseUsesItsOwnSpeedForTheDistance()
    {
        var decay = Assert.IsType<MapPanDecay>(MapPanDecay.TryCreate(new(300, 0)));
        var end = decay.At(TimeSpan.FromMilliseconds(50));

        Assert.False(end.Running);
        Assert.InRange(end.Offset.X, 5.39999, 5.4);
        Assert.Equal(0, end.Offset.Y);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(90, 0)]
    [InlineData(double.NaN, 12)]
    [InlineData(0, double.PositiveInfinity)]
    public void InvalidOrTooSmallVelocityDoesNotStart(double x, double y) =>
        Assert.Null(MapPanDecay.TryCreate(new(x, y)));
}
