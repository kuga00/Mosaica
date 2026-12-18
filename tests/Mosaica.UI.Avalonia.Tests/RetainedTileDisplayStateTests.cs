using Mosaica.Core;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed class RetainedTileDisplayStateTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task PointerPositionUpdateDoesNotWaitForAnInFlightTileDraw()
    {
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 12, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(1200, 900), 1));
        var state = new RetainedTileDisplayState(viewport);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ViewportSnapshot? inFlightBefore = null, inFlightAfter = null;
        using var release = new ManualResetEventSlim();
        var draw = Task.Run(() => state.TryDraw(view =>
        {
            inFlightBefore = view;
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("test draw gate");
            inFlightAfter = view;
        }));
        Task? update = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var next = new ViewportSnapshot(new CameraState(new WorldXY(10, 0), 12, 0, Insets.Zero), viewport.Metrics);
            update = Task.Run(() => { updateStarted.SetResult(); state.Update(next); });
            await updateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The draw gate is intentionally never released before this await.
            // This checks a dependency, not a real-world performance threshold.
            await update.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(draw.IsCompleted);
            release.Set();
            await draw;
            Assert.Same(viewport, inFlightBefore);
            Assert.Same(viewport, inFlightAfter);
            ViewportSnapshot? observed = null;
            Assert.True(state.TryDraw(view => observed = view));
            Assert.Equal(next, observed);
            state.Invalidate();
            Assert.False(state.TryDraw(_ => throw new InvalidOperationException("revoked draw")));
        }
        finally
        {
            release.Set();
            await draw.WaitAsync(TimeSpan.FromSeconds(5));
            if (update is not null) await update.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task PositionUpdatesCannotReviveRevokedContent()
    {
        var view = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 12, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(1200, 900), 1));
        for (var i = 0; i < 100; i++)
        {
            var state = new RetainedTileDisplayState(view);
            var next = new ViewportSnapshot(new CameraState(new WorldXY(10, 0), 12, 0, Insets.Zero), view.Metrics);
            await Task.WhenAll(Task.Run(() => state.Update(next)), Task.Run(state.Invalidate));
            state.Update(view);
            Assert.False(state.TryDraw(_ => throw new InvalidOperationException("revived")));
        }
    }

    [Theory]
    [InlineData("zoom")]
    [InlineData("size")]
    [InlineData("dpi")]
    [InlineData("bearing")]
    [InlineData("padding")]
    public void NonPositionChangesStillRevokeContent(string change)
    {
        var camera = new CameraState(new WorldXY(0, 0), 12, 0, Insets.Zero);
        var metrics = new ViewportMetrics(new SizeD(1200, 900), 1);
        var state = new RetainedTileDisplayState(new(camera, metrics));
        var changedCamera = new CameraState(camera.CenterWorld, change == "zoom" ? 13 : 12,
            change == "bearing" ? 1 : 0, change == "padding" ? new Insets(1, 1, 1, 1) : Insets.Zero);
        var changedMetrics = new ViewportMetrics(new SizeD(change == "size" ? 1201 : 1200, 900), change == "dpi" ? 2 : 1);
        state.Update(new(changedCamera, changedMetrics));
        Assert.False(state.TryDraw(_ => throw new InvalidOperationException("incompatible")));
    }
}
