using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class F2LineGutterTests(ITestOutputHelper output)
{
    private static readonly TilePlacement Left = new(new TileId(14,8191,8192),0);
    private static readonly TilePlacement Right = new(new TileId(14,8192,8192),0);
    private static readonly TileSubregionLayout LeftLayout = new(15,14,1,1,0);
    private static readonly TileSubregionLayout RightLayout = new(15,14,1,0,0);
    private static readonly SKSamplingOptions Linear = new(SKFilterMode.Linear,SKMipmapMode.None);
    private const int Size = 64;

    [Theory]
    [InlineData("butt",-1)]
    [InlineData("butt",0)]
    [InlineData("butt",1)]
    [InlineData("round",-1)]
    [InlineData("round",0)]
    [InlineData("round",1)]
    [InlineData("join",0)]
    [InlineData("gap",0)]
    [InlineData("masked-gap",0)]
    public void CalibrateLineOracle(string shape, int end)
        => Check(shape,end, calibration:true);

    [Theory]
    [InlineData("butt",-1)]
    [InlineData("butt",0)]
    [InlineData("butt",1)]
    [InlineData("round",-1)]
    [InlineData("round",0)]
    [InlineData("round",1)]
    [InlineData("join",0)]
    [InlineData("gap",0)]
    [InlineData("masked-gap",0)]
    [InlineData("wide-offset",0)]
    public void ProductLineBackingsMatchUnsplitReference(string shape, int end)
        => Check(shape,end, calibration:false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T2_OpaqueDiagonalPatternMatchesContinuousRaster(bool reverseSubmission)
        => Check("opaque-pattern",0,calibration:false,reverseSubmission);

    private void Check(string shape, int end, bool calibration, bool reverseSubmission = false)
    {
        var renderer = new SkiaTileRenderer();
        var cap = shape == "round" ? "round" : "butt";
        var join = shape is "join" or "masked-gap" ? "round" : "miter";
        var gap = shape is "gap" or "masked-gap" ? 4 : shape=="wide-offset" ? 12 : 0;
        var width = shape=="wide-offset" ? 42 : 6;
        var offset = shape=="wide-offset" ? 28 : 0;
        var opacity = shape=="opaque-pattern" ? "1" : "0.5";
        var style = StyleCompiler.Compile($$$"""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"l","type":"line","source":"s","source-layer":"roads",
            "layout":{"line-cap":"{{{cap}}}","line-join":"{{{join}}}","line-round-limit":1.57},
            "paint":{"line-color":"#e02080","line-width":{{{width}}},"line-offset":{{{offset}}},"line-opacity":{{{opacity}}},"line-gap-width":{{{gap}}}}}]}
            """);
        Assert.Empty(style.Diagnostics);
        SkiaPreparedTile Prepare(TilePlacement p, int seam)
        {
            TileLocalPoint[] line = shape=="wide-offset"
                ? [new(seam-58,101),new(seam+49,139)]
                : shape=="opaque-pattern" ? [new(seam-12,123),new(seam+12,133)]
                : shape is "join" or "masked-gap"
                ? [new(seam-10,122),new(seam,128),new(seam-10,134)]
                : [new(seam-12,123),new(seam+(shape=="gap"?12:end),128)];
            return renderer.PrepareTile("s",p.Tile,new DecodedVectorTile([new DecodedLayer("roads",2,512,
                [new DecodedFeature(null,new MvtLineGeometry([line]),new Dictionary<string,MvtValue>())])]),style,default);
        }
        using var preparedReference = Prepare(Right,256);
        using var referenceRaster = SkiaRenderSurface.CreateOwned(new SizeD(1028,1028),1);
        referenceRaster.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(referenceRaster, View(Right,256,256,1028)))
            renderer.DrawTile(frame,preparedReference,Right);
        using var whole = referenceRaster.OwnedSurface!.Snapshot();
        using var left = calibration ? Crop(whole,0) : Generate(Left,LeftLayout,512);
        using var right = calibration ? Crop(whole,512) : Generate(Right,RightLayout,0);
        using var paint = new SKPaint { IsAntialias = true };
        foreach (var phase in new[]{.25,.49,.5,.51,.75})
        foreach (var bg in new[]{SKColors.Transparent,new SKColor(31,80,151)})
        {
            var info = new SKImageInfo(Size,Size,SKColorType.Rgba8888,SKAlphaType.Premul);
            using var actual = SKSurface.Create(info)!;
            using var expected = SKSurface.Create(info)!;
            actual.Canvas.Clear(bg); expected.Canvas.Clear(bg);
            var view = View(Right,-phase/2,128,Size);
            SkiaTileSubregionItem leftItem=new(left,Left,LeftLayout),rightItem=new(right,Right,RightLayout);
            SkiaTileSubregionPresentation.Draw(actual.Canvas,view,reverseSubmission?[rightItem,leftItem]:[leftItem,rightItem]);
            expected.Canvas.DrawImage(whole,(float)(Size/2+phase-514),Size/2-258,Linear,paint);
            using var ap = actual.PeekPixels(); using var rp = expected.PeekPixels();
            var max = 0; var solid = 0; var clear = 0; var alphaMismatch = 0;
            for (var y=0;y<Size;y++)
            for (var x=Size/2-2;x<=Size/2+2;x++)
            {
                var a=ap.GetPixelSpan().Slice(y*ap.RowBytes+x*4,4);
                var r=rp.GetPixelSpan().Slice(y*rp.RowBytes+x*4,4);
                for (var c=0;c<4;c++) max=Math.Max(max,Math.Abs(a[c]-r[c]));
                if(r[3]==0) clear++;
                if(r[3]>0) solid++;
                if(r[3] is 0 or 255 && a[3]!=r[3]) alphaMismatch++;
            }
            if(bg.Alpha==0) { Assert.True(solid>0); Assert.True(clear>0); }
            output.WriteLine($"{shape}/{end} phase={phase:R} bg={bg}: max={max} alpha0/255 mismatches={alphaMismatch} covered={solid} empty={clear}");
            Assert.InRange(max,0,1);
            Assert.Equal(0,alphaMismatch);
        }
        SKImage Generate(TilePlacement p,TileSubregionLayout layout,int seam)
        {
            using var prepared=Prepare(p,seam);
            if (shape == "wide-offset")
            {
                Assert.Equal(252,new SkiaTileRenderer.SubregionPaints(prepared,[0],layout).Padding);
                Assert.Equal(500,new SkiaTileRenderer.SubregionPaints(prepared,[0],new(15,14,2,layout.Column,layout.Row)).Padding);
            }
            return SkiaTileLayerRaster.CreateSubregionGroup(renderer,prepared,p,[0],layout,SKColorType.Rgba8888);
        }
    }

    private static SKImage Crop(SKImage whole,int x)
    {
        using var bitmap=SKBitmap.FromImage(whole);
        using var slice=new SKBitmap();
        Assert.True(bitmap.ExtractSubset(slice,new SKRectI(x,0,x+516,516)));
        return SKImage.FromBitmap(slice);
    }

    private static ViewportSnapshot View(TilePlacement placement,double x,double y,int size)
    {
        var center=TileGrid.TileLocalToWorld(new TileLocalPoint(x,y),new TileGeometryContext(placement,512));
        return new(new CameraState(center,15,0,Insets.Zero),new ViewportMetrics(new SizeD(size,size),1));
    }
}
