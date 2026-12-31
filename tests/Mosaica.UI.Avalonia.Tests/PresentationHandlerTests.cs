using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed partial class PresentationHandlerTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task EndReenteringSendThenThrowingPreservesOriginalFaultAndClosesBox() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        PresentationRegistry? registry = null;
        var failure = new InvalidOperationException("send after reentrant End");
        registry = new PresentationRegistry(message =>
        {
            if (message.Ended) return;
            registry!.End(new(2, 2));
            throw failure;
        });
        var packet = Packet(1, MapA, OverlayA);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => registry.Send(new(packet.Stamp, packet))));
        Assert.Equal(0, registry.Count);
        Assert.True(packet.Images.IsClosed);
        Assert.Null(packet.Images.TryAcquire());
        return Task.CompletedTask;
    });

    private static readonly PresentationPosition Position = new(new WorldXY(0, 0), 12, new SizeD(64, 64), 1);
    private static readonly SKColor MapA = new(255, 0, 0, 128), MapB = new(0, 0, 255, 128);
    private static readonly MapOverlayColor OverlayA = new(255, 255, 0, 128), OverlayB = new(0, 255, 0, 128);

    [Trait("Category", "E2E")]
    [Fact]
    public Task SelectionNeverMixesPairsOrRollsBack() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var posts = new List<PresentationDrawn>();
        var handler = new PresentationHandler(posts.Add);
        var a = Packet(1, MapA, OverlayA);
        var b = Packet(2, MapB, OverlayB);
        var c = Packet(3, MapA, OverlayB);
        var delayed = Packet(2, MapB, OverlayA);
        var oldEpochNewRevision = Packet(4, MapB, OverlayA) with { Stamp = new(1, 4) };
        try
        {
            handler.Apply(new PresentationMessage(a.Stamp, a));
            AssertPixels(handler, MapA, OverlayA);
            // Preparing B without delivering it cannot revoke A (R1).
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(new PresentationMessage(b.Stamp, b));
            AssertPixels(handler, MapB, OverlayB);
            // An old queued input is not a second rendering source (R3).
            Assert.False(handler.Apply(new PresentationMessage(a.Stamp, a)));
            AssertPixels(handler, MapB, OverlayB);
            handler.Apply(new PresentationMessage(c.Stamp, c));
            Assert.False(handler.Apply(new PresentationMessage(delayed.Stamp, delayed)));
            Assert.True(delayed.Images.IsClosed);
            Assert.False(handler.Apply(new PresentationMessage(oldEpochNewRevision.Stamp, oldEpochNewRevision)));
            Assert.True(oldEpochNewRevision.Images.IsClosed);
            AssertPixels(handler, MapA, OverlayB);
            Assert.Empty(posts); // no direct UI callback from the draw
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, posts.Count); // first successful draw of each revision only
        }
        finally { a.Images.Close(); b.Images.Close(); c.Images.Close(); delayed.Images.Close(); oldEpochNewRevision.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task OrdinaryInvalidationWaitsForMessageButEndClosesPendingImmediately() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var queue = new List<PresentationMessage>();
        var registry = new PresentationRegistry(queue.Add);
        var handler = new PresentationHandler(_ => { });
        var a = Packet(1, MapA, OverlayA);
        var b = Packet(3, MapB, OverlayB);
        registry.Send(new(a.Stamp, a));
        handler.Apply(queue[0]);
        registry.Send(new(new(2, 2), null));
        Assert.False(a.Images.IsClosed);
        AssertPixels(handler, MapA, OverlayA);
        handler.Apply(queue[1]);
        Assert.True(a.Images.IsClosed);
        AssertBlank(handler);
        handler.Apply(queue[0]);
        AssertBlank(handler);
        registry.Send(new(b.Stamp, b));
        registry.End(new(4, 4));
        Assert.Equal(0, registry.Count);
        Assert.True(b.Images.IsClosed); // before the delayed message is delivered
        handler.Apply(queue[^1]);
        handler.Apply(queue[^2]);
        AssertBlank(handler);
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task EndSendFailureStillClosesEveryBoxAndReleasesIdleImages() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var registry = new PresentationRegistry(message =>
        { if (message.Ended) throw new InvalidOperationException("send"); });
        var a = Packet(1, MapA, OverlayA);
        var b = Packet(2, MapB, OverlayB);
        registry.Send(new(a.Stamp, a)); registry.Send(new(b.Stamp, b));
        var aLease = a.Images.TryAcquire()!;
        var aImage = aLease.Value.Geometry;
        // Keep a real lease; B has no lease and must be physically released now.
        var bImage = GetImage(b);
        Assert.Throws<InvalidOperationException>(() => registry.End(new(3, 3)));
        Assert.Equal(0, registry.Count);
        Assert.True(a.Images.IsClosed); Assert.True(b.Images.IsClosed);
        Assert.Equal(IntPtr.Zero, bImage.Handle);
        Assert.NotEqual(IntPtr.Zero, aImage.Handle);
        aLease.Dispose();
        Assert.Equal(IntPtr.Zero, aImage.Handle);
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task NormalSwapsPruneRegistryWithoutPermanentEnd() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var handler = new PresentationHandler(_ => { });
        var registry = new PresentationRegistry(message => handler.Apply(message));
        for (var i = 1; i <= 50; i++)
        {
            var packet = Packet(i, MapA, OverlayA);
            registry.Send(new(packet.Stamp, packet));
            Assert.InRange(registry.Count, 1, 2);
        }
        registry.End(new(51, 51));
        Assert.Equal(0, registry.Count);
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task SameBoxTransformRejectsOlderRevisionAndPostsNewPosition() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var posts = new List<PresentationDrawn>();
        var handler = new PresentationHandler(posts.Add);
        var packet = Packet(1, MapA, OverlayA);
        try
        {
            handler.Apply(new PresentationMessage(packet.Stamp, packet));
            AssertPixels(handler, MapA, OverlayA);
            var changed = packet with { Stamp = new(1, 2), Position = Position with { Center = new WorldXY(1, 0) } };
            handler.Apply(new PresentationMessage(changed.Stamp, changed));
            Assert.False(handler.Apply(new PresentationMessage(packet.Stamp, packet)));
            Assert.False(packet.Images.IsClosed);
            AssertPixels(handler, MapA, OverlayA);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, posts.Count);
            Assert.Equal(changed.Position, posts[1].Position);
        }
        finally { packet.Images.Close(); }
        return Task.CompletedTask;
    });

    private static SKImage GetImage(PresentationPacket packet)
    {
        using var lease = packet.Images.TryAcquire()!;
        return lease.Value.Geometry;
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task EnqueuedReplacementDoesNotCloseCurrentPairBeforeHandlerAppliesIt() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var messages = new List<PresentationMessage>();
        var registry = new PresentationRegistry(messages.Add);
        var handler = new PresentationHandler(_ => { });
        var a = Packet(1, MapA, OverlayA);
        var b = Packet(2, MapB, OverlayB);
        try
        {
            registry.Send(new(a.Stamp, a)); handler.Apply(messages[0]);
            registry.Send(new(b.Stamp, b));
            Assert.False(a.Images.IsClosed);
            AssertPixels(handler, MapA, OverlayA);
            handler.Apply(messages[1]);
            Assert.True(a.Images.IsClosed);
            AssertPixels(handler, MapB, OverlayB);
        }
        finally { registry.End(new(3, 3)); a.Images.Close(); b.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task CloseDuringMapOverlayDrawKeepsSingleLeaseAliveUntilFinally() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var handler = new PresentationHandler(_ => { });
        var packet = Packet(1, MapA, OverlayA);
        var image = GetImage(packet);
        var previous = SkiaOverlayRenderer.HooksForTesting;
        var previousMapHook = PresentationRenderer.AfterMapForTesting;
        var called = false;
        try
        {
            handler.Apply(new PresentationMessage(packet.Stamp, packet));
            PresentationRenderer.AfterMapForTesting = () => packet.Images.Close();
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                BeforeDraw = (_, _, _) =>
                {
                    called = true;
                    packet.Images.Close();
                    Assert.NotEqual(IntPtr.Zero, image.Handle);
                },
            };
            AssertPixels(handler, MapA, OverlayA);
            Assert.True(called);
            Assert.Equal(IntPtr.Zero, image.Handle);
        }
        finally
        {
            PresentationRenderer.AfterMapForTesting = previousMapHook;
            SkiaOverlayRenderer.HooksForTesting = previous; packet.Images.Close();
        }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task MissingSkiaFeatureDoesNotReportDrawOrRetireSelection() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var posts = new List<PresentationDrawn>();
        var handler = new PresentationHandler(posts.Add) { PostForTesting = action => action() };
        var packet = Packet(1, MapA, OverlayA);
        try
        {
            Assert.True(handler.Apply(new PresentationMessage(packet.Stamp, packet)));
            Assert.False(handler.RenderWithFeature(null));
            Assert.Equal(1, handler.MissingSkiaCount);
            Assert.Empty(posts);
            Assert.False(packet.Images.IsClosed);
            AssertPixels(handler, MapA, OverlayA);
            Assert.Equal(packet.Stamp, Assert.Single(posts).Stamp);
        }
        finally { packet.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task OverlayExceptionReturnsLeaseAndDoesNotPostDrawn() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var posts = new List<PresentationDrawn>();
        var handler = new PresentationHandler(posts.Add);
        var packet = Packet(1, MapA, OverlayA);
        var image = GetImage(packet);
        var previous = SkiaOverlayRenderer.HooksForTesting;
        try
        {
            handler.Apply(new PresentationMessage(packet.Stamp, packet));
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                BeforeDraw = (_, _, _) =>
                { packet.Images.Close(); throw new InvalidOperationException("overlay"); },
            };
            using var surface = SKSurface.Create(new SKImageInfo(64, 64))!;
            Assert.Throws<InvalidOperationException>(() => handler.Render(surface.Canvas));
            Assert.Equal(IntPtr.Zero, image.Handle);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(posts);
        }
        finally { SkiaOverlayRenderer.HooksForTesting = previous; packet.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task FailedHandoffClosesOnlyNewBoxAndPreservesCurrentPair() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var handler = new PresentationHandler(_ => { });
        var fail = false;
        var registry = new PresentationRegistry(message =>
        {
            if (fail) throw new InvalidOperationException("send-before-transfer");
            handler.Apply(message);
        });
        var a = Packet(1, MapA, OverlayA);
        var b = Packet(2, MapB, OverlayB);
        try
        {
            registry.Send(new(a.Stamp, a));
            fail = true;
            Assert.Throws<InvalidOperationException>(() => registry.Send(new(b.Stamp, b)));
            Assert.True(b.Images.IsClosed);
            Assert.False(a.Images.IsClosed);
            AssertPixels(handler, MapA, OverlayA);
            var move = a with { Stamp = new(1, 3) };
            Assert.Throws<InvalidOperationException>(() => registry.Send(new(move.Stamp, move)));
            Assert.False(a.Images.IsClosed);
            AssertPixels(handler, MapA, OverlayA);
        }
        finally { fail = false; registry.End(new(4, 4)); a.Images.Close(); b.Images.Close(); }
        return Task.CompletedTask;
    });

    private static PresentationPacket Packet(int revision, SKColor map, MapOverlayColor overlay)
    {
        var viewport = new ViewportSnapshot(new CameraState(Position.Center, Position.Zoom, 0, Insets.Zero),
            new ViewportMetrics(Position.LogicalSize, Position.DeviceScale));
        using var surface = SKSurface.Create(new SKImageInfo(64, 64))!;
        surface.Canvas.Clear(map);
        var preview = PanPreviewImage.CreateForTesting(surface.Snapshot(), viewport);
        var images = PresentationImages.TryCreate(preview)!;
        preview.Dispose();
        var attribution = new AttributionSnapshot(0, new AttributionResolution(AttributionComplianceState.Resolved,
            [], [], []));
        var snapshot = MapSnapshot.Create(0, true, new MapCamera(new LngLat(0, 0), 12), new MapViewport(64, 64, 1),
            null, [], attribution, Array.AsReadOnly<MapOverlay>([new MapMarker("marker", new LngLat(0, 0), overlay)]));
        return new(new(revision, revision), new(images), new(0, 0, 64, 64), new(0, 0, 64, 64),
            viewport, snapshot, attribution, Position);
    }

    private static void AssertPixels(PresentationHandler handler, SKColor map, MapOverlayColor overlay)
    {
        using var actual = SKSurface.Create(new SKImageInfo(64, 64))!;
        actual.Canvas.Clear(SKColors.White);
        Assert.True(handler.Render(actual.Canvas));
        using var expected = SKSurface.Create(new SKImageInfo(64, 64))!;
        expected.Canvas.Clear(SKColors.White);
        using var paint = new SKPaint { Color = map };
        expected.Canvas.DrawRect(0, 0, 64, 64, paint);
        paint.Color = new(overlay.Red, overlay.Green, overlay.Blue, overlay.Alpha);
        paint.IsAntialias = true;
        using var path = new SKPath(); path.AddCircle(32, 32, 8);
        expected.Canvas.DrawPath(path, paint);
        using var actualImage = actual.Snapshot(); using var expectedImage = expected.Snapshot();
        using var actualBitmap = SKBitmap.FromImage(actualImage); using var expectedBitmap = SKBitmap.FromImage(expectedImage);
        Assert.Equal(expectedBitmap.Pixels, actualBitmap.Pixels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LateSingleInvalidatedBeforePaintFallsBack(bool changeInputs) =>
        Stage1AcceptanceTests.RunOnUiThread(() =>
        {
            var packet = Packet(1, MapA, OverlayA);
            var handler = new PresentationHandler(_ => { });
            handler.SetLateSingle(new(packet, (1, 1)), packet.Viewport);
            handler.BeforeLateSingleDrawForTesting = () =>
            {
                if (changeInputs)
                {
                    var prior = packet.Overlay!;
                    var changed = new MapSnapshot(prior.Revision + 1, true, prior.Camera, prior.Viewport,
                        prior.Content, prior.VisibleSourceIds, prior.Attribution);
                    Assert.True(handler.RetireIncompatibleLateSingle(changed, packet.Viewport.Metrics));
                }
                else Assert.True(handler.UpdateLateSingleTarget(null));
            };
            try { AssertBlank(handler); }
            finally { handler.SetLateSingle(null); }
            return Task.CompletedTask;
        });

    [Fact]
    public Task LateSingleWithMissingLabelsCannotReplaceCompleteImageAtSameCamera() =>
        Stage1AcceptanceTests.RunOnUiThread(() =>
        {
            var complete = Packet(1, MapA, OverlayA);
            var partial = Packet(2, MapB, OverlayA) with { Overlay = complete.Overlay };
            var handler = new PresentationHandler(_ => { });
            try
            {
                handler.SetLateSingle(new(complete, (1, 1)), complete.Viewport);
                handler.SetLateSingle(new(partial, (2, 2), IsComplete: false), partial.Viewport);
                Assert.True(partial.Images.IsClosed);
                Assert.False(complete.Images.IsClosed);
                AssertPixels(handler, MapA, OverlayA);
            }
            finally
            {
                handler.SetLateSingle(null);
                partial.Images.Close();
            }
            return Task.CompletedTask;
        });

    [Fact]
    public Task LateSingleTargetMovedBeforePaintDrawsAtComputedPosition() =>
        Stage1AcceptanceTests.RunOnUiThread(() =>
        {
            var packet = Packet(1, MapA, OverlayA);
            var handler = new PresentationHandler(_ => { });
            handler.SetLateSingle(new(packet, (1, 1)), packet.Viewport);
            var moved = new ViewportSnapshot(new CameraState(new WorldXY(300, 0), Position.Zoom, 0, Insets.Zero),
                packet.Viewport.Metrics);
            using var expected = new SKBitmap(64, 64);
            using var actual = new SKBitmap(64, 64);
            using var expectedCanvas = new SKCanvas(expected);
            using var actualCanvas = new SKCanvas(actual);
            try
            {
                expectedCanvas.Clear(SKColors.White);
                actualCanvas.Clear(SKColors.White);
                Assert.True(handler.Render(expectedCanvas));
                handler.BeforeLateSingleDrawForTesting = () => Assert.True(handler.UpdateLateSingleTarget(moved));
                Assert.True(handler.Render(actualCanvas));
                Assert.Equal(expected.Pixels, actual.Pixels);
            }
            finally { handler.SetLateSingle(null); }
            return Task.CompletedTask;
        });

    private static void AssertBlank(PresentationHandler handler)
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64))!;
        surface.Canvas.Clear(SKColors.Magenta);
        Assert.False(handler.Render(surface.Canvas));
        using var image = surface.Snapshot(); using var bitmap = SKBitmap.FromImage(image);
        Assert.All(bitmap.Pixels, color => Assert.Equal(SKColors.Magenta, color));
    }
}
