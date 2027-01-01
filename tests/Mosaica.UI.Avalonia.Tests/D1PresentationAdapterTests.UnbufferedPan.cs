using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task UnbufferedPan_OrdinaryReleaseDrawsIncompleteTiles() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var setup = CreatePixelContent("release-progress", "#ff0000", "test", PixelLineTileAtY(460));
            var style = setup.Content;
            var content = MapContent.FromStyle(style.Sources, style.Style, style.RuntimeBinding, style.Assets,
                null, hasNetworkTileSource: true);
            await using var f = await InertiaFixture.Create(content: content, zoom: 3);
            var tile = new TileGeometryContext(new TilePlacement(new TileId(3, 2, 5), 0), 512);
            var camera = new MapCamera(WebMercator.Unproject(TileGrid.TileLocalToWorld(new TileLocalPoint(0, 256), tile)), 3);
            f.Model.SetCamera(camera);
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Camera == camera);
            Assert.Equal(new SizeD(320, 320), f.Adapter.SessionViewportForTesting.Metrics.LogicalSize);
            var source = setup.Sources[0];
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Control.BeforePanBufferCaptureForTesting = _ =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };
            try
            {
                f.Window.MouseDown(new Point(160, 120), MouseButton.Left);
                f.Window.MouseMove(new Point(160, 140));
                await Eventually(() => { f.Render(); return entered.Task.IsCompleted; });
                source.HoldOneTile();
                f.Window.MouseMove(new Point(160, 300));
                f.Clock.Advance(200);
                f.Window.MouseUp(new Point(160, 300), MouseButton.Left);
                Assert.False(f.Control.IsPanningForTesting);
                Assert.NotEqual(camera, f.Model.Snapshot.Camera);
                release.Set();
                await Eventually(() =>
                {
                    f.Render();
                    return source.GatedFetches > 0;
                });
                await Eventually(() =>
                {
                    f.Render();
                    return f.Control.PanPreviewCompositedIncompleteForTesting > 0;
                });
                Assert.Equal(camera, f.Control.AdapterAcceptedSnapshotForTesting!.Camera);
                f.RenderWithoutDrawing();
                using var pixels = DrawComposition(f);
                Assert.True(IsRed(pixels.GetPixel(80, 32)) || IsRed(pixels.GetPixel(240, 32)));
            }
            finally
            {
                release.Set();
                source.ReleaseHeldTile();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UnbufferedPan_AlignedPreviewBecomesFormalFrame(bool cancelInertia) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: CreateBackgroundFillContent("#ff0000"));
            var camera = f.Model.Snapshot.Camera;
            var middle = new Point(160, 160);
            f.Window.MouseDown(middle, MouseButton.Left);
            f.Clock.Advance(10);
            f.Window.MouseMove(new Point(220, 160));
            await WaitForPreviewAt(f, f.Control.PanPreviewVisualCenterForTesting!.Value);
            f.Clock.Advance(10);
            f.Window.MouseMove(new Point(190, 160));
            f.Clock.Advance(10);
            f.Window.MouseMove(middle);
            await WaitForPreviewAt(f, camera.Center);
            var submission = f.Adapter.SessionForTesting.SubmissionRevision;
            f.Control.PanCenterPostForTesting = _ => { };
            f.Clock.Advance(cancelInertia ? 1 : 200);
            f.Window.MouseUp(middle, MouseButton.Left);
            if (cancelInertia)
            {
                Assert.True(f.Adapter.IsCurrentPanBufferCenter(camera.Center));
                Assert.Equal(submission, f.Adapter.SessionForTesting.SubmissionRevision);
                Assert.True(f.Control.EndPanInertia(commit: false));
            }
            Assert.False(f.Control.IsPanningForTesting);
            Assert.Equal(camera, f.Model.Snapshot.Camera);
            await Eventually(() => f.Render() && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                && f.Adapter.IsFrameCurrent(identity));
            Assert.Equal(submission, f.Adapter.SessionForTesting.SubmissionRevision);
            f.RenderWithoutDrawing();
            using var pixels = DrawComposition(f);
            Assert.Equal(SKColors.Red, pixels.GetPixel(8, 160));
            Assert.Equal(SKColors.Red, pixels.GetPixel(311, 160));
        });

    private static Task WaitForPreviewAt(InertiaFixture f, LngLat center) =>
        Eventually(() =>
        {
            f.Render();
            return f.Control.PanPreviewViewportForTesting?.Camera.CenterWorld == WebMercator.Project(center)
                && f.Adapter.PanBufferGenerationForTesting is null
                && f.Control.PanBufferGenerationTaskForTesting is null;
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UnbufferedPan_RestoreFailureLetsNextDragDraw(bool inertia) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: CreateBackgroundFillContent("#ff0000"));
            var session = f.Adapter.SessionForTesting;
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Control.BeforePanBufferCaptureForTesting = _ =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };
            try
            {
                var middle = new Point(160, 160);
                f.Window.MouseDown(middle, MouseButton.Left);
                f.Clock.Advance(10);
                f.Window.MouseMove(new Point(190, 160));
                f.Clock.Advance(10);
                f.Window.MouseMove(new Point(220, 160));
                await Eventually(() => { f.Render(); return entered.Task.IsCompleted; });
                f.Clock.Advance(10);
                f.Window.MouseMove(middle);
                f.Clock.Advance(inertia ? 1 : 200);
                var failure = new InvalidOperationException("pan viewport restoration");
                var attempts = 0;
                session.SubmissionFailureForTesting = () => { attempts++; return failure; };
                f.Window.MouseUp(middle, MouseButton.Left);
                if (inertia) Assert.True(f.Control.EndPanInertia(commit: true));
                await Eventually(() => ReferenceEquals(failure, f.Adapter.FaultForTesting));
                Assert.False(f.Control.IsPanningForTesting);
                Assert.False(f.Control.PanPreviewActiveForTesting);
                Assert.Equal(1, attempts);
                session.SubmissionFailureForTesting = null;
                release.Set();
                await Eventually(() => { f.Render(); return f.Control.PanBufferGenerationTaskForTesting is null; });

                var original = f.Model.Snapshot.Camera;
                f.Window.MouseDown(middle, MouseButton.Left);
                f.Window.MouseMove(new Point(210, 160));
                f.Clock.Advance(200);
                f.Window.MouseUp(new Point(210, 160), MouseButton.Left);
                Assert.NotEqual(original, f.Model.Snapshot.Camera);
                await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Camera == f.Model.Snapshot.Camera
                    && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true } identity && f.Adapter.IsFrameCurrent(identity));
                f.RenderWithoutDrawing();
                using var pixels = DrawComposition(f);
                Assert.Equal(SKColors.Red, pixels.GetPixel(160, 160));
            }
            finally
            {
                session.SubmissionFailureForTesting = null;
                release.Set();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, "release")]
    [InlineData(true, "release")]
    [InlineData(false, "capture-lost")]
    [InlineData(false, "inertia")]
    [InlineData(false, "inertia-cancel")]
    public Task UnbufferedPan_RoundTripReleaseRestoresCompleteFrame(bool finishRaster, string end) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: CreateBackgroundFillContent("#ff0000"));
            using var release = new ManualResetEventSlim(finishRaster);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Control.BeforePanBufferCaptureForTesting = _ =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };
            try
            {
                var camera = f.Model.Snapshot.Camera;
                var inertia = end is "inertia" or "inertia-cancel";
                var middle = new Point(160, 160);
                f.Window.MouseDown(middle, MouseButton.Left);
                // This displacement round-trips exactly through Web Mercator at zoom 2.
                if (inertia)
                {
                    f.Clock.Advance(10);
                    f.Window.MouseMove(new Point(190, 160));
                    f.Clock.Advance(10);
                }
                f.Window.MouseMove(new Point(220, 160));
                Assert.False(f.Adapter.IsCurrentPanBufferCenter(camera.Center));
                var shiftedSubmission = f.Adapter.SessionForTesting.SubmissionRevision;
                await Eventually(() =>
                {
                    f.Render();
                    return entered.Task.IsCompleted && (!finishRaster
                        || f.Control.PanBufferGenerationTaskForTesting is null && f.Adapter.PanBufferGenerationForTesting is null);
                });

                f.Clock.Advance(inertia ? 10 : 200);
                f.Window.MouseMove(middle);
                if (end == "capture-lost") f.ActivePointer!.Capture(null);
                else
                {
                    f.Clock.Advance(inertia ? 1 : 200);
                    f.Window.MouseUp(middle, MouseButton.Left);
                    if (inertia) Assert.True(f.Control.EndPanInertia(commit: end == "inertia"));
                }
                Assert.False(f.Control.IsPanningForTesting);
                Assert.Equal(camera, f.Model.Snapshot.Camera);
                f.RenderWithoutDrawing();
                using (var held = DrawComposition(f))
                    Assert.Equal(SKColors.Red, held.GetPixel(160, 160));
                release.Set();

                await Eventually(() =>
                {
                    f.Render();
                    return f.Adapter.IsCurrentPanBufferCenter(camera.Center)
                        && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                        && f.Adapter.IsFrameCurrent(identity);
                });
                var final = f.RenderWithoutDrawing();
                Assert.Equal(shiftedSubmission + 1, f.Adapter.SessionForTesting.SubmissionRevision);
                Assert.Equal(0, final.Destination.X);
                Assert.Equal(320, final.Destination.Width);
                using var pixels = DrawComposition(f);
                Assert.Equal(SKColors.Red, pixels.GetPixel(8, 160));
                Assert.Equal(SKColors.Red, pixels.GetPixel(311, 160));
            }
            finally { release.Set(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task UnbufferedPan_DragRequestsCurrentCenterAndReplaysOnlyLatestAfterRaster() =>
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
                var session = f.Adapter.SessionForTesting;
                Assert.Equal(320, f.Adapter.SessionViewportForTesting.Metrics.LogicalSize.Width);
                Assert.Equal(320, f.Adapter.SessionViewportForTesting.Metrics.LogicalSize.Height);
                var submission = session.SubmissionRevision;
                f.Window.MouseDown(new Point(160, 160), MouseButton.Left);
                f.Window.MouseMove(new Point(186, 160));
                var first = f.Control.PanPreviewVisualCenterForTesting!.Value;
                await Eventually(() => { f.Render(); return entered.Task.IsCompleted; });
                Assert.NotNull(f.ActivePointer);
                Assert.True(f.Adapter.IsCurrentPanBufferCenter(first));
                Assert.Equal(submission + 1, session.SubmissionRevision);

                f.Window.MouseMove(new Point(212, 160));
                f.Window.MouseMove(new Point(238, 160));
                var latest = f.Control.PanPreviewVisualCenterForTesting!.Value;
                Assert.NotEqual(first, latest);
                Assert.True(f.Adapter.IsCurrentPanBufferCenter(first));
                Assert.Equal(submission + 1, session.SubmissionRevision);

                release.Set();
                await Eventually(() =>
                {
                    f.Render();
                    return f.Adapter.IsCurrentPanBufferCenter(latest);
                });
                Assert.NotNull(f.ActivePointer);
                Assert.Equal(submission + 2, session.SubmissionRevision);
            }
            finally { release.Set(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task UnbufferedPan_InertiaRequestsAnotherFrameWhilePreviewStillOverlaps() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: CreateBackgroundFillContent("#ff0000"));
            var session = f.Adapter.SessionForTesting;
            Assert.Equal(320, f.Adapter.SessionViewportForTesting.Metrics.LogicalSize.Width);
            Assert.Equal(320, f.Adapter.SessionViewportForTesting.Metrics.LogicalSize.Height);
            f.MoveTwice();
            var dragCenter = f.Control.PanPreviewVisualCenterForTesting!.Value;
            await Eventually(() =>
            {
                f.Render();
                return f.Adapter.IsCurrentPanBufferCenter(dragCenter)
                    && f.Adapter.PanBufferGenerationForTesting is null
                    && f.Control.PanBufferGenerationTaskForTesting is null;
            });
            var submission = session.SubmissionRevision;
            var input = f.Adapter.InputSequenceForTesting;
            f.ReleaseAfterMoves(26);
            Assert.Null(f.ActivePointer);
            f.Clock.Step(40);
            Assert.True(f.Control.PanPreviewIntersectsForTesting);
            await Eventually(() => { f.Render(); return session.SubmissionRevision > submission; });
            Assert.Equal(submission + 1, session.SubmissionRevision);
            Assert.False(f.Adapter.IsCurrentPanBufferCenter(dragCenter));
            Assert.True(f.Control.IsPanningForTesting);
            Assert.Equal(input, f.Adapter.InputSequenceForTesting);
        });
}
