using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("drag")]
    [InlineData("pinch")]
    [InlineData("glide")]
    public Task TouchContinuesAcrossOverlayUpdate(string motion) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: 14);
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 110);
            if (motion == "pinch")
            {
                TouchPress(f, b, 210);
                TouchMove(f, b, 235);
                f.Clock.Step(16);
            }
            else
            {
                f.Clock.Advance(16);
                TouchMove(f, a, 136);
                f.Clock.Step(16);
                if (motion == "glide")
                {
                    TouchMove(f, a, 162);
                    f.Clock.Step(16);
                    TouchRelease(f, a, 162);
                    f.Clock.Step(16);
                }
            }

            var before = f.Model.Snapshot;
            await Task.Run(() => f.Model.AddOverlay(ContinuationMarker(0)));
            if (motion == "pinch") TouchMove(f, b, 260);
            else if (motion == "drag") TouchMove(f, a, 162);
            Assert.True(f.Clock.Count > 0);
            f.Clock.Step(16);
            if (motion == "glide" && f.Model.Snapshot.Camera == before.Camera && f.Clock.Count > 0)
                f.Clock.Step(16);

            var after = f.Model.Snapshot;
            Assert.NotEqual(before.Camera, after.Camera);
            if (motion == "pinch") AssertMapsTo(before, after, 235, 260);
            if (motion == "drag") AssertMapsTo(before, after, 136, 162);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task MouseDragKeepsRasterUntilExposedAreaFillsAcrossOverlayUpdate() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: CreateBackgroundFillContent("#ff0000"));
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Control.BeforePanBufferCaptureForTesting = _ =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };
            try
            {
                f.Window.MouseDown(new Point(160, 160), MouseButton.Left);
                f.Window.MouseMove(new Point(200, 160));
                await Eventually(() => { f.Render(); return entered.Task.IsCompleted; });
                var preview = Assert.IsType<PanPreviewImage>(f.Control.PanPreviewImageForTesting);
                f.Model.AddOverlay(ContinuationMarker(0));
                await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
                Assert.Same(preview, f.Control.PanPreviewImageForTesting);
                Assert.True(f.Render());
                using (var retained = DrawComposition(f))
                {
                    Assert.Equal(SKColors.Red, retained.GetPixel(250, 120));
                    Assert.NotEqual(SKColors.Red, retained.GetPixel(8, 120));
                }

                release.Set();
                await WaitForPreviewAt(f, f.Control.PanPreviewVisualCenterForTesting!.Value);
                Assert.True(f.Render());
                using var filled = DrawComposition(f);
                Assert.Equal(SKColors.Red, filled.GetPixel(8, 120));
            }
            finally { release.Set(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("drag", 15)]
    [InlineData("drag-tiles", 3)]
    [InlineData("inertia", 15)]
    [InlineData("resumed", 15)]
    [InlineData("touch", 12)]
    [InlineData("touch-tiles", 12)]
    [InlineData("pinch", 12)]
    [InlineData("resize", 12)]
    public Task MotionKeepsFillingWhenEveryStageMeetsAMarkerUpdate(string motion, int fills) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var count = await CountMotionFills(motion);
            Assert.True(count >= fills, $"Only {count} pictures were shown.");
        });

    // No capture or Render drives the map after the last tile: the redraw must come from the map itself.
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("start")]
    [InlineData("move")]
    public Task LastTileNotificationOvertakenByAMarkerUpdateStillShowsTheMap(string when) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var setup = CreatePixelContent("last-tile", "#ff0000", "credit");
            var source = setup.Sources[0];
            await using var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(new A1DeferredAdapter(adapter), new MapCamera(default, 2), new MapViewport(320, 320, 1));
            try
            {
                model.SetContent(setup.Content);
                model.AddOverlay(ContinuationMarker(0));
                if (when != "move") source.HoldAllTiles();
                await model.StartAsync();
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                if (when == "move")
                {
                    await Eventually(() =>
                    {
                        using var frame = window.CaptureRenderedFrame();
                        return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                    });
                    source.HoldAllTiles();
                    model.SetCamera(new MapCamera(new LngLat(120, 40), 4));
                    await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                }
                await Eventually(() => Volatile.Read(ref source.GatedFetches) > 0);
                // Work that is still running would redraw on its own. Start from a map that only waits for tiles.
                await Eventually(() =>
                {
                    Dispatcher.UIThread.RunJobs();
                    return control.HeldTaskForTesting is null && !control.SeparatedFramePendingForTesting;
                });
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();
                Assert.Null(control.HeldTaskForTesting);

                // The UI thread stays here until every tile has been announced.
                var announced = adapter.SessionForTesting.InvalidationSequence;
                source.ReleaseHeldTile();
                Assert.True(SpinWait.SpinUntil(() => adapter.SessionForTesting.InvalidationSequence > announced, 5000));
                do
                {
                    announced = adapter.SessionForTesting.InvalidationSequence;
                    Thread.Sleep(200);
                }
                while (adapter.SessionForTesting.InvalidationSequence != announced);
                model.UpdateOverlay(ContinuationMarker(5));
                var apply = adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                Assert.True(apply.IsCompletedSuccessfully);
                await Eventually(() => control.AdapterFrameIdentityForTesting is { IsComplete: true } shown
                    && shown.InvalidationSequence >= announced
                    && ReferenceEquals(control.AdapterAcceptedSnapshotForTesting, model.Snapshot));
            }
            finally
            {
                source.ReleaseHeldTile();
                window.Close();
            }
        });

    // Every worker stage and queued request meets at least one applied marker update.
    private static async Task<int> CountMotionFills(string motion)
    {
        var tiles = motion.EndsWith("-tiles", StringComparison.Ordinal);
        motion = motion.Replace("-tiles", "", StringComparison.Ordinal);
        var setup = CreatePixelContent("inertia", "#ff0000", "inertia credit");
        await using var f = await InertiaFixture.Create(zoom: 4,
            content: tiles ? setup.Content : CreateBackgroundFillContent("#ff0000"));
        f.Model.AddOverlay(ContinuationMarker(0));
        await Eventually(() => f.Render() && ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
        var tick = 0;
        var ended = false;
        void Hold()
        {
            var until = Volatile.Read(ref tick) + 2;
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref ended) || Volatile.Read(ref tick) >= until, TimeSpan.FromSeconds(10)))
                throw new TimeoutException();
        }
        var posts = new Queue<Action>();
        var first = TouchFinger(1);
        var second = TouchFinger(2);
        switch (motion)
        {
            case "drag": f.Window.MouseDown(new Point(300, 160), MouseButton.Left); break;
            case "inertia": f.ReleaseFast(); break;
            case "resumed":
                f.ReleaseFast(4);
                f.Clock.Step(40);
                f.Render();
                f.Window.MouseDown(new Point(300, 160), MouseButton.Left);
                break;
            case "touch": TouchPress(f, first, 300); break;
            case "pinch": TouchPress(f, first, 150); TouchPress(f, second, 170); break;
        }
        f.Adapter.BeforeRequestedFrameForTesting = _ => Hold();
        f.Adapter.AfterFrameAcquiredForTesting = Hold;
        f.Control.BeforePanBufferCaptureForTesting = _ => Hold();
        f.Control.BeforeTemporaryCaptureForTesting = _ => Hold();
        f.Control.BeforeSingleGenerationForTesting = _ => Hold();
        f.Control.PanHandoffForTesting = async finish =>
        {
            Hold();
            await Dispatcher.UIThread.InvokeAsync(finish);
        };
        f.Control.PanCenterPostForTesting = posts.Enqueue;
        if (tiles) setup.Sources[0].HoldAllTiles();
        var every = motion is "drag" or "inertia" or "resumed" ? 3 : 20;
        var fills = new HashSet<object>(ReferenceEqualityComparer.Instance);
        try
        {
            for (var i = 0; i < 240; i++)
            {
                if (i % every == 0)
                {
                    var step = i / every + 1;
                    switch (motion)
                    {
                        case "drag" or "resumed": f.Window.MouseMove(new Point(300 - (tiles ? 10 : 3) * step, 160)); break;
                        case "inertia": if (f.Clock.Count > 0) f.Clock.Step(8); break;
                        case "touch": TouchMove(f, first, 300 - 20 * step); if (f.Clock.Count > 0) f.Clock.Step(16); break;
                        case "pinch": TouchMove(f, second, 170 + 8 * step); if (f.Clock.Count > 0) f.Clock.Step(16); break;
                        case "resize": f.Window.Width = 320 + 4 * step; break;
                    }
                }
                if (tiles && i % 20 == 10) setup.Sources[0].ReleaseHeldTile();
                if (tiles && i % 20 == 19) setup.Sources[0].HoldAllTiles();
                var due = posts.ToArray();
                posts.Clear();
                f.Model.UpdateOverlay(ContinuationMarker(i % 20));
                f.Render(); // The model already has an update the map has not applied.
                await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
                f.Render();
                foreach (var post in due) post();
                Interlocked.Increment(ref tick);
                await Task.Delay(2);
                object? shown = every == 3 ? f.Control.PanPreviewImageForTesting : f.Control.AdapterFrameLifetimeForTesting;
                if (shown is not null) fills.Add(shown);
            }
            return fills.Count;
        }
        finally
        {
            Volatile.Write(ref ended, true);
            setup.Sources[0].ReleaseHeldTile();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task MouseInertiaKeepsRasterAndMotionAcrossOverlayUpdate() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: CreateBackgroundFillContent("#ff0000"));
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            f.ReleaseFast(8);
            f.Clock.Step(40);
            Assert.True(f.Render());
            var before = f.Control.PanPreviewVisualCenterForTesting;
            var preview = Assert.IsType<PanPreviewImage>(f.Control.PanPreviewImageForTesting);

            f.Model.AddOverlay(ContinuationMarker(0));
            await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
            f.Clock.Step(40);
            Assert.True(f.Control.IsPanningForTesting);
            Assert.NotEqual(before, f.Control.PanPreviewVisualCenterForTesting);
            Assert.True(f.Render());
            using var shown = f.Control.CompositionPacketForTesting!.Images.TryAcquire();
            Assert.Same(preview, shown?.Value.SourcePreview);
            using var bitmap = DrawComposition(f);
            Assert.Equal(SKColors.Red, bitmap.GetPixel(250, 120));
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RepeatedOverlayUpdatesSurviveMouseReleaseAndFormalFrame(bool inertia) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1);
            using var initial = DrawComposition(f);
            var original = BluePixels(initial);
            Assert.True(original.Count > 0);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            f.MoveTwice(8);
            if (inertia) f.ReleaseAfterMoves(8);

            async Task ApplyMarker(double longitude)
            {
                f.Model.UpdateOverlay(ContinuationMarker(longitude));
                await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
            }

            void CheckShownMarker()
            {
                Assert.True(f.Render());
                var target = f.Control.CompositionPacketForTesting!.Viewport;
                var marker = Assert.IsType<MapMarker>(Assert.Single(f.Model.Snapshot.Overlays));
                var expected = new ScreenProjector(target).Project(
                    new RenderInputPoint.World(WebMercator.Project(marker.Position)));
                using var frame = DrawComposition(f);
                var blue = BluePixels(frame);
                Assert.InRange(blue.Count, original.Count * 0.98, original.Count * 1.02);
                Assert.InRange(blue.X + 0.5, expected.X - 1, expected.X + 1);
                Assert.InRange(blue.Y + 0.5, expected.Y - 1, expected.Y + 1);
            }

            for (var i = 0; i < 4; i++)
            {
                await ApplyMarker(-10 - i);
                if (inertia) f.Clock.Step(20);
                else f.Window.MouseMove(new Point(179 + i * 3, 160));
                CheckShownMarker();
            }

            if (inertia) Assert.True(f.Control.EndPanInertia(commit: true));
            else
            {
                f.Clock.Advance(200);
                f.Window.MouseUp(new Point(188, 160), MouseButton.Left);
            }
            await ApplyMarker(4);
            CheckShownMarker();

            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot)
                && f.Control.CompositionPacketForTesting is { IsFormalFrame: true }
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            CheckShownMarker();
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("release")]
    [InlineData("press")]
    public Task MarkerUpdateMergedWithMotionInputKeepsTheShownPosition(string input) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1);
            if (input == "release") f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            Assert.True(f.Render());
            using (DrawComposition(f)) { }
            if (input == "release") Assert.True(f.Control.EndPanInertia(commit: true));
            else f.Window.MouseDown(new Point(100, 160), MouseButton.Left);

            // Replaces the input's snapshot before the adapter applies it.
            f.Model.UpdateOverlay(ContinuationMarker(4));
            Assert.Null(f.Model.Snapshot.InputOriginSequence);
            await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
            f.Render();
            if (input == "press")
            {
                for (var i = 1; i <= 12; i++) f.Window.MouseMove(new Point(100 + i * 24, 160));
                var preview = Assert.IsType<PanPreviewImage>(f.Control.PanPreviewImageForTesting);
                // The area exposed by the continued drag is still requested and filled.
                await Eventually(() => f.Render() && f.Control.PanPreviewImageForTesting is { } filled
                    && !ReferenceEquals(preview, filled));
                f.Window.MouseUp(new Point(388, 160), MouseButton.Left);
                return;
            }
            var shown = WebMercator.Unproject(Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting)
                .Viewport.Camera.CenterWorld);
            Assert.Equal(f.Model.Snapshot.Camera.Center.Longitude, shown.Longitude, 6);
            Assert.NotEqual(0, shown.Longitude, 6);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("overlay")]
    [InlineData("content")]
    [InlineData("viewport")]
    public Task TouchChecksLiveBasisAtSend(string change) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var initial = f.Model.Snapshot;
            var finger = TouchFinger(1);
            TouchPress(f, finger, 110);
            TouchMove(f, finger, 150);
            var calls = 0;
            f.Adapter.BeforeTouchSendForTesting = () =>
            {
                if (calls++ != 0) return;
                switch (change)
                {
                    case "overlay": f.Model.AddOverlay(ContinuationMarker(0)); break;
                    case "content": f.Model.SetContent(CreateBackgroundFillContent("#0000ff")); break;
                    case "viewport": f.Model.SetViewport(new MapViewport(310, 320, 1)); break;
                }
            };

            f.Clock.Step(16);
            Assert.Equal(1, calls);
            var after = f.Model.Snapshot;
            if (change == "overlay")
            {
                AssertMapsTo(initial, after, 110, 150);
                Assert.Single(after.Overlays);
            }
            else
            {
                Assert.Equal(initial.Camera, after.Camera);
                Assert.Null(ControlField("_touchDisplay").GetValue(f.Control));
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchOverlayChangesRemainVisibleUntilTheFormalFrame()
        => Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            var finger = TouchFinger(1);
            TouchPress(f, finger, 110);
            TouchMove(f, finger, 140);
            f.Clock.Step(16);
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
            f.RenderWithoutDrawing();
            using (var added = DrawComposition(f)) Assert.True(BluePixels(added).Count > 0);

            f.Clock.Advance(200);
            TouchRelease(f, finger, 140);
            f.Model.RemoveOverlay("drag-marker");
            await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
            var held = f.RenderWithoutDrawing();
            Assert.True(held.VisualOnly);
            using (var removed = DrawComposition(f)) Assert.Equal(0, BluePixels(removed).Count);

            var latest = ContinuationMarker(6);
            f.Model.AddOverlay(latest);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot)
                && f.Control.CompositionPacketForTesting is { IsFormalFrame: true }
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            var packet = f.Control.CompositionPacketForTesting!;
            Assert.Same(latest, Assert.Single(packet.Overlay!.Overlays));
            using var final = DrawComposition(f);
            var blue = BluePixels(final);
            var target = new ScreenProjector(packet.Viewport).Project(
                new RenderInputPoint.World(WebMercator.Project(latest.Position)));
            Assert.True(blue.Count > 0);
            Assert.InRange(blue.X + 0.5, target.X - 1, target.X + 1);
            Assert.InRange(blue.Y + 0.5, target.Y - 1, target.Y + 1);
        });


    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("mouse")]
    [InlineData("touch")]
    [InlineData("wheel")]
    public Task OverlayUpdatesDoNotStarveCompletedMotionFrame(string motion) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            if (motion == "mouse")
            {
                f.ReleaseFast(8);
                f.Clock.Step(40);
                Assert.True(f.Render());
                f.Clock.Step(5000);
            }
            else if (motion == "touch")
            {
                var finger = TouchFinger(1);
                TouchPress(f, finger, 110);
                f.Clock.Advance(16);
                TouchMove(f, finger, 135);
                f.Clock.Step(16);
                TouchMove(f, finger, 160);
                f.Clock.Step(16);
                TouchRelease(f, finger, 160);
                for (var i = 0; i < 160 && f.Clock.Count > 0; i++) f.Clock.Step(16);
                Assert.Equal(0, f.Clock.Count);
            }
            else Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));

            await Eventually(() => ReferenceEquals(f.Model.Snapshot, f.Adapter.SnapshotForTesting));
            using var release = new ManualResetEventSlim();
            var generating = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Control.BeforeSingleGenerationForTesting = lifetime =>
            {
                if (generating.TrySetResult(lifetime) && !release.Wait(TimeSpan.FromSeconds(20)))
                    throw new TimeoutException();
            };
            try
            {
                f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                await Eventually(() => { f.Render(); return generating.Task.IsCompleted; });
                for (var step = 0; step < 4; step++)
                {
                    f.Model.UpdateOverlay(ContinuationMarker(step));
                    await Eventually(() => ReferenceEquals(f.Model.Snapshot, f.Adapter.SnapshotForTesting));
                    f.Render();
                }
                release.Set();
                await Eventually(() => f.Render()
                    && ReferenceEquals(generating.Task.Result, f.Control.AdapterFrameLifetimeForTesting)
                    && f.Control.CompositionPacketForTesting is { IsFormalFrame: true }
                    && ReferenceEquals(f.Model.Snapshot, f.Control.AdapterAcceptedSnapshotForTesting));
                using var pixels = DrawComposition(f);
                Assert.True(BluePixels(pixels).Count > 0);
            }
            finally { release.Set(); }
        });


    [Trait("Category", "E2E")]
    [Fact]
    public Task MouseInertiaEndsAtSameCameraWithRepeatedOverlayUpdates() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            async Task<(MapCamera Camera, int Ticks)> Fling(bool updateOverlay)
            {
                await using var f = await InertiaFixture.Create(zoom: 12, background: "#00ff00");
                f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                f.ReleaseFast(8);
                var ticks = 0;
                while (f.Control.IsPanningForTesting && ticks < 160)
                {
                    if (updateOverlay && ticks % 6 == 0)
                    {
                        f.Model.ReplaceOverlays([ContinuationMarker(-0.01 + ticks * 0.0001)]);
                        await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
                    }
                    f.Clock.Step(16);
                    f.Render();
                    ticks++;
                }
                Assert.False(f.Control.IsPanningForTesting);
                return (f.Model.Snapshot.Camera, ticks);
            }

            Assert.Equal(await Fling(updateOverlay: false), await Fling(updateOverlay: true));
        });


    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("move", false)]
    [InlineData("remove", false)]
    [InlineData("move", true)]
    [InlineData("remove", true)]
    public Task TouchHeldOverFormalFrameRefreshesMarkers(string change, bool release) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
            var finger = TouchFinger(1);
            TouchPress(f, finger, 110);
            TouchMove(f, finger, 140);
            f.Clock.Step(16);
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot)
                && f.Control.CompositionPacketForTesting is { IsFormalFrame: true }
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            using (var before = DrawComposition(f)) Assert.True(BluePixels(before).Count > 0);
            Assert.NotNull(ControlField("_touchDisplay").GetValue(f.Control));
            if (change == "move") f.Model.UpdateOverlay(ContinuationMarker(6)); else f.Model.RemoveOverlay("drag-marker");
            await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
            if (release) { f.Clock.Advance(300); TouchRelease(f, finger, 140); }
            f.Render();
            f.Render();
            using var a = DrawComposition(f);
            var blue = BluePixels(a);
            var target = new ScreenProjector(f.Control.CompositionPacketForTesting!.Viewport).Project(
                new RenderInputPoint.World(WebMercator.Project(ContinuationMarker(6).Position)));
            if (change == "remove") Assert.Equal(0, blue.Count);
            else
            {
                Assert.True(blue.Count > 0);
                Assert.InRange(blue.X + 0.5, target.X - 1, target.X + 1);
            }
            if (!release) { f.Clock.Advance(300); TouchRelease(f, finger, 140); }
            await Eventually(() => f.Render() && ControlField("_touchDisplay").GetValue(f.Control) is null);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchCapacityResizeDoesNotCarryAnUnalignedOverlay() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
            var budget = (RetainedImageBudget)ControlField("_separatedImageBudget").GetValue(f.Control)!;
            using var pressure = budget.TryReserve(budget.Limit - budget.Used);
            Assert.NotNull(pressure);
            var finger = TouchFinger(1);
            TouchPress(f, finger, 110);
            TouchMove(f, finger, 140);
            f.Clock.Step(16);
            await Eventually(() =>
            {
                f.Render();
                return ControlField("_pairCapacityCandidate").GetValue(f.Control) is not null;
            });
            f.Window.Width = 360;
            f.Window.UpdateLayout();
            await Eventually(() =>
            {
                f.Render();
                return f.Model.Snapshot.Viewport.Width == 360;
            });
            Assert.Null(ControlField("_touchDisplay").GetValue(f.Control));
        });

}
