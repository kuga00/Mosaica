using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileSubregionSceneTests
{
    private static readonly TilePlacement Placement = new(new TileId(14,9000,7000),0);
    private static readonly TileSubregionLayout Layout = new(17,14,1.5,2,5);

    [Fact]
    public void CachedImagesOutliveCacheAndSceneOwnerUntilLastSceneReference()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"red","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(255,0,0,0.5)"}}]}
            """);
        var path = new SKPath(); path.AddRect(new SKRect(0,0,512,512));
        using var prepared = new SkiaPreparedTile(new PreparedTileKey("s",Placement.Tile,default,style.Revision,RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(style.Layers[0],[new SkiaExtentBatch(512,
                [new SkiaPreparedFeature(MvtGeometryKind.Polygon,[path],null,null)])])]);
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _=>new LeaseDrawPin<SkiaPreparedTile>(prepared,static()=>{}),static _=>{});
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(),SKColorType.Rgba8888,Layout.PixelBytes);
        var reference = cache.Acquire(lease,Placement,[0],Layout);
        var image = reference.Image;
        var budget = new TileSceneBudget(Layout.PixelBytes,1);
        var source = new[] { new SkiaTileImageScene.SubregionItem(reference,Placement,Layout) };
        using var scene = SkiaTileImageScene.TryCreateSubregions(source,budget)!;
        source[0] = default; // Input mutation cannot alter scene ownership or draw metadata.
        using var retained = scene.AcquireReference();
        cache.Dispose();
        Assert.Equal(0,cache.RetainedPixelBytes);
        Assert.Equal((Layout.PixelBytes,1),budget.Used);
        DrawAndCheck(scene.Draw,0);
        scene.Dispose();
        Assert.Throws<ObjectDisposedException>(()=>scene.AcquireReference());
        DrawAndCheck(retained.Draw,.25);
        DrawAndCheck(retained.Draw,-.25);
        Assert.NotEqual(IntPtr.Zero,image.Handle);
        retained.Dispose();
        Assert.Equal(IntPtr.Zero,image.Handle);
        Assert.Equal((0L,0),budget.Used);
        Assert.Throws<ObjectDisposedException>(()=>DrawAndCheck(retained.Draw,0));
        Assert.Equal(1,cache.GeneratedImageCount);
    }

    [Fact]
    public void DistinctReferencesToOneImageReserveOnceButBothRelease()
    {
        using var image = Image();
        using var owner = new SharedTileImage(image);
        var a = owner.Acquire(); var b = owner.Acquire();
        var budget = new TileSceneBudget(Layout.PixelBytes,1);
        using var scene = SkiaTileImageScene.TryCreateSubregions(
            [new(a,Placement,Layout),new(b,Placement,Layout)],budget)!;
        Assert.Equal((Layout.PixelBytes,1),budget.Used);
        owner.Dispose();
        scene.Dispose();
        Assert.Equal(IntPtr.Zero,image.Handle);
        Assert.Throws<ObjectDisposedException>(()=>a.Image);
        Assert.Throws<ObjectDisposedException>(()=>b.Image);
        Assert.Equal((0L,0),budget.Used);
    }

    [Fact]
    public void DifferentImagesOfEqualDimensionsRequireTwoBackingsAndFailureConsumesNeither()
    {
        using var first = Image(); using var second = Image();
        using var firstOwner = new SharedTileImage(first); using var secondOwner = new SharedTileImage(second);
        using var a = firstOwner.Acquire(); using var b = secondOwner.Acquire();
        var insufficient = new TileSceneBudget(2*Layout.PixelBytes-1,1);
        Assert.Null(SkiaTileImageScene.TryCreateSubregions([new(a,Placement,Layout),new(b,Placement,Layout)],insufficient));
        Assert.Equal((0L,0),insufficient.Used);
        Assert.Same(first,a.Image); Assert.Same(second,b.Image);
        var exact = new TileSceneBudget(2*Layout.PixelBytes,1);
        using var scene = SkiaTileImageScene.TryCreateSubregions([new(a,Placement,Layout),new(b,Placement,Layout)],exact)!;
        Assert.Equal((2*Layout.PixelBytes,1),exact.Used);
        using var thirdReference = firstOwner.Acquire();
        Assert.Null(SkiaTileImageScene.TryCreateSubregions([new(thirdReference,Placement,Layout)],exact));
        Assert.Same(first,thirdReference.Image);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("dimensions")]
    [InlineData("zoom")]
    [InlineData("dpi")]
    [InlineData("data")]
    [InlineData("disposed")]
    [InlineData("null")]
    public void InvalidInputDoesNotConsumeValidEarlierReferenceOrReserve(string fault)
    {
        using var first = Image(); using var second = Image();
        using var owner = new SharedTileImage(first); using var owner2 = new SharedTileImage(second);
        using var a = owner.Acquire(); using var b = owner2.Acquire();
        if(fault=="disposed") b.Dispose();
        var layout = fault switch
        {
            "dimensions"=>new TileSubregionLayout(17,14,1,2,5),
            "zoom"=>new TileSubregionLayout(18,14,1.5,2,5),
            "dpi"=>new TileSubregionLayout(17,14,1.50001,2,5),
            "data"=>new TileSubregionLayout(17,13,1.5,2,5),
            "null"=>null!, _=>Layout
        };
        var budget = new TileSceneBudget(10*Layout.PixelBytes);
        var error = Record.Exception(()=>SkiaTileImageScene.TryCreateSubregions(
            [new(a,Placement,Layout),new(fault=="duplicate"?a:b,Placement,layout)],budget));
        if(fault=="disposed") Assert.IsType<ObjectDisposedException>(error);
        else Assert.IsAssignableFrom<ArgumentException>(error);
        Assert.Equal((0L,0),budget.Used);
        Assert.Same(first,a.Image);
    }

    [Fact]
    public void ViewportMismatchFailsBeforeDrawingAndWholeSceneStillDraws()
    {
        using var image = Image(); using var owner = new SharedTileImage(image);
        var reference = owner.Acquire();
        using var scene = SkiaTileImageScene.TryCreateSubregions([new(reference,Placement,Layout)],new TileSceneBudget())!;
        using var target = SKSurface.Create(new SKImageInfo(200,200,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        foreach(var (zoom,dpi) in new[] { (17.25,1.5),(17.0,1.0) })
        {
            target.Canvas.Clear(SKColors.Green);
            var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0,0),zoom,0,Insets.Zero),
                new ViewportMetrics(new SizeD(200/dpi,200/dpi),dpi));
            Assert.Throws<ArgumentException>(()=>scene.Draw(target.Canvas,viewport));
            using var snapshot = target.Snapshot(); using var pixels=SKBitmap.FromImage(snapshot);
            Assert.All(pixels.Pixels,p=>Assert.Equal(SKColors.Green,p));
        }
        using var wholeImage = Image(512,512);
        using var wholeOwner = new SharedTileImage(wholeImage);
        var wholeRef = wholeOwner.Acquire();
        var reserved = new TileSceneBudget().TryReserve(512L*512*4)!;
        using var whole = new SkiaTileImageScene([new(wholeRef,Placement,0,new TileRasterLayout(14,14,1))],reserved);
        var center=TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(Placement,512));
        target.Canvas.Clear(SKColors.Transparent);
        whole.Draw(target.Canvas,new ViewportSnapshot(new CameraState(center,14,0,Insets.Zero),new ViewportMetrics(new SizeD(200,200),1)));
        using var drawn=target.Snapshot(); using var bitmap=SKBitmap.FromImage(drawn);
        Assert.Equal(new SKColor(255,0,0,128),bitmap.GetPixel(100,100));
    }

    private static SKImage Image(int width=772,int height=772)
    {
        using var bitmap=new SKBitmap(width,height,SKColorType.Rgba8888,SKAlphaType.Premul);
        bitmap.Erase(new SKColor(255,0,0,128));
        return SKImage.FromBitmap(bitmap);
    }

    private static void DrawAndCheck(Action<SKCanvas,ViewportSnapshot> draw,double phase)
    {
        const int size=200;
        var center=TileGrid.TileLocalToWorld(new TileLocalPoint(2.5*64-phase/12,5.5*64+phase/12),new TileGeometryContext(Placement,512));
        var view=new ViewportSnapshot(new CameraState(center,17,0,Insets.Zero),new ViewportMetrics(new SizeD(size/1.5,size/1.5),1.5));
        using var target=SKSurface.Create(new SKImageInfo(size,size,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        target.Canvas.Clear(SKColors.Transparent); draw(target.Canvas,view);
        using var snapshot=target.Snapshot(); using var bitmap=SKBitmap.FromImage(snapshot);
        Assert.All(bitmap.Pixels,p=>Assert.Equal(new SKColor(255,0,0,128),p));
    }
}
