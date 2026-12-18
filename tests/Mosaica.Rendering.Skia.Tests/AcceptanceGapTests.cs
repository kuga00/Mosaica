using System.Threading;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class AcceptanceGapTests
{
    [Fact]
    public void LayerZoomRangeIsHalfOpenWithoutRepreparing()
    {
        var style = Mosaica.Style.StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "minzoom":1,"maxzoom":2}]}
            """);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0), SkiaTestFixtures.LineTile(), style, default);
        var drawCounts = new Dictionary<double, int>();

        foreach (var zoom in new[] { 0.9, 1.0, 1.5, 2.0 })
        {
            var canvas = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
            using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20), zoom));
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
            drawCounts[zoom] = canvas.DrawnStrokeWidths.Count;
        }

        Assert.Equal(0, drawCounts[0.9]);
        Assert.True(drawCounts[1.0] > 0);
        Assert.True(drawCounts[1.5] > 0);
        Assert.Equal(0, drawCounts[2.0]);
    }

    [Fact]
    public void WrapCopiesProduceDistinctTranslatedMatrices()
    {
        var renderer = new SkiaTileRenderer();
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));

        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), -1));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 1));

        Assert.Equal(3, canvas.ConcatenatedMatrices.Count);
        Assert.True(canvas.ConcatenatedMatrices[0].TransX < canvas.ConcatenatedMatrices[1].TransX);
        Assert.True(canvas.ConcatenatedMatrices[1].TransX < canvas.ConcatenatedMatrices[2].TransX);
    }

    [Fact]
    public void DeviceScaleDoesNotAccumulateAcrossDrawsInOneFrame()
    {
        var renderer = new SkiaTileRenderer();
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2));

        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));

        Assert.Equal(2, canvas.ConcatenatedMatrices.Count);
        Assert.Equal(canvas.ConcatenatedMatrices[0].ScaleX, canvas.ConcatenatedMatrices[1].ScaleX);
        Assert.Equal(canvas.ConcatenatedMatrices[0].ScaleY, canvas.ConcatenatedMatrices[1].ScaleY);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void ParallelBeginFrameOnOneSurfaceAllowsOnlyOneOwner()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));
        using var ownerReady = new ManualResetEventSlim();
        using var releaseOwner = new ManualResetEventSlim();
        SkiaRenderFrame? ownerFrame = null;
        Exception? ownerException = null;
        Exception? contenderException = null;

        var owner = new Thread(() =>
        {
            try
            {
                ownerFrame = renderer.BeginFrame(surface, viewport);
                ownerReady.Set();
                releaseOwner.Wait();
                ownerFrame!.Dispose();
            }
            catch (Exception exception)
            {
                ownerException = exception;
            }
        });
        owner.Start();
        ownerReady.Wait();

        var contender = new Thread(() =>
        {
            try
            {
                using var ignored = renderer.BeginFrame(surface, viewport);
            }
            catch (Exception exception)
            {
                contenderException = exception;
            }
        });
        contender.Start();
        contender.Join();
        releaseOwner.Set();
        owner.Join();

        Assert.Null(ownerException);
        Assert.IsType<InvalidOperationException>(contenderException);
    }

    [Fact]
    public void BorrowedCanvasRejectsNonIdentityNarrowAndNonRectangularClip()
    {
        using (var native = SKSurface.Create(new SKImageInfo(8, 8)))
        {
            native.Canvas.Translate(1, 0);
            using var surface = SkiaRenderSurface.Borrow(native.Canvas, new SizeD(8, 8), new PhysicalPoint(0, 0));
            Assert.Throws<InvalidOperationException>(() =>
                new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(8, 8))));
        }

        using (var native = SKSurface.Create(new SKImageInfo(8, 8)))
        {
            native.Canvas.ClipRect(new SKRect(0, 0, 4, 8));
            using var surface = SkiaRenderSurface.Borrow(native.Canvas, new SizeD(8, 8), new PhysicalPoint(0, 0));
            Assert.Throws<InvalidOperationException>(() =>
                new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(8, 8))));
        }

        using (var native = SKSurface.Create(new SKImageInfo(8, 8)))
        using (var path = new SKPath())
        {
            path.AddCircle(4, 4, 3);
            native.Canvas.ClipPath(path);
            using var surface = SkiaRenderSurface.Borrow(native.Canvas, new SizeD(8, 8), new PhysicalPoint(0, 0));
            Assert.Throws<InvalidOperationException>(() =>
                new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(8, 8))));
        }
    }

    [Fact]
    public void DefaultBorrowedCanvasRejectsTranslateScaleAndRotateStartMatrices()
    {
        var transforms = new Action<SKCanvas>[]
        {
            canvas => canvas.Translate(1, 0),
            canvas => canvas.Scale(2, 2),
            canvas => canvas.RotateDegrees(15),
        };

        foreach (var transform in transforms)
        {
            using var native = SKSurface.Create(new SKImageInfo(8, 8));
            transform(native.Canvas);
            using var surface = SkiaRenderSurface.Borrow(
                native.Canvas,
                new SizeD(8, 8),
                new PhysicalPoint(0, 0));

            Assert.Throws<InvalidOperationException>(() =>
                new SkiaTileRenderer().BeginFrame(
                    surface,
                    SkiaTestFixtures.Viewport(new SizeD(8, 8))));
        }
    }
}
