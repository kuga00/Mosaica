using Mosaica.Core;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class FrameContractTests
{
    [Fact]
    public void NoOpFrame_DoesNotTouchCanvas()
    {
        using var native = SKSurface.Create(new SKImageInfo(8, 8));
        var before = native.Canvas.SaveCount;
        var beforeMatrix = native.Canvas.TotalMatrix;
        using var surface = SkiaRenderSurface.Borrow(
            native.Canvas,
            new SizeD(8, 8),
            new PhysicalPoint(0, 0));
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 1000, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(0, 8), 1));

        using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);

        Assert.True(frame.IsNoOp);
        Assert.Equal(before, native.Canvas.SaveCount);
        Assert.Equal(beforeMatrix, native.Canvas.TotalMatrix);
    }

    [Fact]
    public void FrameCanBeReopenedAfterDispose()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(8, 8), 1);
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(8, 8), 1));
        var renderer = new SkiaTileRenderer();

        using (renderer.BeginFrame(surface, viewport))
        {
        }

        using var second = renderer.BeginFrame(surface, viewport);
        Assert.False(second.IsNoOp);
    }
}
