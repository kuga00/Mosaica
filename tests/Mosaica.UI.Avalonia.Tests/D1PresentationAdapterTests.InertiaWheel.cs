using System.Reflection;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

// QUAL-08 (1): a wheel that stops inertia scales the stopped frame like a wheel
// without inertia, inside the 8da92d1 input hold, until the formal frame.
public sealed partial class D1PresentationAdapterTests
{
    private static readonly MapOverlayColor InertiaWheelBlue = new(0, 0, 255, 255);

    private static async Task<InertiaFixture> CreateInertiaWheelFixture()
    {
        // An opaque map and one shape, so every draw is visible in pixels.
        var f = await InertiaFixture.Create(background: "#00ff00");
        f.Model.AddOverlay(new MapMarker("inertia-wheel", new LngLat(-30, 0), InertiaWheelBlue, 18));
        await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1
            && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
        f.DeliverCompositionMessages();
        Assert.True(f.Render());
        return f;
    }

    private static PresentationRect ExpectedInertiaWheelPlacement(PresentationPacket source, MapCamera camera)
    {
        var size = source.Position.LogicalSize;
        var target = new ViewportSnapshot(new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(size, source.Position.DeviceScale));
        Assert.True(RetainedImageTransform.TryCreate(source.Viewport, target, out var transform, allowExtendedZoom: true));
        var scale = transform.Destination.Width / source.Viewport.Metrics.LogicalSize.Width;
        return new(transform.Destination.X + source.Destination.X * scale, transform.Destination.Y + source.Destination.Y * scale,
            source.Destination.Width * scale, source.Destination.Height * scale);
    }

    private static void AssertPlacement(PresentationRect expected, PresentationRect actual)
    {
        Assert.Equal(expected.X, actual.X, 6);
        Assert.Equal(expected.Y, actual.Y, 6);
        Assert.Equal(expected.Width, actual.Width, 6);
        Assert.Equal(expected.Height, actual.Height, 6);
    }

