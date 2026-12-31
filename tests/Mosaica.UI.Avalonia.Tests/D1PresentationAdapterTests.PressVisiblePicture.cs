using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true, 8)]
    [InlineData(false, 8)]
    [InlineData(false, -8)]
    public Task PressVisiblePictureMovesWhileWheelFrameIsPending(bool retainedPreview, double wheelDelta) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreatePressVisiblePictureFixture();
            using var original = DrawComposition(f);
            await ZoomWithFramePending(f, retainedPreview, wheelDelta);
            using var pointer = new Pointer(611, PointerType.Mouse, true);
            var start = new Point(150, 150);
            var end = start + new Vector(20, 14);
            S5Press(f.Control, pointer, start, 1);
            var handler = f.Control.CompositionHandlerForTesting!;
            using var before = DrawComposition(f);
            S5Move(f.Control, pointer, end);
            f.DeliverCompositionMessages();
            using var after = DrawComposition(f);
            Assert.InRange(RedRowCenterAtX(after, 150) - RedRowCenterAtX(before, 130), 13, 15);
            Assert.True(handler.PressHold?.HoldsVisiblePicture);
            Assert.Null(handler.HitEvidence);

            if (!retainedPreview)
            {
                // The marker is a separate overlay on this packet.
                var markerBefore = BluePixels(before);
                var markerAfter = BluePixels(after);
                Assert.True(markerBefore.Count > 0);
                Assert.Equal(BluePixels(original).Count, markerBefore.Count);
                Assert.Equal(markerBefore.Count, markerAfter.Count);
                Assert.Equal(markerBefore.X + 20, markerAfter.X, 1);
                Assert.Equal(markerBefore.Y + 14, markerAfter.Y, 1);
            }
            S5Release(f.Control, pointer, end);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PressVisiblePictureMovesDrawnStandInAfterSuccessiveWheels() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreatePressVisiblePictureFixture();
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = static () => false;
            var handler = f.Control.CompositionHandlerForTesting!;
            // Start a hold from a fully drawn raster, then supersede it with
            // two wheel inputs while frame acquisition is blocked.
            Assert.True(f.Adapter.RequestCamera(new MapCamera(f.Control.Center, f.Control.Zoom + 0.25)));
            f.DeliverCompositionMessages();
            Assert.True(f.DrawAndDispatchPosts());
            for (var i = 0; i < 2; i++)
            {
                var generation = handler.HoldTarget!.Generation;
                Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
                if (i == 0)
                    await Eventually(() => ReferenceEquals(f.Model.Snapshot, f.Adapter.SnapshotForTesting)
                        && f.Control.Zoom == f.Model.Snapshot.Camera.Zoom);
                f.DeliverCompositionMessages();
                Assert.True(handler.HoldTarget!.Generation > generation);
                Assert.True(f.DrawAndDispatchPosts());
            }
            Assert.Null(f.Control.CompositionPacketForTesting);
            Assert.NotNull(handler.StandInForTesting?.Overlay);
            using var displayed = DrawComposition(f);
            Assert.True(BluePixels(displayed).Count > 0);

            using var pointer = new Pointer(616, PointerType.Mouse, true);
            var start = new Point(150, 150);
            var end = start + new Vector(20, 14);
            S5Press(f.Control, pointer, start, 1);
            using var before = DrawComposition(f);
            S5Move(f.Control, pointer, end);
            f.DeliverCompositionMessages();
            using var after = DrawComposition(f);
            Assert.InRange(RedRowCenterAtX(after, 140) - RedRowCenterAtX(before, 120), 13, 15);
            var markerBefore = BluePixels(before);
            var markerAfter = BluePixels(after);
            Assert.Equal(BluePixels(displayed).Count, markerBefore.Count);
            Assert.Equal(markerBefore.Count, markerAfter.Count);
            Assert.Equal(markerBefore.X + 20, markerAfter.X, 1);
            Assert.Equal(markerBefore.Y + 14, markerAfter.Y, 1);
            S5Release(f.Control, pointer, end);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PressVisiblePictureMovesOnSecondDragAndYieldsToCompletedFrame() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreatePressVisiblePictureFixture();
            await ZoomWithFramePending(f, retainedPreview: false);
            using var pointer = new Pointer(612, PointerType.Mouse, true);
            var start = new Point(150, 150);
            var end = start + new Vector(10, 16);
            var handler = f.Control.CompositionHandlerForTesting!;
            var camera = f.Model.Snapshot.Camera;
            for (var drag = 0; drag < 2; drag++)
            {
                S5Press(f.Control, pointer, start, 1);
                using var before = DrawComposition(f);
                S5Move(f.Control, pointer, end);
                S5Release(f.Control, pointer, end);
                f.DeliverCompositionMessages();
                using var after = DrawComposition(f);
                Assert.InRange(RedRowCenterAtX(after, 130) - RedRowCenterAtX(before, 120), 15, 17);
                Assert.True(handler.PressHold?.HoldsVisiblePicture);
                camera = new MapCamera(CenterAfterPointerMove(camera, start, end), camera.Zoom);
            }
            AssertCameraNear(camera.Center, camera.Zoom, f.Model.Snapshot.Camera);

            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && handler.PressHold is null
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true }
                && ReferenceEquals(f.Model.Snapshot, f.Control.AdapterAcceptedSnapshotForTesting));
            Assert.Equal(f.Model.Snapshot.InputOriginSequence, f.Control.CompositionPacketForTesting!.CompleteFrameInput);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PressVisiblePictureResumesOrdinaryPanWhenCompletionDrawsAfterSecondPress() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreatePressVisiblePictureFixture();
            await ZoomWithFramePending(f, retainedPreview: false);
            using var pointer = new Pointer(615, PointerType.Mouse, true);
            var start = new Point(150, 150);
            var end = start + new Vector(10, 16);
            S5Press(f.Control, pointer, start, 1);
            S5Move(f.Control, pointer, end);
            S5Release(f.Control, pointer, end);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() =>
            {
                f.RenderWithoutDrawing();
                return f.Control.AdapterFrameIdentityForTesting is { IsComplete: true }
                    && ReferenceEquals(f.Model.Snapshot, f.Control.AdapterAcceptedSnapshotForTesting);
            });

            var handler = f.Control.CompositionHandlerForTesting!;
            S5Press(f.Control, pointer, start, 1);
            Assert.True(handler.PressHold?.HoldsVisiblePicture);
            Assert.True(f.DrawAndDispatchPosts());
            Assert.Null(handler.PressHold);
            S5Move(f.Control, pointer, end);
            Assert.NotNull(f.Control.PanPreviewImageForTesting);
            S5Release(f.Control, pointer, end);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PressVisiblePictureLeavesOrdinaryMarkerlessPanOnPreviewPath() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.MoveTwice(8);
            Assert.Null(f.Control.CompositionHandlerForTesting!.PressHold);
            Assert.NotNull(f.Control.PanPreviewImageForTesting);
            f.Clock.Advance(100);
            f.Window.MouseUp(new Point(176, 160), MouseButton.Left);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PressVisiblePictureFastReleaseKeepsMovingPixelsUntilCompletion() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreatePressVisiblePictureFixture();
            await ZoomWithFramePending(f, retainedPreview: true);
            f.Window.MouseDown(new Point(150, 150), MouseButton.Left);
            f.Clock.Advance(10);
            f.Window.MouseMove(new Point(150, 170));
            f.Clock.Advance(10);
            f.Window.MouseMove(new Point(150, 190));
            f.DeliverCompositionMessages();
            using var moving = DrawComposition(f);
            f.Window.MouseUp(new Point(150, 190), MouseButton.Left);
            Assert.False(f.Control.IsPanningForTesting);
            f.DeliverCompositionMessages();
            using var released = DrawComposition(f);
            Assert.Equal(moving.Pixels, released.Pixels);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && f.Control.CompositionHandlerForTesting!.PressHold is null
                && ReferenceEquals(f.Model.Snapshot, f.Control.AdapterAcceptedSnapshotForTesting));
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PressVisiblePictureClickReleasesBorrow(bool doubleClick) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreatePressVisiblePictureFixture();
            await ZoomWithFramePending(f, retainedPreview: false);
            using var pointer = new Pointer(613, PointerType.Mouse, true);
            var start = new Point(150, 150);
            var handler = f.Control.CompositionHandlerForTesting!;
            var camera = f.Model.Snapshot.Camera;
            var sequence = f.Adapter.InputSequenceForTesting;
            S5Press(f.Control, pointer, start, 1);
            Assert.True(handler.PressHold?.HoldsVisiblePicture);
            S5Move(f.Control, pointer, start);
            S5Release(f.Control, pointer, start);
            Assert.Null(handler.PressHold);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            Assert.Equal(camera, f.Model.Snapshot.Camera);
            if (doubleClick)
            {
                S5Press(f.Control, pointer, start, 2);
                Assert.Null(handler.PressHold);
                S5Release(f.Control, pointer, start);
                Assert.True(f.Adapter.InputSequenceForTesting > sequence);
            }
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && ReferenceEquals(f.Model.Snapshot, f.Control.AdapterAcceptedSnapshotForTesting));
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("resize")]
    [InlineData("style")]
    [InlineData("detach")]
    public Task PressVisiblePictureRetiresWhenDrawingInputsChange(string change) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreatePressVisiblePictureFixture();
            await ZoomWithFramePending(f, retainedPreview: false);
            using var pointer = new Pointer(614, PointerType.Mouse, true);
            var start = new Point(150, 150);
            var end = start + new Vector(12, 10);
            var handler = f.Control.CompositionHandlerForTesting!;
            S5Press(f.Control, pointer, start, 1);
            S5Move(f.Control, pointer, end);
            Assert.True(handler.PressHold?.HoldsVisiblePicture);

            switch (change)
            {
                case "resize":
                    f.Window.Width = 340;
                    await Eventually(() =>
                    {
                        using var frame = f.Window.CaptureRenderedFrame();
                        return f.Control.Bounds.Width == 340 && handler.PressHold is null;
                    });
                    break;
                case "style":
                    f.Model.SetContent(CreatePixelContent("changed-press-style", "#ff0000",
                        "new credit", background: "#00ff00").Content);
                    await Eventually(() => handler.PressHold is null);
                    break;
                case "detach":
                    f.Window.Content = null;
                    Assert.Null(handler.PressHold);
                    break;
            }
            S5Release(f.Control, pointer, end);
            Assert.False(f.Control.IsPanningForTesting);
            if (change != "detach")
            {
                f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                await Eventually(() => f.Render() && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true }
                    && ReferenceEquals(f.Model.Snapshot, f.Control.AdapterAcceptedSnapshotForTesting));
            }
        });

    private static async Task<InertiaFixture> CreatePressVisiblePictureFixture()
    {
        var f = await InertiaFixture.Create(content: CreatePixelContent("press-visible-picture", "#ff0000",
            "credit", PixelLineTileAtY(16), background: "#00ff00").Content);
        try
        {
            f.Model.AddOverlay(ContinuationMarker(0));
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }

    private static async Task ZoomWithFramePending(InertiaFixture f, bool retainedPreview, double wheelDelta = 8)
    {
        f.Adapter.AllowFrameCandidateAcquisitionForTesting = static () => false;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeSingle = f.Control.BeforeSingleGenerationForTesting;
        if (retainedPreview)
            f.Control.BeforeSingleGenerationForTesting = _ => release.Task.GetAwaiter().GetResult();
        try
        {
            if (retainedPreview)
            {
                f.MoveTwice(8);
                Assert.True(f.Render());
                f.Clock.Advance(100);
                f.Window.MouseUp(new Point(176, 160), MouseButton.Left);
                await Eventually(() => f.Render() && f.Control.Center == f.Model.Snapshot.Camera.Center);
            }
            var beforeZoom = f.Control.Zoom;
            Assert.True(f.Control.ApplyWheelForTesting(wheelDelta, new Point(160, 160)));
            await Eventually(() => f.Control.Zoom != beforeZoom && ReferenceEquals(f.Model.Snapshot, f.Adapter.SnapshotForTesting));
            Assert.True(f.Render());
            Assert.NotNull(f.Control.CompositionPacketForTesting);
            Assert.NotEqual(f.Control.Zoom, f.Control.AdapterAcceptedSnapshotForTesting!.Camera.Zoom);
            if (retainedPreview)
                Assert.NotEqual(f.Control.Zoom, Assert.IsType<PanPreviewImage>(f.Control.PanPreviewImageForTesting).Viewport.Camera.Zoom);
            else
                Assert.Null(f.Control.PanPreviewImageForTesting);
        }
        finally
        {
            f.Control.BeforeSingleGenerationForTesting = beforeSingle;
            release.TrySetResult();
        }
    }
}
