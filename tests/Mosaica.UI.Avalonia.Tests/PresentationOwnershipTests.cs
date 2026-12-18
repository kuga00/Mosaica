using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class PresentationHandlerTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnMessageRequestsDrawAfterOldCleanupThrows(bool invalidate) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var invalidations = 0;
        var handler = new PresentationHandler(_ => { })
        { InvalidateForTesting = () => invalidations++ };
        await using var first = await BackgroundLifetime.Create();
        first.Lifetime.GenerateSingleImage(() => false);
        var template = Packet(1, MapA, OverlayA);
        var a = PresentationPacket.TryCreate(first.Lifetime, new(1, 1), template.Source, template.Destination,
            template.Viewport, template.Overlay!, Position)!;
        var b = Packet(2, MapB, OverlayB);
        var c = Packet(3, MapA, OverlayB);
        var aImage = GetImage(a);
        handler.OnMessage(new PresentationMessage(a.Stamp, a));
        first.Owner.Dispose(); template.Images.Close();
        Assert.Equal(1, invalidations);
        var previous = MultiSourceMapFrame.CleanupStageObserverForTesting;
        var cleanupCalls = 0;
        var cleanupError = new InvalidOperationException("old frame cleanup");
        MultiSourceMapFrame.CleanupStageObserverForTesting = stage =>
        {
            if (stage == "DisposeLabelPlan")
            { cleanupCalls++; throw cleanupError; }
        };
        try
        {
            var message = new PresentationMessage(new(2, 2), invalidate ? null : b);
            Assert.Same(cleanupError, Assert.Throws<InvalidOperationException>(() => handler.OnMessage(message)));
            Assert.True(a.Images.IsClosed);
            Assert.Equal(IntPtr.Zero, aImage.Handle);
            Assert.Equal(0, first.Budget.Used);
            Assert.Equal(1, first.Lifetime.BaseDisposeCountForTesting);
            Assert.Equal(1, cleanupCalls);
            Assert.Equal(2, invalidations); // state committed even though retiring A failed
            if (invalidate) AssertBlank(handler);
            else AssertPixels(handler, MapB, OverlayB);
            handler.OnMessage(new PresentationMessage(a.Stamp, a));
            Assert.Equal(2, invalidations); // stale rejection is not a state change
            Assert.Equal(1, cleanupCalls);
            handler.OnMessage(new PresentationMessage(c.Stamp, c));
            Assert.Equal(3, invalidations);
            AssertPixels(handler, MapA, OverlayB);
        }
        finally
        {
            MultiSourceMapFrame.CleanupStageObserverForTesting = previous;
            a.Images.Close(); b.Images.Close(); c.Images.Close();
        }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task BakedPreviewOverlayIsNotDrawnTwice() => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        var template = Packet(1, MapA, OverlayA);
        using var raster = SKSurface.Create(new SKImageInfo(64, 64))!;
        raster.Canvas.Clear(MapA);
        using var paint = new SKPaint
        { Color = new SKColor(OverlayA.Red, OverlayA.Green, OverlayA.Blue, OverlayA.Alpha), IsAntialias = true };
        using var path = new SKPath(); path.AddCircle(32, 32, 8);
        raster.Canvas.DrawPath(path, paint);
        var preview = PanPreviewImage.CreateForTesting(raster.Snapshot(), template.Viewport);
        var packet = PresentationPacket.TryCreate(preview, new(1, 1), template.Source, template.Destination,
            template.Viewport, template.Attribution, Position)!;
        preview.Dispose();
        template.Images.Close();
        try
        {
            Assert.Null(packet.Overlay);
            var handler = new PresentationHandler(_ => { });
            handler.Apply(new PresentationMessage(packet.Stamp, packet));
            AssertPixels(handler, MapA, OverlayA);
        }
        finally { packet.Images.Close(); }
        return Task.CompletedTask;
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task UnreadyAndFailedOverlayCandidatesNeverReplaceCurrentPair() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var handler = new PresentationHandler(_ => { });
        var registry = new PresentationRegistry(message => handler.Apply(message));
        var a = Packet(1, MapA, OverlayA);
        registry.Send(new(a.Stamp, a));
        await using var candidate = await BackgroundLifetime.Create();
        var overlay = Packet(2, MapB, OverlayB);
        var previous = ProjectedOverlayPlan.BuildStartedForTesting;
        try
        {
            PresentationPacket? Prepare() => PresentationPacket.TryCreate(candidate.Lifetime, new(2, 2),
                new(0, 0, 64, 64), new(0, 0, 64, 64), overlay.Viewport, overlay.Overlay!, Position);
            Assert.Null(Prepare()); // a frame reference without ready pixels is not a candidate
            AssertPixels(handler, MapA, OverlayA);
            candidate.Lifetime.GenerateSingleImage(() => false);
            ProjectedOverlayPlan.BuildStartedForTesting = () => throw new InvalidOperationException("overlay prepare");
            Assert.Throws<InvalidOperationException>(Prepare);
            Assert.False(a.Images.IsClosed);
            AssertPixels(handler, MapA, OverlayA);
            candidate.Owner.Dispose();
            Assert.Equal(0, candidate.Budget.Used); // failed preparation returned its presentation reference
            Assert.Equal(1, candidate.Lifetime.BaseDisposeCountForTesting);
        }
        finally
        {
            ProjectedOverlayPlan.BuildStartedForTesting = previous;
            registry.End(new(3, 3)); overlay.Images.Close(); a.Images.Close();
        }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PermanentEndContinuesAfterOneRealFrameCleanupThrows() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var queue = new List<PresentationMessage>();
        var registry = new PresentationRegistry(queue.Add);
        await using var first = await BackgroundLifetime.Create();
        await using var second = await BackgroundLifetime.Create();
        first.Lifetime.GenerateSingleImage(() => false);
        second.Lifetime.GenerateSingleImage(() => false);
        var template = Packet(1, MapA, OverlayA);
        var a = PresentationPacket.TryCreate(first.Lifetime, new(1, 1), new(0, 0, 64, 64), new(0, 0, 64, 64),
            template.Viewport, template.Overlay!, Position)!;
        var b = PresentationPacket.TryCreate(second.Lifetime, new(2, 2), a.Source, a.Destination,
            a.Viewport, a.Overlay!, Position)!;
        var aImage = GetImage(a); var bImage = GetImage(b);
        registry.Send(new(a.Stamp, a)); registry.Send(new(b.Stamp, b));
        first.Owner.Dispose(); second.Owner.Dispose(); template.Images.Close();
        var previous = MultiSourceMapFrame.CleanupStageObserverForTesting;
        var cleanupCalls = 0;
        MultiSourceMapFrame.CleanupStageObserverForTesting = stage =>
        {
            if (stage == "DisposeLabelPlan" && Interlocked.Increment(ref cleanupCalls) == 1)
                throw new InvalidOperationException("first cleanup");
        };
        try
        {
            Assert.Throws<InvalidOperationException>(() => registry.End(new(3, 3)));
            // No queued message has been delivered. End must already release all idle boxes.
            Assert.Equal(0, registry.Count);
            Assert.True(a.Images.IsClosed); Assert.True(b.Images.IsClosed);
            Assert.Equal(IntPtr.Zero, aImage.Handle); Assert.Equal(IntPtr.Zero, bImage.Handle);
            Assert.Equal(0, first.Budget.Used); Assert.Equal(0, second.Budget.Used);
            Assert.Equal(1, first.Lifetime.BaseDisposeCountForTesting);
            Assert.Equal(1, second.Lifetime.BaseDisposeCountForTesting);
            var handler = new PresentationHandler(_ => { });
            handler.Apply(queue[^1]);
            handler.Apply(queue[0]); handler.Apply(queue[1]);
            AssertBlank(handler);
            registry.End(new(4, 4));
            var late = Packet(4, MapB, OverlayB);
            var lateImage = GetImage(late);
            Assert.False(registry.Send(new(late.Stamp, late)));
            Assert.Equal(IntPtr.Zero, lateImage.Handle);
        }
        finally
        {
            MultiSourceMapFrame.CleanupStageObserverForTesting = previous;
            a.Images.Close(); b.Images.Close();
        }
    });

    private sealed class BackgroundLifetime : IAsyncDisposable
    {
        private readonly MultiSourceMapSession _session;
        internal AcceptedFrameLifetime Lifetime { get; }
        internal AcceptedFrameReference Owner { get; }
        internal RetainedImageBudget Budget { get; } = new();

        private BackgroundLifetime(MultiSourceMapSession session, MultiSourceMapFrame frame)
        {
            _session = session;
            Lifetime = new(frame, Budget, Budget.TryReserve(2 * 64 * 64)!, separated: false);
            Owner = Lifetime.AcquireOwnerReference();
        }

        internal static Task<BackgroundLifetime> Create()
        {
            var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes("""
                {"version":8,"sources":{},"layers":[{"id":"bg","type":"background",
                "paint":{"background-color":"#0000ff80"}}]}
                """), new StyleBaseLocation("base"));
            var viewport = new ViewportSnapshot(new CameraState(Position.Center, Position.Zoom, 0, Insets.Zero),
                new ViewportMetrics(Position.LogicalSize, Position.DeviceScale));
            var session = new MultiSourceMapSession(viewport);
            session.SetContent(context.Style, new StyleRuntimeBinding(context, new UnusedResolver()), []);
            session.Start();
            var frame = session.TryAcquireFrame();
            Assert.NotNull(frame);
            return Task.FromResult(new BackgroundLifetime(session, frame));
        }

        public async ValueTask DisposeAsync()
        {
            try { Owner.Dispose(); }
            finally { await _session.DisposeAsync(); }
        }
    }

    private sealed class UnusedResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No glyph demand expected.");
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No sprite demand expected.");
    }
}
