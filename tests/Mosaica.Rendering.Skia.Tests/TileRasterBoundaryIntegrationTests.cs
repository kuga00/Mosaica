using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileRasterBoundaryIntegrationTests
{
    private const double P=1267.1353518862932;
    private const double Dpi=P/512;

    private static SkiaPreparedTile Prepare(TileId tile,string material="fill")
    {
        var style=StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"f","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(255,0,0,0.5)","fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        if(material=="line") style=StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"l","type":"line","source":"s","source-layer":"land","paint":{"line-color":"rgba(0,255,0,0.5)","line-width":12}}]}
            """);
        var path=new SKPath();
        path.AddRect(material switch {
            "band"=>new SKRect(480,-32,544,544),
            "transparent-edge"=>new SKRect(-32,-32,480,480),
            _=>new SKRect(-32,-32,544,544) });
        if(material=="line") { path.Reset(); path.MoveTo(-32,256); path.LineTo(544,256); }
        return new(new PreparedTileKey("s",tile,default,style.Revision,RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(style.Layers[0],[new SkiaExtentBatch(512,
                [new SkiaPreparedFeature(material=="line"?MvtGeometryKind.LineString:MvtGeometryKind.Polygon,[path],null,null)])])]);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void ProductRasterThroughPresentationHasNoKnownHoleOrDoubleAlpha(bool group)
    {
        foreach(var direction in new[]{"horizontal","vertical","four"})
        foreach(var phase in new[]{-.5,.5})
        foreach(var white in new[]{false,true})
        {
            var tileIds=direction switch {
                "horizontal"=>new[]{new TileId(12,2047,2047),new TileId(12,2048,2047)},
                "vertical"=>new[]{new TileId(12,2047,2047),new TileId(12,2047,2048)},
                _=>new[]{new TileId(12,2047,2047),new TileId(12,2048,2047),new TileId(12,2047,2048),new TileId(12,2048,2048)} };
            var prepared=tileIds.Select(t=>Prepare(t)).ToArray();
            var leases=prepared.Select(p=>new PreparedTileLease<SkiaPreparedTile>(p.Key,
                _=>new LeaseDrawPin<SkiaPreparedTile>(p,()=>{}),_=>{})).ToArray();
            try
            {
                var corner=TileGrid.TileLocalToWorld(new TileLocalPoint(0,0),new TileGeometryContext(new TilePlacement(new TileId(12,2048,2048),0),512));
                var metrics=new ViewportMetrics(new SizeD(1400/Dpi,1050/Dpi),Dpi);
                var baseView=new ViewportSnapshot(new CameraState(corner,12,0,Insets.Zero),metrics);
                var center=new ScreenProjector(baseView).Unproject(new ScreenPoint((700-phase)/Dpi,(525-phase)/Dpi));
                var view=new ViewportSnapshot(new CameraState(center,12,0,Insets.Zero),metrics);
                using var owner=new SkiaTileLayerImages(new SkiaTileRenderer(),SKColorType.Rgba8888);
                using var target=SKSurface.Create(new SKImageInfo(1400,1050,SKColorType.Rgba8888,SKAlphaType.Premul))!;
                target.Canvas.Clear(white?SKColors.White:SKColors.Transparent);
                if(group) SkiaTileLayerPresentation.DrawGroups(target.Canvas,view,owner,
                    leases.Select((l,i)=>new SkiaTileGroupLeaseItem(l,new(tileIds[i],0),0,0)).ToArray(),bounded:false);
                else SkiaTileLayerPresentation.Draw(target.Canvas,view,owner,
                    prepared.Select((p,i)=>new SkiaTileLayerPresentationItem(p,new(tileIds[i],0),0)).ToArray());
                using var image=target.Snapshot(); using var bitmap=SKBitmap.FromImage(image);
                var sampleX=direction=="vertical"?400:700;
                var sampleY=direction=="horizontal"?400:525;
                for(var y=sampleY-2;y<=sampleY+2;y++) for(var x=sampleX-2;x<=sampleX+2;x++)
                    Assert.Equal(white?new SKColor(255,127,127,255):new SKColor(255,0,0,128),bitmap.GetPixel(x,y));
            }
            finally { foreach(var lease in leases) lease.Dispose(); foreach(var p in prepared) p.Dispose(); }
        }
    }

    [Theory]
    [InlineData("band")] [InlineData("transparent-edge")]
    public void ProductRasterPreservesRealEdgeColorAndTransparency(string material)
    {
        var tile=new TileId(12,2048,2048);
        using var prepared=Prepare(tile,material);
        using var image=SkiaTileLayerRaster.CreateGroup(new SkiaTileRenderer(),prepared,new(tile,0),[0],12,Dpi,SKColorType.Rgba8888);
        using var bitmap=SKBitmap.FromImage(image);
        Assert.Equal(1268,image.Width);
        Assert.Equal(material=="band"?new SKColor(255,0,0,128):new SKColor(0,0,0,0),bitmap.GetPixel(1267,400));
        // A precise internal edge independently checks that ceil-sized pixels were not rescaled to core P.
        var boundary=480*Dpi;
        Assert.Equal(material=="band"?(byte)0:(byte)128,bitmap.GetPixel((int)boundary-2,400).Alpha);
        Assert.Equal(material=="band"?(byte)128:(byte)0,bitmap.GetPixel((int)boundary+2,400).Alpha);
    }

    [Fact]
    public void ProductBufferedLineReachesFractionalRasterEdgeAtUnchangedWidth()
    {
        var tile=new TileId(12,2048,2048);
        using var prepared=Prepare(tile,"line");
        using var image=SkiaTileLayerRaster.Create(new SkiaTileRenderer(),prepared,new(tile,0),0,12,Dpi,SKColorType.Rgba8888);
        using var bitmap=SKBitmap.FromImage(image);
        var cy=(int)(P/2);
        Assert.Equal(new SKColor(0,255,0,128),bitmap.GetPixel(1267,cy));
        Assert.Equal(0,bitmap.GetPixel(1267,cy-25).Alpha);
        Assert.Equal(0,bitmap.GetPixel(1267,cy+25).Alpha);
        var width=Enumerable.Range(cy-25,51).Count(y=>bitmap.GetPixel(400,y).Alpha>=64);
        Assert.InRange(width,(int)Math.Floor(12*Dpi),(int)Math.Ceiling(12*Dpi));
    }

    [Fact]
    public void FractionalLayoutNeverUsesCeilAllocationAsSourceCore()
    {
        var layout=new TileRasterLayout(12,12,Dpi);
        Assert.Equal(1268,layout.PixelSide);
        Assert.Equal(new SKRect(0,0,(float)P,(float)P),layout.SourceCore);
        Assert.NotEqual((float)layout.PixelSide,layout.SourceCore.Right);
    }

    [Theory]
    [InlineData(false,0)] [InlineData(false,1)] [InlineData(false,2)]
    [InlineData(true,0)] [InlineData(true,1)] [InlineData(true,2)]
    public void ProductRasterEdgeFaultReleasesSurfaceStripAndPinBeforeReturning(bool draw,int at)
    {
        using var prepared=Prepare(new TileId(12,2048,2048));
        var pins=0;
        using var lease=new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _=> { pins++; return new LeaseDrawPin<SkiaPreparedTile>(prepared,()=>pins--); },_=>{});
        var strips=new List<SKImage>(); var fault=new InvalidOperationException("edge fault");
        var diagnostics=new SkiaRenderSurfaceDiagnostics();
        var hooks=new SkiaTileRasterTestHooks { Edge=new TileRasterEdgeHooks {
            AfterCopy=strips.Add,
            BeforeCopy=i=> { if(!draw && i==at) throw fault; },
            BeforeDraw=i=> { if(draw && i==at) throw fault; }
        }};
        Assert.Same(fault,Assert.Throws<InvalidOperationException>(()=>SkiaTileLayerRaster.CreateGroup(
            new SkiaTileRenderer(),lease,new(prepared.Key.Tile,0),[0],12,Dpi,SKColorType.Rgba8888,diagnostics,hooks:hooks)));
        Assert.Equal(0,pins); Assert.Equal(1,diagnostics.NativeDisposeCount); Assert.Equal(0,diagnostics.SnapshotCount);
        Assert.All(strips,s=>Assert.Equal(IntPtr.Zero,s.Handle));
        using var retry=SkiaTileLayerRaster.CreateGroup(new SkiaTileRenderer(),lease,new(prepared.Key.Tile,0),[0],12,Dpi,SKColorType.Rgba8888);
        Assert.Equal(1268,retry.Width); Assert.Equal(0,pins);
    }
}
