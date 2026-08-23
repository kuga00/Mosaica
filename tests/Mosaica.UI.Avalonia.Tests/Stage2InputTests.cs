using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class Stage2InputTests
{
    [Fact]
    public void L1_5_L1_6_L1_7_PanUsesProjectorAndFrameCoalescing()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var control = CreateControl(scheduler, new TilePyramidSpec(0, 4, wrapX: true));
            var window = new Window { Width = 100, Height = 100, Content = control };
            var events = 0;

            try
            {
                control.CameraChanged += (_, _) => events++;
                window.Show();
                Layout(window, 100, 100);

                var before = control.Viewport.Camera;
                var beforeWorld = before.CenterWorld;
                var beforeSubmits = control.SubmitCount;
                var pixelsPerMeter = RenderMath.ComputeWorldPixelsPerMeter(before.Zoom);

                window.MouseDown(new Point(50, 50), MouseButton.Left);
                window.MouseMove(new Point(50, 60));

                var afterFirst = control.Viewport.Camera;
                var firstDeltaMeters = afterFirst.CenterWorld.Y - beforeWorld.Y;
                Assert.Equal(before.Zoom, afterFirst.Zoom);
                Assert.Equal(0, afterFirst.BearingDegrees);
                Assert.Equal(10.0 / pixelsPerMeter, firstDeltaMeters, precision: 8);
                Assert.True(afterFirst.CenterWorld.Y > beforeWorld.Y);
                Assert.Equal(beforeSubmits, control.SubmitCount);
                Assert.Equal(1, events);

                window.MouseMove(new Point(50, 70));
                var afterSecond = control.Viewport.Camera;
                Assert.Equal(before.Zoom, afterSecond.Zoom);
                Assert.Equal(beforeSubmits, control.SubmitCount);
                Assert.Equal(2, events);

                window.MouseUp(new Point(50, 70), MouseButton.Left);
                Assert.Equal(beforeSubmits + 1, control.SubmitCount);
                Assert.Equal(afterSecond, control.Viewport.Camera);
                scheduler.AdvanceFrame(); // the released callback is stale
                Assert.Equal(beforeSubmits + 1, control.SubmitCount);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void L1_8_L1_9_WheelKeepsAnchorAndHonorsClamp()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var control = CreateControl(scheduler, new TilePyramidSpec(0, 4, wrapX: true));
            control.Zoom = 1;
            var window = new Window { Width = 100, Height = 100, Content = control };

            try
            {
                window.Show();
                Layout(window, 100, 100);
                var pointer = new Point(75, 25);
                var beforeViewport = control.Viewport;
                var beforeWorld = new ScreenProjector(beforeViewport)
                    .Unproject(new ScreenPoint(pointer.X, pointer.Y));
                var beforeSubmits = control.SubmitCount;
                var events = 0;
                control.CameraChanged += (_, _) => events++;

                window.MouseWheel(pointer, new Vector(0, 1));

                Assert.Equal(1.25, control.Zoom, precision: 12);
                Assert.Equal(beforeSubmits, control.SubmitCount);
                Assert.Equal(1, events);
                Assert.Equal(0, control.Viewport.Camera.BearingDegrees);
                var afterWorld = new ScreenProjector(control.Viewport)
                    .Unproject(new ScreenPoint(pointer.X, pointer.Y));
                Assert.Equal(beforeWorld.X, afterWorld.X, precision: 6);
                Assert.Equal(beforeWorld.Y, afterWorld.Y, precision: 6);
                scheduler.AdvanceFrame();
                Assert.Equal(beforeSubmits + 1, control.SubmitCount);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            // The requested value (1.9 + 0.25) exceeds the source maximum. The
            // anchor must be solved at the clamped effective zoom (2), not at
            // the out-of-range provisional value (2.15).
            var clampedAnchorScheduler = new ManualAnimationFrameScheduler();
            var clampedAnchor = CreateControl(
                clampedAnchorScheduler,
                new TilePyramidSpec(0, 2, wrapX: true));
            clampedAnchor.Zoom = 1.9;
            var clampedAnchorWindow = new Window
            {
                Width = 100,
                Height = 100,
                Content = clampedAnchor,
            };
            try
            {
                clampedAnchorWindow.Show();
                Layout(clampedAnchorWindow, 100, 100);
                var anchor = new Point(75, 25);
                var beforeViewport = clampedAnchor.Viewport;
                var beforeWorld = new ScreenProjector(beforeViewport)
                    .Unproject(new ScreenPoint(anchor.X, anchor.Y));

                clampedAnchorWindow.MouseWheel(anchor, new Vector(0, 1));

                Assert.Equal(2, clampedAnchor.Zoom);
                var afterWorld = new ScreenProjector(clampedAnchor.Viewport)
                    .Unproject(new ScreenPoint(anchor.X, anchor.Y));
                Assert.True(Math.Abs(beforeWorld.X - afterWorld.X) < 1,
                    $"longitude anchor moved by {beforeWorld.X - afterWorld.X} meters");
                Assert.True(Math.Abs(beforeWorld.Y - afterWorld.Y) < 1,
                    $"latitude anchor moved by {beforeWorld.Y - afterWorld.Y} meters");
            }
            finally
            {
                clampedAnchorWindow.Close();
                clampedAnchor.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            var clampedScheduler = new ManualAnimationFrameScheduler();
            var clamped = CreateControl(clampedScheduler, new TilePyramidSpec(1, 2, wrapX: true));
            clamped.Zoom = 2;
            var clampedWindow = new Window { Width = 100, Height = 100, Content = clamped };
            try
            {
                clampedWindow.Show();
                Layout(clampedWindow, 100, 100);
                var initialZoom = clamped.Zoom;
                var initialSubmits = clamped.SubmitCount;
                var initialEvents = 0;
                clamped.CameraChanged += (_, _) => initialEvents++;

                clampedWindow.MouseWheel(new Point(50, 50), new Vector(0, 1));
                Assert.Equal(initialZoom, clamped.Zoom);
                Assert.Equal(initialSubmits, clamped.SubmitCount);
                Assert.Equal(0, initialEvents);

                clampedWindow.MouseWheel(new Point(50, 50), new Vector(0, -1));
                Assert.Equal(1.75, clamped.Zoom, precision: 12);
                Assert.Equal(initialSubmits, clamped.SubmitCount);
                Assert.Equal(1, initialEvents);
                clampedScheduler.AdvanceFrame();
                Assert.Equal(initialSubmits + 1, clamped.SubmitCount);

                clampedWindow.MouseWheel(new Point(50, 50), new Vector(0, -3));
                Assert.Equal(1, clamped.Zoom);
                Assert.Equal(initialSubmits + 1, clamped.SubmitCount);
                Assert.Equal(2, initialEvents);
                clampedScheduler.AdvanceFrame();
                Assert.Equal(initialSubmits + 2, clamped.SubmitCount);

                clampedWindow.MouseWheel(new Point(50, 50), new Vector(0, -1));
                Assert.Equal(1, clamped.Zoom);
                Assert.Equal(initialSubmits + 2, clamped.SubmitCount);
                Assert.Equal(2, initialEvents);
            }
            finally
            {
                clampedWindow.Close();
                clamped.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Theory]
    [InlineData(1.0, 2.25)]
    [InlineData(-1.0, 1.75)]
    [InlineData(0.5, 2.125)]
    [InlineData(-0.5, 1.875)]
    public void FractionalWheelDeltaScalesByQuarterWithoutImmediateSubmission(
        double delta,
        double expectedZoom)
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var control = CreateControl(scheduler, new TilePyramidSpec(0, 4, wrapX: true));
            control.Zoom = 2;
            var window = new Window { Width = 100, Height = 100, Content = control };
            try
            {
                window.Show();
                Layout(window, 100, 100);
                Assert.Equal(2, control.Viewport.Camera.Zoom, precision: 12);
                var beforeSubmits = control.SubmitCount;

                Assert.True(control.ApplyWheelForTesting(delta, new Point(50, 50)));

                Assert.Equal(expectedZoom, control.Zoom, precision: 12);
                Assert.Equal(expectedZoom, control.Viewport.Camera.Zoom, precision: 12);
                Assert.Equal(beforeSubmits, control.SubmitCount);
                scheduler.AdvanceFrame();
                Assert.Equal(beforeSubmits + 1, control.SubmitCount);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void L1_12_ProgrammaticCommitInvalidatesPendingInteractiveFrame()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var control = CreateControl(scheduler, new TilePyramidSpec(0, 4, wrapX: true));
            var window = new Window { Width = 100, Height = 100, Content = control };
            var events = 0;

            try
            {
                window.Show();
                Layout(window, 100, 100);
                control.CameraChanged += (_, _) => events++;
                var initialSubmits = control.SubmitCount;

                window.MouseWheel(new Point(50, 50), new Vector(0, 1));
                window.MouseWheel(new Point(50, 50), new Vector(0, 1));
                Assert.Equal(initialSubmits, control.SubmitCount);
                Assert.True(control.IsAnimationFramePendingForTesting);

                control.SetCamera(new LngLat(10, 10), 3);
                var programmaticCamera = control.Viewport.Camera;
                var afterProgrammaticSubmit = control.SubmitCount;
                var afterProgrammaticEvents = events;

                Assert.Equal(initialSubmits + 1, afterProgrammaticSubmit);
                Assert.Equal(3, afterProgrammaticEvents);

                // The callback armed by the interactive burst is stale. It
                // must not resubmit coverage or alter the programmatic state.
                scheduler.AdvanceFrame();
                Assert.Equal(afterProgrammaticSubmit, control.SubmitCount);
                Assert.Equal(programmaticCamera, control.Viewport.Camera);
                Assert.Equal(afterProgrammaticEvents, events);
                Assert.False(control.IsAnimationFramePendingForTesting);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void L1_12_StaleOutstandingCallbackAllowsNextInteractiveBurst()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var control = CreateControl(scheduler, new TilePyramidSpec(0, 4, wrapX: true));
            var window = new Window { Width = 100, Height = 100, Content = control };

            try
            {
                window.Show();
                Layout(window, 100, 100);
                var initialSubmits = control.SubmitCount;

                // Callback A is physically pending in the manual scheduler.
                window.MouseWheel(new Point(50, 50), new Vector(0, 1));
                Assert.True(control.IsAnimationFramePendingForTesting);

                // The programmatic commit makes A logically stale, but cannot
                // remove A from the scheduler.
                control.SetCamera(new LngLat(5, 5), 2);
                var afterProgrammaticSubmits = control.SubmitCount;
                Assert.Equal(initialSubmits + 1, afterProgrammaticSubmits);
                Assert.True(control.IsAnimationFramePendingForTesting);

                // Start the next burst before stale A fires. RequestFrame must
                // not overwrite/re-request the single physical callback.
                window.MouseWheel(new Point(50, 50), new Vector(0, 1));
                Assert.Equal(afterProgrammaticSubmits, control.SubmitCount);

                scheduler.AdvanceFrame(); // stale A fires and arms callback B
                Assert.Equal(afterProgrammaticSubmits, control.SubmitCount);
                Assert.True(control.IsAnimationFramePendingForTesting);

                scheduler.AdvanceFrame(); // current B closes the burst
                Assert.Equal(afterProgrammaticSubmits + 1, control.SubmitCount);
                Assert.False(control.IsAnimationFramePendingForTesting);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void L1_11_L1_12_L1_13_CoalescerUsesLatestStateAndInvalidatesStaleCallbacks()
    {
        var scheduler = new ManualAnimationFrameScheduler();
        var submitted = new List<CameraState>();
        var latest = default(CameraState);
        var coalescer = new CameraRefreshCoalescer(
            scheduler,
            () => submitted.Add(latest));
        var first = Camera(0, 0);
        var second = Camera(1, 0);
        var third = Camera(2, 0);
        var fourth = Camera(3, 0);

        latest = first;
        coalescer.Commit(first);
        Assert.Empty(submitted);
        Assert.True(coalescer.IsFramePending);

        latest = second;
        coalescer.Commit(second);
        latest = third;
        coalescer.Commit(third);
        Assert.Empty(submitted);

        scheduler.AdvanceFrame();
        Assert.Equal(new[] { third }, submitted);

        latest = fourth;
        coalescer.Commit(fourth);
        coalescer.Release();
        Assert.Equal(new[] { third, fourth }, submitted);

        scheduler.AdvanceFrame();
        Assert.Equal(2, submitted.Count);

        // Releasing an already-submitted latest state is a no-op.
        latest = fourth;
        coalescer.Commit(fourth);
        var afterCommit = submitted.Count;
        Assert.Equal(2, afterCommit);
        coalescer.Release();
        Assert.Equal(afterCommit, submitted.Count);
        Assert.Equal(fourth, submitted[^1]);
    }

    [Fact]
    public Task L1_11_L1_12_L1_13_ReadyQuiescenceAndStaleNotificationAreObserved() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1);
            options.Decoder = static _ => new DecodedVectorTile([]);
            var source = new BlockingDataSource();
            var control = new MapControl(scheduler, options)
            {
                Source = source,
                Style = CreateStyle(),
            };
            var window = new Window { Width = 64, Height = 64, Content = control };

            try
            {
                window.Show();
                Layout(window, 64, 64);
                await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

                var handle = control.Controller.CurrentHandle;
                Assert.NotNull(handle);
                var tile = Assert.Single(control.Placements).Tile;
                var readyOutcome = handle!.WaitForOutcomeAsync(tile).AsTask();
                var readyAndQuiesced = Task.Run(async () =>
                {
                    var outcome = await readyOutcome.ConfigureAwait(false);
                    await control.Controller.WaitForReadyMonitorQuiescenceForTesting()
                        .ConfigureAwait(false);
                    return outcome.Kind;
                });
                var closeResult = new TaskCompletionSource<(TileLoadOutcomeKind Kind, int Invalidates, long Submits)>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                // Queue detach before the Ready callback is posted. The
                // callback waits for the actual Ready outcome and monitor
                // quiescence, proving that ApplyReadyNotification is stale.
                // Never synchronously block the UI dispatcher while waiting
                // for the worker-side ready monitor.  In the full suite a
                // preceding test may leave one continuation queued on the
                // same headless dispatcher; GetResult() here used to make
                // that otherwise bounded race a permanent deadlock.
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        var kind = await readyAndQuiesced.ConfigureAwait(true);
                        window.Close();
                        closeResult.TrySetResult((
                            kind,
                            control.InvalidateRequestCount,
                            control.SubmitCount));
                    }
                    catch (Exception exception)
                    {
                        closeResult.TrySetException(exception);
                    }
                });
                source.Release.TrySetResult(true);
                var closed = await closeResult.Task.WaitAsync(TimeSpan.FromSeconds(2));
                await Dispatcher.UIThread.InvokeAsync(() => { });

                Assert.Equal(0, control.Controller.PendingReadyMonitorCount);
                Assert.Equal(TileLoadOutcomeKind.Ready, closed.Kind);
                Assert.Equal(closed.Invalidates, control.InvalidateRequestCount);
                Assert.Equal(closed.Submits, control.SubmitCount);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Fact]
    public void L1_11_L1_12_L1_13_ReleaseInvalidatesOldCallbackBeforeNextBurst()
    {
        var scheduler = new RecordingAnimationFrameScheduler();
        var submitted = new List<CameraState>();
        var latest = default(CameraState);
        var coalescer = new CameraRefreshCoalescer(
            scheduler,
            () => submitted.Add(latest));
        var first = Camera(0, 0);
        var second = Camera(1, 0);
        var third = Camera(2, 0);

        latest = first;
        coalescer.Commit(first);
        coalescer.Release();

        latest = second;
        coalescer.Commit(second);
        latest = third;
        coalescer.Commit(third);

        // The callback from the released burst is deliberately fired before
        // the callback for the current burst. It must be inert.
        scheduler.Run(0);
        Assert.Equal(new[] { first }, submitted);
        scheduler.Run(1);
        Assert.Equal(new[] { first, third }, submitted);
    }

    private static MapControl CreateControl(
        IAnimationFrameScheduler scheduler,
        TilePyramidSpec pyramid) => new(scheduler)
    {
        Source = new FakeSource(pyramid),
        Style = CreateStyle(),
    };

    private static CameraState Camera(double longitude, double latitude) =>
        new(WebMercator.Project(new LngLat(longitude, latitude)), 1, 0, Insets.Zero);

    private static CompiledStyle CreateStyle() => StyleCompiler.Compile(
        """
        {
          "version": 8,
          "sources": {
            "source": { "type": "vector", "tiles": ["https://example.com/{z}/{x}/{y}.pbf"] }
          },
          "layers": []
        }
        """);

    private static void Layout(Window window, double width, double height)
    {
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
    }

    private sealed class ManualAnimationFrameScheduler : IAnimationFrameScheduler
    {
        private Action<TimeSpan>? _pending;

        public void RequestFrame(Action<TimeSpan> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            if (_pending is not null)
            {
                throw new InvalidOperationException(
                    "The manual animation-frame scheduler already has a pending callback.");
            }

            _pending = callback;
        }

        public void AdvanceFrame(TimeSpan? timestamp = null)
        {
            var callback = _pending;
            _pending = null;
            callback?.Invoke(timestamp ?? TimeSpan.FromMilliseconds(16));
        }
    }

    private sealed class RecordingAnimationFrameScheduler : IAnimationFrameScheduler
    {
        private readonly List<Action<TimeSpan>> _callbacks = new();

        public void RequestFrame(Action<TimeSpan> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            _callbacks.Add(callback);
        }

        public void Run(int index)
        {
            _callbacks[index](TimeSpan.FromMilliseconds(16));
        }
    }

    private sealed class FakeSource : IMvtTileSource
    {
        public FakeSource(TilePyramidSpec pyramid)
        {
            Descriptor = new MvtTileSourceDescriptor(
                "source",
                pyramid);
        }

        public MvtTileSourceDescriptor Descriptor { get; }

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromNoData(tile, NoDataReason.Empty));
    }

    private sealed class BlockingDataSource : IMvtTileSource
    {
        internal BlockingDataSource()
        {
            Descriptor = new MvtTileSourceDescriptor(
                "blocking-stage2-source",
                new TilePyramidSpec(0, 0, wrapX: false));
        }

        internal TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<bool> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<bool> Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MvtTileSourceDescriptor Descriptor { get; }

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Release.Task.ConfigureAwait(false);
            Completed.TrySetResult(true);
            return MvtFetchResult.FromData(tile, new byte[] { 1 });
        }
    }
}