    private static (int Count, double X, double Y) BluePixels(SKBitmap bitmap)
    {
        long n = 0, sx = 0, sy = 0;
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            var c = bitmap.GetPixel(x, y);
            if (c.Blue > 128 && c.Red < 128 && c.Green < 128) { n++; sx += x; sy += y; }
        }
        return ((int)n, n == 0 ? double.NaN : (double)sx / n, n == 0 ? double.NaN : (double)sy / n);
    }

    // A real draw whose UI notifications stay pending (not dispatched).
    private static SKBitmap DrawCompositionHoldingPosts(InertiaFixture f)
    {
        using var feature = new InjectedSkiaFeature(320, 320, 1);
        Assert.True(f.DrawWithoutPosts(feature));
        return feature.Snapshot();
    }

    private static SKBitmap DrawComposition(InertiaFixture f)
    {
        using var feature = new InjectedSkiaFeature(320, 320, 1);
        Assert.True(f.DrawWithoutPosts(feature));
        f.DrawAndDispatchPosts();
        return feature.Snapshot();
    }

    // Stop inertia with a wheel and wait until that wheel's Apply sent the
    // stopped frame placed at the applied camera (or nothing, for a NoOp).
    private static async Task<(PresentationPacket Source, ulong Input, long Generation, List<PresentationMessage> Sent)>
        StopInertiaWithWheel(InertiaFixture f, double delta, bool expectPreview = true, Action? beforeWheel = null)
    {
        f.ReleaseFast();
        for (var i = 0; i < 2; i++) { f.Clock.Step(40); Assert.True(f.Render()); }
        f.DeliverCompositionMessages();
        f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
        var sent = WatchMessages(f.Control);
        beforeWheel?.Invoke();
        Assert.True(f.Control.ApplyWheelForTesting(delta, new Point(160, 160)));
        var input = f.Adapter.InputSequenceForTesting;
        var generation = f.Control.CompositionHoldGenerationForTesting;
        Assert.NotEqual(0, generation);
        f.DeliverCompositionMessages();
        var handler = f.Control.CompositionHandlerForTesting!;
        var source = handler.StandInForTesting!;
        Assert.NotNull(source);
        if (expectPreview)
            await Eventually(() => sent.Any(m => m.Packet is { HoldProvisionalStaysInGeneration: true }));
        return (source, input, generation, sent);
    }

    // §6-1, 2, 4, 5: the stopped frame, placed at the applied wheel camera by
    // the M3 transform, is sent as this hold's provisional image; it draws,
    // is never hit evidence and does not release the hold.
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1d)]
    [InlineData(-1d)]
    public Task InertiaWheel_TheStoppedFrameIsPlacedAtTheWheelCameraInsideTheHold(double delta) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            var sync = 0;
            var handler = f.Control.CompositionHandlerForTesting!;
            // Count from the wheel on, as InputHold_AWheelThatStopsInertia... does.
            var (source, input, generation, sent) = await StopInertiaWithWheel(f, delta,
                beforeWheel: () => f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++);
            var camera = f.Model.Snapshot.Camera;
            Assert.Equal(2 + delta * 0.25, camera.Zoom);
            var preview = Assert.Single(sent, m => m.Packet is { HoldProvisionalStaysInGeneration: true }).Packet!;
            Assert.Equal(generation, preview.HoldProvisional);
            Assert.NotNull(preview.HoldProvisionalEligibility);
            Assert.Equal(camera.Zoom, preview.Position.Zoom);
            Assert.Equal(WebMercator.Project(camera.Center), preview.Position.Center);
            AssertPlacement(ExpectedInertiaWheelPlacement(source, camera), preview.Destination);
            // The stopped inertia frame (a pan preview here), not the accepted frame.
            using (var placed = preview.Images.TryAcquire())
            using (var held = source.Images.TryAcquire())
            {
                Assert.NotNull(placed);
                Assert.NotNull(held);
                Assert.NotNull(placed!.Value.SourcePreview);
                Assert.Same(held!.Value.SourcePreview, placed.Value.SourcePreview);
                Assert.Same(held.Value.Geometry, placed.Value.Geometry);
            }
            Assert.Same(source.Overlay, preview.Overlay);
            Assert.Same(source.OverlayPlan, preview.OverlayPlan);
            var overlayPlacement = Assert.IsType<WheelOverlayTransform>(preview.WheelOverlay);
            var scale = preview.Destination.Width / source.Destination.Width;
            Assert.Equal(scale, overlayPlacement.ScaleX, 5);
            Assert.Equal(scale, overlayPlacement.ScaleY, 5);
            Assert.Equal(preview.Destination.X - scale * source.Destination.X, overlayPlacement.X, 4);
            Assert.Equal(preview.Destination.Y - scale * source.Destination.Y, overlayPlacement.Y, 4);
            f.DeliverCompositionMessages();
            using (var drawn = DrawComposition(f)) Assert.Contains(drawn.Pixels, c => c != InjectedSkiaFeature.Sentinel);
            Assert.Null(handler.HitEvidence);
            Assert.Equal(generation, handler.HoldTarget?.Generation);
            Assert.Equal(generation, f.Control.CompositionHoldGenerationForTesting);
            Assert.Equal(camera, f.Control.InertiaWheelDrawnCameraForTesting);
            Assert.Equal(0, sync);
            Assert.Equal(input, f.Adapter.InputSequenceForTesting);
        });

    // §6-3: with overlays the shapes scale with the map about the wheel anchor,
    // drawn once (they are part of the stopped preview raster).
    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaWheel_OverlaysScaleWithTheStoppedFrame() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            var (source, _, _, sent) = await StopInertiaWithWheel(f, 1, expectPreview: false);
            // The held stopped frame before the wheel's Apply.
            (int Count, double X, double Y) before;
            using (var held = DrawComposition(f)) before = BluePixels(held);
            Assert.True(before.Count > 100);
            await Eventually(() => sent.Any(m => m.Packet is { HoldProvisionalStaysInGeneration: true }));
            f.DeliverCompositionMessages();
            using var after = DrawComposition(f);
            var scaled = BluePixels(after);
            var scale = Math.Pow(2, f.Model.Snapshot.Camera.Zoom - source.Position.Zoom);
            Assert.Equal(160 + (before.X - 160) * scale, scaled.X, 0.75);
            Assert.Equal(160 + (before.Y - 160) * scale, scaled.Y, 0.75);
            Assert.InRange(scaled.Count, before.Count * scale * scale * 0.85, before.Count * scale * scale * 1.15);
        });

    // §6-6 and §6-4: a second wheel of the same gesture places the same stopped
    // frame again; the first provisional image never becomes the next
    // generation's held map, and the scale already drawn is kept in between.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaWheel_ASecondWheelPlacesTheSameFrameAndNeverPromotesTheFirst() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            var handler = f.Control.CompositionHandlerForTesting!;
            var (source, _, first, sent) = await StopInertiaWithWheel(f, 1);
            var firstPreview = sent.Single(m => m.Packet is { HoldProvisionalStaysInGeneration: true }).Packet!;
            f.DeliverCompositionMessages();
            using var firstDrawn = DrawComposition(f);
            sent.Clear();
            Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
            var second = f.Control.CompositionHoldGenerationForTesting;
            Assert.True(second > first);
            // Window (b): the next input is processed, its messages are not yet
            // delivered. The first provisional is still the compositor's
            // selection, still under its own right: it draws, no step back.
            using (var undelivered = DrawCompositionHoldingPosts(f)) Assert.Equal(firstDrawn.Pixels, undelivered.Pixels);
            // In the same UI turn as the new empty selection: the scale sent
            // last, under the new generation's right.
            var keep = Assert.Single(sent, m => m.Packet is { HoldProvisionalStaysInGeneration: true }).Packet!;
            Assert.Equal(second, keep.HoldProvisional);
            Assert.Equal(firstPreview.Position, keep.Position);
            f.DeliverCompositionMessages();
            Assert.NotEqual(firstPreview.Destination, handler.StandInForTesting!.Destination);
            Assert.Equal(source.Destination, handler.StandInForTesting.Destination);
            using (var between = DrawComposition(f)) Assert.Equal(firstDrawn.Pixels, between.Pixels);
            var camera = f.Model.Snapshot.Camera;
            await Eventually(() => sent.Any(m => m.Packet is { HoldProvisionalStaysInGeneration: true } p
                && p.Position.Zoom == camera.Zoom && p.HoldProvisional == second));
            Assert.Equal(2.5, camera.Zoom);
            var secondPreview = sent.Last(m => m.Packet is { HoldProvisionalStaysInGeneration: true }).Packet!;
            AssertPlacement(ExpectedInertiaWheelPlacement(source, camera), secondPreview.Destination);
            // The second placement was computed from the stopped frame itself,
            // never from the first placement.
            Assert.Same(f.Control.InertiaWheelSourcePacketForTesting, f.Control.InertiaWheelPlacementBaseForTesting);
            Assert.Equal(source.Destination, f.Control.InertiaWheelPlacementBaseForTesting!.Destination);
            Assert.Equal(source.Viewport, f.Control.InertiaWheelPlacementBaseForTesting.Viewport);
            f.DeliverCompositionMessages();
            using (var drawn = DrawComposition(f)) Assert.NotEqual(firstDrawn.Pixels, drawn.Pixels);
            Assert.Equal(camera, f.Control.InertiaWheelDrawnCameraForTesting);
        });

    // §6-7: at the zoom limit, a first wheel NoOp keeps the stopped frame; a
    // NoOp in the middle keeps the scale already drawn, by drawing, under the
    // new generation, never the unscaled frame or a blank.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaWheel_ContinuationNeverSelectsAnUnscaledIntermediateFrame() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            var handler = f.Control.CompositionHandlerForTesting!;
            var (_, _, first, sent) = await StopInertiaWithWheel(f, 1);
            f.DeliverCompositionMessages();
            using var expected = DrawComposition(f);
            sent.Clear();
            Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
            var generation = f.Control.CompositionHoldGenerationForTesting;
            Assert.True(generation > first);
            var transition = sent.First(m => m.HoldGeneration == generation);
            Assert.True(handler.Apply(transition));
            // Draw with only the first new-generation message applied. The
            // compositor need not wait for more messages from the UI.
            using var duringTransition = DrawCompositionHoldingPosts(f);
            Assert.Equal(expected.Pixels, duringTransition.Pixels);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaWheel_LimitNoOpBeforeFirstApplyStillPlacesTheInheritedCamera() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            f.Control.MaximumZoom = 2.25;
            var (_, firstInput, first, sent) = await StopInertiaWithWheel(f, 1, expectPreview: false);
            Assert.DoesNotContain(sent, m => m.Packet is { HoldProvisionalStaysInGeneration: true });
            Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
            var second = f.Control.CompositionHoldGenerationForTesting;
            Assert.True(second > first);
            Assert.Equal(2.25, f.Model.Snapshot.Camera.Zoom);
            Assert.Equal(firstInput, f.Model.Snapshot.InputOriginSequence); // second wheel was a NoOp
            await Eventually(() => f.Control.CompositionHoldConfirmedForTesting?.Camera.Zoom == 2.25);
            var placement = Assert.Single(sent, m =>
                m.Packet is { HoldProvisionalStaysInGeneration: true, HoldProvisional: var g } && g == second);
            Assert.Equal(2.25, placement.Packet!.Position.Zoom);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InertiaWheel_IncompleteFallbackCannotDisplaceLivePlacement(bool revoke) =>
        CheckInertiaWheel_IncompleteFallbackCannotDisplaceLivePlacement(revoke);

    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaWheel_InvalidationAtCandidateHandoffKeepsHoldUntilReplacement() =>
        CheckInertiaWheel_IncompleteFallbackCannotDisplaceLivePlacement(revoke: true, invalidateAtHandoff: true);

    private static Task CheckInertiaWheel_IncompleteFallbackCannotDisplaceLivePlacement(
        bool revoke, bool invalidateAtHandoff = false) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            // One source shows red geography; the other is ready but draws
            // white on the white background. Only the red tiles are delayed
            // after inertia. The marker is independent of the source tiles.
            var setup = CreateTwoSourcePixelContent(whiteCandidate: true);
            await using var f = await InertiaFixture.Create(content: setup.Content);
            f.Model.AddOverlay(new MapMarker("inertia-wheel", new LngLat(-30, 0), InertiaWheelBlue, 18));
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            try
            {
                var (_, _, first, sent) = await StopInertiaWithWheel(f, -1,
                    beforeWheel: setup.Sources[1].HoldAllTiles);
                f.DeliverCompositionMessages();
                using (DrawComposition(f)) { }
                sent.Clear();
                Assert.True(f.Control.ApplyWheelForTesting(-1, new Point(160, 160)));
                var generation = f.Control.CompositionHoldGenerationForTesting;
                Assert.True(generation > first);
                await Eventually(() => sent.Any(m => m.Packet is { HoldProvisionalStaysInGeneration: true } p
                    && p.HoldProvisional == generation && p.Position.Zoom == 1.5));
                f.DeliverCompositionMessages();
                var preview = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
                using var before = DrawComposition(f);
                Assert.Contains(SKColors.Lime, before.Pixels);
                Assert.True(BluePixels(before).Count > 0);
                var sync = 0;
                var captured = new List<CandidatePreviewCaptureResult>();
                f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;
                f.Control.CandidatePreviewCaptureResultForTesting = captured.Add;
                // Reproduce the existing offscreen/retired-pan fallback
                // condition without a dependency on the OS frame schedule.
                ControlField("_suppressRetainedFrameForPanPreview").SetValue(f.Control, 1);
                if (revoke) preview.HoldProvisionalEligibility!.Invalidate();
                var workerField = ControlField("_heldFrameAcquisition");
                AdapterFrameIdentity? issued = null;
                var acquiredPartial = false;
                for (var i = 0; i < 150; i++)
                {
                    // Do not let the headless dispatcher take the completed
                    // worker result before the test can examine its identity.
                    f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                    f.RenderWithoutDrawing();
                    f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                    var worker = workerField.GetValue(f.Control);
                    if (worker is not null
                        && worker.GetType().GetProperty("Task", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(worker) is Task task)
                    {
                        Assert.True(SpinWait.SpinUntil(() => task.IsCompleted, TimeSpan.FromSeconds(2)));
                        issued = (AdapterFrameIdentity?)worker.GetType()
                            .GetProperty("IssuedIdentity", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(worker);
                        if (issued is { IsComplete: false, Richness: > 0 })
                        {
                            acquiredPartial = true;
                            break;
                        }
                    }
                    await Task.Delay(10);
                }
                Assert.True(acquiredPartial, $"issued={issued}; gated={setup.Sources[1].GatedFetches}; worker starts={f.Control.HeldAcquisitionStartsForTesting}; hold={f.Control.CompositionHoldGenerationForTesting}; sync={sync}");
                Assert.True(setup.Sources[1].GatedFetches > 0);
                f.RenderWithoutDrawing();
                if (revoke)
                    await Eventually(() =>
                    {
                        f.RenderWithoutDrawing();
                        return captured.Any(result => result.Published);
                    });
                using var incomplete = DrawComposition(f);
                Assert.Equal(0, sync);
                var handler = f.Control.CompositionHandlerForTesting!;
                Assert.Equal(generation, handler.HoldTarget?.Generation);
                if (revoke)
                {
                    Assert.Contains(captured, r => r.Published);
                    Assert.False(f.Control.CompositionPacketForTesting!.HoldProvisionalStaysInGeneration);
                    Assert.DoesNotContain(SKColors.Lime, incomplete.Pixels);
                    Assert.Contains(SKColors.White, incomplete.Pixels);
                    Assert.True(BluePixels(incomplete).Count > 0);
                }
                else
                {
                    Assert.Empty(captured);
                    Assert.Same(preview, f.Control.CompositionPacketForTesting);
                    Assert.Equal(before.Pixels, incomplete.Pixels);
                }

                if (invalidateAtHandoff)
                {
                    var invalidated = false;
                    f.Control.BeforeCandidatePreviewHandoffForTesting = () =>
                    {
                        f.Control.BeforeCandidatePreviewHandoffForTesting = null;
                        var session = f.Adapter.SessionForTesting;
                        var sequence = session.InvalidationSequence;
                        session.QueueInvalidationForTesting(session.Generation);
                        Assert.True(SpinWait.SpinUntil(() => session.InvalidationSequence > sequence, TimeSpan.FromSeconds(2)));
                        invalidated = true;
                    };
                    f.RenderWithoutDrawing();
                    Assert.True(invalidated);
                    f.DeliverCompositionMessages();
                    Assert.Equal(generation, handler.HoldTarget?.Generation);
                    Assert.Null(f.Control.CompositionPacketForTesting);
                }

                f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() => f.Render() && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true }
                    && f.Control.AdapterAcceptedSnapshotForTesting?.Camera.Zoom == 1.5 && handler.HoldTarget is null);
                Assert.Contains(sent, m => m.Packet?.HoldReplacement?.Generation == generation);
                using var formal = DrawComposition(f);
                Assert.True(BluePixels(formal).Count > 0);
            }
            finally { setup.Sources[1].ReleaseHeldTile(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("first")]
    [InlineData("middle")]
    public Task InertiaWheel_ANoOpAtTheLimitNeverGoesBackOrBlank(string when) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            f.Control.MaximumZoom = when == "first" ? 2 : 2.25;
            // Finish the range-only Apply before starting the input hold it could otherwise end.
            var rangeRevision = f.Model.Snapshot.Revision;
            await Eventually(() => f.Adapter.LastSuccessfullyAppliedSnapshot?.Revision == rangeRevision
                && f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Revision == rangeRevision);
            var handler = f.Control.CompositionHandlerForTesting!;
            var (source, input, generation, sent) = await StopInertiaWithWheel(f, 1, expectPreview: when == "middle");
            if (when == "first")
            {
                using var held = DrawComposition(f);
                for (var i = 0; i < 10; i++) { await Task.Delay(20); f.DeliverCompositionMessages(); }
                Assert.Equal(2, f.Model.Snapshot.Camera.Zoom);
                Assert.DoesNotContain(sent, m => m.Packet is { HoldProvisionalStaysInGeneration: true });
                Assert.Equal(generation, handler.HoldTarget?.Generation);
                using var still = DrawComposition(f);
                Assert.Equal(held.Pixels, still.Pixels);
                Assert.Contains(still.Pixels, c => c != InjectedSkiaFeature.Sentinel);
                return;
            }
            f.DeliverCompositionMessages();
            // Window (a): the first provisional actually drew, but the UI has
            // not received that notification yet.
            using var drawnFirst = DrawCompositionHoldingPosts(f);
            Assert.Null(f.Control.InertiaWheelDrawnCameraForTesting);
            var revision = f.Model.Snapshot.Revision;
            sent.Clear();
            Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
            var second = f.Control.CompositionHoldGenerationForTesting;
            Assert.True(second > generation);
            // Re-placed at the camera sent last, in the same UI turn.
            Assert.Contains(sent, m => m.Packet is { HoldProvisionalStaysInGeneration: true } p
                && p.HoldProvisional == second && p.Position.Zoom == 2.25);
            // Window (b): before those messages reach the compositor.
            using (var undelivered = DrawCompositionHoldingPosts(f)) Assert.Equal(drawnFirst.Pixels, undelivered.Pixels);
            f.DrawAndDispatchPosts();
            f.DeliverCompositionMessages();
            using (var between = DrawComposition(f)) Assert.Equal(drawnFirst.Pixels, between.Pixels);
            for (var i = 0; i < 10; i++) { await Task.Delay(20); f.DeliverCompositionMessages(); }
            Assert.Equal(revision, f.Model.Snapshot.Revision); // really a NoOp
            Assert.Equal(second, handler.HoldTarget?.Generation);
            Assert.Equal(source.Destination, handler.StandInForTesting!.Destination);
            using var after = DrawComposition(f);
            Assert.Equal(drawnFirst.Pixels, after.Pixels);
            Assert.All(sent.Where(m => m.Packet is { HoldProvisionalStaysInGeneration: true }),
                m => Assert.Equal(2.25, m.Packet!.Position.Zoom));
        });

    // §6-9: the UI's borrow returns at budget reclaim, also while a draw holds
    // a reference; the selected provisional is not drawn again and the
    // reservation finally goes down.
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1d)]
    [InlineData(-1d)]
    public Task InertiaWheel_ReclaimReturnsTheBorrowAndTheSelectedPreview(double delta) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            var budget = (RetainedImageBudget)typeof(MapControl).GetField("_separatedImageBudget",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Control)!;
            var (source, _, _, sent) = await StopInertiaWithWheel(f, delta);
            long reserved;
            using (var lease = source.Images.TryAcquire()) reserved = lease!.Value.ImageReservation!.Pixels;
            f.DeliverCompositionMessages();
            using (DrawComposition(f)) { }
            Assert.True(f.Control.HasInertiaWheelSourceForTesting);
            var before = budget.Used;
            using (var feature = new InjectedSkiaFeature(320, 320, 1))
            {
                feature.BeforeCanvas = () => budget.ReclaimOptionalTouchDraw!();
                f.DrawWithoutPosts(feature);
            }
            Assert.False(f.Control.HasInertiaWheelSourceForTesting);
            await Eventually(() =>
            {
                f.DeliverCompositionMessages();
                return budget.Used <= before - reserved;
            });
            // The provisional image is no longer selected anywhere.
            Assert.False(f.Control.CompositionPacketForTesting is { HoldProvisionalStaysInGeneration: true });
            Assert.DoesNotContain(sent.Skip(sent.FindLastIndex(m => m.Packet is { HoldProvisionalStaysInGeneration: true }) + 1),
                m => m.Packet is { HoldProvisionalStaysInGeneration: true });
        });

    // §6-9: other inputs, the formal frame and termination return the borrow.
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("press")]
    [InlineData("formal")]
    [InlineData("dispose")]
    public Task InertiaWheel_TheBorrowReturnsWhenItsHoldEnds(string end) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = await CreateInertiaWheelFixture();
            try
            {
                await StopInertiaWithWheel(f, 1);
                Assert.True(f.Control.HasInertiaWheelSourceForTesting);
                switch (end)
                {
                    case "press":
                        // A press sends no input; its first move does.
                        f.Window.MouseDown(new Point(160, 160), MouseButton.Left);
                        f.Clock.Advance(20);
                        f.Window.MouseMove(new Point(190, 160));
                        Assert.False(f.Control.HasInertiaWheelSourceForTesting);
                        f.Window.MouseUp(new Point(190, 160), MouseButton.Left);
                        break;
                    case "formal":
                        f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                        await Eventually(() =>
                        {
                            f.Render();
                            f.DeliverCompositionMessages();
                            f.DrawAndDispatchPosts();
                            return !f.Control.HasInertiaWheelSourceForTesting;
                        });
                        Assert.Equal(0, f.Control.CompositionHoldGenerationForTesting);
                        break;
                    case "dispose":
                        await f.DisposeAsync();
                        Assert.False(f.Control.HasInertiaWheelSourceForTesting);
                        f = null;
                        break;
                }
            }
            finally { if (f is not null) await f.DisposeAsync(); }
        });

    // P2-3: a reclaim exactly before or after a placement's right registers.
    // Before: nothing is sent and the borrow returns once. After: the image is
    // sent under a right the reclaim already revoked, so it never draws. Either
    // way the reservation returns and the formal frame then ends the hold.
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public Task InertiaWheel_ReclaimAroundRegistrationNeverLeavesADrawableBorrow(string when) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            var budget = (RetainedImageBudget)typeof(MapControl).GetField("_separatedImageBudget",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Control)!;
            var reclaimed = 0;
            f.Control.InertiaWheelRegistrationForTesting = step =>
            {
                if (step == when && reclaimed++ == 0) budget.ReclaimOptionalTouchDraw!();
            };
            var released = 0;
            budget.Released += () => released++;
            var (source, _, _, sent) = await StopInertiaWithWheel(f, 1, expectPreview: false);
            long reserved;
            using (var lease = source.Images.TryAcquire()) reserved = lease!.Value.ImageReservation!.Pixels;
            var used = budget.Used;
            await Eventually(() => reclaimed == 1);
            Assert.False(f.Control.HasInertiaWheelSourceForTesting);
            var placements = sent.Where(m => m.Packet is { HoldProvisionalStaysInGeneration: true }).ToList();
            if (when == "before") Assert.Empty(placements);
            else Assert.Single(placements);
            f.DeliverCompositionMessages();
            using (var feature = new InjectedSkiaFeature(320, 320, 1))
            {
                f.DrawWithoutPosts(feature);
                using var bitmap = feature.Snapshot();
                // Never the placed (scaled) image: at most the plain fallback.
                Assert.False(f.Control.CompositionPacketForTesting is { HoldProvisionalStaysInGeneration: true } p
                    && p.HoldProvisionalEligibility?.IsEligible == true);
                // The reclaim also released the stand-in: nothing at all may
                // draw, in particular not the placed image.
                Assert.All(bitmap.Pixels, c => Assert.Equal(InjectedSkiaFeature.Sentinel, c));
            }
            await Eventually(() =>
            {
                f.DeliverCompositionMessages();
                return budget.Used <= used - reserved;
            });
            Assert.True(released > 0);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            var camera = f.Model.Snapshot.Camera;
            await Eventually(() =>
            {
                f.Render();
                f.DeliverCompositionMessages();
                f.DrawAndDispatchPosts();
                return f.Control.AdapterAcceptedSnapshotForTesting?.Camera == camera
                    && f.Control.CompositionHoldGenerationForTesting == 0;
            });
        });

    // Review item 4: while the source serves the hold, redraws of the control
    // keep the placed image selected (the pre-drag accepted frame is not resent
    // over it); the formal frame of the confirmed camera still ends the hold.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaWheel_RedrawsKeepThePlacedImageUntilTheFormalFrame() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            var (_, _, generation, _) = await StopInertiaWithWheel(f, 1);
            for (var i = 0; i < 5; i++)
            {
                f.Render();
                f.DeliverCompositionMessages();
                f.DrawAndDispatchPosts();
                Assert.True(f.Control.CompositionPacketForTesting is { HoldProvisionalStaysInGeneration: true });
                Assert.Equal(generation, f.Control.CompositionHoldGenerationForTesting);
            }
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            var camera = f.Model.Snapshot.Camera;
            await Eventually(() =>
            {
                f.Render();
                f.DeliverCompositionMessages();
                f.DrawAndDispatchPosts();
                return f.Control.CompositionHoldGenerationForTesting == 0;
            });
            Assert.Equal(camera, f.Control.AdapterAcceptedSnapshotForTesting?.Camera);
            Assert.False(f.Control.CompositionPacketForTesting is { HoldProvisionalStaysInGeneration: true });
        });

    // Re-review P2-1: a drawn inertia wheel provisional never becomes a touch
    // raster, neither from the compositor's last whole draw nor from the UI's
    // drawn selection.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaWheel_TheDrawnProvisionalNeverPassesToTouch() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            var handler = f.Control.CompositionHandlerForTesting!;
            await StopInertiaWithWheel(f, 1);
            f.DeliverCompositionMessages();
            using (DrawComposition(f)) { }
            var selected = f.Control.CompositionPacketForTesting!;
            Assert.True(selected.HoldProvisionalStaysInGeneration);
            Assert.NotNull(f.Control.InertiaWheelDrawnCameraForTesting); // it really drew
            var kept = handler.BorrowLastTouchDraw(packet => packet);
            Assert.False(kept is { HoldProvisionalStaysInGeneration: true });
            var borrow = typeof(MapControl).GetMethod("BorrowTouchRaster", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var raster = (PresentationPacket?)borrow.Invoke(f.Control, [selected, f.Adapter.SnapshotForTesting!]);
            Assert.Null(raster);
        });

    // Re-review P2-2: the hold's end is handled on the UI before the reclaim
    // reaches the source (the source is already gone): the selected provisional
    // is still retired, its reservation returns, and the formal frame follows.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaWheel_ReclaimAfterTheHoldEndedStillRetiresTheSelection() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await CreateInertiaWheelFixture();
            var budget = (RetainedImageBudget)typeof(MapControl).GetField("_separatedImageBudget",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Control)!;
            var handler = f.Control.CompositionHandlerForTesting!;
            var (source, _, _, _) = await StopInertiaWithWheel(f, 1);
            long reserved;
            using (var lease = source.Images.TryAcquire()) reserved = lease!.Value.ImageReservation!.Pixels;
            f.DeliverCompositionMessages();
            using var placed = DrawComposition(f);
            var used = budget.Used;
            // The compositor's hold-end notice first: the UI ends the hold and
            // returns the source before any reclaim of it.
            handler.ReleaseStandIn();
            f.DrawAndDispatchPosts();
            Assert.False(f.Control.HasInertiaWheelSourceForTesting);
            Assert.Equal(0, f.Control.CompositionHoldGenerationForTesting);
            Assert.True(f.Control.CompositionPacketForTesting is { HoldProvisionalStaysInGeneration: true });
            budget.ReclaimOptionalTouchDraw!();
            await Eventually(() =>
            {
                f.DeliverCompositionMessages();
                return budget.Used <= used - reserved;
            });
            Assert.False(f.Control.CompositionPacketForTesting is { HoldProvisionalStaysInGeneration: true });
            using (var after = new InjectedSkiaFeature(320, 320, 1))
            {
                f.DrawWithoutPosts(after);
                using var bitmap = after.Snapshot();
                Assert.NotEqual(placed.Pixels, bitmap.Pixels);
            }
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            var camera = f.Model.Snapshot.Camera;
            await Eventually(() =>
            {
                f.Render();
                f.DeliverCompositionMessages();
                f.DrawAndDispatchPosts();
                return f.Control.AdapterAcceptedSnapshotForTesting?.Camera == camera
                    && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
            });
            using var formal = DrawComposition(f);
            Assert.Contains(formal.Pixels, c => c != InjectedSkiaFeature.Sentinel);
        });

    // P2-2: only a stopped frame covering the whole viewport is a source.
    [Fact]
    public void InertiaWheel_OnlyAWholeViewportRasterIsASource()
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64))!;
        surface.Canvas.Clear(SKColors.Red);
        var viewport = new ViewportSnapshot(new CameraState(default, 2, 0, Insets.Zero), new ViewportMetrics(new SizeD(32, 32), 1));
        var preview = PanPreviewImage.CreateForTesting(surface.Snapshot(), viewport);
        var images = PresentationImages.TryCreate(preview)!;
        preview.Dispose();
        try
        {
            var credit = new AttributionSnapshot(0, new AttributionResolution(AttributionComplianceState.Resolved, [], [], []));
            var packet = new PresentationPacket(new(1, 1), new(images), new(0, 0, 64, 64), new(-16, -16, 64, 64),
                viewport, null, credit, new(default, 2, new SizeD(32, 32), 1));
            Assert.True(MapControl.IsWholeViewportSource(packet, images));
            Assert.False(MapControl.IsWholeViewportSource(packet with { Destination = new(4, -16, 64, 64) }, images));
            Assert.False(MapControl.IsWholeViewportSource(packet with { Destination = new(-16, -16, 40, 64) }, images));
            Assert.False(MapControl.IsWholeViewportSource(packet, PresentationImages.CreateBackground()));
        }
        finally { images.Dispose(); }
    }
}

