using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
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
            var movement = MapPanInertia.TryCreate(new(52, 0), 0.02)!.Value;
            var basis = new ViewportSnapshot(new CameraState(WebMercator.Project(start), 2, 0, Insets.Zero),
                MapInputInteraction.SnapshotViewport(before).Metrics);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => { syncCalls++; return true; };
            Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
            Assert.True(f.Control.IsPanningForTesting);
            Assert.Null(f.ActivePointer);
            f.Clock.Step(140);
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
            f.Clock.Step(300);
            await Eventually(() =>
            {
                f.Render();
                return f.Control.PanPreviewViewportForTesting is { } p
                    && p.Camera.CenterWorld != sourceCenter
                    && p.Metrics.LogicalSize == logical;
            });
            Assert.Equal(max, f.Adapter.SessionViewportForTesting.Metrics.LogicalSize.Width);
            var predicted = MapInputInteraction.DragCenter(basis, default, movement.At(TimeSpan.FromMilliseconds(640)), false);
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

    [Fact]
    public Task InertiaRequestsAnotherBufferWhenItMovesBeyondTheNewBasis() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var generation = f.Adapter.SessionForTesting.Generation;
            f.ReleaseFast(43);
            f.Clock.Step(200);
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
                f.Clock.Step(1000);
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
                var motion = MapPanInertia.TryCreate(new(86, 0), 0.02)!.Value;
                var basis = new ViewportSnapshot(new CameraState(WebMercator.Project(start), 2, 0, Insets.Zero),
                    MapInputInteraction.SnapshotViewport(f.Model.Snapshot).Metrics);
                var predicted = MapInputInteraction.DragCenter(basis, default, motion.At(TimeSpan.FromMilliseconds(1300)), false);
                Assert.InRange(Math.Abs(WebMercator.Project(predicted).X - f.Control.PanPreviewViewportForTesting!.Camera.CenterWorld.X), 0, 1e-6);
                Assert.Equal(2, Volatile.Read(ref captures));
                Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
                Assert.False(ImagesIsBackground(f.RenderWithoutDrawing()));
                Assert.True(f.DrawWithoutPosts());
            }
            finally { release.Set(); }
        });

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

    [Fact]
    public Task InertiaWithNoBufferNeededPreservesReadySingleThroughNoOp() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var before = f.Model.Snapshot;
            // Net displacement zero; the last two moves are still fast enough to start inertia.
            f.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            f.Clock.Advance(20);
            f.Window.MouseMove(new Point(108, 160));
            f.Clock.Advance(200);
            f.Window.MouseMove(new Point(134, 160));
            f.Clock.Advance(20);
            f.Window.MouseMove(new Point(160, 160));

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
                f.Window.MouseUp(new Point(160, 160), MouseButton.Left);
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
            Assert.Equal(lastDrawn.Position, reframe.Position);
            await Eventually(() => f.Adapter.SnapshotForTesting?.InputOriginSequence == sequence);
            Assert.Same(accepted, f.Control.AdapterAcceptedSnapshotForTesting);
            var drawings = new List<PresentationDrawn>();
            var handler = new PresentationHandler(drawings.Add) { PostForTesting = callback => callback() };
            Assert.True(handler.Apply(new PresentationMessage(reframe.Stamp, reframe)));
            using var fresh = new InjectedSkiaFeature(320, 320, 1);
            Assert.True(handler.RenderWithFeature(fresh));
            Assert.Same(reframe, Assert.Single(drawings).Packet);
        });

    private static LngLat WorldCenter(PresentationPacket packet) => WebMercator.Unproject(packet.Position.Center);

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
            Assert.Equal(background.Position, hold.Position);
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

    [Fact]
    public Task InertiaDirectInterruptionBeforeFirstDrawCommitsDragEnd() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(direct: true);
            var start = f.Model.Snapshot.Camera;
            var sequence = f.Adapter.InputSequenceForTesting;
            f.MoveTwice();
            Assert.True(f.Control.PanPreviewActiveForTesting);
            using (var frame = f.Window.CaptureRenderedFrame())
            using (var bitmap = Decode(frame)) Assert.Contains(bitmap.Pixels, IsRed);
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
            f.ReleaseFast();
            f.Clock.Step(100);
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
                        "overlay" => f.Model.AddOverlay(new MapMarker("changed", new LngLat(0, 0), new(0, 0, 0, 255))),
                        _ => f.Model.SetContent(CreatePixelContent("changed", "#00ff00", "new").Content),
                    };
                    await Eventually(() => f.Adapter.AcceptedRevision == rev);
                    break;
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
            Control = new(Clock, coordinatorOptions: null, Clock);
            Control.DirectAdapterFramesForTesting = direct;
            Window = new Window { Width = 320, Height = 320, Content = Control };
            Window.Show();
            Adapter = Control.CreatePresentationAdapterForTesting();
            Model = new MapModel(Adapter, new MapCamera(default, zoom), new MapViewport(320, 320, 1));
            _capture = new CompositionCapture(Control);
        }

        internal static async Task<InertiaFixture> Create(bool direct = false, string? background = null, double zoom = 2)
        {
            var f = new InertiaFixture(direct, zoom);
            try
            {
                f.Model.SetContent(CreatePixelContent("inertia", "#ff0000", "inertia credit", background: background).Content);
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
            Clock.Advance(20);
            Window.MouseMove(new Point(160 + delta, 160));
            Clock.Advance(20);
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
