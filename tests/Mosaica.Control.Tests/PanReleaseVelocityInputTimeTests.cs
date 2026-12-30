using Mosaica.Rendering;

namespace Mosaica.Control.Tests;

public sealed class PanReleaseVelocityInputTimeTests
{
    private const double MeasuredSpeed = 1570;
    private static readonly (double Receipt, int X)[][] FirstDrags =
    [
        [(0, 580), (4, 560), (113.4, 380), (117.9, 380)],
        [(0, 580), (3.5, 560), (107.4, 400), (109.2, 380), (127.3, 380)],
        [(0, 580), (3.5, 560), (98.9, 400), (105.9, 380), (124.3, 380)],
        [(0, 580), (3.5, 560), (105.5, 400), (107.6, 380), (125.8, 380)],
        [(0, 580), (3.4, 560), (93.6, 400), (106.9, 380), (125.2, 380)],
        [(0, 580), (3.5, 560), (108.3, 380), (126, 380)],
    ];

    public static IEnumerable<object[]> RecordedDrags()
    {
        for (var run = 0; run < FirstDrags.Length; run++)
        foreach (var interval in new[] { 12, 16, 20 })
        foreach (var quantum in new[] { 1, 16 })
            yield return [run, interval, quantum];
    }

    [Theory]
    [MemberData(nameof(RecordedDrags))]
    public void FirstDragAfterUiStallStaysWithinDistanceLimit(int run, int interval, int quantum)
    {
        var velocity = new PanReleaseVelocity();
        var raw = FirstDrags[run];
        for (var i = 0; i < raw.Length - 1; i++)
        {
            var (receipt, x) = raw[i];
            // Each 20 px step represents one input interval, including steps
            // coalesced by the platform. The receipt sequence is unmodified.
            var sourceMs = (580 - x) / 20 * interval;
            velocity.Record(Ms(receipt), new(x, 0), Timestamp(sourceMs, quantum));
        }
        var (up, end) = raw[^1];
        var release = velocity.AtRelease(Ms(up), new(end, 0),
            Timestamp((580 - end) / 20 * interval + interval, quantum));

        Assert.InRange(Distance(release), 1, 1.5 * Distance(new(MeasuredSpeed, 0)));
        Assert.True(release.X < 0);
        Assert.Equal(0, release.Y);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ReceiptTimeAloneOvershootsOnRecordedDrags(int run)
    {
        var velocity = new PanReleaseVelocity();
        var raw = FirstDrags[run];
        foreach (var (receipt, x) in raw[..^1]) velocity.Record(Ms(receipt), new(x, 0));
        var (up, end) = raw[^1];

        Assert.True(Distance(velocity.AtRelease(Ms(up), new(end, 0))) > 1.5 * Distance(new(MeasuredSpeed, 0)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public void ReleasedDuringSubMillisecondBacklogStaysWithinDistanceLimit(int quantum)
    {
        var velocity = new PanReleaseVelocity();
        velocity.Record(TimeSpan.Zero, default, Timestamp(0, quantum));
        velocity.Record(Ms(10), new(15, 0), Timestamp(10, quantum));
        for (var i = 2; i < 11; i++)
            velocity.Record(Ms(110 + (i - 2) * 0.7), new(15 * i, 0), Timestamp(i * 10, quantum));

        var result = velocity.AtRelease(Ms(116), new(165, 0), Timestamp(110, quantum));

        // With 16 ms ticks, a 40 ms interval can be measured as 32 ms.
        // The resulting distance is about 8 px above the 1.5x limit.
        var limit = quantum == 16 ? 1.6 : 1.5;
        Assert.InRange(Distance(result), 1, limit * Distance(new(1500, 0)));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(125)]
    [InlineData(240)]
    [InlineData(500)]
    [InlineData(1000)]
    public void SmoothDeliveryKeepsExactVelocity(int hz)
    {
        var receiptOnly = new PanReleaseVelocity();
        var withSource = new PanReleaseVelocity();
        for (var i = 0; i <= hz / 5; i++)
        {
            var time = Ms(i * 1000.0 / hz);
            var point = new ScreenPoint(i * 610.0 / hz, i * i * 0.4 / hz);
            receiptOnly.Record(time, point);
            withSource.Record(time, point, Timestamp((int)time.TotalMilliseconds, 16));
        }
        var up = Ms(204);
        var end = new ScreenPoint(122, 18);
        var expected = receiptOnly.AtRelease(up, end);
        var actual = withSource.AtRelease(up, end, Timestamp(204, 16));

        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.X), BitConverter.DoubleToInt64Bits(actual.X));
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Y), BitConverter.DoubleToInt64Bits(actual.Y));
    }

