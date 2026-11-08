using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class HaloColorTests
{
    [Fact]
    public void ZeroSdfInteriorUsesOpaqueWhiteHaloNotBlack()
    {
        var pixels = Draw("#ffffff", 8);
        Assert.Equal(SKColors.White, pixels.Zero);
        Assert.Equal(SKColors.Red, pixels.Body);
    }

    [Fact]
    public void HalfWhiteHaloCompositesOnceOverKnownBackground()
    {
        var pixels = Draw("rgba(255,255,255,0.5)",8);
        // Parsed alpha=128: round(white*128/255 + background*127/255).
        Assert.Equal(new SKColor(138,158,178),pixels.Zero);
        Assert.Equal(SKColors.Red,pixels.Body);
    }

    [Fact]
    public void ThinHaloLeavesZeroSdfInteriorUnpainted()
    {
        var pixels=Draw("#ffffff",1.2);
        Assert.Equal(new SKColor(20,60,100),pixels.Zero);
        Assert.Equal(SKColors.Red,pixels.Body);
    }

    private static (SKColor Zero, SKColor Body) Draw(string halo, double width)
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64,64),1);
        surface.OwnedSurface!.Canvas.Clear(new SKColor(20,60,100));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface,new ViewportSnapshot(
            new CameraState(new WorldXY(0,0),0,0,Insets.Zero),new ViewportMetrics(new SizeD(64,64),1)));
        // Wide constant interiors keep the sampled points away from interpolation boundaries.
        var data = Enumerable.Range(0,24*12).Select(i=>(byte)(i%24<12?0:255)).ToArray();
        var glyph = new LabelGlyphDrawCommand(65,data,24,12,24,12,0,0,24,0,0,0);
        using var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
            [new LabelPlacementResult("test",new ScreenPoint(10,10),16,0,Color("#ff0000"),Color(halo),1,width,0,[glyph])],
            Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        renderer.DrawLabels(frame,plan);
        using var snapshot=surface.OwnedSurface.Snapshot();
        using var encoded=snapshot.Encode(SKEncodedImageFormat.Png,100);
        using var bitmap=SKBitmap.Decode(encoded);
        return (bitmap.GetPixel(13,13),bitmap.GetPixel(22,13));
    }

    private static StyleColor Color(string text) => StyleCompiler.Compile(System.Text.Encoding.UTF8.GetBytes(
        $$$"""{"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[{"id":"l","type":"line","source":"s","source-layer":"r","paint":{"line-color":"{{{text}}}"}}]}""")).Layers[0].Line!.Color;
}
