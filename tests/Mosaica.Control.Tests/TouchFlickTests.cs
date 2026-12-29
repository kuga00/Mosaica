using Mosaica.Rendering;

namespace Mosaica.Control.Tests;

public sealed class TouchFlickTests
{
    [Fact]
    public void SwipeGlidesFromTheFirstFrameAndEndsAtTheExactDisplacement()
    {
        var (flick, motion, anchor) = SampleSwipe();
        flick.StartGlide(motion, anchor, hasDoubleTapZoom: false, hasStartedDrag: true, hasWork: true, displayChanged: false);

        var origin = TimeSpan.FromSeconds(1);
        var first = flick.Advance(origin)!.Value;
        Assert.Equal((anchor, anchor, true), first);
        var second = flick.Advance(origin + TimeSpan.FromMilliseconds(40))!.Value;
        var third = flick.Advance(origin + TimeSpan.FromMilliseconds(70))!.Value;
        Assert.Equal(first.To, second.From);
        Assert.True(second.To.X > second.From.X && second.To.Y > second.From.Y);
        Assert.Equal(second.To, third.From);
        Assert.True(third.Running);
        var last = flick.Advance(origin + TimeSpan.FromSeconds(10))!.Value;
        Assert.Equal(third.To, last.From);
        Assert.Equal(new ScreenPoint(anchor.X + motion.Displacement.X, anchor.Y + motion.Displacement.Y), last.To);
        Assert.False(last.Running);
        Assert.False(flick.IsGliding);
        Assert.Null(flick.Advance(origin + TimeSpan.FromSeconds(11)));
    }

    [Theory]
    [InlineData(160, false)]
    [InlineData(164, true)]
    public void ContactMustCrossTapSlopEvenWhenAnEarlierDisplayChanged(double releaseX, bool startedDrag)
    {
        var touch = new MapTouchInteraction();
        var flick = new TouchFlick();
        var origin = new ScreenPoint(160, 0);
        Assert.True(touch.Press(1, origin, TimeSpan.Zero, default));
        Assert.True(flick.Press(origin, TimeSpan.Zero, touch.Count, touch.Suppressed, otherPointerHeld: false));
        var edge = new ScreenPoint(163, 0);
        touch.Move(1, edge);
        flick.Move(edge, TimeSpan.FromMilliseconds(1));
        touch.Move(1, origin);
        flick.Move(origin, TimeSpan.FromMilliseconds(2));
        Assert.False(touch.HasStartedDrag);

        var release = new ScreenPoint(releaseX, 0);
        var time = TimeSpan.FromMilliseconds(3);
        var motion = Assert.IsType<MapPanDecay>(flick.SampleRelease(release, time, touch.Count, touch.Suppressed));
        Assert.True(double.Hypot(motion.Displacement.X, motion.Displacement.Y) >= 4);
        var tap = touch.Release(1, release, time, default);
        Assert.Equal(startedDrag, touch.HasStartedDrag);
        flick.StartGlide(motion, release, tap is not null, touch.HasStartedDrag, touch.HasWork, displayChanged: true);

        Assert.Equal(startedDrag, flick.IsGliding);
    }

    [Fact]
    public void ASecondContactDisablesFlickEvenAfterItLeaves()
    {
        var flick = new TouchFlick();
        Assert.True(flick.Press(default, TimeSpan.Zero, 1, suppressed: false, otherPointerHeld: false));
        flick.Move(new(24, 0), TimeSpan.FromMilliseconds(8));
        Assert.False(flick.Press(new(50, 0), TimeSpan.FromMilliseconds(9), 2, suppressed: false, otherPointerHeld: true));
        Assert.Null(flick.SampleRelease(new(50, 0), TimeSpan.FromMilliseconds(10), 2, suppressed: false));

        flick.Move(new(48, 0), TimeSpan.FromMilliseconds(16));
        flick.Move(new(72, 0), TimeSpan.FromMilliseconds(24));
        Assert.Null(flick.SampleRelease(new(72, 0), TimeSpan.FromMilliseconds(24), 1, suppressed: false));
        Assert.False(flick.IsGliding);
    }

    [Fact]
    public void DisplacementUnderFourPixelsDoesNotStartGlide()
    {
        var (flick, motion, anchor) = SampleSwipe(dx: 2, dy: 0);
        Assert.InRange(motion.Displacement.X, 0.5, 3.99);
        flick.StartGlide(motion, anchor, hasDoubleTapZoom: false, hasStartedDrag: true, hasWork: true, displayChanged: true);

        Assert.Null(flick.Advance(TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, true)]
    [InlineData(true, true, true, false)]
    public void ReleaseRequiresDragWorkOrAChangedDisplayAndCannotBeATap(
        bool isTap, bool hasWork, bool displayChanged, bool glides)
    {
        var (flick, motion, anchor) = SampleSwipe();
        flick.StartGlide(motion, anchor, isTap, hasStartedDrag: true, hasWork, displayChanged);
        Assert.Equal(glides, flick.IsGliding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellingAnActiveGlidePreventsAnyMoreSteps(bool clear)
    {
        var (flick, motion, anchor) = SampleSwipe();
        flick.StartGlide(motion, anchor, hasDoubleTapZoom: false, hasStartedDrag: true, hasWork: true, displayChanged: false);
        Assert.NotNull(flick.Advance(TimeSpan.Zero));
        Assert.NotNull(flick.Advance(TimeSpan.FromMilliseconds(30)));
        if (clear) flick.Clear();
        else Assert.True(flick.StopGlide());

        Assert.False(flick.IsGliding);
        Assert.Null(flick.Advance(TimeSpan.FromMilliseconds(60)));
    }

    private static (TouchFlick Flick, MapPanDecay Motion, ScreenPoint Anchor) SampleSwipe(double dx = 20, double dy = 5)
    {
        var flick = new TouchFlick();
        Assert.True(flick.Press(new(10, 20), TimeSpan.Zero, 1, suppressed: false, otherPointerHeld: false));
        flick.Move(new(10 + dx, 20 + dy), TimeSpan.FromMilliseconds(10));
        var endTime = TimeSpan.FromMilliseconds(20);
        var anchor = new ScreenPoint(10 + 2 * dx, 20 + 2 * dy);
        flick.Move(anchor, endTime);
        var motion = Assert.IsType<MapPanDecay>(flick.SampleRelease(anchor, endTime, 1, suppressed: false));
        return (flick, motion, anchor);
    }
}
