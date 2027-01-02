using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaRendersPreviewAndWorkerPanBufferWithoutSendingIntermediateCameras() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var before = f.Model.Snapshot;
            var seq = f.Adapter.InputSequenceForTesting;
            var accepted = f.Control.AdapterAcceptedSnapshotForTesting;
            var max = f.Adapter.SessionViewportForTesting.Metrics.LogicalSize.Width;
            var generation = f.Adapter.SessionForTesting.Generation;
            var syncCalls = 0;
            var requests = 0;
            f.Control.PanCenterPostForTesting = submit => { requests++; submit(); };
            var start = f.ReleaseFast();
            var sourceCenter = f.Control.PanPreviewViewportForTesting!.Camera.CenterWorld;
            var movement = MapPanDecay.TryCreate(new(2600, 0))!.Value;
            var basis = new ViewportSnapshot(new CameraState(WebMercator.Project(start), 2, 0, Insets.Zero),
                MapInputInteraction.SnapshotViewport(before).Metrics);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => { syncCalls++; return true; };
            Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
            Assert.True(f.Control.IsPanningForTesting);
            Assert.Null(f.ActivePointer);
            f.Clock.Step(40);
            Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
            var presented = f.Control.PanPreviewVisualCenterForTesting;
            Assert.NotEqual(start, presented);
            var logical = f.Control.PanPreviewViewportForTesting!.Metrics.LogicalSize;
            f.Render();
            Assert.Equal(0, requests);
            Assert.Equal(0, syncCalls);
            Assert.Same(before, f.Model.Snapshot);
            Assert.Same(accepted, f.Control.AdapterAcceptedSnapshotForTesting);

            // The first buffer uses the current tick plus the default lead time.
            f.Clock.Step(200);
            await Eventually(() =>
            {
                f.Render();
                return f.Control.PanPreviewViewportForTesting is { } p
                    && p.Camera.CenterWorld != sourceCenter
                    && p.Metrics.LogicalSize == logical;
            });
            Assert.Equal(max, f.Adapter.SessionViewportForTesting.Metrics.LogicalSize.Width);
            var predicted = MapInputInteraction.DragCenter(basis, default, movement.At(TimeSpan.FromMilliseconds(440)).Offset, false);
            Assert.InRange(Math.Abs(WebMercator.Project(predicted).X - f.Adapter.SessionViewportForTesting.Camera.CenterWorld.X), 0, 1e-6);
            Assert.Equal(generation + 1, f.Adapter.SessionForTesting.Generation);
            await Eventually(() =>
            {
                f.Render();
                return !f.Control.PanBufferGenerationPendingForTesting && f.Adapter.PanBufferGenerationForTesting is null;
            });
            f.Clock.Step(300);
            f.Render();
            Assert.Equal(1, requests);
            Assert.Equal(generation + 1, f.Adapter.SessionForTesting.Generation);
            Assert.Equal(0, syncCalls);
            Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
            Assert.Same(accepted, f.Control.AdapterAcceptedSnapshotForTesting);

            f.Clock.Step(3000);
            Assert.False(f.Control.IsPanningForTesting);
            Assert.Equal(seq + 1, f.Adapter.InputSequenceForTesting);
            Assert.Equal(seq + 1, f.Model.Snapshot.InputOriginSequence);
            Assert.NotEqual(before.Camera, f.Model.Snapshot.Camera);
            Assert.Equal(MapInputInteraction.DragCenter(basis, default, movement.Displacement, false),
                f.Model.Snapshot.Camera.Center);
            await Eventually(() =>
            {
                f.Render();
                return f.Control.AdapterAcceptedSnapshotForTesting?.InputOriginSequence == seq + 1
                    && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
            });
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaRequestsAnotherBufferWhenItMovesBeyondTheNewBasis() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var generation = f.Adapter.SessionForTesting.Generation;
            f.ReleaseFast(43);
            f.Clock.Step(100);
            await Eventually(() =>
            {
                f.Render();
                return f.Adapter.SessionForTesting.Generation == generation + 1
                    && !f.Control.PanBufferGenerationPendingForTesting && f.Adapter.PanBufferGenerationForTesting is null;
            });
            f.Clock.Step(1200);
            await Eventually(() => { f.Render(); return f.Adapter.SessionForTesting.Generation == generation + 2; });
            Assert.True(f.Control.IsPanningForTesting);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaRecalculatesPendingCenterWhenOldImageIsOffscreen() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var captures = 0;
            f.Control.BeforePanBufferCaptureForTesting = _ =>
            {
                if (Interlocked.Increment(ref captures) != 1) return;
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            };
            var seq = f.Adapter.InputSequenceForTesting;
            f.MoveTwice(43);
            Assert.True(f.Adapter.RequestPanBuffer(new LngLat(10, 0)));
            var oldGeneration = f.Adapter.SessionForTesting.Generation;
            var oldImage = f.Control.PanPreviewImageForTesting;
            try
            {
                await Eventually(() => { f.Render(); return entered.Task.IsCompleted; });
                var start = f.ReleaseAfterMoves(43);
                f.Clock.Step(700);
                Assert.True(ImagesIsBackground(f.RenderWithoutDrawing()));
                Assert.True(f.DrawWithoutPosts());
                Assert.Equal(oldGeneration, f.Adapter.SessionForTesting.Generation);
                Assert.Same(oldImage, f.Control.PanPreviewImageForTesting);
                f.Clock.Step(100);
                f.Render();
                Assert.Equal(oldGeneration, f.Adapter.SessionForTesting.Generation);
                release.Set();
                await Eventually(() =>
                {
                    f.Render();
                    return f.Adapter.SessionForTesting.Generation == oldGeneration + 1
                        && !ReferenceEquals(oldImage, f.Control.PanPreviewImageForTesting);
                });
                var motion = MapPanDecay.TryCreate(new(4300, 0))!.Value;
                var basis = new ViewportSnapshot(new CameraState(WebMercator.Project(start), 2, 0, Insets.Zero),
                    MapInputInteraction.SnapshotViewport(f.Model.Snapshot).Metrics);
                var predicted = MapInputInteraction.DragCenter(basis, default, motion.At(TimeSpan.FromMilliseconds(1000)).Offset, false);
                Assert.InRange(Math.Abs(WebMercator.Project(predicted).X - f.Control.PanPreviewViewportForTesting!.Camera.CenterWorld.X), 0, 1e-6);
                Assert.Equal(2, Volatile.Read(ref captures));
                Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
                Assert.False(ImagesIsBackground(f.RenderWithoutDrawing()));
                Assert.True(f.DrawWithoutPosts());
            }
            finally { release.Set(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaDrainsReadySingleWithoutAdoptingItWhenBufferIsNeeded() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.MoveTwice();
            var dispatcher = new PairTestDispatcher();
            f.Control.SeparatedDispatcher = dispatcher;
            var transfer = typeof(MapControl).GetField("_adapterTransferInProgress",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var startSingle = typeof(MapControl).GetMethod("TryStartSeparatedFrame",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var request = f.Adapter.GetAcquisitionRequest()!.Value;
            var accepted = f.Control.AdapterFrameIdentityForTesting;
            var requests = 0;
            f.Control.PanCenterPostForTesting = submit => { requests++; submit(); };
            AdapterFrameCandidate? candidate = null;
            transfer.SetValue(f.Control, true); // keep Render from draining the already-ready Single before release
            try
            {
                Assert.True(f.Adapter.RetryAcquisition(request));
                await Eventually(() => (candidate ??= f.Adapter.TryAcquireFrameCandidate()) is not null);
                var frame = candidate!.Frame;
                Assert.True((bool)startSingle.Invoke(f.Control, [candidate])!);
                candidate = null;
                var task = Assert.IsAssignableFrom<Task>(f.Control.SeparatedFrameTaskForTesting);
                await Eventually(() => Volatile.Read(ref dispatcher.Pending) is not null);
                dispatcher.Complete();
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Same(task, f.Control.SeparatedFrameTaskForTesting);
                Assert.Equal(0, frame.DisposeCountForTesting);
                f.ReleaseAfterMoves(26);
                f.Clock.Step(500);
                Assert.Equal(0, requests);
                transfer.SetValue(f.Control, false);

                f.Render();
                Assert.Null(f.Control.SeparatedFrameTaskForTesting);
                Assert.Equal(1, frame.DisposeCountForTesting);
                Assert.Equal(request.Generation + 1, f.Adapter.PanBufferGenerationForTesting);
                Assert.Equal(1, requests);
                Assert.Equal(accepted, f.Control.AdapterFrameIdentityForTesting);
                f.Clock.Step(140);
                f.Render();
                Assert.Equal(1, requests);
            }
            finally
            {
                transfer.SetValue(f.Control, false);
                candidate?.Frame.Dispose();
                dispatcher.Abort();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaWithNoBufferNeededPreservesReadySingleThroughNoOp() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var before = f.Model.Snapshot;
            // Net displacement zero; the last two moves are still fast enough to start inertia.
            var origin = new Point(160, 160);
            var pointer = new global::Avalonia.Input.Pointer(427, PointerType.Mouse, true);
            ulong inputTime = 1000;
            f.Control.RaiseEvent(new PointerPressedEventArgs(f.Control, pointer, f.Window, origin, inputTime,
                new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
            Move(new(108, 160), 20);
            Move(new(134, 160), 100);
            Move(origin, 20);

            void Move(Point point, int elapsed)
            {
                // The long wait is part of the gesture, on both clocks.
                f.Clock.Advance(elapsed);
                inputTime += (uint)elapsed;
                f.Control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, f.Control, pointer, f.Window,
                    point, inputTime, new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
            }

            var dispatcher = new PairTestDispatcher();
            f.Control.SeparatedDispatcher = dispatcher;
            var transfer = typeof(MapControl).GetField("_adapterTransferInProgress",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            AdapterFrameCandidate? candidate = null;
            transfer.SetValue(f.Control, true);
            try
            {
                Assert.True(f.Adapter.RetryAcquisition(f.Adapter.GetAcquisitionRequest()!.Value));
                await Eventually(() => (candidate ??= f.Adapter.TryAcquireFrameCandidate()) is not null);
                var identity = candidate!.Identity;
                var start = typeof(MapControl).GetMethod("TryStartSeparatedFrame",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.True((bool)start.Invoke(f.Control, [candidate])!);
                candidate = null;
                var task = Assert.IsAssignableFrom<Task>(f.Control.SeparatedFrameTaskForTesting);
                await Eventually(() => Volatile.Read(ref dispatcher.Pending) is not null);
                dispatcher.Complete();
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                f.Control.RaiseEvent(new PointerReleasedEventArgs(f.Control, pointer, f.Window, origin, inputTime,
                    new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
                Assert.Equal(1, f.Clock.Count);
                transfer.SetValue(f.Control, false);

                // Submit but do not draw an inertia packet before the press-side termination.
                f.RenderWithoutDrawing();
                Assert.Same(task, f.Control.SeparatedFrameTaskForTesting);
                Assert.NotEqual(identity, f.Control.AdapterFrameIdentityForTesting);
                Assert.True(f.Control.EndPanInertia(commit: true));
                Assert.Same(before, f.Model.Snapshot); // NoOp, not a fresh frame request
                // The adapter posts the NoOp result back to the UI dispatcher.
                await Eventually(() => f.Render() && f.Control.AdapterFrameIdentityForTesting == identity);
            }
            finally
            {
                transfer.SetValue(f.Control, false);
                candidate?.Frame.Dispose();
                dispatcher.Abort();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaStopsAtLastDrawnBackgroundCenter() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var generation = f.Adapter.SessionForTesting.Generation;
            f.ReleaseFast(43);
            f.Clock.Step(1000);
            var first = f.RenderWithoutDrawing();
            Assert.True(ImagesIsBackground(first));
            Assert.True(f.DrawWithoutPosts());
            f.Clock.Step(45);
            var second = f.RenderWithoutDrawing();
            Assert.True(ImagesIsBackground(second));
            Assert.True(f.DrawWithoutPosts());
            Assert.NotEqual(first.Position.Center, second.Position.Center);
            Assert.InRange(f.Adapter.SessionForTesting.Generation, generation, generation + 1);
            f.Clock.Step(45); // an undrawn tick does not replace the last displayed center
            var expected = WebMercator.Unproject(second.Position.Center);
            var seq = f.Adapter.InputSequenceForTesting;
            f.Window.MouseDown(new Point(190, 160), MouseButton.Left);
            Assert.Equal(seq + 1, f.Model.Snapshot.InputOriginSequence);
            Assert.Equal(expected, f.Model.Snapshot.Camera.Center);
            f.Window.MouseUp(new Point(190, 160), MouseButton.Left);
        });

    private static bool ImagesIsBackground(PresentationPacket packet)
    {
        using var lease = packet.Images.TryAcquire();
        return lease?.Value.IsBackgroundOnly == true;
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("press")]
    [InlineData("wheel")]
    [InlineData("camera")]
    public Task InertiaLateWorkerCannotBecomeVisibleAfterNewInput(string interrupt) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Control.PanHandoffForTesting = async finish =>
            {
                ready.TrySetResult();
                await release.Task.ConfigureAwait(false);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(finish);
            };
            f.ReleaseFast();
            f.Clock.Step(500);
            try
            {
                await Eventually(() => { f.Render(); return ready.Task.IsCompleted; });
                var work = f.Control.PanBufferGenerationTaskForTesting!;
                var staleCenter = f.Adapter.SessionViewportForTesting.Camera.CenterWorld;
                var external = new MapCamera(new LngLat(12, 10), 4);
                if (interrupt == "press") f.Window.MouseDown(new Point(190, 160), MouseButton.Left);
                else if (interrupt == "wheel") Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
                else
                {
                    var revision = f.Model.SetCamera(external);
                    await Eventually(() => f.Adapter.SnapshotForTesting?.Revision == revision);
                }
                release.TrySetResult();
                await work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotEqual(staleCenter, f.Control.PanPreviewViewportForTesting?.Camera.CenterWorld);
                if (interrupt == "press") f.Window.MouseUp(new Point(190, 160), MouseButton.Left);
                if (interrupt == "camera")
                {
                    f.Clock.Step(3000);
                    Assert.Equal(external, f.Model.Snapshot.Camera);
                }
            }
            finally { release.TrySetResult(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("press", false)]
    [InlineData("wheel", false)]
    [InlineData("natural", true)]
    [InlineData("press", true)]
    [InlineData("wheel", true)]
    public Task InertiaCommitsVisiblePositionOrLosesToCodeAtTheGate(string end, bool race) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var seq = f.Adapter.InputSequenceForTesting;
            f.ReleaseFast();
            f.Clock.Step(100);
            Assert.True(f.Render());
            var visual = f.Control.PanPreviewVisualCenterForTesting!.Value;
            var external = new MapCamera(new LngLat(12, 10), 4);
            if (race)
                f.Model.BeforeInputGateForTesting = number =>
                {
                    if (number == seq + 1) f.Model.SetCamera(external);
                };
            if (end == "natural") f.Clock.Step(3000);
            if (end == "press") f.Window.MouseDown(new Point(190, 160), MouseButton.Left);
            if (end == "wheel") Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
            f.Model.BeforeInputGateForTesting = null;
            var expected = race ? external.Center : visual;
            var camera = f.Model.Snapshot.Camera;
            Assert.Equal(expected.Longitude, camera.Center.Longitude, 8);
            Assert.Equal(expected.Latitude, camera.Center.Latitude, 8);
            Assert.Equal((race ? external.Zoom : 2) + (end == "wheel" ? 0.25 : 0), camera.Zoom);
            Assert.Equal(seq + (end == "wheel" ? 2UL : 1UL), f.Adapter.InputSequenceForTesting);
            if (end != "natural")
            {
                f.Clock.Step(3000); // stale callback cannot submit a second end
                Assert.Equal(camera, f.Model.Snapshot.Camera);
            }
            if (end == "press") f.Window.MouseUp(new Point(190, 160), MouseButton.Left);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("camera")]
    [InlineData("overlay")]
    [InlineData("content")]
    public Task InertiaKeepsClockThroughChangesButNeverOverridesNewerCamera(string change) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.ReleaseFast();
            f.Clock.Step(110);
            var seq = f.Adapter.InputSequenceForTesting;
            var external = new MapCamera(new LngLat(12, 10), 4);
            var revision = change switch
            {
                "camera" => f.Model.SetCamera(external),
                "overlay" => f.Model.AddOverlay(new MapMarker("new", new LngLat(0, 0), new(0, 0, 0, 255))),
                _ => f.Model.SetContent(CreatePixelContent("new", "#00ff00", "new credits").Content),
            };
            await Eventually(() => f.Adapter.AcceptedRevision == revision);
            Assert.True(f.Control.IsPanningForTesting);
            f.Clock.Step(3000);
            Assert.False(f.Control.IsPanningForTesting);
            Assert.Equal(seq + 1, f.Adapter.InputSequenceForTesting);
            if (change == "camera") Assert.Equal(external, f.Model.Snapshot.Camera);
            else Assert.Equal(seq + 1, f.Model.Snapshot.InputOriginSequence);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("pause")]
    [InlineData("no-preview")]
    [InlineData("lost")]
    public Task InertiaIneligibleReleaseUsesOrdinaryPath(string kind) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var seq = f.Adapter.InputSequenceForTesting;
            f.MoveTwice();
            if (kind == "no-preview") f.ClearPreview();
            if (kind == "pause") f.Clock.Advance(170);
            if (kind == "lost") f.ActivePointer!.Capture(null);
            f.Window.MouseUp(new Point(212, 160), MouseButton.Left);
            Assert.False(f.Control.IsPanningForTesting);
            Assert.Equal(0, f.Clock.Count);
            Assert.Equal(seq + 1, f.Adapter.InputSequenceForTesting);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("detach")]
    [InlineData("stop")]
    [InlineData("dispose")]
    public Task InertiaCleanupNeverSubmitsToInactiveSession(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var seq = f.Adapter.InputSequenceForTesting;
            f.ReleaseFast();
            f.Clock.Step(100);
            if (boundary == "detach") f.Window.Content = null;
            if (boundary == "stop") await f.Model.StopAsync();
            if (boundary == "dispose") await f.Control.DisposeAsync();
            f.Clock.Step(3000);
            Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
            Assert.False(f.Control.IsPanningForTesting);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaOldCaptureNoticeAndReservationDoNotWinOverNewDrag() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.MoveTwice();
            var old = f.ActivePointer!;
            f.Window.MouseUp(new Point(212, 160), MouseButton.Left);
            var prior = f.Clock.Take();
            f.Control.RaiseEvent(new PointerCaptureLostEventArgs(f.Control, old));
            Assert.True(f.Control.IsPanningForTesting);

            // Finalise the first motion, then use the official frame for the next drag.
            Assert.True(f.Control.EndPanInertia(commit: true));
            await Eventually(() => f.Render() &&
                f.Control.AdapterAcceptedSnapshotForTesting?.InputOriginSequence == f.Model.Snapshot.InputOriginSequence);
            f.MoveTwice();
            f.Control.RaiseEvent(new PointerCaptureLostEventArgs(f.Control, old));
            Assert.NotNull(f.ActivePointer);
            f.Window.MouseUp(new Point(212, 160), MouseButton.Left);
            Assert.Equal(1, f.Clock.Count);
            var seq = f.Adapter.InputSequenceForTesting;
            var before = f.Control.PanPreviewVisualCenterForTesting;
            f.Clock.Advance(100);
            prior(TimeSpan.Zero);
            Assert.Equal(before, f.Control.PanPreviewVisualCenterForTesting);
            Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
            f.Clock.Step(100);
            Assert.NotEqual(before, f.Control.PanPreviewVisualCenterForTesting);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaNoOpEndsWithoutWaitingForAnotherApplyOrSendingAgain() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.MoveTwice();
            Assert.True(f.Render());
            var visual = WorldCenter(f.Control.CompositionPacketForTesting!);
            // Before release, change desired to the currently visible position;
            // without giving the UI a turn, its eligible drag raster is still the same.
            var rev = f.Model.SetCamera(new(visual, 2));
            f.Window.MouseUp(new Point(212, 160), MouseButton.Left);
            Assert.True(f.Control.IsPanningForTesting);
            var seq = f.Adapter.InputSequenceForTesting;
            Assert.True(f.Control.EndPanInertia(commit: true));
            Assert.Equal(rev, f.Model.Snapshot.Revision);
            Assert.False(f.Control.IsPanningForTesting);
            Assert.False(f.Control.PanPreviewActiveForTesting);
            f.Clock.Step(3000);
            Assert.Equal(seq + 1, f.Adapter.InputSequenceForTesting);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InertiaInterruptionUsesDrawnFrameNotNextTick(bool wheel) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.ReleaseFast();
            f.Clock.Step(100);
            var drawn = f.RenderWithoutDrawing();
            Assert.NotNull(drawn.RecordInertiaDrawn);
            // Actual pixels are drawn, but the compositor's UI Post has not run.
            Assert.True(f.DrawWithoutPosts());
            var expected = WorldCenter(drawn);
            f.Clock.Step(120);
            // Do not submit the next packet: headless MouseDown can pump the
            // render loop and actually draw a packet already given to the handler.
            Assert.NotEqual(expected, f.Control.PanPreviewVisualCenterForTesting);
            if (wheel) Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
            else f.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            var final = f.Model.Snapshot.Camera;
            Assert.Equal(expected.Longitude, final.Center.Longitude, 8);
            Assert.Equal(expected.Latitude, final.Center.Latitude, 8);
            Assert.Equal(wheel ? 2.25 : 2, final.Zoom);
            if (!wheel) f.Window.MouseUp(new Point(160, 160), MouseButton.Left);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaNaturalEndReframeStillDrawsAfterCompatibleApplyBeforeFinalFrame() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var accepted = f.Control.AdapterAcceptedSnapshotForTesting;
            var sequence = f.Adapter.InputSequenceForTesting + 1;
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            Assert.True(f.Render());
            var lastDrawn = f.Control.CompositionPacketForTesting!;
            Assert.Null(f.Control.PanPreviewCandidateIdentityForTesting);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            f.Clock.Step(1000);
            var reframe = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            Assert.NotNull(reframe.DrawEligibility);
            Assert.Null(reframe.RecordInertiaDrawn);
            Assert.NotEqual(lastDrawn.Position.Center, reframe.Position.Center);
            var final = f.Model.Snapshot.Camera;
            var finalWorld = WebMercator.Project(final.Center);
            Assert.Equal(finalWorld, reframe.Position.Center);
            Assert.Equal(finalWorld, reframe.Viewport.Camera.CenterWorld);
            Assert.Equal(lastDrawn.Source, reframe.Source);
            var oldCenterAtFinal = new ScreenProjector(reframe.Viewport)
                .Project(new RenderInputPoint.World(lastDrawn.Position.Center));
            Assert.Equal(lastDrawn.Destination.X + oldCenterAtFinal.X - reframe.Position.LogicalSize.Width / 2,
                reframe.Destination.X, 8);
            Assert.Equal(lastDrawn.Destination.Y + oldCenterAtFinal.Y - reframe.Position.LogicalSize.Height / 2,
                reframe.Destination.Y, 8);
            await Eventually(() => f.Adapter.SnapshotForTesting?.InputOriginSequence == sequence);
            Assert.Same(accepted, f.Control.AdapterAcceptedSnapshotForTesting);
            var drawings = new List<PresentationDrawn>();
            var handler = new PresentationHandler(drawings.Add) { PostForTesting = callback => callback() };
            Assert.True(handler.Apply(new PresentationMessage(reframe.Stamp, reframe)));
            using var fresh = new InjectedSkiaFeature(320, 320, 1);
            Assert.True(handler.RenderWithFeature(fresh));
            Assert.Empty(drawings);
            Assert.Same(accepted, f.Control.AdapterAcceptedSnapshotForTesting);
            Assert.Equal(final, f.Model.Snapshot.Camera);
            Assert.Equal(sequence, f.Model.Snapshot.InputOriginSequence);
        });

    private static LngLat WorldCenter(PresentationPacket packet) => WebMercator.Unproject(packet.Position.Center);

    [Fact]
    public void InertiaHandoffMovesOnlyTheLastDrawnPixelsWithoutPublishingAPosition()
    {
        var metrics = new ViewportMetrics(new SizeD(40, 20), 1);
        var source = new ViewportSnapshot(new CameraState(default, 2, 0, Insets.Zero), metrics);
        using var raster = SKSurface.Create(new SKImageInfo(20, 20));
        raster.Canvas.Clear(SKColors.Red);
        using var preview = PanPreviewImage.CreateForTesting(raster.Snapshot(), source);
        var handoff = new InertiaPresentationHandoff();
        var gate = new PanPreviewDisplayEligibility(handoff);
        var nextGate = new PanPreviewDisplayEligibility(handoff);
        var normalGate = new PanPreviewDisplayEligibility(handoff);
        var otherHandoff = new InertiaPresentationHandoff();
        var otherGate = new PanPreviewDisplayEligibility(otherHandoff);
        var drawn = new List<PresentationDrawn>();
        var display = new PresentationHandler(drawn.Add) { PostForTesting = post => post() };
        var packet = new PresentationPacket(new(1, 1), new(PresentationImages.TryCreate(preview)!),
            new(0, 0, 20, 20), new(10, 0, 20, 20), source, null, null!,
            new(default, 2, metrics.LogicalSize, 1))
        {
            DrawEligibility = gate,
            InertiaBackground = (canvas, _) => canvas.DrawColor(SKColors.Lime),
        };
        try
        {
            Assert.True(display.Apply(new PresentationMessage(packet.Stamp, packet)));
            using var frame = SKSurface.Create(new SKImageInfo(40, 20));
            Assert.True(display.Render(frame.Canvas));
            Assert.Same(packet, Assert.Single(drawn).Packet);
            drawn.Clear();

            gate.InvalidateForHandoff(() => packet);
            // The compositor still selects G1 when the producer also revokes G2.
            nextGate.InvalidateForHandoff(() => packet);
            var targetCenter = new ScreenProjector(source).Unproject(new ScreenPoint(28, 10));
            handoff.Move(targetCenter);
            Assert.False(gate.IsEligible);
            frame.Canvas.Clear(SKColors.Gray);
            Assert.True(display.Render(frame.Canvas));
            using var rendered = frame.Snapshot();
            using var pixels = SKBitmap.FromImage(rendered);
            Assert.Equal(SKColors.Red, pixels.GetPixel(5, 10));
            Assert.Equal(SKColors.Lime, pixels.GetPixel(25, 10));
            Assert.Empty(drawn);

            normalGate.Invalidate();
            otherGate.InvalidateForHandoff(() => packet);
            Assert.False(handoff.Draw(normalGate, frame.Canvas));
            Assert.False(handoff.Draw(otherGate, frame.Canvas));
            handoff.End();
            Assert.False(display.Render(frame.Canvas));
            Assert.Empty(drawn);
        }
        finally
        {
            otherHandoff.End();
            handoff.End();
            display.Apply(new PresentationMessage(new(2, 2), null, Ended: true));
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("next")]
    [InlineData("press")]
    [InlineData("stop")]
    [InlineData("dispose")]
    public Task InertiaHandoffNaturalEndDrawsAcrossTheGapButNotAfterBoundary(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            var packet = f.RenderWithoutDrawing();
            var drawn = new List<PresentationDrawn>();
            var display = new PresentationHandler(drawn.Add) { PostForTesting = post => post() };
            Assert.True(display.Apply(new PresentationMessage(packet.Stamp, packet)));
            using (var feature = new InjectedSkiaFeature(320, 320, 1))
                Assert.True(display.RenderWithFeature(feature));
            Assert.Single(drawn);
            drawn.Clear();

            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            f.Clock.Step(1000);
            Assert.False(packet.DrawEligibility!.IsEligible);
            var camera = f.Model.Snapshot.Camera;
            var accepted = f.Control.AdapterAcceptedSnapshotForTesting;
            var sequence = f.Adapter.InputSequenceForTesting;
            using (var feature = new InjectedSkiaFeature(320, 320, 1))
                Assert.True(display.RenderWithFeature(feature));
            Assert.Empty(drawn);
            Assert.Equal(camera, f.Model.Snapshot.Camera);
            Assert.Same(accepted, f.Control.AdapterAcceptedSnapshotForTesting);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);

            switch (boundary)
            {
                case "press": f.Window.MouseDown(new Point(160, 160), MouseButton.Left); break;
                case "stop": await f.Model.StopAsync(); break;
                case "dispose": await f.Control.DisposeAsync(); break;
                default:
                    var replacement = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
                    Assert.NotSame(packet, replacement);
                    Assert.True(display.Apply(new PresentationMessage(replacement.Stamp, replacement)));
                    // Selection retires these pixels even before its new packet draws.
                    using (var frame = SKSurface.Create(new SKImageInfo(320, 320)))
                        Assert.False(packet.DrawEligibility.Handoff!.Draw(packet.DrawEligibility, frame.Canvas));
                    return;
            }
            using var fresh = new InjectedSkiaFeature(320, 320, 1);
            Assert.False(display.RenderWithFeature(fresh));
            Assert.Empty(drawn);
            if (boundary == "press") f.Window.MouseUp(new Point(160, 160), MouseButton.Left);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaHandoffBufferChangeDrawsWithoutCommittingTheCamera() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.Control.PanCenterPostForTesting = _ => { }; // The test submits the compatible replacement itself.
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            var packet = f.RenderWithoutDrawing();
            var drawn = new List<PresentationDrawn>();
            var display = new PresentationHandler(drawn.Add) { PostForTesting = post => post() };
            Assert.True(display.Apply(new PresentationMessage(packet.Stamp, packet)));
            using (var feature = new InjectedSkiaFeature(320, 320, 1))
                Assert.True(display.RenderWithFeature(feature));
            drawn.Clear();
            var modelCamera = f.Model.Snapshot.Camera;
            var position = f.Control.PanPreviewVisualCenterForTesting;
            var sequence = f.Adapter.InputSequenceForTesting;

            f.Control.RetainTemporaryPanPreviewForPanBuffer(keepDisjointBasis: true);
            Assert.False(packet.DrawEligibility!.IsEligible);
            f.Clock.Step(20);
            Assert.NotEqual(position, f.Control.PanPreviewVisualCenterForTesting);
            using var fresh = new InjectedSkiaFeature(320, 320, 1);
            Assert.True(display.RenderWithFeature(fresh));
            Assert.Empty(drawn);
            Assert.Equal(modelCamera, f.Model.Snapshot.Camera);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("ordinary")]
    [InlineData("apply-wait")]
    [InlineData("capacity")]
    [InlineData("late-disjoint")]
    public Task ResumedDragReplenishesWithoutSynchronousFrames(string path) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: path == "late-disjoint" ? 4 : 2);
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            Assert.True(f.Render());
            var drawn = f.Control.CompositionPacketForTesting!;
            var source = f.Control.PanPreviewImageForTesting;
            Assert.NotNull(source);
            var sourceImage = source.Image;
            var sourcePixels = (long)sourceImage.Width * sourceImage.Height;
            using var heldSource = path == "capacity" ? drawn.Images.TryAcquire() : null;
            var movedBeforeApply = false;
            var postsBeforeApply = 0;
            var beforePromotion = f.Control.SeparatedPixelsForTesting;
            var wasAccounted = source.ImageReservation is not null;
            if (path == "apply-wait")
                f.Adapter.BeforeApplyOnUiForTesting = snapshot =>
                {
                    if (snapshot.InputOriginSequence is null || f.ActivePointer is null || movedBeforeApply) return;
                    movedBeforeApply = true;
                    f.Control.PanCenterPostForTesting = _ => postsBeforeApply++;
                    try
                    {
                        for (var i = 1; i <= 12; i++)
                        {
                            // Headless MouseMove pumps dispatcher jobs, which can
                            // publish another Apply before this callback returns.
                            var position = f.Control.TranslatePoint(new Point(100 + i * 24, 160), f.Window)!.Value;
                            f.Control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, f.Control,
                                f.ActivePointer!, f.Window, position, (ulong)i,
                                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                                KeyModifiers.None));
                        }
                        f.Render();
                    }
                    finally { f.Control.PanCenterPostForTesting = null; }
                };
            f.Window.MouseDown(new Point(100, 160), MouseButton.Left);
            Assert.NotNull(f.Control.CompositionHandlerForTesting!.PressHold);
            var input = f.Adapter.InputSequenceForTesting;
            var sync = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;
            using var unblock = new ManualResetEventSlim();
            using var unblockLatest = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            if (path == "late-disjoint")
                f.Control.BeforePanBufferCaptureForTesting = _ =>
                {
                    var call = Interlocked.Increment(ref calls);
                    if (call == 1) entered.TrySetResult();
                    var gate = call == 1 ? unblock : unblockLatest;
                    if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                };
            if (path == "apply-wait")
            {
                await Eventually(() => movedBeforeApply);
                f.Adapter.BeforeApplyOnUiForTesting = null;
                Assert.Equal(0, postsBeforeApply);
            }
            else f.Window.MouseMove(new Point(124, 160));
            var budgeted = f.Control.SeparatedPixelsForTesting;
            using var reservation = path == "capacity" ? f.Control.ReserveResumedCapacityForTesting(1) : null;
            if (path != "apply-wait")
                for (var i = 2; i <= 12; i++)
                    f.Window.MouseMove(new Point(100 + i * 24, 160));
            var center = Assert.IsType<LngLat>(f.Control.PanPreviewVisualCenterForTesting);
            var initial = Assert.IsType<PanPreviewImage>(f.Control.PanPreviewImageForTesting);
            Assert.Same(sourceImage, initial.Image);
            var dx = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, drawn.Position.Zoom));
            Assert.InRange(Math.Abs(WebMercator.Project(center).X - (drawn.Position.Center.X - 288 * dx)), 0, 1e-5);
            if (path == "capacity")
            {
                Assert.NotNull(heldSource);
                var sharedReservation = Assert.IsType<RetainedImageBudget.Reservation>(source.ImageReservation);
                Assert.Same(sharedReservation, initial.ImageReservation);
                Assert.Equal(sourcePixels, sharedReservation.Pixels);
                Assert.InRange(budgeted, sourcePixels, beforePromotion + (wasAccounted ? 0 : sourcePixels));
                Assert.NotNull(reservation);
                await Eventually(() => { f.Render(); return f.Control.ResumedDragWaitingForCapacityForTesting; });
                Assert.Same(initial, f.Control.PanPreviewImageForTesting);
                Assert.Equal(0, sync);
                reservation.Dispose();
            }
            if (path == "late-disjoint")
            {
                try
                {
                    await Eventually(() => { f.Render(); return entered.Task.IsCompleted; });
                    f.Window.MouseMove(new Point(1900, 160));
                    Assert.False(f.Control.PanPreviewIntersectsForTesting);
                    f.Render();
                    Assert.Equal(0, sync);
                }
                finally { unblock.Set(); }
                center = Assert.IsType<LngLat>(f.Control.PanPreviewVisualCenterForTesting);
                try
                {
                    await Eventually(() => { f.Render(); return Volatile.Read(ref calls) >= 2; });
                    Assert.Same(initial, f.Control.PanPreviewImageForTesting);
                }
                finally { unblockLatest.Set(); }
            }
            await Eventually(() =>
            {
                if (!f.Render() || f.Control.PanPreviewImageForTesting is not { } replacement
                    || ReferenceEquals(initial, replacement) || f.Control.CompositionPacketForTesting is not { } packet
                    || f.Control.CompositionDrawnRevisionForTesting != packet.Stamp.Revision) return false;
                using var images = packet.Images.TryAcquire();
                return ReferenceEquals(images?.Value.Geometry, replacement.Image);
            });
            Assert.Equal(center, f.Control.PanPreviewVisualCenterForTesting);
            Assert.Equal(input, f.Adapter.InputSequenceForTesting);
            Assert.Equal(0, sync);
            Assert.NotNull(f.ActivePointer);
            if (path == "capacity")
            {
                Assert.True(f.Control.SeparatedPixelsForTesting > budgeted);
                await f.Model.StopAsync();
                f.DeliverCompositionMessages();
                await Eventually(() => f.Control.SeparatedPixelsForTesting == sourcePixels);
                heldSource!.Dispose(); // Last composition reference to the original pixels.
                await Eventually(() => f.Control.SeparatedPixelsForTesting == 0);
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ResumedDragDropsMoveSupersededByCaptureLoss() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            Assert.True(f.Render());
            f.Window.MouseDown(new Point(100, 160), MouseButton.Left);
            Assert.NotNull(f.Control.CompositionHandlerForTesting!.PressHold);
            var input = f.Adapter.InputSequenceForTesting;
            // Exercise the temporary-preview retirement message inside promotion.
            // Without a release fallback the clear publishes an empty selection.
            typeof(MapControl).GetMethod("ClearInertiaRelease", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(f.Control, [null]);
            ControlField("_panPreviewDisplayEligibility").SetValue(f.Control, new PanPreviewDisplayEligibility());
            var original = f.Control.PresentationMessageSinkForTesting!;
            var reentered = false;
            f.Control.PresentationMessageSinkForTesting = message =>
            {
                original(message);
                if (reentered) return;
                reentered = true;
                f.ActivePointer!.Capture(null);
            };
            try
            {
                f.Control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, f.Control,
                    f.ActivePointer!, f.Control, new Point(124, 160), 2,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
            }
            finally { f.Control.PresentationMessageSinkForTesting = original; }
            Assert.True(reentered, $"No clear was sent. Promoted: {ControlField("_resumedDrag").GetValue(f.Control) is not null}; " +
                $"preview: {f.Control.PanPreviewImageForTesting is not null}; position: {ControlField("_previousPointer").GetValue(f.Control)}");
            Assert.Null(f.ActivePointer);
            Assert.Null(ControlField("_panInputCenter").GetValue(f.Control));
            Assert.Equal(input, f.Adapter.InputSequenceForTesting);
            Assert.Null(f.Control.PanPreviewImageForTesting);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ResumedDragNoOpReleaseRestoresCompletedFrame() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            Assert.True(f.Render());
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            f.Window.MouseDown(new Point(100, 160), MouseButton.Left);
            var stop = f.Adapter.InputSequenceForTesting;
            await Eventually(() => f.Adapter.SnapshotForTesting?.InputOriginSequence == stop);
            var stopped = f.Model.Snapshot;
            var built = false;
            f.Control.OrdinaryCandidateBuiltForTesting = candidate =>
                built = candidate.Identity.IsComplete && candidate.Snapshot.InputOriginSequence == stop;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            f.Render();
            var worker = Assert.IsAssignableFrom<Task>(f.Control.HeldTaskForTesting);
            // Keep dispatcher renders from adopting the stopped frame before the first move.
            var transfer = ControlField("_adapterTransferInProgress");
            transfer.SetValue(f.Control, true);
            try
            {
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(built);
                f.Window.MouseMove(new Point(116, 160));
            }
            finally { transfer.SetValue(f.Control, false); }
            Assert.NotNull(ControlField("_resumedDrag").GetValue(f.Control));
            var request = f.Adapter.GetAcquisitionRequest();
            f.Render();
            Assert.Null(f.Control.HeldTaskForTesting);
            f.Window.MouseMove(new Point(100, 160));
            f.Render();
            Assert.Equal(request, f.Adapter.GetAcquisitionRequest());
            Assert.Null(f.Adapter.PanBufferGenerationForTesting);
            var release = new TaskCompletionSource<HostingInputOriginResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Adapter.BeforeInputOriginResultForTesting = value => release.TrySetResult(value);
            f.Window.MouseUp(new Point(100, 160), MouseButton.Left);
            Assert.Equal(stop + 1, f.Adapter.InputSequenceForTesting);
            Assert.Equal(HostingInputOriginOutcome.NoOp, (await release.Task.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
            Assert.Same(stopped, f.Model.Snapshot);
            await Eventually(() => f.Render()
                && f.Control.AdapterAcceptedSnapshotForTesting?.InputOriginSequence == stop
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            Assert.Same(stopped, f.Model.Snapshot);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ResumedDragDefersAcquisitionDuringCompositionTransfer() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            Assert.True(f.Render());
            f.Window.MouseDown(new Point(100, 160), MouseButton.Left);
            Action? submit = null;
            f.Control.PanCenterPostForTesting = callback => submit = callback;
            for (var i = 1; i <= 12; i++) f.Window.MouseMove(new Point(100 + i * 24, 160));
            var initial = Assert.IsType<PanPreviewImage>(f.Control.PanPreviewImageForTesting);
            await Eventually(() =>
            {
                f.Render();
                return submit is not null;
            });
            f.Control.PanCenterPostForTesting = null;
            submit!(); // Publish the request without pumping another Render.
            var request = Assert.IsType<AvaloniaMapPresentationAdapter.AcquisitionRequest>(f.Adapter.GetAcquisitionRequest());
            Assert.Equal(request.Generation, f.Adapter.PanBufferGenerationForTesting);
            Assert.Null(ControlField("_frameAcquisition").GetValue(f.Control));
            Assert.False(f.Control.PanBufferGenerationPendingForTesting);
            var packet = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            var original = f.Control.PresentationMessageSinkForTesting!;
            var reentered = false;
            object? acquisitionDuringTransfer = null;
            bool workerDuringTransfer = false;
            PanPreviewImage? previewDuringTransfer = null;
            f.Control.PresentationMessageSinkForTesting = message =>
            {
                original(message);
                if (reentered) return;
                reentered = true;
                Assert.Equal(true, ControlField("_adapterTransferInProgress").GetValue(f.Control));
                f.RenderWithoutDrawing(deliver: false);
                acquisitionDuringTransfer = ControlField("_frameAcquisition").GetValue(f.Control);
                workerDuringTransfer = f.Control.PanBufferGenerationPendingForTesting;
                previewDuringTransfer = f.Control.PanPreviewImageForTesting;
            };
            try
            {
                typeof(MapControl).GetMethod("TransferCompositionMessage", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(f.Control, [new PresentationMessage(packet.Stamp, packet)]);
            }
            finally { f.Control.PresentationMessageSinkForTesting = original; }
            Assert.True(reentered);
            Assert.Null(acquisitionDuringTransfer);
            Assert.False(workerDuringTransfer);
            Assert.Same(initial, previewDuringTransfer);
            await Eventually(() => f.Render() && !ReferenceEquals(initial, f.Control.PanPreviewImageForTesting));
            Assert.NotNull(f.ActivePointer);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ResumedDragRejectsAnIntersectingWorkerFromAnOlderSubmission() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            Assert.True(f.Render());
            f.Window.MouseDown(new Point(100, 160), MouseButton.Left);
            var delayed = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Control.PanHandoffForTesting = finish => { delayed.TrySetResult(finish); return completed.Task; };
            try
            {
                for (var i = 1; i <= 12; i++) f.Window.MouseMove(new Point(100 + i * 24, 160));
                var initial = Assert.IsType<PanPreviewImage>(f.Control.PanPreviewImageForTesting);
                await Eventually(() => { f.Render(); return delayed.Task.IsCompleted; });
                var work = ControlField("_panBufferWork").GetValue(f.Control)!;
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                Assert.NotNull(work.GetType().GetProperty("Resumed", flags)!.GetValue(work));
                var result = Assert.IsType<PanPreviewImage>(work.GetType().GetField("_result", flags)!.GetValue(work));
                var old = Assert.IsType<AvaloniaMapPresentationAdapter.AcquisitionRequest>(f.Adapter.GetAcquisitionRequest());
                var center = Assert.IsType<LngLat>(f.Control.PanPreviewVisualCenterForTesting);
                var accepted = f.Control.AdapterFrameIdentityForTesting;
                // Advance the session tuple behind the waiting handoff without
                // proactively cancelling the old worker through RequestPanBuffer.
                // This isolates rejection at the worker's final admission gate.
                var session = f.Adapter.SessionForTesting;
                session.SetViewportWithCorrelation(session.ViewportForTesting, default, renewPresentation: true);
                var current = Assert.IsType<AvaloniaMapPresentationAdapter.AcquisitionRequest>(f.Adapter.GetAcquisitionRequest());
                Assert.Same(old.Snapshot, current.Snapshot);
                Assert.True(current.Generation > old.Generation);
                Assert.True(current.Submission > old.Submission);
                Assert.True(f.Control.PanPreviewIntersectsForTesting);
                Assert.Equal(true, typeof(MapControl).GetMethod("PanPreviewIntersects", flags)!
                    .Invoke(f.Control, [result, center]));
                (await delayed.Task)();
                Assert.Same(initial, f.Control.PanPreviewImageForTesting);
                Assert.Equal(accepted, f.Control.AdapterFrameIdentityForTesting);
                f.Control.PanHandoffForTesting = null;
                completed.TrySetResult();
                await Eventually(() => f.Render() && !ReferenceEquals(initial, f.Control.PanPreviewImageForTesting));
                Assert.Equal(center, f.Control.PanPreviewVisualCenterForTesting);
                Assert.Equal(accepted, f.Control.AdapterFrameIdentityForTesting);
            }
            finally
            {
                f.Control.PanHandoffForTesting = null;
                completed.TrySetResult();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("draw")]
    [InlineData("release-selection")]
    [InlineData("reframed-then-empty")]
    [InlineData("aligned-preview")]
    [InlineData("refling")]
    [InlineData("external-camera")]
    [InlineData("no-move-release")]
    [InlineData("stop")]
    [InlineData("dispose")]
    [InlineData("size")]
    [InlineData("dpi")]
    [InlineData("style")]
    public Task InertiaPressHandoffTracksDragUntilReplacementDrawOrShutdown(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.ReleaseFast(delta: 4);
            f.Clock.Step(40);
            var inertia = f.RenderWithoutDrawing(deliver: false);
            var display = f.Control.CompositionHandlerForTesting!;
            using var raster = SKSurface.Create(new SKImageInfo(20, 20));
            raster.Canvas.Clear(SKColors.Blue);
            using var preview = PanPreviewImage.CreateForTesting(raster.Snapshot(), inertia.Viewport);
            var marker = inertia with
            {
                Images = new(PresentationImages.TryCreate(preview)!),
                Source = new(0, 0, 20, 20), Destination = new(150, 150, 20, 20),
                InertiaBackground = null, InertiaSceneCoverage = null, Overlay = null, OverlayPlan = null,
            };
            // Use the real inertia recorder with an unambiguous image edge.
            Assert.True(display.Apply(new PresentationMessage(marker.Stamp, marker)));
            f.DeliverCompositionMessages();
            using (var feature = new InjectedSkiaFeature(320, 320, 1))
            {
                Assert.True(display.RenderWithFeature(feature));
                using var pixels = feature.Snapshot();
                Assert.Equal(SKColors.Blue, pixels.GetPixel(160, 160));
            }

            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            if (boundary == "refling") f.ClearPreview(); // Simulate an unavailable prior drag preview.
            f.Window.MouseDown(new Point(220, 160), MouseButton.Left);
            Assert.NotNull(display.PressHold);
            if (boundary == "refling")
            {
                _ = f.Clock.Take(); // Invalidated callback from the first fling.
                // Keep candidate acquisition suspended. Seed a compatible drag
                // preview instead, so the second release can actually fling.
                var viewport = MapInputInteraction.SnapshotViewport(f.Model.Snapshot);
                using var dragImage = SKSurface.Create(new SKImageInfo(320, 320));
                dragImage.Canvas.Clear(SKColors.Green);
                f.Control.SeedPanPreviewForTesting(dragImage.Snapshot(), viewport, f.Model.Snapshot.Camera.Center);
                f.Clock.Advance(20);
                f.Window.MouseMove(new Point(232, 160));
                f.Clock.Advance(20);
                f.Window.MouseMove(new Point(244, 160));
                Assert.NotNull(display.PressHold);
                f.Control.InvalidateCompositionSelection(PresentationInvalidation.Input);
                Assert.Null(f.Control.CompositionPacketForTesting);
                f.DeliverCompositionMessages();
                var releaseCenter = f.Control.PanPreviewVisualCenterForTesting!.Value;
                f.Window.MouseUp(new Point(244, 160), MouseButton.Left);
                Assert.Null(f.ActivePointer);
                Assert.Equal(1, f.Clock.Count);
                using (var feature = new InjectedSkiaFeature(320, 320, 1))
                {
                    Assert.True(f.DrawWithoutPosts(feature)); // Still no new inertia packet.
                    using var pixels = feature.Snapshot();
                    Assert.Equal(SKColors.Blue, pixels.GetPixel(184, 160));
                }
                f.Clock.Step(80);
                var nextCenter = f.Control.PanPreviewVisualCenterForTesting!.Value;
                Assert.NotEqual(releaseCenter, nextCenter);
                using (var feature = new InjectedSkiaFeature(320, 320, 1))
                {
                    var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, marker.Position.Zoom));
                    var shift = (int)Math.Round((WebMercator.Project(releaseCenter).X - WebMercator.Project(nextCenter).X) / resolution);
                    Assert.True(f.DrawWithoutPosts(feature));
                    using var pixels = feature.Snapshot();
                    Assert.Equal(SKColors.Blue, pixels.GetPixel(184 + shift, 160));
                    Assert.NotEqual(SKColors.Blue, pixels.GetPixel(184, 160));
                }
                var advanced = f.RenderWithoutDrawing();
                Assert.NotNull(advanced.RecordInertiaDrawn);
                Assert.True(f.DrawAndDispatchPosts());
                Assert.Equal(advanced.Position, f.Control.CompositionDrawnPositionForTesting);
                Assert.Null(display.PressHold);
                return;
            }
            if (boundary == "no-move-release")
            {
                f.Window.MouseUp(new Point(220, 160), MouseButton.Left);
                f.DeliverCompositionMessages();
                // Deliver an empty selection directly: the separate inertia
                // release bridge can still be valid at the stopped camera.
                var last = f.Control.CompositionPacketForTesting?.Stamp ?? marker.Stamp;
                Assert.True(display.Apply(new PresentationMessage(new(last.Epoch + 1, last.Revision + 1), null)));
                using var empty = new InjectedSkiaFeature(320, 320, 1);
                Assert.False(display.RenderWithFeature(empty));
                Assert.Null(display.PressHold);
                return;
            }
            var releaseSelected = boundary == "release-selection";
            var release = f.Control.CompositionPacketForTesting;
            if (releaseSelected)
            {
                Assert.NotNull(release);
                Assert.NotSame(inertia, release);
                Assert.NotNull(release.DrawEligibility);
                // Keep the real release packet eligible in this controlled
                // compositor ordering. Otherwise the UI gate alone masks the
                // priority bug, regardless of which packet Render prefers.
                var selectedRelease = release with { DrawEligibility = new() };
                using var images = selectedRelease.Images.TryAcquire();
                Assert.NotNull(images);
                Assert.True(selectedRelease.CoversMap(images.Value));
                Assert.True(display.Apply(new PresentationMessage(selectedRelease.Stamp, selectedRelease)));
                f.DeliverCompositionMessages();
            }
            PresentationMessage? moveSelection = null;
            var send = f.Control.PresentationMessageSinkForTesting!;
            f.Control.PresentationMessageSinkForTesting = message =>
            {
                moveSelection = message;
                send(message);
            };
            try { f.Window.MouseMove(new Point(260, 160)); }
            finally { f.Control.PresentationMessageSinkForTesting = send; }
            if (boundary == "aligned-preview")
            {
                var newer = Assert.IsType<PresentationMessage>(moveSelection);
                var center = new ScreenProjector(marker.Viewport).Unproject(new ScreenPoint(120, 160));
                var moved = Assert.IsType<PresentationPacket>(marker.MoveInertiaImage(center));
                raster.Canvas.Clear(SKColors.Green);
                using var aligned = PanPreviewImage.CreateForTesting(raster.Snapshot(), marker.Viewport);
                var packet = moved with { Stamp = newer.Stamp, Images = new(PresentationImages.TryCreate(aligned)!),
                    DrawEligibility = null, RecordInertiaDrawn = null };
                Assert.True(display.Apply(new PresentationMessage(packet.Stamp, packet)));
                using var frame = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(display.RenderWithFeature(frame));
                using var pixels = frame.Snapshot();
                Assert.Equal(SKColors.Green, pixels.GetPixel(200, 160));
                Assert.NotNull(display.PressHold);
                return;
            }
            if (boundary == "reframed-then-empty")
            {
                // Force the logged ordering: a reframe of the old raster is
                // selected with a new stamp, before the empty selection.
                var newer = Assert.IsType<PresentationMessage>(moveSelection);
                var reframe = marker with { Stamp = newer.Stamp, Images = new(PresentationImages.TryCreate(preview)!),
                    DrawEligibility = null, RecordInertiaDrawn = null };
                Assert.True(display.Apply(new PresentationMessage(reframe.Stamp, reframe)));
                using var fallbackFrame = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(display.RenderWithFeature(fallbackFrame));
                using var fallbackPixels = fallbackFrame.Snapshot();
                Assert.Equal(SKColors.Blue, fallbackPixels.GetPixel(200, 160));
                Assert.NotEqual(SKColors.Blue, fallbackPixels.GetPixel(160, 160));
                Assert.NotNull(display.PressHold);
            }
            if (!releaseSelected)
            {
                f.Control.InvalidateCompositionSelection(PresentationInvalidation.Input);
                Assert.Null(f.Control.CompositionPacketForTesting);
                f.DeliverCompositionMessages();
            }
            // Otherwise, leave the already-delivered release selected and withhold
            // any newer input messages: that is a valid compositor interleaving.
            using (var feature = new InjectedSkiaFeature(320, 320, 1))
            {
                Assert.True(display.RenderWithFeature(feature));
                using var pixels = feature.Snapshot();
                Assert.True(pixels.GetPixel(200, 160) == SKColors.Blue,
                    $"Blue pixels at y=160: {string.Join(',', Enumerable.Range(0, 320).Where(x => pixels.GetPixel(x, 160) == SKColors.Blue))}");
                Assert.NotEqual(SKColors.Blue, pixels.GetPixel(160, 160));
            }

            switch (boundary)
            {
                case "release-selection": return;
                case "stop": await f.Model.StopAsync(); break;
                case "dispose": await f.Control.DisposeAsync(); break;
                case "external-camera":
                    // Let the drag apply first, so its result cannot retire
                    // the hold as superseded. Then change only the center.
                    await Eventually(() => f.Adapter.AcceptedRevision == f.Model.Snapshot.Revision);
                    Assert.NotNull(display.PressHold);
                    var externalRevision = f.Model.SetCamera(new(new LngLat(42, 17), f.Model.Snapshot.Camera.Zoom));
                    await Eventually(() => f.Adapter.AcceptedRevision == externalRevision);
                    f.Control.InvalidateCompositionSelection(PresentationInvalidation.Input);
                    f.DeliverCompositionMessages();
                    break;
                case "size":
                case "dpi":
                case "style":
                    var revision = boundary switch
                    {
                        "size" => f.Model.SetViewport(new(315, 320, 1)),
                        "dpi" => f.Model.SetViewport(new(320, 320, 1.5)),
                        _ => f.Model.SetContent(CreatePixelContent("changed", "#00ff00", "new").Content),
                    };
                    await Eventually(() => f.Adapter.AcceptedRevision == revision);
                    break;
                default:
                    f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                    f.Window.MouseUp(new Point(260, 160), MouseButton.Left);
                    await Eventually(() =>
                    {
                        f.RenderWithoutDrawing();
                        return f.Control.CompositionPacketForTesting is { CompleteFrameInput: not null };
                    });
                    Assert.NotNull(display.PressHold); // Queuing/selecting the successor is not a draw.
                    Assert.True(f.DrawAndDispatchPosts());
                    f.Control.InvalidateCompositionSelection(PresentationInvalidation.Input);
                    f.DeliverCompositionMessages();
                    break;
            }
            Assert.Null(display.PressHold);
            using var fresh = new InjectedSkiaFeature(320, 320, 1);
            Assert.False(display.RenderWithFeature(fresh));
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InertiaBackgroundRendersThroughCompatibleEndUntilCompleteFrame(bool press) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            var seq = f.Adapter.InputSequenceForTesting + 1;
            var accepted = f.Control.AdapterAcceptedSnapshotForTesting;
            f.ReleaseFast(43);
            var workerPost = f.Control.PanCenterPostForTesting;
            f.Control.PanCenterPostForTesting = _ => { }; // No newly ready map while moving off the old one.
            f.Clock.Step(1000);
            var background = f.RenderWithoutDrawing();
            Assert.True(ImagesIsBackground(background));
            using (var pixels = DrawPacket(background))
                Assert.Equal(SKColors.Lime, pixels.GetPixel(160, 160));
            Assert.True(f.DrawWithoutPosts());
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            if (press) f.Window.MouseDown(new Point(190, 160), MouseButton.Left);
            else f.Clock.Step(3000);
            await Eventually(() => f.Adapter.SnapshotForTesting?.InputOriginSequence == seq);
            var hold = f.RenderWithoutDrawing();
            Assert.True(ImagesIsBackground(hold));
            if (press) Assert.Equal(background.Position, hold.Position);
            else Assert.Equal(WebMercator.Project(f.Model.Snapshot.Camera.Center), hold.Position.Center);
            using (var pixels = DrawPacket(hold))
                Assert.Equal(SKColors.Lime, pixels.GetPixel(160, 160));
            Assert.Same(accepted, f.Control.AdapterAcceptedSnapshotForTesting);
            if (press) f.Window.MouseUp(new Point(190, 160), MouseButton.Left);
            f.Control.PanCenterPostForTesting = workerPost;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => true;
            PresentationPacket? final = null;
            await Eventually(() =>
            {
                final = f.RenderWithoutDrawing(deliver: false);
                return final?.Overlay?.InputOriginSequence == seq
                    && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
            });
            Assert.NotSame(hold, final);
            Assert.True(hold.DrawEligibility!.IsEligible);
            using (var fresh = new InjectedSkiaFeature(320, 320, 1))
            {
                Assert.True(f.DrawWithoutPosts(fresh)); // The real handler still has the held packet.
                using var pixels = fresh.Snapshot();
                Assert.Equal(SKColors.Lime, pixels.GetPixel(160, 160));
            }
            f.DeliverCompositionMessages();
            Assert.True(hold.DrawEligibility.IsEligible); // Selection alone does not end the hold.
            Assert.True(f.DrawAndDispatchPosts());
            Assert.False(hold.DrawEligibility!.IsEligible);
        });

    [Fact]
    public void InertiaRasterBackgroundPaintsOnlyOutsideImage()
    {
        using var raster = SKSurface.Create(new SKImageInfo(20, 20));
        raster.Canvas.Clear(new SKColor(255, 0, 0, 128));
        var src = new ViewportSnapshot(new CameraState(default, 2, 0, Insets.Zero), new ViewportMetrics(new(20, 20), 1));
        var target = src.WithMetrics(new ViewportMetrics(new(40, 20), 1));
        using var preview = PanPreviewImage.CreateForTesting(raster.Snapshot(), src);
        var images = PresentationImages.TryCreate(preview)!;
        var packet = new PresentationPacket(default, new(images), new(0, 0, 20, 20), new(10, 0, 20, 20),
            target, null, null!, new(default, 2, new(40, 20), 1))
        { InertiaBackground = (canvas, _) => canvas.DrawColor(SKColors.Lime) };
        try
        {
            using var surface = SKSurface.Create(new SKImageInfo(40, 20));
            surface.Canvas.Clear(SKColors.Transparent);
            using var lease = packet.Images.TryAcquire()!;
            PresentationRenderer.Render(packet, lease, surface.Canvas);
            using var rendered = surface.Snapshot();
            using var pixels = SKBitmap.FromImage(rendered);
            Assert.Equal(SKColors.Lime, pixels.GetPixel(5, 10));
            Assert.Equal(new SKColor(255, 0, 0, 128), pixels.GetPixel(20, 10));
            Assert.Equal(SKColors.Lime, pixels.GetPixel(35, 10));
        }
        finally { packet.Images.Close(); }
    }

    private static SKBitmap DrawPacket(PresentationPacket packet)
    {
        var handler = new PresentationHandler(_ => { }) { PostForTesting = callback => callback() };
        Assert.True(handler.Apply(new PresentationMessage(packet.Stamp, packet)));
        using var feature = new InjectedSkiaFeature(320, 320, 1);
        Assert.True(handler.RenderWithFeature(feature));
        return feature.Snapshot();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaDirectInterruptionBeforeFirstDrawCommitsDragEnd() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(direct: true,
                content: CreatePixelContent("inertia", "#ff0000", "inertia credit", tile: PixelLineTileAtY(4)).Content);
            var start = f.Model.Snapshot.Camera;
            var sequence = f.Adapter.InputSequenceForTesting;
            f.MoveTwice();
            Assert.True(f.Control.PanPreviewActiveForTesting);
            using (var frame = f.Window.CaptureRenderedFrame())
            using (var bitmap = Decode(frame)) Assert.Contains(SKColors.Red, bitmap.Pixels);
            var dragEnd = MapInputInteraction.DragCenter(MapInputInteraction.SnapshotViewport(f.Model.Snapshot),
                default, new ScreenPoint(52, 0), subtractBeforeAdding: false);
            Assert.NotEqual(start.Center, dragEnd);
            // A headless input can pump Render. Do not let it draw the first inertia image.
            f.Control.PanPreviewCustomSinkForTesting = operation => operation.Dispose();
            f.Window.MouseUp(new Point(212, 160), MouseButton.Left);
            Assert.True(f.Control.IsPanningForTesting);
            Assert.Equal(1, f.Clock.Count); // Nothing in the inertia run has had a frame callback.
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            f.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            Assert.Equal(sequence + 1, f.Model.Snapshot.InputOriginSequence);
            Assert.Equal(dragEnd.Longitude, f.Model.Snapshot.Camera.Center.Longitude, 8);
            Assert.Equal(dragEnd.Latitude, f.Model.Snapshot.Camera.Center.Latitude, 8);
            f.Window.MouseUp(new Point(160, 160), MouseButton.Left);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("press")]
    [InlineData("stop")]
    [InlineData("viewport")]
    [InlineData("dpi")]
    [InlineData("overlay")]
    [InlineData("content")]
    public Task InertiaQueuedCompositionPreviewCannotDrawAfterInvalidation(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            if (boundary == "overlay")
            {
                f.Model.AddOverlay(ContinuationMarker(-18));
                await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1);
            }
            f.ReleaseFast(boundary == "overlay" ? 8 : 26);
            f.Clock.Step(boundary == "overlay" ? 40 : 100);
            f.Render();
            var packet = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            Assert.NotNull(packet.DrawEligibility);
            // Use the real handler with the queued packet; withhold newer messages.
            var drawn = new List<PresentationDrawn>();
            var display = new PresentationHandler(drawn.Add) { PostForTesting = action => action() };
            Assert.True(display.Apply(new PresentationMessage(packet.Stamp, packet)));
            using (var feature = new InjectedSkiaFeature(320, 320, 1)) Assert.True(display.RenderWithFeature(feature));
            drawn.Clear();
            switch (boundary)
            {
                case "press": f.Window.MouseDown(new Point(160, 160), MouseButton.Left); break;
                case "stop": await f.Model.StopAsync(); break;
                default:
                    var rev = boundary switch
                    {
                        "viewport" => f.Model.SetViewport(new(315, 320, 1)),
                        "dpi" => f.Model.SetViewport(new(320, 320, 1.5)),
                        "overlay" => f.Model.UpdateOverlay(ContinuationMarker(0)),
                        _ => f.Model.SetContent(CreatePixelContent("changed", "#00ff00", "new").Content),
                    };
                    await Eventually(() => f.Adapter.AcceptedRevision == rev);
                    break;
            }
            if (boundary == "overlay")
            {
                Assert.True(packet.DrawEligibility!.IsEligible);
                using var before = DrawComposition(f);
                var old = BluePixels(before);
                Assert.True(old.Count > 0);
                f.RenderWithoutDrawing();
                var next = f.Control.CompositionPacketForTesting!;
                Assert.Same(packet.Images, next.Images);
                using var after = DrawComposition(f);
                var marker = BluePixels(after);
                var position = new ScreenProjector(next.Viewport).Project(
                    new RenderInputPoint.World(WebMercator.Project(default)));
                Assert.InRange(marker.Count, old.Count * 0.98, old.Count * 1.02);
                Assert.NotEqual(SKColors.Blue, after.GetPixel((int)Math.Round(old.X), (int)Math.Round(old.Y)));
                Assert.InRange(marker.X + 0.5, position.X - 1, position.X + 1);
                Assert.InRange(marker.Y + 0.5, position.Y - 1, position.Y + 1);
                return;
            }
            Assert.False(packet.DrawEligibility!.IsEligible);
            using var fresh = new InjectedSkiaFeature(320, 320, 1);
            Assert.False(display.RenderWithFeature(fresh));
            Assert.Empty(drawn);
            if (boundary == "press") f.Window.MouseUp(new Point(160, 160), MouseButton.Left);
        });

    private sealed class InertiaClock : TimeProvider, IAnimationFrameScheduler
    {
        private long _now;
        private readonly Queue<Action<TimeSpan>> _pending = new();
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void RequestFrame(Action<TimeSpan> callback) => _pending.Enqueue(callback);
        internal int Count => _pending.Count;
        internal Action<TimeSpan> Take() => _pending.Dequeue();
        internal void Advance(int ms) => _now += TimeSpan.FromMilliseconds(ms).Ticks;
        internal void Step(int ms) { Advance(ms); Take()(TimeSpan.Zero); }
    }

    private sealed class InertiaFixture : IAsyncDisposable
    {
        internal InertiaClock Clock { get; } = new();
        internal MapControl Control { get; }
        internal Window Window { get; }
        internal AvaloniaMapPresentationAdapter Adapter { get; }
        internal MapModel Model { get; }
        private readonly CompositionCapture _capture;
        private readonly InjectedSkiaFeature _feature = new(320, 320, 1);
        internal IPointer? ActivePointer => (IPointer?)typeof(MapControl).GetField("_activePointer",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Control);

        private InertiaFixture(bool direct, double zoom)
        {
            Control = new(Clock, Clock);
            Control.DirectAdapterFramesForTesting = direct;
            Window = new Window { Width = 320, Height = 320, Content = Control };
            Window.Show();
            Adapter = Control.CreatePresentationAdapterForTesting();
            Model = new MapModel(Adapter, new MapCamera(default, zoom), new MapViewport(320, 320, 1));
            _capture = new CompositionCapture(Control);
        }

        internal static async Task<InertiaFixture> Create(bool direct = false, string? background = null, double zoom = 2,
            MapContent? content = null)
        {
            var f = new InertiaFixture(direct, zoom);
            try
            {
                f.Model.SetContent(content ?? CreatePixelContent("inertia", "#ff0000", "inertia credit", background: background).Content);
                await f.Model.StartAsync();
                if (direct)
                    await Eventually(() =>
                    {
                        using var frame = f.Window.CaptureRenderedFrame();
                        return f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
                    });
                else await Eventually(() => f.Render() && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }

        internal bool Render() { _capture.Submit(); return _capture.Draw(_feature); }
        internal PresentationPacket RenderWithoutDrawing(bool deliver = true) => _capture.Submit(deliver);
        internal void DeliverCompositionMessages() => _capture.DeliverMessages();
        internal bool DrawAndDispatchPosts() => _capture.Draw(_feature);
        internal bool DrawWithoutPosts(InjectedSkiaFeature? feature = null) =>
            Control.CompositionHandlerForTesting!.RenderWithFeature(feature ?? _feature);

        internal void ClearPreview() => typeof(MapControl).GetMethod("ClearPanPreview",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Control, [true, false]);

        internal void MoveTwice(double delta = 26)
        {
            Window.MouseDown(new Point(160, 160), MouseButton.Left);
            Clock.Advance(10);
            Window.MouseMove(new Point(160 + delta, 160));
            Clock.Advance(10);
            Window.MouseMove(new Point(160 + 2 * delta, 160));
        }

        internal LngLat ReleaseFast(double delta = 26)
        {
            MoveTwice(delta);
            return ReleaseAfterMoves(delta);
        }

        internal LngLat ReleaseAfterMoves(double delta)
        {
            var origin = Control.PanPreviewVisualCenterForTesting!.Value;
            Window.MouseUp(new Point(160 + 2 * delta, 160), MouseButton.Left);
            Assert.True(Control.IsPanningForTesting);
            Assert.Equal(1, Clock.Count);
            return origin;
        }

        public async ValueTask DisposeAsync()
        {
            _capture.Dispose();
            _feature.Dispose();
            Window.Close();
            await Model.DisposeAsync();
            await Control.DisposeAsync();
        }
    }
}