public sealed partial class PresentationHandlerTests
{
    // §6-4: the provisional image of the wheel that stopped inertia never
    // becomes the next generation's held map; another provisional image
    // (inertia, pan) still does, as before.
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OnlyTheInertiaWheelProvisionalStaysInItsGeneration(bool inertiaWheel) => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var released = new List<long>();
        var handler = HoldHandler(released);
        var a = Packet(1, MapA, OverlayA);
        var b = Packet(3, MapB, OverlayA) with { Overlay = a.Overlay };
        var right = new PanPreviewDisplayEligibility();
        try
        {
            handler.Apply(new PresentationMessage(a.Stamp, a));
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(HoldEmpty(2, Hold(1, a)));
            var provisional = b with { HoldProvisional = 1, HoldProvisionalEligibility = right,
                HoldProvisionalStaysInGeneration = inertiaWheel };
            handler.Apply(InHold(provisional, 1));
            AssertPixels(handler, MapB, OverlayA);
            Assert.Empty(released);
            handler.Apply(HoldEmpty(4, Hold(2, a)));
            right.Invalidate();
            if (inertiaWheel)
            {
                AssertPixels(handler, MapA, OverlayA);
            }
            else AssertPixels(handler, MapB, OverlayA);
            Assert.Equal(2, handler.HoldTarget?.Generation);
        }
        finally { a.Images.Close(); b.Images.Close(); }
        return Task.CompletedTask;
    });

    // P2-2: with no hold, or with a hold of another generation, the inertia
    // wheel's provisional image is never drawn as an ordinary packet.
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("no-hold")]
    [InlineData("other-generation")]
    public Task TheInertiaWheelProvisionalNeverDrawsOutsideItsGeneration(string state) => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var released = new List<long>();
        var handler = HoldHandler(released);
        var a = Packet(1, MapA, OverlayA);
        var b = Packet(3, MapB, OverlayA) with { Overlay = a.Overlay };
        var right = new PanPreviewDisplayEligibility();
        try
        {
            handler.Apply(new PresentationMessage(a.Stamp, a));
            AssertPixels(handler, MapA, OverlayA);
            if (state == "other-generation") handler.Apply(HoldEmpty(2, Hold(2, a)));
            var provisional = b with { HoldProvisional = 1, HoldProvisionalEligibility = right,
                HoldProvisionalStaysInGeneration = true };
            handler.Apply(InHold(provisional, state == "other-generation" ? 2 : 0));
            if (state == "no-hold")
            {
                AssertBlank(handler);
                Assert.Null(handler.HitEvidence);
                // Not counted as a whole draw: a later hold does not borrow it.
                handler.Apply(HoldEmpty(4, Hold(3, a)));
                Assert.Null(handler.StandInForTesting);
            }
            else AssertPixels(handler, MapA, OverlayA);
        }
        finally { a.Images.Close(); b.Images.Close(); }
        return Task.CompletedTask;
    });
}
