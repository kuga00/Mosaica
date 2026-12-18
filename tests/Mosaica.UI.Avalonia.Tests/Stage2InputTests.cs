using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Mosaica.Control;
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
    [Trait("Category", "E2E")]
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
                control.LegacyCameraChanged += (_, _) => events++;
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

    [Trait("Category", "E2E")]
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
                control.LegacyCameraChanged += (_, _) => events++;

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

            // The requested value (1.9 + 0.25) exceeds the control maximum. The
            // anchor must be solved at the clamped effective zoom (2), not at
            // the out-of-range provisional value (2.15).  The source's native
            // range is deliberately wider than the camera range here.
            var clampedAnchorScheduler = new ManualAnimationFrameScheduler();
            var clampedAnchor = CreateControl(
                clampedAnchorScheduler,
                new TilePyramidSpec(0, 2, wrapX: true));
            clampedAnchor.MaximumZoom = 2;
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
            clamped.MinimumZoom = 1;
            clamped.MaximumZoom = 2;
            clamped.Zoom = 2;
            var clampedWindow = new Window { Width = 100, Height = 100, Content = clamped };
            try
            {
                clampedWindow.Show();
                Layout(clampedWindow, 100, 100);
                var initialZoom = clamped.Zoom;
                var initialSubmits = clamped.SubmitCount;
                var initialEvents = 0;
                clamped.LegacyCameraChanged += (_, _) => initialEvents++;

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

    [Trait("Category", "E2E")]
    [Fact]
    public void CameraRangeIsFiniteTransactionalAndSourceIndependent()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var source14 = new FakeSource(new TilePyramidSpec(0, 14, wrapX: false), "native14");
            var source10 = new FakeSource(new TilePyramidSpec(0, 10, wrapX: false), "native10");
            var control = new MapControl(scheduler)
            {
                Style = CreateStyle(),
            };
            var window = new Window { Width = 128, Height = 96, Content = control };
            try
            {
                control.Zoom = 16;
                control.Source = source14;
                window.Show();
                Layout(window, 128, 96);

                Assert.Equal(0, control.MinimumZoom);
                Assert.Equal(TileId.MaxZoomLevel, control.MaximumZoom);
                Assert.Equal(16, control.Zoom);
                Assert.Equal(16, control.Viewport.Camera.Zoom);
                Assert.All(control.Placements, placement => Assert.InRange(placement.Tile.Z, 0, 14));

                var events = 0;
                control.LegacyCameraChanged += (_, _) => events++;
                var beforeSubmit = control.SubmitCount;
                var beforeInvalidation = control.InvalidateRequestCount;

                control.MaximumZoom = 15;
                Assert.Equal(15, control.Zoom);
                Assert.Equal(15, control.Viewport.Camera.Zoom);
                Assert.Equal(1, events);
                Assert.Equal(beforeSubmit + 1, control.SubmitCount);
                Assert.Equal(beforeInvalidation + 1, control.InvalidateRequestCount);

                // An in-range range change does not mutate the camera.
                var beforeNoOpEvents = events;
                var beforeNoOpSubmit = control.SubmitCount;
                var beforeNoOpInvalidation = control.InvalidateRequestCount;
                control.MaximumZoom = 20;
                Assert.Equal(15, control.Zoom);
                Assert.Equal(beforeNoOpEvents, events);
                Assert.Equal(beforeNoOpSubmit, control.SubmitCount);
                Assert.Equal(beforeNoOpInvalidation, control.InvalidateRequestCount);
                control.MaximumZoom = 20; // equivalent assignment is also a no-op.
                Assert.Equal(beforeNoOpEvents, events);
                Assert.Equal(beforeNoOpSubmit, control.SubmitCount);
                Assert.Equal(beforeNoOpInvalidation, control.InvalidateRequestCount);

                var beforeInvalidRange = (
                    MinimumZoom: control.MinimumZoom,
                    MaximumZoom: control.MaximumZoom,
                    Zoom: control.Zoom,
                    SubmitCount: control.SubmitCount,
                    InvalidateRequestCount: control.InvalidateRequestCount,
                    Events: events);
                Assert.Throws<ArgumentOutOfRangeException>(() => control.MinimumZoom = double.NaN);
                Assert.Throws<ArgumentOutOfRangeException>(() => control.MinimumZoom = double.PositiveInfinity);
                Assert.Throws<ArgumentOutOfRangeException>(() => control.MinimumZoom = -1);
                Assert.Throws<ArgumentOutOfRangeException>(() => control.MaximumZoom = double.NaN);
                Assert.Throws<ArgumentOutOfRangeException>(() => control.MaximumZoom = double.NegativeInfinity);
                Assert.Throws<ArgumentOutOfRangeException>(() => control.MaximumZoom = TileId.MaxZoomLevel + 1d);
                Assert.Throws<ArgumentOutOfRangeException>(() => control.MinimumZoom = TileId.MaxZoomLevel + 1d);
                Assert.Equal(beforeInvalidRange.MinimumZoom, control.MinimumZoom);
                Assert.Equal(beforeInvalidRange.MaximumZoom, control.MaximumZoom);
                Assert.Equal(beforeInvalidRange.Zoom, control.Zoom);
                Assert.Equal(beforeInvalidRange.SubmitCount, control.SubmitCount);
                Assert.Equal(beforeInvalidRange.InvalidateRequestCount, control.InvalidateRequestCount);
                Assert.Equal(beforeInvalidRange.Events, events);

                control.Zoom = 4;
                var beforeMinimum = events;
                control.MinimumZoom = 5;
                Assert.Equal(5, control.Zoom);
                Assert.Equal(5, control.Viewport.Camera.Zoom);
                Assert.Equal(beforeMinimum + 1, events);

                control.Source = source10;
                Assert.Equal(5, control.Zoom);
                Assert.Equal(5, control.Viewport.Camera.Zoom);
                Assert.All(control.Placements, placement => Assert.InRange(placement.Tile.Z, 0, 10));
                control.Source = null;
                Assert.Equal(5, control.Zoom);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    // C1 (approved change): a maximum below the minimum is not rejected; the
    // effective maximum becomes the minimum and the getters keep the request.
    [Trait("Category", "E2E")]
    [Fact]
    public void MaximumBelowMinimumRaisesTheEffectiveMaximumToTheMinimum()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var control = CreateControl(scheduler, new TilePyramidSpec(0, 14, wrapX: false));
            var window = new Window { Width = 128, Height = 96, Content = control };
            try
            {
                window.Show();
                Layout(window, 128, 96);
                control.MinimumZoom = 5;
                control.Zoom = 8;

                var center = control.Center;
                var events = 0;
                control.LegacyCameraChanged += (_, _) => events++;

                control.MaximumZoom = 4;

                Assert.Equal(5, control.MinimumZoom);
                Assert.Equal(4, control.MaximumZoom);
                Assert.Equal(MapZoomRange.Normalize(5, 5), control.EffectiveZoomRange);
                Assert.Equal(5, control.Zoom);
                Assert.Equal(5, control.Viewport.Camera.Zoom);
                Assert.Equal(center, control.Center);
                Assert.Equal(1, events);
                control.Zoom = 9;
                Assert.Equal(5, control.Zoom);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void NativeMaxDoesNotBlockFractionalWheelButMaximumZoomDoes()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var source = new FakeSource(new TilePyramidSpec(0, 14, wrapX: true), "native14");
            var control = new MapControl(scheduler)
            {
                Source = source,
                Style = CreateStyle(),
                Zoom = 14,
            };
            var window = new Window { Width = 100, Height = 100, Content = control };
            try
            {
                window.Show();
                Layout(window, 100, 100);
                var pointer = new Point(76, 23);
                var beforeWorld = new ScreenProjector(control.Viewport)
                    .Unproject(new ScreenPoint(pointer.X, pointer.Y));
                var beforeEvents = 0;
                control.LegacyCameraChanged += (_, _) => beforeEvents++;

                Assert.True(control.ApplyWheelForTesting(1, pointer));
                Assert.Equal(14.25, control.Zoom, precision: 12);
                Assert.Equal(14.25, control.Viewport.Camera.Zoom, precision: 12);
                Assert.Equal(1, beforeEvents);
                Assert.All(control.Placements, placement => Assert.InRange(placement.Tile.Z, 0, 14));
                var afterWorld = new ScreenProjector(control.Viewport)
                    .Unproject(new ScreenPoint(pointer.X, pointer.Y));
                Assert.Equal(beforeWorld.X, afterWorld.X, precision: 6);
                Assert.Equal(beforeWorld.Y, afterWorld.Y, precision: 6);

                control.MaximumZoom = 14.25;
                var submits = control.SubmitCount;
                var events = beforeEvents;
                Assert.False(control.ApplyWheelForTesting(1, pointer));
                Assert.Equal(14.25, control.Zoom, precision: 12);
                Assert.Equal(submits, control.SubmitCount);
                Assert.Equal(events, beforeEvents);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task NativeSourceSwapPreservesCameraZoomAndUsesEachNativeMaximum() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var source14 = new FakeSource(
                new TilePyramidSpec(0, 14, wrapX: false),
                "native14-swap",
                returnData: true);
            var source10 = new FakeSource(
                new TilePyramidSpec(0, 10, wrapX: false),
                "native10-swap",
                returnData: true);
            var control = new MapControl(scheduler, options)
            {
                Style = CreateStyle(),
                Zoom = 16,
            };
            var window = new Window { Width = 128, Height = 96, Content = control };
            var events = 0;

            try
            {
                window.Show();
                Layout(window, 128, 96);
                control.LegacyCameraChanged += (_, _) => events++;

                control.Source = source14;
                var source14Coverage = await WaitForCurrentCoverageAsync(control);
                Assert.NotEmpty(source14Coverage);
                Assert.Equal(16, control.Zoom);
                Assert.Equal(16, control.Viewport.Camera.Zoom);
                Assert.All(source14Coverage, static tile => Assert.Equal(14, tile.Z));
                Assert.All(control.Placements, static placement => Assert.Equal(14, placement.Tile.Z));
                Assert.All(SnapshotFetches(source14), static tile => Assert.Equal(14, tile.Z));
                Assert.NotEmpty(SnapshotFetches(source14));

                control.Source = source10;
                var source10Coverage = await WaitForCurrentCoverageAsync(control);
                Assert.NotEmpty(source10Coverage);
                Assert.Equal(16, control.Zoom);
                Assert.Equal(16, control.Viewport.Camera.Zoom);
                Assert.All(source10Coverage, static tile => Assert.Equal(10, tile.Z));
                Assert.All(control.Placements, static placement => Assert.Equal(10, placement.Tile.Z));
                Assert.All(SnapshotFetches(source10), static tile => Assert.Equal(10, tile.Z));
                Assert.NotEmpty(SnapshotFetches(source10));
                Assert.All(SnapshotFetches(source14), static tile => Assert.Equal(14, tile.Z));

                control.Source = null;
                Assert.Equal(16, control.Zoom);
                Assert.Equal(16, control.Viewport.Camera.Zoom);
                Assert.Empty(control.Placements);
                Assert.Null(control.Controller.CurrentHandle);
                Assert.Equal(0, events);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ProgrammaticOverzoomSequenceUsesNativeFloorWithoutCameraClamp() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var source = new FakeSource(
                new TilePyramidSpec(0, 14, wrapX: false),
                "native14-sequence",
                returnData: true);
            var control = new MapControl(scheduler, options)
            {
                Style = CreateStyle(),
                Zoom = 14,
            };
            var window = new Window { Width = 128, Height = 96, Content = control };
            var events = 0;

            try
            {
                window.Show();
                Layout(window, 128, 96);
                control.LegacyCameraChanged += (_, _) => events++;
                control.Source = source;
                await WaitForCurrentCoverageAsync(control);

                var initialSubmits = control.SubmitCount;
                var initialEvents = events;
                control.Zoom = 14;
                Assert.Equal(14, control.Zoom);
                Assert.Equal(14, control.Viewport.Camera.Zoom);
                Assert.Equal(initialSubmits, control.SubmitCount);
                Assert.Equal(initialEvents, events);

                foreach (var expectedZoom in new[] { 14.25, 16.0, 18.0 })
                {
                    var beforeSubmits = control.SubmitCount;
                    var beforeEvents = events;
                    control.Zoom = expectedZoom;

                    Assert.Equal(expectedZoom, control.Zoom, precision: 12);
                    Assert.Equal(expectedZoom, control.Viewport.Camera.Zoom, precision: 12);
                    Assert.Equal(beforeSubmits + 1, control.SubmitCount);
                    Assert.Equal(beforeEvents + 1, events);
                    await WaitForCurrentCoverageAsync(control);
                    Assert.All(control.Placements, static placement => Assert.Equal(14, placement.Tile.Z));
                    Assert.All(SnapshotFetches(source), static tile => Assert.Equal(14, tile.Z));
                }

                var sameSubmits = control.SubmitCount;
                var sameEvents = events;
                control.Zoom = 18;
                Assert.Equal(18, control.Zoom);
                Assert.Equal(18, control.Viewport.Camera.Zoom);
                Assert.Equal(sameSubmits, control.SubmitCount);
                Assert.Equal(sameEvents, events);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public void WheelClampAtControlMaximumPreservesPointerAnchor()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var source = new FakeSource(new TilePyramidSpec(0, 14, wrapX: true), "native14");
            var control = new MapControl(scheduler)
            {
                Source = source,
                Style = CreateStyle(),
                Zoom = 14,
                MaximumZoom = 14.1,
            };
            var window = new Window { Width = 100, Height = 100, Content = control };
            try
            {
                window.Show();
                Layout(window, 100, 100);
                var pointer = new Point(76, 23);
                var beforeWorld = new ScreenProjector(control.Viewport)
                    .Unproject(new ScreenPoint(pointer.X, pointer.Y));

                Assert.True(control.ApplyWheelForTesting(1, pointer));
                Assert.Equal(14.1, control.Zoom, precision: 12);
                Assert.Equal(14.1, control.Viewport.Camera.Zoom, precision: 12);
                Assert.All(control.Placements, placement => Assert.InRange(placement.Tile.Z, 0, 14));

                var afterWorld = new ScreenProjector(control.Viewport)
                    .Unproject(new ScreenPoint(pointer.X, pointer.Y));
                Assert.Equal(beforeWorld.X, afterWorld.X, precision: 6);
                Assert.Equal(beforeWorld.Y, afterWorld.Y, precision: 6);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task CameraZoomDoesNotSplitNativeTileCache() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var source = new FakeSource(
                new TilePyramidSpec(0, 14, wrapX: false),
                "cache-native14",
                returnData: true);
            var control = new MapControl(scheduler, options)
            {
                Source = source,
                Style = CreateStyle(),
                Zoom = 14,
            };
            var window = new Window { Width = 32, Height = 32, Content = control };
            try
            {
                window.Show();
                Layout(window, 32, 32);
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    lock (source.Fetches)
                    {
                        if (source.Fetches.Count > 0) break;
                    }

                    await Task.Delay(10);
                }

                // Let the first submitted coverage settle before capturing the
                // baseline; the coordinator may complete its native tiles in
                // separate worker turns.
                await Task.Delay(200);

                int initialFetches;
                lock (source.Fetches) initialFetches = source.Fetches.Count;
                Assert.True(initialFetches > 0, "the native source must receive an initial fetch");
                Assert.All(source.Fetches, tile => Assert.Equal(14, tile.Z));

                control.Zoom = 16;
                await Task.Delay(100);

                int finalFetches;
                lock (source.Fetches) finalFetches = source.Fetches.Count;
                Assert.Equal(initialFetches, finalFetches);
                Assert.Equal(16, control.Viewport.Camera.Zoom);
                Assert.All(source.Fetches, tile => Assert.Equal(14, tile.Z));
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public void RangeChangeSupersedesPendingInteractiveRefreshExactlyOnce()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var scheduler = new ManualAnimationFrameScheduler();
            var control = CreateControl(scheduler, new TilePyramidSpec(0, 14, wrapX: true));
            var window = new Window { Width = 100, Height = 100, Content = control };
            try
            {
                window.Show();
                Layout(window, 100, 100);
                control.Zoom = 14;
                var events = 0;
                control.LegacyCameraChanged += (_, _) => events++;
                var submits = control.SubmitCount;
                var invalidates = control.InvalidateRequestCount;

                Assert.True(control.ApplyWheelForTesting(1, new Point(50, 50)));
                Assert.Equal(14.25, control.Zoom, precision: 12);
                Assert.True(control.IsAnimationFramePendingForTesting);
                Assert.Equal(submits, control.SubmitCount);

                control.MaximumZoom = 14;
                Assert.Equal(14, control.Zoom);
                Assert.Equal(14, control.Viewport.Camera.Zoom);
                Assert.Equal(2, events);
                Assert.Equal(submits + 1, control.SubmitCount);
                // The wheel commit has already requested one visual frame;
                // the superseding range transaction contributes exactly one
                // additional request.
                Assert.Equal(invalidates + 2, control.InvalidateRequestCount);

                scheduler.AdvanceFrame();
                Assert.Equal(2, events);
                Assert.Equal(submits + 1, control.SubmitCount);
                Assert.Equal(invalidates + 2, control.InvalidateRequestCount);
            }
            finally
            {
                window.Close();
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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
                control.LegacyCameraChanged += (_, _) => events++;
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    private static async Task<TileId[]> WaitForCurrentCoverageAsync(MapControl control)
    {
        var handle = control.Controller.CurrentHandle;
        Assert.NotNull(handle);
        var tiles = control.Placements
            .Select(static placement => placement.Tile)
            .Distinct()
            .ToArray();
        Assert.NotEmpty(tiles);

        await Task.WhenAll(tiles.Select(async tile =>
            await handle!.WaitForOutcomeAsync(tile)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2))));
        return tiles;
    }

    private static TileId[] SnapshotFetches(FakeSource source)
    {
        lock (source.Fetches)
        {
            return source.Fetches.ToArray();
        }
    }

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
        private readonly bool _returnData;

        public FakeSource(TilePyramidSpec pyramid, string id = "source", bool returnData = false)
        {
            Descriptor = new MvtTileSourceDescriptor(
                id,
                pyramid);
            _returnData = returnData;
        }

        public MvtTileSourceDescriptor Descriptor { get; }

        public List<TileId> Fetches { get; } = new();

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            lock (Fetches)
            {
                Fetches.Add(tile);
            }

            MvtFetchResult result = _returnData
                ? MvtFetchResult.FromData(tile, new byte[] { 1 })
                : MvtFetchResult.FromNoData(tile, NoDataReason.Empty);
            return new ValueTask<MvtFetchResult>(result);
        }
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
