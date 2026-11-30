using Mosaica.Core;

namespace Mosaica.Control.Tests;

public sealed class WheelStepTests
{
    [Theory]
    [InlineData(12, 4, 13)]
    [InlineData(12, -4, 11)]
    [InlineData(12.09, 1, 12.25)]
    [InlineData(12.09, -1, 12)]
    [InlineData(12.09, 3, 12.75)]
    [InlineData(12.09, -3, 11.5)]
    [InlineData(12.09, 0, 12.09)]
    [InlineData(12.250000000001, -1, 12)]
    [InlineData(12.249999999999, 1, 12.5)]
    [InlineData(0, -1, 0)]
    [InlineData(30, 1, 30)]
    public void GridUsesDirectionalBoundary(double zoom, int steps, double expected) =>
        Assert.Equal(expected, MapWheelStepCamera.Zoom(zoom, steps));

    [Theory]
    [InlineData(0.1, 1)]
    [InlineData(-0.1, -1)]
    public void TenthTenthReachesOneStep(double delta, int expected)
    {
        var interaction = new MapInputInteraction();
        var version = new WheelCameraVersion(1, 7);
        var count = 0;
        for (var i = 0; i < 10; i++)
        {
            var before = count;
            Assert.True(interaction.HandleWheel(delta, default, () => version, request =>
            {
                count++;
                Assert.Equal(expected, request.Accumulated.Count);
                Assert.Equal(0, request.Accumulated.Remainder);
                return new(true, version, true, 1, default, default);
            }));
            if (i < 9) Assert.Equal(before, count);
        }
        Assert.Equal(1, count);
    }

    [Fact]
    public void ReversalAndResetDropOnlyTheOldFraction()
    {
        var interaction = new MapInputInteraction();
        var version = new WheelCameraVersion(1, 7);
        List<int> steps = [];
        void Wheel(double delta) => Assert.True(interaction.HandleWheel(delta, default, () => version, request =>
        {
            steps.Add(request.Accumulated.Count);
            return new(true, version, true, 1, default, default);
        }));
        Wheel(0.99);
        Wheel(-0.6);
        Assert.Empty(steps);
        Wheel(-0.4);
        Wheel(0.6);
        interaction.ResetWheel();
        Wheel(0.5);
        Assert.Equal(new[] { -1 }, steps);
        Wheel(0.5);
        Assert.Equal(new[] { -1, 1 }, steps);
    }

    [Fact]
    public void ExceptionAndResetDoNotLeaveQueuedWheelsOrRestoreOldRemainder()
    {
        var interaction = new MapInputInteraction();
        var version = new WheelCameraVersion(1, 7);
        var sends = 0;
        WheelStepResult? Settle(WheelStepRequest request)
        {
            sends++;
            return new(true, version, true, 1, default, default);
        }
        bool Wheel(double delta, Func<WheelStepRequest, WheelStepResult?>? submit = null) =>
            interaction.HandleWheel(delta, default, () => version, submit ?? Settle);
        Wheel(0.6);
        Assert.Throws<InvalidOperationException>(() => Wheel(0.5, _ =>
        {
            Wheel(0.9);
            throw new InvalidOperationException();
        }));
        Wheel(0.5);
        Assert.Equal(0, sends);
        Wheel(0.6, request =>
        {
            Wheel(0.9);
            interaction.ResetWheel();
            return Settle(request);
        });
        Wheel(0.5);
        Assert.Equal(1, sends);
        Wheel(0.5);
        Assert.Equal(2, sends);
    }
}
