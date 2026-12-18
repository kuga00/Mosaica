using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("single")]
    [InlineData("overtake")]
    [InlineData("overtake-after-preview")]
    public Task DragHold_DisplayedMapReachesHeldPositionAfterSubmittedTilesAndWorkersFinish(string path) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var setup = CreatePixelContent("hold-stall", "#ff0000", "credit", PixelLineTileAtY(0));
            var source = setup.Sources[0];
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 4),
                new MapViewport(320, 320, 1));
            var overtakeBuffer = path != "single";
            var showIncompletePreview = path == "overtake-after-preview";
            var releasePoint = new Point(showIncompletePreview ? 1980 : 1480, 160);
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true }
                        && control.AdapterFrameLifetimeForTesting?.HasReadyImages == true;
                });
                using var capture = new CompositionCapture(control);
                var initialPacket = capture.Submit();
                using var initialFeature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(capture.Draw(initialFeature));

                var session = adapter.SessionForTesting;
                var readyWorker = new TaskCompletionSource<(WorldXY Center, bool Complete)>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var rasterCandidates = new ConcurrentQueue<(WorldXY Center, bool Complete)>();
                control.BeforePanBufferCaptureForTesting = owner =>
                {
                    var raster = (owner.Frame.Viewport.Camera.CenterWorld, owner.Frame.IsComplete);
                    rasterCandidates.Enqueue(raster);
                    readyWorker.TrySetResult(raster);
                };
                control.PanDrainPostForTesting = action => Dispatcher.UIThread.Post(() =>
                {
                    action(); // same dispatch as the product, with no gate
                    drained.TrySetResult();
                });
                long lastUiSequence = -1;
                adapter.FrameInvalidated += (_, e) => lastUiSequence = (long)e.Sequence;
                var inputSequence = adapter.InputSequenceForTesting;
                source.HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                if (overtakeBuffer)
                {
                    if (showIncompletePreview) window.MouseMove(new Point(1060, 160));
                    else MoveBeforeNextRender(control, window, new Point(560, 160));
                    if (showIncompletePreview)
                    {
                        // Fixed order, not a worker race: allow the natural
                        // incomplete candidate to be selected while only new
                        // source reads are gated. No worker or dispatch is gated.
                        await Eventually(() =>
                        {
                            capture.Submit();
                            return control.PanPreviewCandidateIdentityForTesting is { IsComplete: false }
                                && AcquisitionTask(control) is null
                                && control.CompositionPacketForTesting is not null;
                        });
                        using var intermediate = new InjectedSkiaFeature(320, 320, 1);
                        Assert.True(capture.Draw(intermediate));
                        using var pixels = intermediate.Snapshot();
                        Assert.True(ContainsColor(pixels, IsRed));
                    }
                }
                MoveBeforeNextRender(control, window, releasePoint);

                var requestedCenter = adapter.SessionViewportForTesting.Camera.CenterWorld;
                var held = Assert.IsType<LngLat>(ControlField("_panInputCenter").GetValue(control));
                var heldCenter = WebMercator.Project(held);
                Assert.Equal(!overtakeBuffer, CentersMatch(requestedCenter, heldCenter));
                Assert.NotNull(adapter.PanBufferGenerationForTesting);
                if (overtakeBuffer) Assert.False(control.PanPreviewIntersectsForTesting);
                await Eventually(() => Volatile.Read(ref source.GatedFetches) > 0);
                var branch = Assert.Single(session.BranchesForTesting);
                var submission = branch.CurrentSubmission;
                var closingSequence = session.InvalidationSequence;
                var invalidates = control.InvalidateRequestCount;
                var renders = control.RenderPassCountForTesting;
                source.ReleaseHeldTile();

                // First observe invalidation without a forced Render or further pointer input.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var outcomes = await Task.WhenAll(submission.Targets.Select(placement => placement.Tile).Distinct()
                    .Select(tile => submission.Handle!.WaitForOutcomeAsync(tile, timeout.Token).AsTask()));
                Assert.NotEmpty(outcomes);
                Assert.All(outcomes, outcome => Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind));
                await Eventually(() => !session.IsInvalidationDispatcherRunningForTesting
                    && lastUiSequence > closingSequence && control.InvalidateRequestCount > invalidates);
                var naturalRenderDelta = control.RenderPassCountForTesting - renders;
                var invalidateDelta = control.InvalidateRequestCount - invalidates;

                // Explicit rendering below only exercises/observes rendering after the
                // independent invalidation check. Workers and their dispatch can finish freely.
                await Eventually(() => { capture.Submit(); return readyWorker.Task.IsCompleted && drained.Task.IsCompleted; });
                var result = await readyWorker.Task;
                Assert.True(result.Complete);
                Assert.True(CentersMatch(requestedCenter, result.Center));
                // The earlier task can have requested another frame already.
                // Observe the winning full preview as well as the submission;
                // neither an accepted model snapshot nor an old bitmap suffices.
                await Eventually(() =>
                {
                    capture.Submit();
                    return CentersMatch(adapter.SessionViewportForTesting.Camera.CenterWorld, heldCenter)
                        && rasterCandidates.Any(raster => raster.Complete && CentersMatch(raster.Center, heldCenter))
                        && control.PanPreviewImageForTesting is { } latest
                        && CentersMatch(latest.Viewport.Camera.CenterWorld, heldCenter)
                        && adapter.PanBufferGenerationForTesting is null
                        && control.PanBufferGenerationTaskForTesting is null;
                });
                Assert.True(control.IsPanningForTesting);
                Assert.Equal(inputSequence, adapter.InputSequenceForTesting);
                var heldPacket = capture.Submit();
                Assert.True(heldPacket.Stamp.Revision > initialPacket.Stamp.Revision);
                using var holdFeature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(capture.Draw(holdFeature));
                using var heldPixels = holdFeature.Snapshot();
                Assert.True(ContainsColor(heldPixels, IsRed));
                Assert.True(CentersMatch(control.CompositionDrawnPositionForTesting!.Value.Center, heldCenter),
                    $"invalidates={invalidateDelta}, native renders before forced={naturalRenderDelta}");
                // No successor is generated from a consumed intent while the
                // pointer is stationary, including subsequent Render turns.
                var submissionAfter = adapter.SessionForTesting.SubmissionRevision;
                for (var i = 0; i < 3; i++) capture.Submit();
                Assert.Equal(submissionAfter, adapter.SessionForTesting.SubmissionRevision);
                Assert.Null(ControlField("_pendingPanCenter").GetValue(control));
                window.MouseUp(releasePoint, MouseButton.Left);
            }
            finally
            {
                source.ReleaseHeldTile();
                window.Close();
                await control.DisposeAsync();
            }

            static bool CentersMatch(WorldXY a, WorldXY b) => Math.Abs(a.X - b.X) < 1 && Math.Abs(a.Y - b.Y) < 1;
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("release")]
    [InlineData("stop")]
    [InlineData("detach")]
    [InlineData("resize")]
    [InlineData("dpi")]
    [InlineData("snapshot")]
    public Task DragPendingCenter_TerminalOrChangedContextDropsAnAlreadyPostedRequest(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new DragPendingFixture();
            await f.Start();
            using var capture = new CompositionCapture(f.Control);
            var callback = await f.WaitForReplayPost(capture);
            Assert.NotNull(PendingCenter(f.Control));
            switch (boundary)
            {
                case "release":
                    f.Release();
                    break;
                case "stop":
                    await f.Adapter.StopAsync(CancellationToken.None);
                    break;
                case "detach":
                    f.Adapter.SetAttached(false);
                    break;
                case "resize":
                    f.Window.Width = 312;
                    f.Control.Width = 312;
                    f.Window.UpdateLayout();
                    f.Control.UpdatePresentationViewportForTesting(new SizeD(312, 320), 1);
                    break;
                case "dpi":
                    f.Window.SetRenderScaling(1.5);
                    f.Control.UpdatePresentationViewportForTesting(new SizeD(320, 320), 1.5);
                    break;
                case "snapshot":
                    f.Model.SetCamera(new MapCamera(new LngLat(30, 0), 4));
                    await Eventually(() => ReferenceEquals(f.Model.Snapshot, f.Adapter.SnapshotForTesting));
                    break;
            }
            Assert.Null(PendingCenter(f.Control));
            var submission = f.Adapter.SessionForTesting.SubmissionRevision;
            callback();
            Assert.Equal(submission, f.Adapter.SessionForTesting.SubmissionRevision);
            Assert.Null(f.Adapter.PanBufferGenerationForTesting);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DragPendingCenter_OldPostedCallbackCannotConsumeANewerGesture() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new DragPendingFixture();
            await f.Start();
            using var capture = new CompositionCapture(f.Control);
            var oldCallback = await f.WaitForReplayPost(capture);
            var oldPending = Assert.IsType<object>(PendingCenter(f.Control), exactMatch: false);
            f.Release();
            await Eventually(() =>
            {
                capture.Submit();
                return ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot)
                    && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
            });

            await f.WaitForReplayPost(capture);
            var pending = Assert.IsType<object>(PendingCenter(f.Control), exactMatch: false);
            Assert.NotSame(oldPending, pending);
            var submission = f.Adapter.SessionForTesting.SubmissionRevision;
            oldCallback();
            Assert.Equal(submission, f.Adapter.SessionForTesting.SubmissionRevision);
            Assert.Same(pending, PendingCenter(f.Control));
            Assert.Same(pending, ControlField("_postedPanCenter").GetValue(f.Control));
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DragPendingCenter_WaitsForRasterCleanupThenUsesOnlyTheLatestCenterOnce() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new DragPendingFixture();
            using var unblock = new ManualResetEventSlim();
            try
            {
                await f.Start();
                using var capture = new CompositionCapture(f.Control);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var posted = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
                var posts = 0;
                f.Control.PanCenterPostForTesting = callback => { posts++; posted.TrySetResult(callback); };
                f.Control.BeforePanWorkerCleanupForTesting = () =>
                {
                    entered.TrySetResult();
                    if (!unblock.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("raster cleanup not released");
                };
                f.BeginOvertake(oneMoreMove: true);
                var expected = Assert.IsType<LngLat>(ControlField("_panInputCenter").GetValue(f.Control));
                var firstSubmission = f.Adapter.SessionForTesting.SubmissionRevision;
                f.Source.ReleaseHeldTile();
                await Eventually(() => { capture.Submit(); return entered.Task.IsCompleted; });
                Assert.Null(f.Adapter.PanBufferGenerationForTesting);
                Assert.False(f.Control.PanBufferGenerationTaskForTesting!.IsCompleted);
                capture.Submit();
                Assert.Equal(0, posts);
                Assert.Equal(firstSubmission, f.Adapter.SessionForTesting.SubmissionRevision);

                unblock.Set();
                await Eventually(() => { capture.Submit(); return posted.Task.IsCompleted; });
                var callback = await posted.Task;
                callback();
                Assert.Equal(firstSubmission + 1, f.Adapter.SessionForTesting.SubmissionRevision);
                Assert.True(f.Adapter.IsCurrentPanBufferCenter(expected));
                Assert.Null(PendingCenter(f.Control));
                callback();
                Assert.Equal(firstSubmission + 1, f.Adapter.SessionForTesting.SubmissionRevision);
                Assert.Equal(1, posts);
            }
            finally
            {
                unblock.Set();
                f.Control.BeforePanWorkerCleanupForTesting = null;
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DragPendingCenter_ReturnToSubmittedCenterCancelsTheOvertakenPosition() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new DragPendingFixture();
            await f.Start();
            f.BeginOvertake();
            var submission = f.Adapter.SessionForTesting.SubmissionRevision;
            MoveBeforeNextRender(f.Control, f.Window, new Point(560, 160));
            using var capture = new CompositionCapture(f.Control);
            var posts = 0;
            f.Control.PanCenterPostForTesting = _ => posts++;
            f.Source.ReleaseHeldTile();
            await Eventually(() =>
            {
                capture.Submit();
                return f.Adapter.PanBufferGenerationForTesting is null
                    && f.Control.PanBufferGenerationTaskForTesting is null;
            });
            Assert.Null(PendingCenter(f.Control));
            Assert.Equal(0, posts);
            Assert.Equal(submission, f.Adapter.SessionForTesting.SubmissionRevision);
        });

    private static object? PendingCenter(MapControl control) =>
        ControlField("_pendingPanCenter").GetValue(control);

    private static void MoveBeforeNextRender(MapControl control, Window window, Point point)
    {
        // The headless input helper pumps UI jobs. Defer Render admission
        // during this input delivery so the stimulus is independent of a
        // worker winning that pump. This gate is off throughout the hold.
        var field = ControlField("_adapterTransferInProgress");
        var prior = field.GetValue(control);
        field.SetValue(control, true);
        try { window.MouseMove(point); }
        finally { field.SetValue(control, prior); }
    }

    private sealed class DragPendingFixture : IAsyncDisposable
    {
        internal MapControl Control { get; } = new();
        internal Window Window { get; }
        internal MapModel Model { get; }
        internal AvaloniaMapPresentationAdapter Adapter { get; }
        internal Source Source { get; }
        private static readonly Point Last = new(1480, 160);

        internal DragPendingFixture()
        {
            Window = new Window { Width = 320, Height = 320, Content = Control };
            Window.Show();
            Adapter = Control.CreatePresentationAdapterForTesting();
            Model = new MapModel(Adapter, new MapCamera(new LngLat(0, 0), 4), new MapViewport(320, 320, 1));
            var setup = CreatePixelContent("pending-lifecycle", "#ff0000", "credit", PixelLineTileAtY(0));
            Source = setup.Sources[0];
            Model.SetContent(setup.Content);
        }

        internal async Task Start()
        {
            await Model.StartAsync();
            await Eventually(() =>
            {
                using var frame = Window.CaptureRenderedFrame();
                return Control.AdapterFrameIdentityForTesting is { IsComplete: true }
                    && Control.AdapterFrameLifetimeForTesting?.HasReadyImages == true;
            });
        }

        internal void BeginOvertake(bool oneMoreMove = false)
        {
            Source.HoldAllTiles();
            Window.MouseDown(new Point(160, 160), MouseButton.Left);
            MoveBeforeNextRender(Control, Window, new Point(560, 160));
            if (oneMoreMove) MoveBeforeNextRender(Control, Window, new Point(1420, 160));
            MoveBeforeNextRender(Control, Window, Last);
            Assert.NotNull(PendingCenter(Control));
        }

        internal async Task<Action> WaitForReplayPost(CompositionCapture capture)
        {
            var post = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
            Control.PanCenterPostForTesting = callback => post.TrySetResult(callback);
            BeginOvertake();
            Source.ReleaseHeldTile();
            await Eventually(() => { capture.Submit(); return post.Task.IsCompleted; });
            Assert.Null(Adapter.PanBufferGenerationForTesting);
            Assert.Null(Control.PanBufferGenerationTaskForTesting);
            Assert.Null(AcquisitionTask(Control));
            return await post.Task;
        }

        internal void Release() => Window.MouseUp(Last, MouseButton.Left);

        public async ValueTask DisposeAsync()
        {
            Source.ReleaseHeldTile();
            Control.PanCenterPostForTesting = null;
            Window.Close();
            await Model.DisposeAsync();
            await Control.DisposeAsync();
        }
    }
}