    [Theory]
    [InlineData(50, 1)]
    [InlineData(100, 1)]
    [InlineData(150, 1)]
    [InlineData(50, 16)]
    [InlineData(100, 16)]
    [InlineData(150, 16)]
    public void WaitingBeforeMovingDoesNotShortenTheFlick(int wait, int quantum) =>
        Assert.Equal(AfterWaiting(0, quantum), AfterWaiting(wait, quantum));

    [Fact]
    public void CoalescedMovementIsLimitedByInputTime() =>
        Assert.InRange(Replay([(0, 0, 0), (10, 10, 2), (110, 94, 22), (112, 102, 34),
            (114, 110, 46), (130, 126, 46)], useInputTime: true).X, 1, 1500);

    [Fact]
    public void MovementWithinTheStartingTimestampContributesToTheLimit()
    {
        (int Receipt, int Input, int X)[] events =
            [(0, 1000, 0), (50, 1000, 24), (52, 1016, 25), (54, 1032, 26), (56, 1032, 26)];

        Assert.Equal(Replay(events, useInputTime: false), Replay(events, useInputTime: true));
    }

    [Fact]
    public void FlickOfOnlySixMillisecondsAfterWaitingMayBeShorter()
    {
        (int Receipt, int Input, int X)[] events =
            [(0, 0, 0), (10, 10, 2), (110, 110, 14), (112, 112, 17), (114, 114, 20), (116, 116, 20)];
        Assert.InRange(Replay(events, useInputTime: true).X, 0, Replay(events, useInputTime: false).X);
    }

    [Theory]
    [InlineData(60, 1)]
    [InlineData(60, 16)]
    [InlineData(125, 1)]
    [InlineData(125, 16)]
    [InlineData(1000, 1)]
    [InlineData(1000, 16)]
    public void WaitingAfterAnInitialMoveKeepsFlicksOfAtLeast32InputMilliseconds(int hz, int quantum)
    {
        Assert.Equal(Distance(ReleaseAfterPause(0)), Distance(ReleaseAfterPause(100)), precision: 8);

        ScreenPoint ReleaseAfterPause(int pause)
        {
            var velocity = new PanReleaseVelocity();
            velocity.Record(Ms(0), default, Timestamp(0, quantum));
            velocity.Record(Ms(10), new(20, 0), Timestamp(10, quantum));
            var sampleCount = (int)Math.Ceiling(hz * 0.096);
            for (var i = 1; i <= sampleCount; i++)
            {
                var movementMs = i * 1000.0 / hz;
                var ms = 10 + pause + movementMs;
                velocity.Record(Ms(ms), new(20 + movementMs, 0), Timestamp((int)ms, quantum));
            }
            var duration = sampleCount * 1000.0 / hz;
            var release = 12 + pause + duration;
            return velocity.AtRelease(Ms(release), new(20 + duration, 0), Timestamp((int)release, quantum));
        }
    }

    [Fact]
    public void DecelerationBeforeReleaseRemainsTheLimit()
    {
        var receiptOnly = new PanReleaseVelocity();
        var withSource = new PanReleaseVelocity();
        var points = new (int Receipt, int Input, int X)[]
        {
            (0, 0, 0), (10, 10, 15), (110, 20, 30), (112, 30, 45),
            (122, 40, 60), (135, 55, 67), (150, 70, 70), (165, 85, 71),
        };
        foreach (var (receipt, input, x) in points)
        {
            receiptOnly.Record(Ms(receipt), new(x, 0));
            withSource.Record(Ms(receipt), new(x, 0), Timestamp(input, 1));
        }

        var expected = receiptOnly.AtRelease(Ms(180), new(71, 0));
        Assert.True(expected.X > 0);
        Assert.Equal(expected, withSource.AtRelease(Ms(180), new(71, 0), Timestamp(100, 1)));
    }

    [Fact]
    public void CounterWrapMatchesOrdinaryInputTime() =>
        Assert.Equal(BurstWithClock(static value => 1000 + value),
            BurstWithClock(static value => unchecked(uint.MaxValue - 20 + value)));

