using System.Text;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using BindingFlags = System.Reflection.BindingFlags;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task NaturalEndPressKeepsPaintedPixelsBeforeNextPacket(bool marker, bool delivered) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: CreatePixelContent(
                "natural-end-press", "#ff0000", "credit", PixelLineTileAtY(64), background: "#00ff00").Content);
            if (marker)
            {
                f.Model.AddOverlay(ContinuationMarker(-8));
                await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1);
            }
            await DrawNaturalReleaseForPress(f, delivered);
            using var before = DrawCompositionHoldingPosts(f);
            Assert.Equal(marker, BluePixels(before).Count > 0);

            var point = new Point(110, 160);
            var pointer = PressDuringNaturalRelease(f, point);
            using var frame = new InjectedSkiaFeature(320, 320, 1);
            Assert.True(f.DrawWithoutPosts(frame));
            using var pressed = frame.Snapshot();
            Assert.True(before.Pixels.SequenceEqual(pressed.Pixels));

            f.Control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, f.Control, pointer, f.Window,
                new Point(134, 172), 2, new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                KeyModifiers.None));
            using var moved = DrawCompositionHoldingPosts(f);
            Assert.Equal(RedRowCenterAtX(before, 140) + 12, RedRowCenterAtX(moved, 164));
            if (marker)
            {
                var beforeMarker = BluePixels(before);
                var movedMarker = BluePixels(moved);
                Assert.Equal(beforeMarker.Count, movedMarker.Count);
                Assert.Equal(beforeMarker.X + 24, movedMarker.X, 1);
                Assert.Equal(beforeMarker.Y + 12, movedMarker.Y, 1);
            }
            Assert.Null(f.Control.CompositionHandlerForTesting!.HitEvidence);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("move")]
    [InlineData("click")]
    [InlineData("overlay")]
    public Task NaturalEndPressHoldEndsOnReplacementDrawOrIncompatibleInput(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: NaturalPressBackground());
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1);
            await DrawNaturalReleaseForPress(f, delivered: false);
            using var before = DrawCompositionHoldingPosts(f);
            var handler = f.Control.CompositionHandlerForTesting!;
            var camera = f.Model.Snapshot.Camera;
            var point = new Point(110, 160);
            var pointer = PressDuringNaturalRelease(f, point);
            var hold = Assert.IsType<PressPresentationHold>(handler.PressHold);
            if (boundary == "overlay")
            {
                var revision = f.Model.UpdateOverlay(ContinuationMarker(8));
                await Eventually(() => f.Adapter.AcceptedRevision == revision);
                Assert.Same(hold, handler.PressHold);
                using var updated = DrawCompositionHoldingPosts(f);
                var old = BluePixels(before);
                var current = BluePixels(updated);
                Assert.True(old.Count > 0);
                Assert.InRange(current.Count, old.Count * 0.98, old.Count * 1.02);
                Assert.InRange(current.X - old.X, 16 * 512 * Math.Pow(2, camera.Zoom) / 360 - 1,
                    16 * 512 * Math.Pow(2, camera.Zoom) / 360 + 1);
                Assert.InRange(current.Y - old.Y, -1, 1);
                Assert.NotEqual(SkiaSharp.SKColors.Blue, updated.GetPixel((int)Math.Round(old.X), (int)Math.Round(old.Y)));
            }

            if (boundary is "click" or "overlay")
            {
                f.Control.RaiseEvent(new PointerReleasedEventArgs(f.Control, pointer, f.Window, point, 2,
                    new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
                Assert.False(f.Control.IsPanningForTesting);
                Assert.Equal(camera, f.Model.Snapshot.Camera);
                using var clicked = DrawCompositionHoldingPosts(f);
                if (boundary == "click") Assert.True(before.Pixels.SequenceEqual(clicked.Pixels));
                Assert.Null(handler.HitEvidence);
            }
            else
            {
                point = new Point(134, 172);
                f.Control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, f.Control, pointer, f.Window,
                    point, 2, new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
                Assert.Same(hold, handler.PressHold);
                f.Clock.Advance(100);
                f.Control.RaiseEvent(new PointerReleasedEventArgs(f.Control, pointer, f.Window, point, 3,
                    new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
                Assert.Same(hold, handler.PressHold);
            }
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            if (f.Adapter.GetAcquisitionRequest() is { } request) f.Adapter.RetryAcquisition(request);
            await Eventually(() => f.RenderWithoutDrawing(deliver: false) is { IsFormalFrame: true } replacement
                && (boundary == "overlay" ? ReferenceEquals(replacement.Overlay, f.Model.Snapshot)
                    : replacement.CompleteFrameInput is not null));
            Assert.Same(hold, handler.PressHold);
            f.DeliverCompositionMessages();
            Assert.Same(hold, handler.PressHold);
            Assert.True(f.DrawWithoutPosts());
            Assert.Null(handler.PressHold);
        });

    private static async Task DrawNaturalReleaseForPress(InertiaFixture f, bool delivered)
    {
        f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
        f.ReleaseFast(delta: 4);
        f.Clock.Step(40);
        Assert.True(f.Render());
        f.Clock.Step(1000);
        Assert.False(f.Control.IsPanningForTesting);
        await Eventually(() => f.Adapter.SnapshotForTesting?.Camera == f.Model.Snapshot.Camera);
        Assert.True(f.RenderWithoutDrawing(deliver: delivered).VisualOnly);
        Assert.True(f.DrawAndDispatchPosts());
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NaturalEndPressCanAdoptFinalPacketSelectedBeforePress(bool move) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: NaturalPressBackground());
            await DrawNaturalReleaseForPress(f, delivered: true);
            var handler = f.Control.CompositionHandlerForTesting!;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            if (f.Adapter.GetAcquisitionRequest() is { } request) f.Adapter.RetryAcquisition(request);
            await Eventually(() => f.RenderWithoutDrawing(deliver: false) is { CompleteFrameInput: not null });
            var final = f.Control.CompositionPacketForTesting!;
            f.DeliverCompositionMessages();
            Assert.NotEqual(final.Stamp, handler.LastWholeDrawStamp);

            var origin = new Point(110, 160);
            var pointer = PressDuringNaturalRelease(f, origin);
            Assert.NotNull(handler.PressHold);
            if (move)
            {
                Move(new(134, 172));
                Assert.True(f.DrawWithoutPosts());
                Assert.NotNull(handler.PressHold);
                Assert.NotEqual(final.Stamp, handler.LastWholeDrawStamp);
                Move(origin); // The selected final frame is aligned again.
            }
            else
            {
                f.Control.RaiseEvent(new PointerReleasedEventArgs(f.Control, pointer, f.Window, origin, 2,
                    new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
            }
            Assert.True(f.DrawWithoutPosts());
            Assert.Equal(final.Stamp, handler.LastWholeDrawStamp);
            Assert.Null(handler.PressHold);

            void Move(Point point) => f.Control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, f.Control,
                pointer, f.Window, point, 2, new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NaturalEndPressStationaryReleaseRequestsDrawOfReadySingle(bool marker) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(content: NaturalPressBackground());
            if (marker)
            {
                f.Model.AddOverlay(ContinuationMarker(-8));
                await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1);
            }
            await DrawNaturalReleaseForPress(f, delivered: true);
            var origin = new Point(110, 160);
            var pointer = PressDuringNaturalRelease(f, origin);
            Assert.NotNull(f.Control.CompositionHandlerForTesting!.PressHold);
            var transfer = ControlField("_adapterTransferInProgress");
            transfer.SetValue(f.Control, true);
            AdapterFrameCandidate? candidate = null;
            try
            {
                await f.Adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => !f.Adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                await Eventually(() => ControlField("_singlePendingInput").GetValue(f.Control) is null);
                f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                var request = Assert.IsType<AvaloniaMapPresentationAdapter.AcquisitionRequest>(f.Adapter.GetAcquisitionRequest());
                Assert.True(f.Adapter.RetryAcquisition(request));
                await Eventually(() => (candidate ??= f.Adapter.TryAcquireFrameCandidate()) is not null);
                Assert.True(candidate!.Identity.IsComplete);
                var start = typeof(MapControl).GetMethod("TryStartSeparatedFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.True((bool)start.Invoke(f.Control, [candidate])!);
                candidate = null;
                await Assert.IsAssignableFrom<Task>(f.Control.SeparatedFrameTaskForTesting).WaitAsync(TimeSpan.FromSeconds(5));
                transfer.SetValue(f.Control, false);
                var ready = ControlField("_readySingleWork");
                await Eventually(() =>
                {
                    f.RenderWithoutDrawing();
                    return ready.GetValue(f.Control) is not null;
                });

                var input = f.Adapter.InputSequenceForTesting;
                var invalidations = f.Control.InvalidateRequestCount;
                f.Control.RaiseEvent(new PointerReleasedEventArgs(f.Control, pointer, f.Window, origin, 2,
                    new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
                Assert.False(f.Control.IsPanningForTesting);
                Assert.Equal(input, f.Adapter.InputSequenceForTesting);
                Assert.Equal(invalidations + 1, f.Control.InvalidateRequestCount);
            }
            finally
            {
                candidate?.Frame.Dispose();
                transfer.SetValue(f.Control, false);
            }
        });

    private static MapContent NaturalPressBackground()
    {
        // A tile can invalidate a completed Single between acquisition and
        // admission. These tests control only pointer and presentation order.
        var style = StyleDocumentContext.Load(Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#00ff00"}}]}
            """), new StyleBaseLocation("base"));
        AttributionDeclarationInput[] declarations =
            [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];
        return new([], MapStyleBinding.Create(style.Style, declarations), new StyleRuntimeBinding(style, new Resolver()),
            [], AttributionPolicy.RequireResolved);
    }

    private static Pointer PressDuringNaturalRelease(InertiaFixture f, Point point)
    {
        var pointer = new Pointer(471, PointerType.Mouse, true);
        f.Control.RaiseEvent(new PointerPressedEventArgs(f.Control, pointer, f.Window, point, 1,
            new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
        return pointer;
    }
}
