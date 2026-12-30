namespace Mosaica.Control.Tests;

public sealed class PanReleaseVelocityBatchTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0.03)]
    [InlineData(4, 0.03)]
    [InlineData(6, 0.03)]
    [InlineData(2, 0.6)]
    [InlineData(4, 0.6)]
    [InlineData(6, 0.6)]
    public void BatchedDeliveryKeepsReleaseVelocityCloseToActualMovement(int batchSize, double gapMs)
    {
        const double speed = 800;
        const int samplesPerSecond = 120;
        var samples = new PanReleaseVelocity();
        for (var i = 0; i <= samplesPerSecond; i++)
        {
            var sampleTime = TimeSpan.FromSeconds((double)i / samplesPerSecond);
            var batchStart = TimeSpan.FromSeconds((double)(i / batchSize * batchSize) / samplesPerSecond);
            var withinBatch = TimeSpan.FromMilliseconds(i % batchSize * gapMs);
            samples.Record(batchStart + withinBatch, new(speed * sampleTime.TotalSeconds, 0));
        }

        var velocity = samples.AtRelease(TimeSpan.FromSeconds(1), new(speed, 0));

        if (batchSize == 1) Assert.Equal(speed, velocity.X, precision: 9);
        else Assert.InRange(velocity.X, 533, 803);
        Assert.Equal(0, velocity.Y);
    }

    [Fact]
    public void BatchThatSpansOneMillisecondDoesNotCreateASecondMovingInterval()
    {
        var samples = new PanReleaseVelocity();
        samples.Record(TimeSpan.Zero, default);
        samples.Record(TimeSpan.FromMilliseconds(16), new(10, 0));
        samples.Record(TimeSpan.FromMilliseconds(16.99), new(20, 0));
        samples.Record(TimeSpan.FromMilliseconds(17.01), new(40, 0));

        Assert.Equal(default, samples.AtRelease(TimeSpan.FromMilliseconds(17.1), new(40, 0)));
    }

    [Fact]
    public void ContinuousSubMillisecondInputStillProducesMovingIntervals()
    {
        const int lastSample = 8013; // Release partway through the final batch.
        var samples = new PanReleaseVelocity();
        for (var i = 0; i <= lastSample; i++)
            samples.Record(TimeSpan.FromTicks(i * 1250), new(i / 10.0, 0));

        var velocity = samples.AtRelease(TimeSpan.FromTicks(lastSample * 1250), new(lastSample / 10.0, 0));

        Assert.InRange(velocity.X, 600, 800);
        Assert.Equal(0, velocity.Y);
    }

    [Fact]
    public void NearPressAndReleasePositionsDoNotAddIndependentIntervals()
    {
        var samples = new PanReleaseVelocity();
        samples.Record(TimeSpan.Zero, default);
        samples.Record(TimeSpan.FromMilliseconds(0.5), new(2, 0));
        samples.Record(TimeSpan.FromMilliseconds(10), new(12, 0));

        Assert.Equal(default, samples.AtRelease(TimeSpan.FromMilliseconds(10.5), new(14, 0)));
    }
}
