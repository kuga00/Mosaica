using Mosaica.Rendering;

namespace Mosaica.Control.Tests;

public sealed class PanReleaseVelocityTests
{
    [Theory]
    [InlineData(8, 0, 1000)]
    [InlineData(16, 0, 1000)]
    [InlineData(8, 8, 600)]
    [InlineData(16, 49, 600)]
    [InlineData(16, 50, 0)]
    [InlineData(16, 100, 0)]
    public void ConstantMotionAndPauseAtRelease(int intervalMs, int pauseMs, double expected)
    {
        var samples = new PanReleaseVelocity();
        for (var ms = 0; ms <= 128; ms += intervalMs)
            samples.Record(TimeSpan.FromMilliseconds(ms), new(ms, -ms / 2.0));

        var velocity = samples.AtRelease(TimeSpan.FromMilliseconds(128 + pauseMs), new(128, -64));

        Assert.Equal(expected, velocity.X, precision: 9);
        Assert.Equal(-expected / 2, velocity.Y, precision: 9);
    }

    [Theory]
    [InlineData(8, true, 0, 1450)]
    [InlineData(16, true, 0, 1300)]
    [InlineData(8, false, 0, 350)]
    [InlineData(16, false, 0, 500)]
    [InlineData(16, false, 8, 260)]
    public void WeightsRecentMovementMoreWhenSpeedChanges(int intervalMs, bool accelerating, int pauseMs, double expected)
    {
        double Position(int ms) => accelerating ? 0.00625 * ms * ms : 1.8 * ms - 0.00625 * ms * ms;

        var samples = new PanReleaseVelocity();
        for (var ms = 0; ms <= 128; ms += intervalMs)
            samples.Record(TimeSpan.FromMilliseconds(ms), new(Position(ms), 0));

        var velocity = samples.AtRelease(TimeSpan.FromMilliseconds(128 + pauseMs), new(Position(128), 0));

        Assert.Equal(expected, velocity.X, precision: 9);
    }

    [Fact]
    public void UsesActualIntervalsAcrossDroppedSamples()
    {
        var samples = new PanReleaseVelocity();
        int[] times = [0, 8, 16, 24, 32, 96, 104, 112, 120, 128];
        foreach (var ms in times)
            samples.Record(TimeSpan.FromMilliseconds(ms), new(ms, 0));

        Assert.Equal(new ScreenPoint(1000, 0), samples.AtRelease(TimeSpan.FromMilliseconds(128), new(128, 0)));
    }

    [Theory]
    [InlineData(1, 0, 2000)]
    [InlineData(2, 0, 2000)]
    [InlineData(1, 6, 1200)]
    [InlineData(2, 6, 1200)]
    public void ShortFlickKeepsTheSubFrameTiming(int intervalMs, int pauseMs, double expected)
    {
        var samples = new PanReleaseVelocity();
        for (var i = 0; i <= 4; i++)
        {
            var elapsed = intervalMs * i;
            samples.Record(TimeSpan.FromMilliseconds(elapsed), new(elapsed * 2, 0));
        }

        var release = TimeSpan.FromMilliseconds(intervalMs * 4 + pauseMs);
        var velocity = samples.AtRelease(release, new(intervalMs * 8, 0));

        Assert.Equal(expected, velocity.X, precision: 9);
        Assert.Equal(0, velocity.Y);
    }

    [Fact]
    public void ANewGestureDiscardsHistoryAndOneMovementDoesNotGlide()
    {
        var samples = new PanReleaseVelocity();
        samples.Record(TimeSpan.Zero, default);
        samples.Record(TimeSpan.FromMilliseconds(8), new(8, 0));
        samples.Record(TimeSpan.FromMilliseconds(16), new(16, 0));

        samples.Clear();
        samples.Record(TimeSpan.Zero, new(16, 0));
        samples.Record(TimeSpan.FromMilliseconds(8), new(24, 0));

        Assert.Equal(default, samples.AtRelease(TimeSpan.FromMilliseconds(8), new(24, 0)));
    }
}
