using Mosaica.Core;

namespace Mosaica.Control.Tests;

public sealed class PresentationSelectionTests
{
    private static readonly PresentationPosition Position = new(new WorldXY(0, 0), 12, new SizeD(1280, 800), 1.5);

    [Fact]
    public void UnreadyCandidateDoesNotChangeSelectionAndStampsAlwaysAdvance()
    {
        var state = new PresentationSelectionState();
        var a = state.Select(new(1, 1, Position), true);
        Assert.Equal(a, state.Select(new(2, 1, Position), false));
        var moved = state.Move(Position with { Zoom = 13 });
        Assert.Equal(a.Stamp.Epoch, moved.Stamp.Epoch);
        Assert.True(moved.Stamp.Revision > a.Stamp.Revision);
        var b = state.Select(new(2, 1, Position), true);
        Assert.True(b.Stamp.Epoch > moved.Stamp.Epoch);
        Assert.True(b.Stamp.Revision > moved.Stamp.Revision);
    }

    [Fact]
    public void DelayedReverseInvalidatedAndTerminalDrawnPostsAreRejected()
    {
        var state = new PresentationSelectionState();
        Assert.Null(state.DrawnPosition);
        var a = state.Select(new(1, 1, Position), true);
        var movedPosition = Position with { Zoom = 13 };
        var b = state.Move(movedPosition);
        Assert.True(state.AcceptDrawn(b.Stamp, movedPosition));
        Assert.False(state.AcceptDrawn(a.Stamp, Position));
        Assert.Equal(movedPosition, state.DrawnPosition);
        state.Invalidate(PresentationInvalidation.Input);
        Assert.False(state.AcceptDrawn(b.Stamp, movedPosition));
        Assert.Null(state.DrawnPosition);
        var c = state.Select(new(2, 1, Position), true);
        state.Invalidate(PresentationInvalidation.Dispose);
        Assert.False(state.AcceptDrawn(c.Stamp, Position));
        var end = state.Current;
        Assert.Equal(end, state.Select(new(3, 1, Position), true));
        Assert.Equal(end, state.Move(Position));
        Assert.Equal(end, state.Invalidate(PresentationInvalidation.Stop));
    }

    [Fact]
    public void NewSelectionKeepsLastConfirmedPositionUntilItsDrawnPostArrives()
    {
        var state = new PresentationSelectionState();
        var a = state.Select(new(1, 1, Position), true);
        Assert.True(state.AcceptDrawn(a.Stamp, Position));
        var newPosition = Position with { Zoom = 17 };
        var b = state.Select(new(2, 1, newPosition), true);
        Assert.Equal(Position, state.DrawnPosition);
        Assert.False(state.AcceptDrawn(a.Stamp, Position));
        Assert.True(state.AcceptDrawn(b.Stamp, newPosition));
        Assert.Equal(newPosition, state.DrawnPosition);
    }
}
