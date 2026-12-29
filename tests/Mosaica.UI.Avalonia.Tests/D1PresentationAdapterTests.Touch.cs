using Avalonia;
using Avalonia.Input;
using BindingFlags = System.Reflection.BindingFlags;
using Mosaica.Control;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("fast")]
    [InlineData("paused")]
    [InlineData("interrupted")]
    [InlineData("wheel")]
    public Task OneFingerFlickGlidesOnlyAfterAnEligibleRelease(string path) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: 14);
            var finger = TouchFinger(1);
            TouchPress(f, finger, 160);
            f.Clock.Advance(16);
            TouchMove(f, finger, 186);
            f.Clock.Step(16);
            TouchMove(f, finger, 212);
            f.Clock.Step(16);
            if (path == "paused") f.Clock.Advance(200);
            TouchRelease(f, finger, 218); // The last drag displacement must be applied before coasting.
            f.Clock.Step(16);
            var released = f.Model.Snapshot;
            Assert.Equal(14, released.Camera.Zoom);
            if (path == "paused")
            {
                Assert.Equal(0, f.Clock.Count);
                return;
            }
            f.Clock.Step(16); // Establish the animation's origin, without moving the map.
            Assert.Same(released, f.Model.Snapshot);
            f.Clock.Step(16);
            var gliding = f.Model.Snapshot;
            Assert.True(gliding.Camera.Center.Longitude < released.Camera.Center.Longitude);
            Assert.True(f.Render());
            if (path == "wheel")
            {
                var sequence = f.Adapter.InputSequenceForTesting;
                var anchor = new Point(160, 160);
                Assert.True(f.Control.ApplyWheelForTesting(0.5, anchor));
                Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
                f.Clock.Step(16); // Previously queued glide tick must do nothing.
                Assert.Same(gliding, f.Model.Snapshot);
                Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
                Assert.True(f.Control.ApplyWheelForTesting(0.5, anchor));
                Assert.Equal(sequence + 1, f.Adapter.InputSequenceForTesting);
                Assert.Equal(14.25, f.Model.Snapshot.Camera.Zoom);
                return;
            }
            if (path == "interrupted")
            {
                TouchPress(f, TouchFinger(3), 150);
                f.Clock.Step(16); // Previously queued glide tick is stale.
                Assert.Same(gliding, f.Model.Snapshot);
                Assert.Equal(0, f.Clock.Count);
                return;
            }
            for (var i = 0; i < 150 && f.Clock.Count > 0; i++) f.Clock.Step(16);
            Assert.Equal(0, f.Clock.Count);
            var final = f.Model.Snapshot;
            Assert.True(final.Camera.Center.Longitude < gliding.Camera.Center.Longitude);
            Assert.Equal(14, final.Camera.Zoom);
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, final));
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TouchWithinTapSlopDoesNotGlideWhileThePreviousDisplayIsStillChanged(bool longTap) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: 14);
            var initial = f.Model.Snapshot;
            var previous = TouchFinger(1);
            TouchPress(f, previous, 80);
            TouchMove(f, previous, 100);
            f.Clock.Step(16);
            TouchRelease(f, previous, 100);
            var before = f.Model.Snapshot;
            Assert.NotSame(initial, before);
            Assert.Equal(0, f.Clock.Count);

            var finger = TouchFinger(2);
            TouchPress(f, finger, 160);
            var display = ControlField("_touchDisplay").GetValue(f.Control);
            Assert.NotNull(display);
            Assert.True((bool)display.GetType().GetField("HasChanged",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(display)!);
            if (longTap)
            {
                f.Clock.Advance(251);
                TouchMove(f, finger, 160);
            }
            f.Clock.Advance(1);
            TouchMove(f, finger, 162);
            f.Clock.Advance(1);
            TouchMove(f, finger, 160);
            f.Clock.Advance(1);
            TouchRelease(f, finger, 160);

            for (var i = 0; i < 3 && f.Clock.Count > 0; i++) f.Clock.Step(16);
            Assert.Same(before, f.Model.Snapshot);
            Assert.Equal(0, f.Clock.Count);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchReturningToPressBeforeDrawingDoesNotGlide() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: 14);
            var before = f.Model.Snapshot;
            var finger = TouchFinger(1);
            TouchPress(f, finger, 160);
            f.Clock.Advance(1);
            TouchMove(f, finger, 164);
            f.Clock.Advance(1);
            TouchMove(f, finger, 160);
            f.Clock.Advance(1);
            TouchRelease(f, finger, 160);

            Assert.Null(ControlField("_touchDisplay").GetValue(f.Control));
            Assert.Equal(1, f.Clock.Count);
            // Run the pending drag callback without drawing. It should leave no glide callback.
            f.Clock.Step(16);
            Assert.Equal(0, f.Clock.Count);
            Assert.Same(before, f.Model.Snapshot);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchPinchEndsWithBothSegmentsWithoutWaitingForAnotherMove() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var original = f.Model.Snapshot;
            var sequence = f.Adapter.InputSequenceForTesting;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            Assert.Equal(0, f.Clock.Count);
            TouchMove(f, a, 70);
            TouchMove(f, b, 190);
            TouchRelease(f, b, 230); // terminal sample beyond the last Move
            TouchMove(f, a, 82);
            TouchRelease(f, a, 94);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            f.Clock.Step(16);
            var pair = f.Model.Snapshot;
            Assert.Equal(sequence + 1, f.Adapter.InputSequenceForTesting);
            Assert.Equal(original.Camera.Zoom + 1, pair.Camera.Zoom, 10);
            AssertMapsTo(original, pair, 120, 150);
            f.Clock.Step(16);
            var final = f.Model.Snapshot;
            Assert.Equal(sequence + 2, f.Adapter.InputSequenceForTesting);
            Assert.Equal(pair.Camera.Zoom, final.Camera.Zoom);
            AssertMapsTo(pair, final, 70, 94);
            Assert.Equal(0, f.Clock.Count);
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, final));
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("third")]
    [InlineData("capture")]
    [InlineData("zero")]
    public Task TouchPinchDropsOldReservationsAtBoundaries(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var sequence = f.Adapter.InputSequenceForTesting;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchMove(f, a, 94); // obsolete one-finger reservation
            TouchPress(f, b, 160);
            f.Clock.Step(16);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            TouchMove(f, a, 102);
            Assert.Equal(1, f.Clock.Count);
            if (boundary == "third") TouchPress(f, TouchFinger(3), 200);
            else if (boundary == "capture") a.Capture(null);
            else TouchMove(f, a, 160);
            f.Clock.Step(16);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("success")]
    [InlineData("external")]
    public Task TouchDoubleTapUsesOneConditionalExactZoom(string path) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: 2.13);
            var sequence = f.Adapter.InputSequenceForTesting;
            var original = f.Model.Snapshot;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 120);
            TouchRelease(f, a, 120);
            Assert.Equal(0, f.Clock.Count);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            f.Clock.Advance(100);
            if (path == "external")
                f.Model.SetCamera(new MapCamera(new(11, 9), 3));
            TouchPress(f, b, 122);
            TouchRelease(f, b, 122);
            if (path == "external")
            {
                Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
                Assert.Equal(3, f.Model.Snapshot.Camera.Zoom);
            }
            else
            {
                Assert.Equal(sequence + 1, f.Adapter.InputSequenceForTesting);
                Assert.Equal(3.13, f.Model.Snapshot.Camera.Zoom, 10);
                AssertMapsTo(original, f.Model.Snapshot, 122, 122);
                S5Click(f.Control, new Pointer(99, PointerType.Mouse, true), new(122, 160), 2);
                Assert.Equal(sequence + 1, f.Adapter.InputSequenceForTesting);
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TouchPinchUsesOnlyWorkersWithOrWithoutAnImage(bool withImage) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            if (!withImage) f.Control.InvalidateCompositionSelection(PresentationInvalidation.Input);
            var sequence = f.Adapter.InputSequenceForTesting;
            var accepted = f.Control.AdapterFrameIdentityForTesting;
            var synchronous = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => synchronous++;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            var desired = f.Model.Snapshot;
            for (var i = 0; i < 5; i++) f.Render();
            if (withImage) Assert.True(f.Control.CompositionPacketForTesting?.VisualOnly);
            else Assert.Null(f.Control.CompositionPacketForTesting);
            Assert.Equal(accepted, f.Control.AdapterFrameIdentityForTesting);
            Assert.Equal(sequence + 1, f.Adapter.InputSequenceForTesting);
            Assert.Equal(0, synchronous);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, desired));
            Assert.Equal(0, synchronous);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchPinchDoesNotSendAnOldPacketDuringAReentrantTransfer() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var old = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            var previousSink = f.Control.PresentationMessageSinkForTesting!;
            var entered = false;
            var during = new List<PresentationMessage>();
            f.Control.PresentationMessageSinkForTesting = message =>
            {
                if (entered) { during.Add(message); return; }
                entered = true;
                f.RenderWithoutDrawing(deliver: false);
            };
            try
            {
                typeof(MapControl).GetMethod("TransferCompositionMessage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(f.Control, [new PresentationMessage(old.Stamp, old)]);
            }
            finally { f.Control.PresentationMessageSinkForTesting = previousSink; }
            Assert.True(entered);
            Assert.Empty(during);
            Assert.Null(ControlField("_touchAcquisition").GetValue(f.Control));
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TouchPinchKeepsDrawingAtCapacityAndWakesWithoutNewInput(bool distinctReservation) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            RetainedImageBudget.Reservation drawnReservation;
            int edge;
            if (distinctReservation)
            {
                var latest = await SelectUndrawnReplacement(f);
                (drawnReservation, edge) = (latest.OldReservation, latest.Edge);
            }
            else
            {
                using var image = f.Control.CompositionPacketForTesting!.Images.TryAcquire();
                var drawn = Assert.IsType<PresentationImages>(image?.Value);
                drawnReservation = Assert.IsType<RetainedImageBudget.Reservation>(drawn.ImageReservation);
                Assert.Same(f.Control.AdapterFrameLifetimeForTesting!.ImageReservation, drawnReservation);
                Assert.Equal(drawn.Geometry.Width, drawn.Geometry.Height);
                edge = drawn.Geometry.Width;
            }
            var budget = ControlBudget(f.Control);
            // The new worker fits only if every held reservation is counted
            // exactly once and the artificial temporary pressure is released.
            SetTestBudgetLimit(budget, budget.Used + 2L * edge * edge);
            using var pressure = Assert.IsType<RetainedImageBudget.Reservation>(f.Control.ReserveResumedCapacityForTesting(1));
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            var desired = f.Model.Snapshot;
            var count = f.Adapter.InputSequenceForTesting;
            var sync = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;
            f.Render();
            await Eventually(() => { f.Render(); return ControlField("_pairCapacityVersion").GetValue(f.Control) is not null; });
            var waiting = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            Assert.True(waiting.VisualOnly);
            using (var pixels = waiting.Images.TryAcquire())
            {
                Assert.True(waiting.CoversMap(Assert.IsType<PresentationImages>(pixels?.Value)));
                Assert.Same(drawnReservation, pixels!.Value.ImageReservation);
            }
            var before = f.Control.AdapterAcceptedSnapshotForTesting;
            Assert.NotSame(desired, before);
            Assert.True(f.DrawAndDispatchPosts());
            Assert.Same(before, f.Control.AdapterAcceptedSnapshotForTesting);
            Assert.True(f.Control.SeparatedPixelsForTesting <= ControlBudget(f.Control).Limit);
            await Task.Yield();
            var invalidations = (int)ControlField("_invalidateRequestCount").GetValue(f.Control)!;
            pressure.Dispose();
            await Eventually(() => (int)ControlField("_invalidateRequestCount").GetValue(f.Control)! > invalidations);
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, desired));
            Assert.False(f.Control.CompositionPacketForTesting?.VisualOnly);
            Assert.True(f.Control.SeparatedPixelsForTesting <= ControlBudget(f.Control).Limit);
            Assert.Equal(count, f.Adapter.InputSequenceForTesting);
            Assert.Equal(0, sync);
        });

    private static RetainedImageBudget ControlBudget(MapControl control) =>
        Assert.IsType<RetainedImageBudget>(ControlField("_separatedImageBudget").GetValue(control));

    private static void SetTestBudgetLimit(RetainedImageBudget budget, long limit) =>
        typeof(RetainedImageBudget).GetField("<Limit>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(budget, limit);

    private static async Task<(PresentationPacket Old, RetainedImageBudget.Reservation OldReservation,
        RetainedImageBudget.Reservation CurrentReservation, int Edge)> SelectUndrawnReplacement(InertiaFixture f)
    {
        var old = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
        RetainedImageBudget.Reservation oldReservation;
        using (var image = old.Images.TryAcquire())
            oldReservation = Assert.IsType<RetainedImageBudget.Reservation>(image?.Value.ImageReservation);
        f.Model.SetCamera(new MapCamera(f.Model.Snapshot.Camera.Center, 2.25));
        await Eventually(() => f.RenderWithoutDrawing() is { VisualOnly: false } pending
            && pending.Stamp != old.Stamp
            && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
        Assert.True(old.Images.IsClosed);
        var current = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
        using var lease = current.Images.TryAcquire();
        var images = Assert.IsType<PresentationImages>(lease?.Value);
        var currentReservation = Assert.IsType<RetainedImageBudget.Reservation>(images.ImageReservation);
        Assert.Same(f.Control.AdapterFrameLifetimeForTesting!.ImageReservation, currentReservation);
        Assert.NotSame(oldReservation, currentReservation);
        Assert.True(oldReservation.Pixels > 0);
        Assert.Equal(images.Geometry.Width, images.Geometry.Height);
        return (old, oldReservation, currentReservation, images.Geometry.Width);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task MouseDragReclaimsUndrawnReplacementCacheOnlyWhenItsCaptureNeedsRoom() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var (_, old, current, edge) = await SelectUndrawnReplacement(f);
            var budget = ControlBudget(f.Control);
            var limit = current.Pixels + 2L * edge * edge;
            Assert.Equal(old.Pixels + current.Pixels, budget.Used);
            Assert.InRange(budget.Used, 1, limit);
            SetTestBudgetLimit(budget, limit);
            // Invoke the same capture as the first drag move before pumping
            // native mouse events, which may draw B and release A on their own.
            typeof(MapControl).GetMethod("TryCapturePanPreview", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(f.Control, null);
            Assert.True(f.Control.PanPreviewImageForTesting?.HasImage);
            Assert.Equal(0L, old.Pixels);
            f.MoveTwice();
            Assert.True(f.Control.IsPanningForTesting);
            Assert.True(f.Control.PanPreviewImageForTesting?.HasImage);
            Assert.Null(f.Adapter.FaultForTesting);
            Assert.InRange(budget.Used, 1, limit);
            Assert.True(f.Render());
            Assert.True(f.Control.PanPreviewActiveForTesting);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchDrawCleanupFaultDoesNotBlockCompositionEnd() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var oldFrame = f.Control.AdapterFrameLifetimeForTesting!;
            var (_, oldReservation, _, _) = await SelectUndrawnReplacement(f);
            var replacement = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            Assert.False(oldFrame.IsFrameDisposedForTesting);
            Assert.False(replacement.Images.IsClosed);
            var fault = new InvalidOperationException("Optional last draw cleanup failed.");
            var injected = false;
            MultiSourceMapFrame.CleanupStageObserverForTesting = stage =>
            {
                if (injected || stage != "DisposeLabelPlan") return;
                injected = true;
                throw fault;
            };
            try
            {
                typeof(MapControl).GetMethod("EndCompositionPresentation", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(f.Control, [PresentationInvalidation.Detach]);
                f.DeliverCompositionMessages();
            }
            finally { MultiSourceMapFrame.CleanupStageObserverForTesting = null; }
            Assert.True(injected);
            Assert.True(oldFrame.IsFrameDisposedForTesting);
            Assert.Equal(0L, oldReservation.Pixels);
            Assert.Same(fault, f.Adapter.FaultForTesting);
            Assert.Null(f.Control.CompositionHandlerForTesting);
            Assert.Null(f.Control.CompositionPacketForTesting);
            Assert.True(replacement.Images.IsClosed);
            Assert.False(f.DrawAndDispatchPosts());
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchPinchUsesLastDrawNotTheUndrawnSelection() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var (_, oldReservation, _, _) = await SelectUndrawnReplacement(f);
            // B has reached the compositor, closing A's selected box, but
            // it has never been drawn. Touch must still borrow the drawn A.
            var before = f.Model.Snapshot;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 100);
            TouchPress(f, b, 150);
            TouchMove(f, b, 300);
            f.Clock.Step(16);
            Assert.NotSame(before, f.Model.Snapshot);
            Assert.True(f.Render());
            var held = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            Assert.True(held.VisualOnly);
            using var lease = held.Images.TryAcquire();
            Assert.Same(oldReservation, lease?.Value.ImageReservation);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchPinchAtHardCapacityKeepsMapAndReevaluatesOnShrink() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var budget = ControlBudget(f.Control);
            // Size the test ledger between the two buffered-image requests.
            // The worker allocates buffered pixels, not just the window.
            var (_, oldReservation, currentReservation, edge) = await SelectUndrawnReplacement(f);
            Assert.Equal(oldReservation.Pixels + currentReservation.Pixels, budget.Used);
            var next = 2L * edge * edge;
            var limit = Math.Max(currentReservation.Pixels + next, budget.Used + 2L * (edge - 60) * (edge - 60));
            Assert.True(budget.Used + next > limit);
            Assert.InRange(budget.Used, 1, limit);
            SetTestBudgetLimit(budget, limit);
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            var desired = f.Model.Snapshot;
            await Eventually(() => f.Render() && f.Control.ImageGenerationStatus == ImageGenerationState.CapacityRejected);
            Assert.True(f.Control.ImageGenerationHasOldImage);
            Assert.Null(ControlField("_pairCapacityCandidate").GetValue(f.Control));
            for (var i = 0; i < 3; i++)
            {
                Assert.True(f.Render());
                var shown = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
                Assert.True(shown.VisualOnly);
                using var lease = shown.Images.TryAcquire();
                Assert.Same(oldReservation, lease?.Value.ImageReservation);
                Assert.NotSame(desired, f.Control.AdapterAcceptedSnapshotForTesting);
                Assert.InRange(budget.Used, 1, limit);
            }
            f.Window.Width = f.Window.Height = 220;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            await Eventually(() => f.Render() && f.Model.Snapshot.Viewport.Width < 320);
            Assert.True(f.Control.CompositionPacketForTesting?.VisualOnly);
            Assert.InRange(budget.Used, 1, limit);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
            Assert.False(f.Control.CompositionPacketForTesting?.VisualOnly);
            Assert.Equal(desired.Camera, f.Model.Snapshot.Camera);
            Assert.InRange(budget.Used, 1, limit);
            Assert.Null(a.Captured);
            Assert.Null(b.Captured);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchPinchFromZoom14Through16NeverReturnsToTheOldScale() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: 14);
            var old = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            Assert.Equal(14, old.Position.Zoom);
            var oldScale = old.Destination.Width / old.Source.Width;
            var initialPixels = f.Control.SeparatedPixelsForTesting;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 100);
            TouchPress(f, b, 150);
            foreach (var (fingerX, zoom) in new[] { (200, 15), (250, 14 + Math.Log2(3)), (300, 16) })
            {
                TouchMove(f, b, fingerX);
                f.Clock.Step(16);
                Assert.Equal(zoom, f.Model.Snapshot.Camera.Zoom, 8);
                Assert.True(f.Render());
                var held = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
                Assert.True(held.VisualOnly);
                Assert.Equal(zoom, held.Position.Zoom, 8);
                Assert.Equal(oldScale * Math.Pow(2, zoom - 14), held.Destination.Width / held.Source.Width, 8);
                Assert.Equal(initialPixels, f.Control.SeparatedPixelsForTesting);
            }
            var desired = f.Model.Snapshot;
            Assert.NotSame(desired, f.Control.AdapterAcceptedSnapshotForTesting);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() =>
            {
                Assert.True(f.Render());
                Assert.Equal(16, f.Control.CompositionPacketForTesting!.Position.Zoom, 8);
                return ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, desired);
            });
            Assert.False(f.Control.CompositionPacketForTesting?.VisualOnly);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchReleaseReturnsPresentationAlreadyDrawnWithoutNewInput() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var a = TouchFinger(1);
            TouchPress(f, a, 80);
            TouchMove(f, a, 100);
            f.Clock.Step(16);
            var desired = f.Model.Snapshot;
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, desired)
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            Assert.NotNull(ControlField("_touchDisplay").GetValue(f.Control));
            var sequence = f.Adapter.InputSequenceForTesting;
            var identity = f.Control.AdapterFrameIdentityForTesting!.Value;
            TouchRelease(f, a, 100);
            Assert.Equal(0, f.Clock.Count);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            Assert.Null(ControlField("_touchDisplay").GetValue(f.Control));
            var request = f.Adapter.GetAcquisitionRequest()!.Value;
            Assert.True(f.Adapter.RetryAcquisition(request));
            await Eventually(() => f.Render() && f.Control.AdapterFrameIdentityForTesting is { } updated
                && updated.InvalidationSequence != identity.InvalidationSequence);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TouchCancellationRevokesOnlyItsCandidate(bool capacity)
        => Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            using var pressure = capacity
                ? Assert.IsType<RetainedImageBudget.Reservation>(f.Control.ReserveResumedCapacityForTesting(1)) : null;
            using var release = new ManualResetEventSlim(false);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!capacity) f.Control.BeforeSingleGenerationForTesting = _ =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            var accepted = f.Control.AdapterFrameIdentityForTesting;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            var desired = f.Model.Snapshot;
            try
            {
                await Eventually(() =>
                {
                    f.Render();
                    return capacity ? ControlField("_pairCapacityCandidate").GetValue(f.Control) is not null : entered.Task.IsCompleted;
                });
                var oldRequest = f.Adapter.GetAcquisitionRequest()!.Value;
                var oldWorker = f.Control.SeparatedFrameTaskForTesting;
                if (capacity) TouchPress(f, TouchFinger(3), 250);
                else a.Capture(null);
                Assert.Null(ControlField("_pairCapacityCandidate").GetValue(f.Control));
                if (!capacity)
                {
                    Assert.Same(oldWorker, f.Control.SeparatedFrameTaskForTesting);
                    var work = ControlField("_separatedFrameWork").GetValue(f.Control)!;
                    Assert.True((bool)work.GetType().GetField("Invalid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(work)!);
                }
                Assert.Equal(accepted, f.Control.AdapterFrameIdentityForTesting);
                pressure?.Dispose();
                release.Set();
                if (oldWorker is not null) await oldWorker.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, desired));
                Assert.NotEqual(oldRequest.Sequence, f.Control.AdapterFrameIdentityForTesting!.Value.InvalidationSequence);
            }
            finally { release.Set(); f.Control.BeforeSingleGenerationForTesting = null; }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("transaction")]
    [InlineData("pan")]
    public Task TouchRenderDoesNotAcquireAcrossAnOccupiedAdmissionBoundary(string boundary)
        => Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            // Leave the request available, but prevent automatic dispatcher
            // renders while waiting for it from starting a worker first.
            var acquisitionCalls = 0;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => { acquisitionCalls++; return false; };
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            await Eventually(() => f.Adapter.GetAcquisitionRequest() is { } request && ReferenceEquals(request.Snapshot, f.Model.Snapshot));
            var accepted = f.Control.AdapterFrameIdentityForTesting;
            var previousPacket = f.Control.CompositionPacketForTesting;
            acquisitionCalls = 0;
            var field = ControlField(boundary == "transaction" ? "_adapterPresentationTransaction" : "_frameAcquisition");
            var panCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (boundary == "transaction")
            {
                Assert.False((bool)ControlField("_adapterTransferInProgress").GetValue(f.Control)!);
                // Active is the default outcome. The gate must not inspect the
                // transaction's staged payload, or run acquisition behind it.
                field.SetValue(f.Control, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(field.FieldType));
            }
            else
            {
                var work = Activator.CreateInstance(field.FieldType, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                    null, [f.Adapter, f.Adapter.GetAcquisitionRequest()!.Value, new object(), f.Control.Bounds.Size, 1.0, true, null], null)!;
                field.FieldType.GetProperty("Task", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(work, panCompletion.Task);
                field.FieldType.GetMethod("Invalidate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(work, [false]);
                field.SetValue(f.Control, work);
            }
            try
            {
                f.RenderWithoutDrawing();
                Assert.Equal(0, acquisitionCalls);
                Assert.Equal(accepted, f.Control.AdapterFrameIdentityForTesting);
                Assert.Null(ControlField("_touchAcquisition").GetValue(f.Control));
                if (boundary == "transaction") Assert.Same(previousPacket, f.Control.CompositionPacketForTesting);
                else Assert.True(f.Control.CompositionPacketForTesting?.VisualOnly != false);
            }
            finally { field.SetValue(f.Control, null); panCompletion.TrySetResult(); }
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchDoubleTapCancellationDuringSendPreparationDoesNotReachModel() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var modelCalls = 0;
            f.Model.BeforeInputGateForTesting = _ => modelCalls++;
            var original = f.Model.Snapshot;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 120);
            TouchRelease(f, a, 120);
            f.Clock.Advance(100);
            TouchPress(f, b, 122);
            var prepared = 0;
            f.Adapter.BeforeTouchSendForTesting = () =>
            {
                prepared++;
                f.Control.InvalidateCompositionSelection(PresentationInvalidation.Stop);
            };
            TouchRelease(f, b, 122);
            Assert.Equal(1, prepared);
            Assert.Equal(0, modelCalls);
            Assert.Same(original, f.Model.Snapshot);
            Assert.Null(ControlField("_touchDisplay").GetValue(f.Control));
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchCancelledSingleRequestsRedrawOnUiAfterWorkerReleasesSlot() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var originalDispatcher = f.Control.SeparatedDispatcher;
            var dispatcher = new PairTestDispatcher();
            f.Control.SeparatedDispatcher = dispatcher;
            using var release = new ManualResetEventSlim(false);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var offUi = 0;
            var onUiAfterRelease = 0;
            var observe = false;
            var priorObserver = MapControl.InvalidateVisualObserverForTesting;
            MapControl.InvalidateVisualObserverForTesting = () =>
            {
                if (!global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref offUi);
                else if (observe && !f.Control.SeparatedFramePendingForTesting) onUiAfterRelease++;
            };
            f.Control.BeforeSingleGenerationForTesting = _ =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            try
            {
                TouchPress(f, a, 80);
                TouchPress(f, b, 160);
                TouchMove(f, b, 200);
                f.Clock.Step(16);
                await Eventually(() => { f.Render(); return entered.Task.IsCompleted; });
                var worker = Assert.IsAssignableFrom<Task>(f.Control.SeparatedFrameTaskForTesting);
                f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                a.Capture(null);
                Assert.Same(worker, f.Control.SeparatedFrameTaskForTesting);
                release.Set();
                await Eventually(() => Volatile.Read(ref dispatcher.Pending) is not null);
                dispatcher.Complete();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(f.Control.SeparatedFramePendingForTesting);
                // Capacity release can post without requesting a redraw. Deliver
                // callbacks until both redraws arrive without input or manual Render.
                observe = true;
                await Eventually(() =>
                {
                    dispatcher.DeliverLate();
                    return onUiAfterRelease >= 2;
                });
                observe = false;
                Assert.Equal(0, Volatile.Read(ref offUi));
                Assert.Equal(2, onUiAfterRelease);
            }
            finally
            {
                release.Set();
                if (Volatile.Read(ref dispatcher.Pending) is not null) dispatcher.Complete();
                else dispatcher.Abort();
                MapControl.InvalidateVisualObserverForTesting = priorObserver;
                f.Control.BeforeSingleGenerationForTesting = null;
                f.Control.SeparatedDispatcher = originalDispatcher;
            }
        });

    private static Pointer TouchFinger(int id) => new(id, PointerType.Touch, id == 1);
    private static Point TouchRootPoint(InertiaFixture f, double x) => f.Control.TranslatePoint(new(x, 160), f.Window)!.Value;
    private static void TouchPress(InertiaFixture f, IPointer pointer, double x) =>
        f.Control.RaiseEvent(new PointerPressedEventArgs(f.Control, pointer, f.Window, TouchRootPoint(f, x), 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
    private static void TouchMove(InertiaFixture f, IPointer pointer, double x) =>
        f.Control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, f.Control, pointer, f.Window,
            TouchRootPoint(f, x), 2, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
    private static void TouchRelease(InertiaFixture f, IPointer pointer, double x) =>
        f.Control.RaiseEvent(new PointerReleasedEventArgs(f.Control, pointer, f.Window, TouchRootPoint(f, x), 3,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));

    private static void AssertMapsTo(MapSnapshot before, MapSnapshot after, double source, double target)
    {
        var anchor = new ScreenProjector(MapInputInteraction.SnapshotViewport(before)).Unproject(new(source, 160));
        var screen = new ScreenProjector(MapInputInteraction.SnapshotViewport(after)).Project(new RenderInputPoint.World(anchor));
        Assert.InRange(Math.Abs(target - screen.X), 0, 1e-6);
        Assert.InRange(Math.Abs(160 - screen.Y), 0, 1e-6);
    }
}
