using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

// Compositor side of the input hold (stage 6 restore fix, impl-design.md 5th).
public sealed partial class PresentationHandlerTests
{
    private static readonly SizeD HoldSize = new(64, 64);

    private static PresentationHoldTarget Hold(long generation, PresentationPacket basis, WorldXY? center = null,
        double? zoom = null) => new(generation, basis.Overlay!, HoldSize, 1, center, zoom);

    private static PresentationMessage HoldEmpty(int revision, PresentationHoldTarget hold) =>
        new(new(revision, revision), null) { Hold = hold, HoldGeneration = hold.Generation };

    private static PresentationMessage InHold(PresentationPacket packet, long generation) =>
        new(packet.Stamp, packet) { HoldGeneration = generation };

    private static PresentationPacket Mark(PresentationPacket packet, long generation) =>
        packet with { HoldReplacement = new PresentationHoldReplacement(generation, packet.Position.Center, packet.Position.Zoom) };

    private static PresentationHandler HoldHandler(List<long> released)
    {
        var handler = new PresentationHandler(_ => { }) { PostForTesting = action => action() };
        handler.OnHoldReleased = released.Add;
        return handler;
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task HoldKeepsLastDrawnMapUntilAQualifiedReplacementActuallyDrawsWhole() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var released = new List<long>();
        var handler = HoldHandler(released);
        var a = Packet(1, MapA, OverlayA);
        var stale = Packet(3, MapB, OverlayA) with { Overlay = a.Overlay };
        var wrongGeneration = Mark(Packet(4, MapB, OverlayA) with { Overlay = a.Overlay }, 7);
        var replacement = Mark(Packet(5, MapB, OverlayA) with { Overlay = a.Overlay }, 1);
        try
        {
            handler.Apply(new PresentationMessage(a.Stamp, a));
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(HoldEmpty(2, Hold(1, a)));
            // An empty input selection keeps the last drawn map.
            AssertPixels(handler, MapA, OverlayA);
            // A drawable but unqualified packet (old placement, preview) does not overwrite it.
            handler.Apply(InHold(stale, 1));
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(InHold(wrongGeneration, 1));
            AssertPixels(handler, MapA, OverlayA);
            // Adoption alone is not replacement.
            handler.Apply(InHold(replacement, 1));
            Assert.Empty(released);
            Assert.NotNull(handler.HoldTarget);
            // A dirty-clip draw of the replacement neither releases the hold
            // nor replaces the held map.
            using (var partial = SKSurface.Create(new SKImageInfo(64, 64))!)
            {
                partial.Canvas.ClipRect(SKRect.Create(0, 0, 32, 64));
                Assert.True(handler.Render(partial.Canvas));
            }
            Assert.Empty(released);
            Assert.Equal(a.Stamp, handler.StandInForTesting!.Stamp);
            AssertPixels(handler, MapB, OverlayA);
            Assert.Equal([1L], released);
            Assert.Null(handler.HoldTarget);
            Assert.False(handler.HasStandIn); // nothing stays pinned after the hold
        }
        finally { a.Images.Close(); stale.Images.Close(); wrongGeneration.Images.Close(); replacement.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task HeldDrawLeavesNoHitEvidence() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var handler = HoldHandler([]);
        var a = Packet(1, MapA, OverlayA);
        var ticket = new DisplayedHitTicket(handler.HitEpoch, true);
        a = a with { HitTicket = ticket };
        ticket.Bind(a);
        var stale = Packet(3, MapB, OverlayA) with { Overlay = a.Overlay };
        try
        {
            handler.Apply(new PresentationMessage(a.Stamp, a));
            AssertPixels(handler, MapA, OverlayA);
            Assert.NotNull(handler.HitEvidence);
            handler.Apply(HoldEmpty(2, Hold(1, a)));
            handler.Apply(InHold(stale, 1));
            AssertPixels(handler, MapA, OverlayA);
            Assert.Null(handler.HitEvidence);
        }
        finally { a.Images.Close(); stale.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task NonInputInvalidationEndOrContentChangeDropsTheHeldMap() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var released = new List<long>();
        var handler = HoldHandler(released);
        var a = Packet(1, MapA, OverlayA);
        var other = Packet(4, MapB, OverlayB);
        var source = other.Overlay!;
        var content = D1PresentationAdapterTests.CreateBackgroundFillContent("#000000");
        other = other with { Overlay = MapSnapshot.Create(source.Revision, source.IsRunning, source.Camera,
            source.Viewport, content, source.VisibleSourceIds, source.Attribution, source.Overlays) };
        try
        {
            handler.Apply(new PresentationMessage(a.Stamp, a));
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(new PresentationMessage(new(2, 2), null)); // non-input empty
            AssertBlank(handler);
            Assert.False(handler.HasStandIn);
            // A later hold cannot revive the dropped pixels.
            handler.Apply(HoldEmpty(3, Hold(1, a)));
            AssertBlank(handler);

            var b = Packet(5, MapA, OverlayA) with { Overlay = a.Overlay };
            handler.Apply(new PresentationMessage(b.Stamp, b));
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(HoldEmpty(6, Hold(2, b)));
            AssertPixels(handler, MapA, OverlayA);
            var markerOnly = Packet(7, MapA, OverlayB);
            handler.Apply(InHold(markerOnly, 2));
            Assert.True(handler.HasStandIn);
            Assert.DoesNotContain(2L, released);
            AssertPixels(handler, MapA, OverlayA);
            var changed = other with { Stamp = new(8, 8) };
            handler.Apply(InHold(changed, 2));
            Assert.Contains(2L, released);
            Assert.False(handler.HasStandIn);
            AssertPixels(handler, MapB, OverlayB);
            b.Images.Close();
        }
        finally { a.Images.Close(); other.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task NothingIsPinnedOutsideAHoldAndReclaimClosesAdmissionNow() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var released = new List<long>();
        var handler = HoldHandler(released);
        var a = Packet(1, MapA, OverlayA);
        try
        {
            handler.Apply(new PresentationMessage(a.Stamp, a));
            AssertPixels(handler, MapA, OverlayA);
            Assert.False(handler.HasStandIn); // an ordinary draw pins nothing
            handler.Apply(HoldEmpty(2, Hold(1, a)));
            Assert.True(handler.HasStandIn);
            handler.ReleaseStandIn();          // budget reclaim / terminal
            Assert.False(handler.HasStandIn);
            Assert.Equal([1L], released);
            AssertBlank(handler);
            handler.Apply(HoldEmpty(3, Hold(2, a)));
            AssertBlank(handler);              // nothing to revive
        }
        finally { a.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task WheelHandoffIsBoundToItsInertiaGateAndWheelAndEndsAtTermination() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var handler = HoldHandler([]);
        var a = Packet(1, MapA, OverlayA);
        var gate = new PanPreviewDisplayEligibility();
        var otherGate = new PanPreviewDisplayEligibility();
        otherGate.Invalidate();
        var inertia = Packet(2, MapA, OverlayA) with { Overlay = a.Overlay, DrawEligibility = gate };
        var refused = Packet(3, MapB, OverlayA) with { Overlay = a.Overlay, DrawEligibility = gate };
        var unrelated = Packet(4, MapB, OverlayA) with { Overlay = a.Overlay, DrawEligibility = otherGate };
        var drawnLater = Packet(9, MapA, OverlayA) with { Overlay = a.Overlay };
        var drawnLast = Packet(12, MapA, OverlayA) with { Overlay = a.Overlay };
        try
        {
            handler.Apply(new PresentationMessage(inertia.Stamp, inertia));
            AssertPixels(handler, MapA, OverlayA);
            gate.Invalidate(() => handler.ReserveWheelHandoff(inertia, gate, 5)); // inside the gate
            Assert.True(handler.HasWheelHandoffForTesting);
            // The revoked inertia selection itself: covered by its own handoff.
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(new PresentationMessage(refused.Stamp, refused));
            AssertPixels(handler, MapA, OverlayA);
            // Another revoked packet, not of this inertia gate: never covered.
            handler.Apply(new PresentationMessage(unrelated.Stamp, unrelated));
            AssertBlank(handler);
            // A hold of another wheel chain does not consume it, and drops it.
            handler.Apply(HoldEmpty(5, Hold(1, a) with { HandoffToken = 6 }));
            Assert.False(handler.HasWheelHandoffForTesting);
            AssertBlank(handler);

            var gate2 = new PanPreviewDisplayEligibility();
            var inertia2 = drawnLater with { Stamp = new(9, 9), DrawEligibility = gate2 };
            handler.Apply(new PresentationMessage(inertia2.Stamp, inertia2));
            AssertPixels(handler, MapA, OverlayA);
            gate2.Invalidate(() => handler.ReserveWheelHandoff(inertia2, gate2, 7));
            var revoked2 = refused with { Stamp = new(10, 10), DrawEligibility = gate2 };
            handler.Apply(new PresentationMessage(revoked2.Stamp, revoked2));
            handler.Apply(HoldEmpty(11, Hold(2, a) with { HandoffToken = 7 })); // its own wheel adopts it
            AssertPixels(handler, MapA, OverlayA);

            // Budget reclaim closes a pending handoff too.
            var gate4 = new PanPreviewDisplayEligibility();
            gate4.Invalidate(() => handler.ReserveWheelHandoff(drawnLast, gate4, 9));
            Assert.True(handler.HasWheelHandoffForTesting);
            handler.ReleaseStandIn();
            Assert.False(handler.HasWheelHandoffForTesting);

            // Termination is a latch: no later handoff, hold or borrow restarts it.
            handler.CloseForTerminal();
            Assert.False(handler.HasStandIn);
            var gate3 = new PanPreviewDisplayEligibility();
            gate3.Invalidate(() => handler.ReserveWheelHandoff(drawnLast, gate3, 8));
            Assert.False(handler.HasWheelHandoffForTesting);
            handler.Apply(new PresentationMessage(drawnLast.Stamp, drawnLast));
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(HoldEmpty(13, Hold(3, a)));
            Assert.False(handler.HasStandIn);
            AssertBlank(handler);
        }
        finally
        {
            a.Images.Close(); inertia.Images.Close(); refused.Images.Close(); unrelated.Images.Close();
            drawnLater.Images.Close(); drawnLast.Images.Close();
        }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task AProvisionalImageForTheHoldShowsWithoutEvidenceOrRelease() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var released = new List<long>();
        var handler = HoldHandler(released);
        var a = Packet(1, MapA, OverlayA);
        var right = new PanPreviewDisplayEligibility();
        var provisional = Packet(3, MapB, OverlayA) with
        {
            Overlay = a.Overlay, HoldProvisional = 1, HoldProvisionalEligibility = right,
        };
        var ticket = new DisplayedHitTicket(handler.HitEpoch, true);
        provisional = provisional with { HitTicket = ticket };
        ticket.Bind(provisional);
        var otherHold = Packet(4, MapB, OverlayB) with
        {
            Overlay = a.Overlay, HoldProvisional = 9, HoldProvisionalEligibility = new PanPreviewDisplayEligibility(),
        };
        var unproven = Packet(5, MapB, OverlayB) with { Overlay = a.Overlay, HoldProvisional = 1 };
        try
        {
            handler.Apply(new PresentationMessage(a.Stamp, a));
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(HoldEmpty(2, Hold(1, a)));
            handler.Apply(InHold(provisional, 1));
            AssertPixels(handler, MapB, OverlayA);
            Assert.Null(handler.HitEvidence);
            Assert.Empty(released);
            Assert.NotNull(handler.HoldTarget);
            right.Invalidate();                      // its proving right is revoked
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(InHold(otherHold, 1));     // made for another hold: not provisional here
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(InHold(unproven, 1));      // a mark without a proving right is not enough
            AssertPixels(handler, MapA, OverlayA);
        }
        finally { a.Images.Close(); provisional.Images.Close(); otherHold.Images.Close(); unproven.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ReapplyingHoldCannotBorrowRevokedProvisionalPixels() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var released = new List<long>();
        var handler = HoldHandler(released);
        var a = Packet(1, MapA, OverlayA);
        var right = new PanPreviewDisplayEligibility();
        var provisional = Packet(3, MapB, OverlayA) with
        {
            Overlay = a.Overlay, HoldProvisional = 1, HoldProvisionalEligibility = right,
        };
        try
        {
            handler.Apply(new PresentationMessage(a.Stamp, a));
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(HoldEmpty(2, Hold(1, a)));
            handler.Apply(InHold(provisional, 1));
            AssertPixels(handler, MapB, OverlayA);
            right.Invalidate();
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(HoldEmpty(4, Hold(1, a)));
            AssertPixels(handler, MapA, OverlayA);
            Assert.Empty(released);
        }
        finally { a.Images.Close(); provisional.Images.Close(); }
        return Task.CompletedTask;
    });

    // impl-design.md P2-3: the held map moves map-only to the hold camera only
    // when the moved raster still covers the viewport; otherwise it stays put.
    [Trait("Category", "E2E")]
    [Fact]
    public Task HeldMapMovesMapOnlyWhenTheMovedRasterCoversTheViewport() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var handler = HoldHandler([]);
        var wide = SplitPacket(1, 128, new(32, 32, 64, 64), overlays: false);
        var tight = SplitPacket(5, 64, new(0, 0, 64, 64), overlays: false);
        var baked = SplitPacket(9, 128, new(32, 32, 64, 64), overlays: true);
        try
        {
            var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, 12));
            var east = new WorldXY(Position.Center.X + 10 * resolution, Position.Center.Y);

            handler.Apply(new PresentationMessage(wide.Stamp, wide));
            Assert.Equal(SKColors.Red, Pixel(handler, 25));          // boundary at x=32
            handler.Apply(HoldEmpty(2, Hold(1, wide, east, 12)));
            Assert.Equal(SKColors.Blue, Pixel(handler, 25));         // moved 10px left
            handler.Apply(HoldEmpty(3, Hold(2, wide, east, 12.25)));
            Assert.Equal(SKColors.Red, Pixel(handler, 25));          // zoom differs: fixed fallback

            handler.Apply(new PresentationMessage(tight.Stamp, tight));
            Assert.Equal(SKColors.Red, Pixel(handler, 25));
            handler.Apply(HoldEmpty(6, Hold(3, tight, east, 12)));
            Assert.Equal(SKColors.Red, Pixel(handler, 25));          // would not cover: fixed

            handler.Apply(new PresentationMessage(baked.Stamp, baked));
            Assert.Equal(SKColors.Red, Pixel(handler, 25));          // only a drawn selection can be held
            handler.Apply(HoldEmpty(10, Hold(4, baked, east, 12)));
            Assert.Equal(SKColors.Red, Pixel(handler, 25));          // overlays baked in a preview: fixed
        }
        finally { wide.Images.Close(); tight.Images.Close(); baked.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DragHoldScalesTheHeldTileSubregionsAtTheirOriginalRasterZoom() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var tile = new TilePlacement(new TileId(11, 1024, 1024), 0);
        var layout = new TileSubregionLayout(12, 11, 1, 0, 0);
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(128, 128), new TileGeometryContext(tile, 512));
        using var bitmap = new SKBitmap(layout.PixelWidth, layout.PixelHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        bitmap.Erase(SKColors.Red);
        using var image = new SharedTileImage(SKImage.FromBitmap(bitmap));
        using var scene = SkiaTileImageScene.TryCreateSubregions([new(image.Acquire(), tile, layout)], new TileSceneBudget())!;
        var handler = HoldHandler([]);
        var basis = SplitPacket(1, 64, new(0, 0, 64, 64), overlays: false);
        var packet = basis with
        {
            Images = new(PresentationImages.Create(scene)),
            Position = Position with { Center = center },
            Viewport = new(new CameraState(center, 12, 0, Insets.Zero), basis.Viewport.Metrics),
        };
        try
        {
            handler.Apply(new PresentationMessage(packet.Stamp, packet));
            Assert.Equal(SKColors.Red, Pixel(handler, 2));
            var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, 12));
            var east = new WorldXY(center.X + 20 * resolution, center.Y);
            handler.Apply(HoldEmpty(2, Hold(1, packet, east, 11) with { FollowsDrag = true }));
            Assert.Equal(SKColors.White, Pixel(handler, 2, y: 32));
            Assert.Equal(SKColors.Red, Pixel(handler, 20, y: 32));
            Assert.Equal(SKColors.White, Pixel(handler, 50, y: 32));
        }
        finally { handler.ReleaseStandIn(); packet.Images.Close(); basis.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DragHoldDrawsRasterPaddingAfterTheOriginalCropLeavesTheViewport() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var handler = HoldHandler([]);
        var packet = SplitPacket(1, 128, new(32, 32, 64, 64), overlays: false);
        try
        {
            handler.Apply(new PresentationMessage(packet.Stamp, packet));
            Assert.Equal(SKColors.Red, Pixel(handler, 12));
            var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, Position.Zoom));
            var east = new WorldXY(Position.Center.X + 72 * resolution, Position.Center.Y);
            handler.Apply(HoldEmpty(2, Hold(1, packet, east, Position.Zoom) with { FollowsDrag = true }));
            Assert.Equal(SKColors.Blue, Pixel(handler, 12));
            Assert.Equal(SKColors.White, Pixel(handler, 28));
        }
        finally { handler.ReleaseStandIn(); packet.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DragHoldKeepsGreaterCoverageThanALateSingle() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var handler = HoldHandler([]);
        var packet = SplitPacket(1, 64, new(0, 0, 64, 64), overlays: false);
        var late = SplitPacket(3, 64, new(0, 0, 64, 64), overlays: false);
        try
        {
            handler.Apply(new PresentationMessage(packet.Stamp, packet));
            Assert.Equal(SKColors.Red, Pixel(handler, 2));
            var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, Position.Zoom));
            var east = new WorldXY(Position.Center.X + 8 * resolution, Position.Center.Y);
            var target = new ViewportSnapshot(new CameraState(east, Position.Zoom, 0, Insets.Zero), packet.Viewport.Metrics);
            handler.Apply(HoldEmpty(2, Hold(1, packet, east, Position.Zoom) with { FollowsDrag = true }));
            // Held raster covers x=0..56. The late raster overlaps only x=56..64.
            var lateCenter = new WorldXY(east.X + 56 * resolution, east.Y);
            late = late with { Viewport = new(new CameraState(lateCenter, Position.Zoom, 0, Insets.Zero), late.Viewport.Metrics) };
            handler.SetLateSingle(new(late, (1, 1)), target);
            Assert.Equal(SKColors.Red, Pixel(handler, 2));
            Assert.Equal(SKColors.White, Pixel(handler, 60));
        }
        finally { handler.SetLateSingle(null); handler.ReleaseStandIn(); late.Images.Close(); packet.Images.Close(); }
        return Task.CompletedTask;
    });

    private static PresentationPacket SplitPacket(int revision, int size, PresentationRect source, bool overlays)
    {
        var scale = size / 64.0;
        var viewport = new ViewportSnapshot(new CameraState(Position.Center, Position.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(64 * scale, 64 * scale), 1));
        using var surface = SKSurface.Create(new SKImageInfo(size, size))!;
        using (var paint = new SKPaint { Color = SKColors.Red })
            surface.Canvas.DrawRect(0, 0, size / 2f, size, paint);
        using (var paint = new SKPaint { Color = SKColors.Blue })
            surface.Canvas.DrawRect(size / 2f, 0, size / 2f, size, paint);
        var preview = PanPreviewImage.CreateForTesting(surface.Snapshot(), viewport);
        var images = PresentationImages.TryCreate(preview)!;
        preview.Dispose();
        var attribution = new AttributionSnapshot(0, new AttributionResolution(AttributionComplianceState.Resolved,
            [], [], []));
        MapOverlay[] list = overlays ? [new MapMarker("marker", new LngLat(0, 0), OverlayA)] : [];
        var snapshot = MapSnapshot.Create(0, true, new MapCamera(new LngLat(0, 0), 12), new MapViewport(64, 64, 1),
            null, [], attribution, Array.AsReadOnly(list));
        var shown = new ViewportSnapshot(new CameraState(Position.Center, Position.Zoom, 0, Insets.Zero),
            new ViewportMetrics(Position.LogicalSize, Position.DeviceScale));
        return new(new(revision, revision), new(images), source, new(0, 0, 64, 64), shown, snapshot, attribution, Position);
    }

    private static SKColor Pixel(PresentationHandler handler, int x, int y = 2)
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64))!;
        surface.Canvas.Clear(SKColors.White);
        Assert.True(handler.Render(surface.Canvas));
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        return bitmap.GetPixel(x, y);
    }
}
