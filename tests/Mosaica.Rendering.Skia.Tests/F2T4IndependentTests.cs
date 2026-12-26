using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class F2T4IndependentTests(ITestOutputHelper output)
{
    const int Size=80;
    const double Zoom=15.75;
    static readonly double Scale=Math.Pow(2,Zoom-14);
    static readonly TilePlacement Left=new(new TileId(14,8191,8192),0);
    static readonly TilePlacement Right=new(new TileId(14,8192,8192),0);
    public static IEnumerable<object[]> Phases()
        => new[] {.25,.49,.5,.51,.75}.Select(p=>new object[]{p});

    [Theory]
    [MemberData(nameof(Phases))]
    public void OwnershipCountAndFourParentColors(double phase)
    {
        var items=new List<SkiaTileSubregionItem>();
        var placements=new List<TilePlacement>();
        var layouts=new List<TileSubregionLayout>();
        var view=View(40+phase,40+phase,0);
        try
        {
            for(var y=0;y<2;y++)
            for(var x=0;x<2;x++)
            {
                var p=new TilePlacement(new TileId(14,8191+x,8191+y),0);
                var l=new TileSubregionLayout(Zoom,14,1,1-x,1-y);
                placements.Add(p); layouts.Add(l);
                using var bitmap=new SKBitmap(l.PixelWidth,l.PixelHeight,SKColorType.Rgba8888,SKAlphaType.Premul);
                bitmap.Erase(SKColors.Red.WithAlpha(128));
                items.Add(new(SKImage.FromBitmap(bitmap),p,l));
            }
            using var surface=Present(view,items);
            using var pixels=surface.PeekPixels();
            var failures=0;
            for(var y=37;y<=44;y++)
            for(var x=37;x<=44;x++)
                if(Pixel(pixels,x,y)[3]!=128) failures++;
            output.WriteLine($"I phase={phase:R} total=64 failures={failures}");
            foreach(var item in items) item.Image.Dispose();
            items.Clear();
            var colors=new[]{"#ff0000","#00ff00","#0000ff","rgba(0,0,0,0)"};
            for(var i=0;i<4;i++)
                items.Add(new(Make(placements[i],layouts[i],colors[i],null,new(0,0,512,512)),placements[i],layouts[i]));
            using var colored=Present(view,items);
            using var cp=colored.PeekPixels();
            var prohibited=0; var empty=0; var heavy=0; var controls=0;
            for(var y=38;y<=42;y++)
            for(var x=38;x<=42;x++)
            {
                var owner=(y+.5<40+phase?0:2)+(x+.5<40+phase?0:1);
                var a=Pixel(cp,x,y);
                if(owner==3 && a[3]!=0) empty++;
                for(var c=0;c<3;c++) if(c!=owner && a[c]!=0) prohibited++;
                if(a[3]>129) heavy++;
            }
            foreach(var q in new[]{(35,35,0),(46,35,1),(35,46,2)})
            {
                var a=Pixel(cp,q.Item1,q.Item2);
                if(a[q.Item3]==128 && a[3]==128) controls++;
            }
            output.WriteLine($"III-corner phase={phase:R} samples=25 emptyFail={empty} forbiddenFail={prohibited} highFail={heavy} controls={controls}/3");
            Assert.Equal(3,controls);
            Assert.Equal(0,failures+empty+prohibited+heavy);
        }
        finally { foreach(var item in items) item.Image.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(Phases))]
    public void ContinuousSurfaceAndTransparentMasks(double phase)
    {
        var view=View(40+phase,40,320);
        var ll=new TileSubregionLayout(Zoom,14,1,1,1);
        var rl=new TileSubregionLayout(Zoom,14,1,0,1);
        var band=new SKRect(464,308,512,332);
        using var left=Make(Left,ll,"#ff0000",null,band);
        using var right=Make(Right,rl,"#ff0000",null,new(0,308,48,332));
        using var surface=Present(view,[new(left,Left,ll),new(right,Right,rl)]);
        using var pm=surface.PeekPixels();
        var lower=new List<byte>();
        for(var y=38;y<=42;y++)
        for(var x=38;x<=42;x++)
        {
            // Independent local Y uses the XYZ parent scale; strip [308,332]
            // projects to [40-12*Scale,40+12*Scale]. X straddles the two parents.
            Assert.InRange(320+(y+.5-40)/Scale,309,331);
            lower.Add(Pixel(pm,x,y)[3]);
        }
        output.WriteLine($"II phase={phase:R} alpha={string.Join(',',lower)}");
        // Frozen from 55036a4, t4-v8-9261-baseline.trx (five identical rows
        // per phase, with the center as the only reduced-alpha column).
        var centerBaseline=phase switch {.25=>96,.49=>65,.5=>64,.51=>0,.75=>76,_=>throw new ArgumentOutOfRangeException(nameof(phase))};
        var centerMinimum = Math.Max(0, centerBaseline - 1);
        for(var i=0;i<lower.Count;i++)
            Assert.InRange((int)lower[i],i%5==2?centerMinimum:128,129);
        Assert.Equal(128,Pixel(pm,32,40)[3]);
        Assert.Equal(128,Pixel(pm,48,40)[3]);
        Assert.All(lower,a=>Assert.InRange(a,0,129));

        // A distinct horizontal band ends far above this interior hole.
        using var strip=Make(Left,ll,"#ff0000",null,new(464,308,512,315));
        using var hole=Present(view,[new(strip,Left,ll)]);
        using var hp=hole.PeekPixels();
        Assert.InRange(320+(20.5-40)/Scale,308.5,314.5);
        Assert.Equal(128,Pixel(hp,32,20)[3]);
        var bad=0;
        for(var y=38;y<=42;y++)
        for(var x=38;x<=42;x++)
            if(Pixel(hp,x,y)[3]!=0) bad++;
        output.WriteLine($"III-hole phase={phase:R} samples=25 alphaFail={bad} control=128");
        Assert.Equal(0,bad);
    }

    [Theory]
    [InlineData("butt",.25)]
    [InlineData("butt",.75)]
    [InlineData("round",.25)]
    [InlineData("round",.75)]
    public void NothingDrawsBeyondLineCap(string cap,double phase)
    {
        double edge=40+phase, end=edge-Scale;
        var view=View(edge,40,320);
        var ll=new TileSubregionLayout(Zoom,14,1,1,1);
        using var image=Make(Left,ll,"#ff0000",cap,default);
        using var surface=Present(view,[new(image,Left,ll)]);
        using var pm=surface.PeekPixels();
        Assert.Equal(128,Pixel(pm,32,39)[3]);
        var count=0; var bad=0;
        for(var y=38;y<=42;y++)
        for(var x=38;x<=44;x++)
            if(x+.5>end+(cap=="round"?2:0)+1)
            {
                count++;
                if(Pixel(pm,x,y)[3]!=0) bad++;
            }
        Assert.True(count>0);
        output.WriteLine($"III-cap type={cap} phase={phase:R} samples={count} alphaFail={bad} control=128");
        Assert.Equal(0,bad);
    }

    [Theory]
    [MemberData(nameof(Phases))]
    public void ThickLineWithNoNeighborDoesNotInventCoverage(double phase)
    {
        var edge=40+phase;
        const int width=48;
        // Endpoint is one local coordinate before the seam. The round cap's
        // 24-physical-pixel radius substantially exceeds this room.
        Assert.True(width/2>Scale);
        var view=View(edge,40,320);
        var ll=new TileSubregionLayout(Zoom,14,1,1,1);
        using var image=Make(Left,ll,"#ff0000","round",default,width);
        using var surface=Present(view,[new(image,Left,ll)]);
        using var pm=surface.PeekPixels();
        Assert.Equal(128,Pixel(pm,28,39)[3]);
        var empty=0; var emptyFail=0; var colorFail=0; var high=0;
        for(var y=38;y<=42;y++)
        for(var x=38;x<=45;x++)
        {
            var sample=Pixel(pm,x,y);
            if(x+.5>=edge) { empty++; if(sample[3]!=0) emptyFail++; }
            if(sample[1]!=0 || sample[2]!=0) colorFail++;
            if(sample[3]>129) high++;
        }
        Assert.True(empty>0);
        output.WriteLine($"III-wide-no-neighbor phase={phase:R} samples={empty} emptyFail={emptyFail} forbiddenFail={colorFail} highFail={high}");
        Assert.Equal(0,emptyFail+colorFail+high);
    }

    static ViewportSnapshot View(double x,double y,double localY)
    {
        var origin=TileGrid.TileLocalToWorld(new(0,localY),new(Right,512));
        var ppm=512*Math.Pow(2,Zoom)/(2*WebMercator.WorldExtentMeters);
        return new(new CameraState(new(origin.X+(40-x)/ppm,origin.Y+(y-40)/ppm),Zoom,0,Insets.Zero),
            new ViewportMetrics(new(Size,Size),1));
    }

    static SKImage Make(TilePlacement placement,TileSubregionLayout layout,string color,string? cap,SKRect rectangle,int width=4)
    {
        var renderer=new SkiaTileRenderer();
        var json=cap is null
            ? $$$"""{"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[{"id":"l","type":"fill","source":"s","source-layer":"g","paint":{"fill-color":"{{{color}}}","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}"""
            : $$$"""{"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[{"id":"l","type":"line","source":"s","source-layer":"g","layout":{"line-cap":"{{{cap}}}"},"paint":{"line-color":"{{{color}}}","line-opacity":0.5,"line-width":{{{width}}}}}]}""";
        var style=StyleCompiler.Compile(json);
        Assert.Empty(style.Diagnostics);
        if(cap is not null)
        {
            TileLocalPoint[] line=[new(464,320),new(511,320)];
            using var data=renderer.PrepareTile("s",placement.Tile,new DecodedVectorTile([new DecodedLayer("g",2,512,
                [new DecodedFeature(null,new MvtLineGeometry([line]),new Dictionary<string,MvtValue>())])]),style,default);
            return SkiaTileLayerRaster.CreateSubregionGroup(renderer,data,placement,[0],layout,SKColorType.Rgba8888);
        }
        var path=new SKPath(); path.AddRect(rectangle);
        using var prepared=new SkiaPreparedTile(new("s",placement.Tile,default,style.Revision,RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(style.Layers[0],[new SkiaExtentBatch(512,
                [new SkiaPreparedFeature(MvtGeometryKind.Polygon,[path],null,null)])])]);
        return SkiaTileLayerRaster.CreateSubregionGroup(renderer,prepared,placement,[0],layout,SKColorType.Rgba8888);
    }

    static SKSurface Present(ViewportSnapshot view,IReadOnlyList<SkiaTileSubregionItem> items)
    {
        var surface=SKSurface.Create(new SKImageInfo(Size,Size,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        surface.Canvas.Clear(SKColors.Transparent);
        SkiaTileSubregionPresentation.Draw(surface.Canvas,view,items);
        return surface;
    }

    static ReadOnlySpan<byte> Pixel(SKPixmap pixels,int x,int y) =>
        pixels.GetPixelSpan().Slice(y*pixels.RowBytes+x*4,4);
}