    [Fact]
    public void EightKilohertzFlickAfterReceiptStallStillGlides()
    {
        var smooth = ReleaseAt8000Hz(stall: false);
        var stalled = ReleaseAt8000Hz(stall: true);

        Assert.True(stalled.X > 0);
        Assert.InRange(stalled.X, 0, smooth.X);
        Assert.True(Distance(stalled) > 0);

        static ScreenPoint ReleaseAt8000Hz(bool stall)
        {
            var velocity = new PanReleaseVelocity();
            velocity.Record(TimeSpan.Zero, default, 1000);
            var start = stall ? 51 : 1;
            var receiptInterval = stall ? 0.0625 : 0.125;
            const int release = 511;
            for (var i = 0; i < release; i++)
                velocity.Record(Ms(start + i * receiptInterval), PointAt(i), (uint)(1000 + start + i / 8));

            return velocity.AtRelease(Ms(start + release * receiptInterval), PointAt(release),
                (uint)(1000 + start + release / 8));
        }

        // Accelerate so the smooth release speed exceeds the 32 ms average even with timestamp quantization.
        static ScreenPoint PointAt(int sample) => new(sample * (0.125 + sample / 16384.0), 0);
    }

    [Fact]
    public void InputTimeReversalBreaksTheMinimumSpan() =>
        Assert.Equal(default, Replay([(0, 1000, 0), (16, 1016, 24), (116, 1008, 48),
            (118, 1032, 72), (133, 1032, 72)], useInputTime: true));

    [Fact]
    public void ReversalUsesPathDistanceAndKeepsReceiptVelocityDirection()
    {
        var velocity = new PanReleaseVelocity();
        velocity.Record(Ms(0), default, 1000);
        velocity.Record(Ms(20), new(20, 0), 1016);
        velocity.Record(Ms(120), new(-20, 0), 1032);
        velocity.Record(Ms(122), default, 1048);
        var result = velocity.AtRelease(Ms(138), default, 1064);

        Assert.Equal(1875, result.X, precision: 9); // 60 px of travel in 32 ms.
        Assert.Equal(0, result.Y);
    }

    [Fact]
    public void FrozenReversedAndVeryShortClocksCannotLaunchAFlick()
    {
        Assert.Equal(default, BurstWithClock(static _ => 0));
        Assert.Equal(default, BurstWithClock(static value => 1000 - value));
        Assert.Equal(default, BurstWithClock(static value => 1000 + value / 20));
    }

    private static ScreenPoint BurstWithClock(Func<uint, uint> clock)
    {
        var velocity = new PanReleaseVelocity();
        velocity.Record(Ms(0), default, clock(0));
        velocity.Record(Ms(16), new(24, 0), clock(16));
        velocity.Record(Ms(116), new(48, 0), clock(32));
        velocity.Record(Ms(118), new(72, 0), clock(48));
        return velocity.AtRelease(Ms(133), new(72, 0), clock(64));
    }

    private static ScreenPoint AfterWaiting(int wait, int quantum)
    {
        var velocity = new PanReleaseVelocity();
        velocity.Record(TimeSpan.Zero, default, Timestamp(0, quantum));
        for (var i = 1; i <= 6; i++)
            velocity.Record(Ms(wait + i * 14), new(i * 22, 0), Timestamp(wait + i * 14, quantum));
        return velocity.AtRelease(Ms(wait + 96), new(132, 0), Timestamp(wait + 96, quantum));
    }

    private static uint Timestamp(int ms, int quantum) => (uint)((1000 + ms) / quantum * quantum);
    private static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);

    private static ScreenPoint Replay((int Receipt, int Input, int X)[] events, bool useInputTime)
    {
        var velocity = new PanReleaseVelocity();
        foreach (var (receipt, input, x) in events[..^1])
            velocity.Record(Ms(receipt), new(x, 0), useInputTime ? (uint)input : null);
        var (up, upInput, end) = events[^1];
        return velocity.AtRelease(Ms(up), new(end, 0), useInputTime ? (uint)upInput : null);
    }

    private static double Distance(ScreenPoint velocity) =>
        MapPanDecay.TryCreate(velocity) is { } decay
            ? double.Hypot(decay.Displacement.X, decay.Displacement.Y) : 0;
}
