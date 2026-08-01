using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class DrawFailureContractTests
{
    [Fact]
    public void UnrepresentableLogicalStrokeWidthFailsBeforeCanvasMutation()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":1e300}}]}
            """);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(0, 0, 0);
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = renderer.PrepareTile(
            "s",
            tile,
            SkiaTestFixtures.LineTile(),
            style,
            default);
        var operationsBeforeDraw = canvas.Operations.ToArray();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            renderer.DrawTile(frame, prepared, new TilePlacement(tile, 0)));

        Assert.Equal(operationsBeforeDraw, canvas.Operations);
        Assert.Empty(canvas.DrawnStrokeWidths);
    }

    [Fact]
    public void DrawAndRestoreFailurePropagatesDrawFailureAndStoresRestoreCause()
    {
        var canvas = new TestCanvasAdapter
        {
            ThrowOnDraw = true,
            RestoreFailure = count => count == 2
                ? new InvalidOperationException("injected tile restore failure")
                : null,
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        var exception = Assert.Throws<InvalidOperationException>(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0)));

        Assert.Equal("injected draw failure", exception.Message);
        Assert.True(frame.IsFaulted);
        Assert.True(surface.IsFaulted);
        Assert.Equal("injected tile restore failure", surface.FaultCause!.Message);
    }

    [Fact]
    public void RestoreFailureAfterSuccessfulDrawIsPropagated()
    {
        var canvas = new TestCanvasAdapter
        {
            RestoreFailure = count => count == 2
                ? new InvalidOperationException("injected tile restore failure")
                : null,
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        var exception = Assert.Throws<InvalidOperationException>(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0)));

        Assert.Equal("injected tile restore failure", exception.Message);
        Assert.True(frame.IsFaulted);
        Assert.True(surface.IsFaulted);
    }

    [Fact]
    public void FaultedFrameDisposeSuppressesSecondRestoreFailureAndKeepsFirstCause()
    {
        var canvas = new TestCanvasAdapter
        {
            RestoreFailure = count => count switch
            {
                2 => new InvalidOperationException("first tile failure"),
                1 => new InvalidOperationException("second frame failure"),
                _ => null,
            },
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        Assert.Throws<InvalidOperationException>(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0)));
        frame.Dispose();

        Assert.Equal("first tile failure", surface.FaultCause!.Message);
        Assert.Contains("restore:1", canvas.Operations);
    }

    private static void AssertFinite(SKMatrix matrix)
    {
        Assert.True(float.IsFinite(matrix.ScaleX));
        Assert.True(float.IsFinite(matrix.SkewX));
        Assert.True(float.IsFinite(matrix.TransX));
        Assert.True(float.IsFinite(matrix.SkewY));
        Assert.True(float.IsFinite(matrix.ScaleY));
        Assert.True(float.IsFinite(matrix.TransY));
        Assert.True(float.IsFinite(matrix.Persp0));
        Assert.True(float.IsFinite(matrix.Persp1));
        Assert.True(float.IsFinite(matrix.Persp2));
    }

    private static void AssertFinite(SKRect rect)
    {
        Assert.True(float.IsFinite(rect.Left));
        Assert.True(float.IsFinite(rect.Top));
        Assert.True(float.IsFinite(rect.Right));
        Assert.True(float.IsFinite(rect.Bottom));
    }
}
