using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class F2GeneratedCorner9268Tests(ITestOutputHelper output)
{
    const double Zoom=15.75;
    const int Size=88, Mid=44;
    const int DataZoom=14;

    [Theory]
    [InlineData(255,false)]
    [InlineData(128,false)]
    [InlineData(0,true)]
    public void FourGeneratedParentsMatchIndependentCornerOracle(int expectedAlpha,bool hole)
    {
        // One world-space rectangle, centered on the four-parent intersection,
        // with an optional even-odd hole. All parents independently get the
        // same complete geometry translated to their own local coordinates.
        // For every XY phase, the central 5×5 is strictly inside the fill
        // or the hole, away from any genuine geometric or AA edge.
        var items=new List<SkiaTileSubregionItem>();
        var renderer=new SkiaTileRenderer();
        var opacity=expectedAlpha==128?"0.5":"1";
        var style=StyleCompiler.Compile($$$"""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"fill","type":"fill","source":"s","source-layer":"g","paint":{
            "fill-color":"#2864a0","fill-opacity":{{{opacity}}},"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        Assert.Empty(style.Diagnostics);
        try
        {
            for(var y=0;y<2;y++)
            for(var x=0;x<2;x++)
            {
                var p=new TilePlacement(new TileId(DataZoom,8191+x,8191+y),0);
                var l=new TileSubregionLayout(Zoom,DataZoom,1,1-x,1-y);
                var u=512*(1-x); var v=512*(1-y);
                var path=new SKPath { FillType=SKPathFillType.EvenOdd };
                path.AddRect(new(u-64,v-64,u+64,v+64));
                if(hole) path.AddRect(new(u-4,v-4,u+4,v+4));
                using var prepared=new SkiaPreparedTile(new("s",p.Tile,default,style.Revision,RenderBackendKind.Skia),
                    [new SkiaPreparedDrawable(style.Layers[0],[new SkiaExtentBatch(512,
                        [new SkiaPreparedFeature(MvtGeometryKind.Polygon,[path],null,null)])])]);
                items.Add(new(SkiaTileLayerRaster.CreateSubregionGroup(renderer,prepared,p,[0],l,SKColorType.Rgba8888),p,l));
            }
            using var surface=SKSurface.Create(new SKImageInfo(Size,Size,SKColorType.Rgba8888,SKAlphaType.Premul))!;
            var phases=new[]{.25,.49,.5,.51,.75};
            byte[] expected=expectedAlpha switch {255=>[40,100,160,255],128=>[20,50,80,128],_=>[0,0,0,0]};
            var failed=0; var strictAlpha=0; var max=0;var controlFailed=0;
            var ppm=512*Math.Pow(2,Zoom)/(2*WebMercator.WorldExtentMeters);
            foreach(var px in phases)
            foreach(var py in phases)
            {
                // The chosen parent intersection is the mathematical Web
                // Mercator origin. A separately defined camera places it at
                // (Mid+px,Mid+py) in physical pixels.
                var view=new ViewportSnapshot(new CameraState(new(-px/ppm,py/ppm),Zoom,0,Insets.Zero),new ViewportMetrics(new(Size,Size),1));
                surface.Canvas.Clear(SKColors.Transparent);
                SkiaTileSubregionPresentation.Draw(surface.Canvas,view,items);
                using var pixels=surface.PeekPixels();
                for(var y=Mid-2;y<=Mid+2;y++)
                for(var x=Mid-2;x<=Mid+2;x++)
                {
                    var measured=pixels.GetPixelSpan().Slice(y*pixels.RowBytes+4*x,4);
                    var d=0;
                    for(var c=0;c<4;c++) d=Math.Max(d,Math.Abs(measured[c]-expected[c]));
                    max=Math.Max(max,d);
                    var alphaBad=(expectedAlpha is 0 or 255) && measured[3]!=expectedAlpha;
                    if(alphaBad) strictAlpha++;
                    if(alphaBad||d>1) failed++;
                }
                foreach(var (x,y) in new[]{(22,22),(66,22),(22,66),(66,66)})
                {
                    var a=pixels.GetPixelSpan()[y*pixels.RowBytes+4*x+3];
                    if(a!=(expectedAlpha==128?128:255)) controlFailed++;
                }
            }
            output.WriteLine($"corner alpha={expectedAlpha} samples=625 max={max} invalid={failed} strictAlpha={strictAlpha} nonemptyControls=100 controlFailures={controlFailed}");
            Assert.Equal(0,controlFailed);
            Assert.Equal(0,failed);
        }
        finally { foreach(var i in items) i.Image.Dispose(); }
    }
}
