using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

public sealed partial class SessionOverlapPanTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task SerializedContextSharesImagesAcrossDistinctCpuThreads()
        => await WithPresentationFrames((initial, final, style) =>
        {
            using var context = new TileLayerPresentationContext(new SkiaTileRenderer(), SKColorType.Bgra8888, 4 * 1024 * 1024);
            var firstThread = 0;
            RunCpuThread(() => { firstThread = Environment.CurrentManagedThreadId; CheckContextPixels(context, initial, style, 128, [A, B]); });
            Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
            RunCpuThread(() =>
            {
                Assert.NotEqual(firstThread, Environment.CurrentManagedThreadId);
                CheckContextPixels(context, final, style, 640, [B, C]);
            });
            Assert.Equal((3, 3L * 1024 * 1024), context.DiagnosticsForTesting);
            context.Dispose();
            Assert.Equal((3, 0L), context.DiagnosticsForTesting);
            AssertPresentationLeasesAlive(initial, final);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SerializedContextBlocksOtherPresentationOrDisposeUntilDrawEnds(bool dispose)
        => await WithPresentationFrames((initial, final, style) =>
        {
            using var context = new TileLayerPresentationContext(new SkiaTileRenderer(), SKColorType.Bgra8888, 4 * 1024 * 1024);
            CheckContextPixels(context, initial, style, 128, [A, B]);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var contended = new ManualResetEventSlim();
            var errors = new ConcurrentQueue<Exception>();
            var firstDone = 0;
            var secondDone = 0;
            var retirementEntries = 0;
            context.BeforeRetirementForTesting = () => Interlocked.Increment(ref retirementEntries);
            context.ContentionForTesting = contended.Set;
            var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
            MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
            {
                if (stage != "BeginFrame" || Environment.CurrentManagedThreadId != Volatile.Read(ref firstDone)) return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("outer presentation");
            };
            var first = new Thread(() =>
            {
                try
                {
                    Volatile.Write(ref firstDone, Environment.CurrentManagedThreadId);
                    CheckContextPixels(context, initial, style, 128, [A, B]);
                }
                catch (Exception error) { errors.Enqueue(error); }
            });
            var second = new Thread(() =>
            {
                try
                {
                    if (dispose) context.Dispose();
                    else CheckContextPixels(context, final, style, 640, [B, C]);
                    Volatile.Write(ref secondDone, 1);
                }
                catch (Exception error) { errors.Enqueue(error); }
            });
            first.Start();
            var secondStarted = false;
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                second.Start(); secondStarted = true;
                Assert.True(contended.Wait(TimeSpan.FromSeconds(10))); // Actual failed TryEnter, not a timed guess.
                Assert.Equal(0, Volatile.Read(ref secondDone));
                Assert.Equal(1, Volatile.Read(ref retirementEntries));
            }
            finally
            {
                release.Set();
                Assert.True(first.Join(TimeSpan.FromSeconds(10)));
                if (secondStarted) Assert.True(second.Join(TimeSpan.FromSeconds(10)));
                MultiSourceMapFrame.RenderStageObserverForTesting = previous;
            }
            Assert.Empty(errors);
            Assert.Equal(1, secondDone);
            Assert.Equal(dispose ? 1 : 2, retirementEntries);
            Assert.Equal(dispose ? (2, 0L) : (3, 3L * 1024 * 1024), context.DiagnosticsForTesting);
            AssertPresentationLeasesAlive(initial, final);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SerializedContextRejectsSynchronousReentryAndRecovers(bool dispose, bool propagate)
        => await WithPresentationFrames((initial, final, style) =>
        {
            using var context = new TileLayerPresentationContext(new SkiaTileRenderer(), SKColorType.Bgra8888, 4 * 1024 * 1024);
            CheckContextPixels(context, initial, style, 128, [A, B]);
            using var innerRaster = SKSurface.Create(new SKImageInfo(768, 256, SKColorType.Bgra8888, SKAlphaType.Premul));
            innerRaster.Canvas.Clear(SKColors.White);
            using var inner = SkiaRenderSurface.Borrow(innerRaster.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0));
            var entries = 0;
            var beginCalls = 0;
            context.BeforeRetirementForTesting = () => entries++;
            InvalidOperationException? rejection = null;
            var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
            MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
            {
                if (stage != "BeginFrame") return;
                beginCalls++;
                var before = context.DiagnosticsForTesting;
                rejection = Assert.Throws<InvalidOperationException>(() =>
                {
                    if (dispose) context.Dispose();
                    else context.Present(final, inner); // A different frame would retire A without the active guard.
                });
                Assert.Equal(before, context.DiagnosticsForTesting);
                Assert.Equal(1, entries);
                if (propagate) throw rejection;
            };
            try
            {
                if (propagate)
                {
                    var error = Assert.Throws<InvalidOperationException>(() => CheckContextPixels(context, initial, style, 128, [A, B]));
                    Assert.Same(rejection, error);
                }
                else CheckContextPixels(context, initial, style, 128, [A, B]);
            }
            finally { MultiSourceMapFrame.RenderStageObserverForTesting = previous; }
            Assert.Equal(1, beginCalls);
            Assert.NotNull(rejection);
            Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
            using var image = innerRaster.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            Assert.All(pixels.Pixels, pixel => Assert.Equal(SKColors.White, pixel));
            CheckContextPixels(context, final, style, 640, [B, C]);
            Assert.Equal((3, 3L * 1024 * 1024), context.DiagnosticsForTesting);
            context.Dispose(); context.Dispose();
            Assert.Throws<ObjectDisposedException>(() => context.Present(final, inner));
            Assert.Equal(0, context.DiagnosticsForTesting.RetainedBytes);
            AssertPresentationLeasesAlive(initial, final);
        });

    private static async Task WithPresentationFrames(Action<MultiSourceMapFrame, MultiSourceMapFrame, StyleDocumentContext> check)
    {
        await using var fixture = await Fixture.Create();
        using var initial = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        fixture.ReleaseC.TrySetResult();
        fixture.Session.SetViewport(At(640));
        await fixture.Ready();
        using var final = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        check(initial, final, fixture.Context);
    }

    private static void RunCpuThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception error) { failure = error; } });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void AssertPresentationLeasesAlive(params MultiSourceMapFrame[] frames)
    {
        foreach (var item in frames.SelectMany(frame => frame.Items))
        {
            Assert.False(item.Lease.IsDisposed);
            using var pin = item.Lease.AcquireDrawPin();
            pin.Raw.ThrowIfDisposed();
        }
    }

    private static void CheckContextPixels(TileLayerPresentationContext context, MultiSourceMapFrame frame,
        StyleDocumentContext style, int left, TileId[] tiles)
    {
        var renderer = new SkiaTileRenderer();
        var info = new SKImageInfo(768, 256, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var actual = SKSurface.Create(info);
        actual.Canvas.Clear(SKColors.White);
        using (var surface = SkiaRenderSurface.Borrow(actual.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
            context.Present(frame, surface);
        using var expected = SKSurface.Create(info);
        expected.Canvas.Clear(SKColors.White);
        using var p0 = renderer.PrepareTile("s", tiles[0], Geometry(), style.Style, default);
        using var p1 = renderer.PrepareTile("s", tiles[1], Geometry(), style.Style, default);
        using (var surface = SkiaRenderSurface.Borrow(expected.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
        using (var render = renderer.BeginFrame(surface, At(left)))
            foreach (var layer in new[] { 0, 1 })
            {
                renderer.DrawTileLayerSlice(render, p0, new(tiles[0], 0), layer);
                renderer.DrawTileLayerSlice(render, p1, new(tiles[1], 0), layer);
            }
        using var ai = actual.Snapshot(); using var ei = expected.Snapshot();
        using var ap = SKBitmap.FromImage(ai); using var ep = SKBitmap.FromImage(ei);
        Assert.Equal(ep.Pixels, ap.Pixels);
        Assert.Equal(new SKColor(127, 63, 191, 255), ap.GetPixel(136, 40));
        Assert.Equal(SKColors.White, ap.GetPixel(136, 0));
    }
}
