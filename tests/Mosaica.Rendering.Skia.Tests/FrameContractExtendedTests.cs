using System.Threading;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class FrameContractExtendedTests
{
    [Fact]
    public void BeginFrame_AppliesTranslateThenScaleThenLogicalClip()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 80),
            new PhysicalPoint(7, 11));
        var renderer = new SkiaTileRenderer();

        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 16), deviceScale: 2.5));

        Assert.Equal(
            ["save", "translate:7:11", "scale:2.5", "clip:0:0:20:16"],
            canvas.Operations.Take(4));
    }

    [Fact]
    public void BeginFrame_ClipFailureRollsBackAndReleasesClaim()
    {
        var canvas = new TestCanvasAdapter { ThrowOnClip = true };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));

        Assert.Throws<InvalidOperationException>(() => renderer.BeginFrame(surface, viewport));
        Assert.Equal(1, canvas.SaveCount);
        Assert.False(surface.IsFaulted);

        canvas.ThrowOnClip = false;
        using var reopened = renderer.BeginFrame(surface, viewport);
        Assert.False(reopened.IsNoOp);
    }

    [Fact]
    public void BeginFrame_SaveFailureDoesNotRestoreBorrowedStack()
    {
        var canvas = new TestCanvasAdapter { ThrowOnSave = true };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));

        Assert.Throws<InvalidOperationException>(() => renderer.BeginFrame(surface, viewport));
        Assert.Equal(1, canvas.SaveCount);
        Assert.DoesNotContain(canvas.Operations, operation => operation.StartsWith("restore:", StringComparison.Ordinal));

        canvas.ThrowOnSave = false;
        using var reopened = renderer.BeginFrame(surface, viewport);
        Assert.False(reopened.IsNoOp);
    }

    [Fact]
    public void BeginFrame_RollbackFailureFaultsSurfaceButPropagatesOriginalFailure()
    {
        var canvas = new TestCanvasAdapter
        {
            ThrowOnClip = true,
            RestoreFailure = count => count == 1
                ? new InvalidOperationException("injected rollback failure")
                : null,
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20))));

        Assert.Equal("injected clip failure", exception.Message);
        Assert.True(surface.IsFaulted);
        Assert.Equal("injected rollback failure", surface.FaultCause!.Message);
        Assert.Throws<InvalidOperationException>(() =>
            renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20))));
    }

    [Fact]
    public void ActiveFrameExcludesSecondBeginFrame()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));
        using var first = renderer.BeginFrame(surface, viewport);

        Assert.Throws<InvalidOperationException>(() => renderer.BeginFrame(surface, viewport));
    }

    [Fact]
    public void NoOpDrawDoesNotTouchCanvas()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(20, 20),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(0, 20), zoom: 1024));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));

        Assert.True(frame.IsNoOp);
        Assert.Empty(canvas.Operations);
    }

    [Fact]
    public void FrameCannotBeDrawnFromAnotherThread()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        Exception? exception = null;
        var thread = new Thread(() => exception = Record.Exception(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0))));
        thread.Start();
        thread.Join();

        Assert.IsType<InvalidOperationException>(exception);
    }

    [Fact]
    public void DisposedFrameCannotBeDrawn()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        frame.Dispose();

        Assert.Throws<ObjectDisposedException>(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0)));
    }

    [Fact]
    public void ActiveFramePreventsSurfaceDispose()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));

        Assert.Throws<InvalidOperationException>(() => surface.Dispose());
    }

    [Fact]
    public void BorrowedSurfaceDisposeDoesNotDisposeBorrowedCanvas()
    {
        using var native = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(8, 8));
        var surface = SkiaRenderSurface.Borrow(
            native.Canvas,
            new SizeD(8, 8),
            new PhysicalPoint(0, 0));

        surface.Dispose();
        native.Canvas.Clear(SkiaSharp.SKColors.Transparent);
        Assert.False(surface.IsOwned);
    }

    [Fact]
    public void PreparedTileKeyPreservesPrepareInputs()
    {
        var style = SkiaTestFixtures.LineStyle();
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 2);
        using var prepared = renderer.PrepareTile(
            "s",
            tile,
            SkiaTestFixtures.LineTile(),
            style,
            new TileContentRevision(42));

        Assert.Equal("s", prepared.Key.SourceId);
        Assert.Equal(tile, prepared.Key.Tile);
        Assert.Equal(new TileContentRevision(42), prepared.Key.ContentRevision);
        Assert.Equal(style.Revision, prepared.Key.StyleRevision);
        Assert.Equal(RenderBackendKind.Skia, prepared.Key.BackendKind);
    }

    [Fact]
    public void PlacementTileMismatchIsRejected()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));
        using var frame = renderer.BeginFrame(surface, viewport);
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        Assert.Throws<ArgumentException>(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(1, 0, 1), 0)));
    }

    [Fact]
    public void PreparedTileDisposeIsIdempotentAndDrawAfterDisposeIsRejected()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        prepared.Dispose();
        prepared.Dispose();

        Assert.Throws<ObjectDisposedException>(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0)));
    }

    [Fact]
    public async Task TwoSurfacesCanDrawTheSamePreparedTileConcurrently()
    {
        var renderer = new SkiaTileRenderer();
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        using var surfaceA = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        using var surfaceB = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));
        var gate = new Barrier(2);

        var taskA = Task.Run(() =>
        {
            using var frame = renderer.BeginFrame(surfaceA, viewport);
            gate.SignalAndWait();
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        });
        var taskB = Task.Run(() =>
        {
            using var frame = renderer.BeginFrame(surfaceB, viewport);
            gate.SignalAndWait();
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        });

        await Task.WhenAll(taskA, taskB);
        Assert.False(prepared.IsDisposed);
    }
}
