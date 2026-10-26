using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileNoOpTests
{
    [Theory]
    [InlineData("release", false)]
    [InlineData("release", true)]
    [InlineData("draw", false)]
    [InlineData("draw", true)]
    [InlineData("obsolete", false)]
    [InlineData("obsolete", true)]
    [InlineData("success", false)]
    [InlineData("success", true)]
    public void ClassificationPinIsReleasedBeforePresentationAndFaultsArePreserved(string mode, bool bounded)
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 0);
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"land","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"#0000ff"}}]}
            """);
        using var path = new SKPath();
        path.AddRect(new SKRect(64,64,448,448));
        using var prepared = new SkiaPreparedTile(new PreparedTileKey("s",tile,default,style.Revision,RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(style.Layers[0], [new SkiaExtentBatch(512,
                [new SkiaPreparedFeature(MvtGeometryKind.Polygon,[new SKPath(path)],new SkiaPaintDescriptor(default,1),null)])])]);
        var active = 0; var acquired = 0; var released = 0;
        var releaseFault = new InvalidOperationException("classification release");
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key, _ =>
        {
            active++; acquired++;
            var first = acquired == 1;
            return new LeaseDrawPin<SkiaPreparedTile>(prepared, () =>
            {
                active--; released++;
                if (first && mode == "release") throw releaseFault;
            });
        }, static _ => { });
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888, maxRetainedPixelBytes:0);
        if (bounded) owner.PrepareBoundedWorkingSet([]);
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(placement,512));
        var view = new ViewportSnapshot(new CameraState(center,2,0,Insets.Zero),new ViewportMetrics(new SizeD(512,512),1));
        using var surface = SKSurface.Create(new SKImageInfo(512,512,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        // Unbounded needs one retained image; capacity does not affect pin order.
        using var unboundedOwner = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888);
        var selectedOwner = bounded ? owner : unboundedOwner;
        var drawFault = new InvalidOperationException("draw");
        var obsolete = new OperationCanceledException("obsolete");
        var checkedCount = 0; var drawCalls = 0; SKImage? temporary = null;
        var error = Record.Exception(() => SkiaTileLayerPresentation.Draw(surface.Canvas,view,selectedOwner,
            [new SkiaTileLayerLeasePresentationItem(lease,placement,0)], () =>
            {
                if (++checkedCount == 2)
                {
                    Assert.Equal(0,active);
                    if (mode == "obsolete") throw obsolete;
                }
            }, bounded, hooks:new SkiaTilePresentationTestHooks
            {
                AfterTemporaryCreated = image => temporary = image,
                BeforeDraw = () => { Assert.Equal(0,active); drawCalls++; if (mode == "draw") throw drawFault; }
            }));
        if (mode == "release") { Assert.Same(releaseFault,error); Assert.Equal(1,checkedCount); Assert.Equal(0,drawCalls); }
        else if (mode == "draw") Assert.Same(drawFault,error);
        else if (mode == "obsolete") Assert.Same(obsolete,error);
        else Assert.Null(error);
        Assert.Equal(0,active); Assert.Equal(acquired,released);
        if (bounded && mode != "release") Assert.NotNull(temporary);
        if (temporary is not null) Assert.Equal(IntPtr.Zero,temporary.Handle);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void ZoomVisibilityUsesInclusiveMinimumAndExclusiveMaximum(int zoom, bool expected)
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(zoom, 0, 0);
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"visible","type":"fill","minzoom":2,"maxzoom":3,"source":"s","source-layer":"land","paint":{"fill-color":"#0000ff"}}]}
            """);
        using var path = new SKPath();
        path.AddRect(new SKRect(1,1,10,10));
        // Hand-built managed fixture owns a separate native path through prepared.
        var feature = new SkiaPreparedFeature(MvtGeometryKind.Polygon, [new SKPath(path)],
            new SkiaPaintDescriptor(default,1), null);
        using var prepared = new SkiaPreparedTile(new PreparedTileKey("s",tile,default,style.Revision,RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(style.Layers[0],[new SkiaExtentBatch(512,[feature])])]);
        Assert.Equal(expected, SkiaTileLayerRaster.HasDrawWork(prepared,new(tile,0),0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmptyBatchStillRejectsInvalidExtentOnlyWhenVisible(bool visible)
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2,1,1);
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"empty","type":"fill","minzoom":2,"source":"s","source-layer":"land","paint":{"fill-color":"#0000ff"}}]}
            """);
        var actualTile = visible ? tile : new TileId(1,0,0);
        using var prepared = new SkiaPreparedTile(new PreparedTileKey("s",actualTile,default,style.Revision,RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(style.Layers[0],[new SkiaExtentBatch(0,[])])]);
        var placement = new TilePlacement(actualTile,0);
        if (visible)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => SkiaTileLayerRaster.HasDrawWork(prepared,placement,0));
            Assert.Throws<ArgumentOutOfRangeException>(() => SkiaTileLayerRaster.Create(renderer,prepared,placement,0,2,1,SKColorType.Rgba8888));
        }
        else Assert.False(SkiaTileLayerRaster.HasDrawWork(prepared,placement,0));
    }

    [Fact]
    public void EmptyAndHiddenSlicesDoNotConsumeBudgetOrGeneratePixels()
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 0);
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"empty","type":"fill","source":"s","source-layer":"missing","paint":{"fill-color":"#ff0000"}},
            {"id":"hidden","type":"fill","minzoom":3,"source":"s","source-layer":"land","paint":{"fill-color":"#00ff00"}},
            {"id":"visible","type":"fill","minzoom":2,"maxzoom":3,"source":"s","source-layer":"land","paint":{"fill-color":"#0000ff"}}]}
            """);
        var geometry = new DecodedVectorTile([new DecodedLayer("missing", 2, 512, []), new DecodedLayer("land", 2, 512,
            [new DecodedFeature(null, new MvtPolygonGeometry([new MvtPolygon([
                new TileLocalPoint(64,64),new TileLocalPoint(448,64),new TileLocalPoint(448,448),new TileLocalPoint(64,448)],
                MvtPolygon.NoHoles)]), new Dictionary<string,MvtValue>())])]);
        using var prepared = renderer.PrepareTile("s", tile, geometry, style, default);
        var pins = 0;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _ => { pins++; return new LeaseDrawPin<SkiaPreparedTile>(prepared, () => pins--); }, static _ => { });
        var items = Enumerable.Range(0,3).Select(l => new SkiaTileLayerLeasePresentationItem(lease,placement,l)).ToArray();
        using var owner = new SkiaTileLayerImages(renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:SkiaTileLayerImages.ImagePixelBytes);
        owner.PrepareBoundedWorkingSet(items);
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(placement,512));
        var view = new ViewportSnapshot(new CameraState(center,2,0,Insets.Zero),new ViewportMetrics(new SizeD(512,512),1));
        using var actual = SKSurface.Create(new SKImageInfo(512,512,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        using var expected = SKSurface.Create(new SKImageInfo(512,512,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        actual.Canvas.Clear(SKColors.Transparent); expected.Canvas.Clear(SKColors.Transparent);
        foreach(var item in items)
        {
            using var image=SkiaTileLayerRaster.Create(renderer,prepared,placement,item.DocumentLayerIndex,2,1,SKColorType.Rgba8888);
            expected.Canvas.DrawImage(image,0,0);
        }
        SkiaTileLayerPresentation.Draw(actual.Canvas,view,owner,items,bounded:true);
        using var a=actual.Snapshot(); using var e=expected.Snapshot();
        using var ab=SKBitmap.FromImage(a); using var eb=SKBitmap.FromImage(e);
        Assert.Equal(eb.Bytes,ab.Bytes);
        Assert.Equal(1,owner.GeneratedImageCount);
        Assert.Equal(0,owner.TemporaryImageCount);
        Assert.Equal(SkiaTileLayerImages.ImagePixelBytes,owner.RetainedPixelBytes);
        using(var scene=owner.TryAcquireScene(items,new TileSceneBudget(SkiaTileLayerImages.ImagePixelBytes))) Assert.NotNull(scene);
        Assert.Null(owner.TryAcquireScene(items.Take(2).ToArray(),new TileSceneBudget()));
        owner.RetainOnly([]);
        Assert.Null(owner.TryAcquireScene(items,new TileSceneBudget()));
        Assert.Equal(0,pins);
    }
}
