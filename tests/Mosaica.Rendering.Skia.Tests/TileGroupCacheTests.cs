using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed partial class TileGroupCacheTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(1.75)]
    public void CameraZoomKeysPreserveBothRastersAndChargeActualPixels(double dpi)
    {
        using var a = new Fixture();
        var firstBytes = checked((long)Math.Pow(Math.Ceiling(512 * Math.Pow(2, .137) * dpi), 2) * 4);
        var secondBytes = checked((long)Math.Pow(Math.Ceiling(512 * Math.Pow(2, .25) * dpi), 2) * 4);
        using var owner = new SkiaTileLayerImages(a.Renderer, SKColorType.Rgba8888,
            maxRetainedPixelBytes: firstBytes + secondBytes);
        owner.SetRasterViewport(2.137, dpi);
        owner.PrepareBoundedGroupWorkingSet([a.Item()], retainOffscreen: true);
        var first = owner.GetOrCreateGroup(a.Lease, a.Placement, 0, 1);
        Assert.Equal((int)Math.Ceiling(512 * Math.Pow(2, .137) * dpi), first.Width);
        owner.SetRasterViewport(2.25, dpi);
        owner.PrepareBoundedGroupWorkingSet([a.Item()], retainOffscreen: true);
        var second = owner.GetOrCreateGroup(a.Lease, a.Placement, 0, 1);
        Assert.NotSame(first, second);
        Assert.Equal((int)Math.Ceiling(512 * Math.Pow(2, .25) * dpi), second.Width);
        Assert.Equal(firstBytes + secondBytes, owner.RetainedPixelBytes);
        owner.SetRasterViewport(2.137, dpi);
        owner.PrepareBoundedGroupWorkingSet([a.Item()], retainOffscreen: true);
        Assert.Same(first, owner.GetOrCreateGroup(a.Lease, a.Placement, 0, 1));
        Assert.Equal(2, owner.GeneratedImageCount);
        using var temporary = owner.CreateTemporaryGroup(a.Lease, a.Placement, 0, 1);
        Assert.Equal(first.Width, temporary.Width);
        Assert.Equal(firstBytes + secondBytes, owner.RetainedPixelBytes);
        var budget = new TileSceneBudget(firstBytes);
        using var scene = owner.TryAcquireGroupScene([a.Item()], budget);
        Assert.NotNull(scene);
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256), new TileGeometryContext(a.Placement, 512));
        var view = new ViewportSnapshot(new CameraState(center, 2.137, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(400, 400), dpi));
        using var surface = SKSurface.Create(new SKImageInfo((int)(400 * dpi), (int)(400 * dpi),
            SKColorType.Rgba8888, SKAlphaType.Premul))!;
        surface.Canvas.Clear(SKColors.Transparent);
        scene!.Draw(surface.Canvas, view);
        using var before = surface.Snapshot();
        using var beforePixels = SKBitmap.FromImage(before);
        using var sourcePixels = SKBitmap.FromImage(first);
        var color = sourcePixels.GetPixel(first.Width / 2, first.Height / 2);
        Assert.Equal(color, beforePixels.GetPixel((int)(200 * dpi), (int)(200 * dpi)));
        // Fixture's blue rectangle starts at tile-local x128; center is x256.
        // Compute the boundary independently of ScreenProjector/scene/layout.
        var blueEdge = (200 - 128 * Math.Pow(2, .137)) * dpi;
        var sampleY = (int)(200 * dpi);
        var red = SKColors.Red;
        var purple = new SKColor(127, 0, 128, 255);
        Assert.Equal(red, beforePixels.GetPixel((int)Math.Floor(blueEdge) - 2, sampleY));
        Assert.Equal(purple, beforePixels.GetPixel((int)Math.Ceiling(blueEdge) + 2, sampleY));
        var traversedX = (int)Math.Floor(blueEdge - 10 * dpi);
        Assert.Equal(red, beforePixels.GetPixel(traversedX, sampleY));
        var pan = new ScreenProjector(view).Unproject(new ScreenPoint(220, 200));
        surface.Canvas.Clear(SKColors.Transparent);
        scene.Draw(surface.Canvas, new(new CameraState(pan, 2.137, 0, Insets.Zero), view.Metrics));
        using var after = surface.Snapshot();
        using var afterPixels = SKBitmap.FromImage(after);
        Assert.Equal(color, afterPixels.GetPixel((int)(180 * dpi), (int)(200 * dpi)));
        var movedEdge = blueEdge - 20 * dpi;
        Assert.Equal(red, afterPixels.GetPixel((int)Math.Floor(movedEdge) - 2, sampleY));
        Assert.Equal(purple, afterPixels.GetPixel((int)Math.Ceiling(movedEdge) + 2, sampleY));
        Assert.Equal(purple, afterPixels.GetPixel(traversedX, sampleY));
        Assert.Equal(2, owner.GeneratedImageCount);
        Assert.Throws<ArgumentException>(() => scene.Draw(surface.Canvas,
            new(new CameraState(center, 2.25, 0, Insets.Zero), view.Metrics)));
        owner.Dispose();
        Assert.NotEqual(IntPtr.Zero, first.Handle);
        scene.Dispose();
        Assert.Equal(IntPtr.Zero, first.Handle);
        Assert.Equal((0L, 0), budget.Used);
    }

    [Theory]
    [InlineData(1)] [InlineData(1.25)] [InlineData(1.75)] [InlineData(2)]
    [InlineData(1.0001)]
    public void HighDpiPanAndSceneReuseActualPixelsAndRejectDifferentDpi(double dpi)
    {
        using var a=new Fixture(); using var b=new Fixture(2);
        var layout=new TileRasterLayout(2,2,dpi);
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:layout.PixelBytes*2);
        owner.SetRasterScale(dpi);
        owner.PrepareBoundedGroupWorkingSet([a.Item(),b.Item()],retainOffscreen:true);
        var ai=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        var bi=owner.GetOrCreateGroup(b.Lease,b.Placement,0,1);
        Assert.Equal(layout.PixelSide,ai.Width);
        Assert.Equal(layout.PixelBytes*2,owner.RetainedPixelBytes);
        var budget=new TileSceneBudget(layout.PixelBytes*2);
        using var scene=owner.TryAcquireGroupScene([a.Item(),a.Item(),b.Item()],budget);
        Assert.NotNull(scene); Assert.Equal((layout.PixelBytes*2,1),budget.Used);
        owner.PrepareBoundedGroupWorkingSet([b.Item()],retainOffscreen:true);
        owner.PrepareBoundedGroupWorkingSet([a.Item()],retainOffscreen:true);
        Assert.Same(ai,owner.GetOrCreateGroup(a.Lease,a.Placement,0,1));
        Assert.Same(bi,owner.GetOrCreateGroup(b.Lease,b.Placement,0,1));
        Assert.Equal(2,owner.GeneratedImageCount);
        using var raster=SKSurface.Create(new SKImageInfo(layout.PixelSide,layout.PixelSide,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        var center=TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(a.Placement,512));
        var view=new ViewportSnapshot(new CameraState(center,2,0,Insets.Zero),new ViewportMetrics(new SizeD(512,512),dpi));
        scene!.Draw(raster.Canvas,view);
        using var actualImage=raster.Snapshot(); using var actual=SKBitmap.FromImage(actualImage);
        using var expected=SKBitmap.FromImage(ai);
        Assert.Equal(expected.Bytes,actual.Bytes);
        Assert.Throws<ArgumentException>(()=>scene.Draw(raster.Canvas,new(view.Camera,new ViewportMetrics(new SizeD(512,512),dpi+.125))));
        owner.Dispose(); Assert.NotEqual(IntPtr.Zero,ai.Handle);
        scene.Dispose(); Assert.Equal(IntPtr.Zero,ai.Handle); Assert.Equal((0L,0),budget.Used);
    }

    [Fact]
    public void DpiKeysAndWorkingSetUseDifferentActualByteCosts()
    {
        using var a=new Fixture();
        var low=new TileRasterLayout(2,2,1); var high=new TileRasterLayout(2,2,1.75);
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:low.PixelBytes+high.PixelBytes);
        owner.PrepareBoundedGroupWorkingSet([a.Item()],retainOffscreen:true);
        var first=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        owner.SetRasterScale(1.75);
        owner.PrepareBoundedGroupWorkingSet([a.Item()],retainOffscreen:true);
        var second=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        Assert.NotSame(first,second);
        Assert.Equal(low.PixelBytes+high.PixelBytes,owner.RetainedPixelBytes);
        owner.SetRasterScale(1);
        owner.PrepareBoundedGroupWorkingSet([a.Item()],retainOffscreen:true);
        Assert.Same(first,owner.GetOrCreateGroup(a.Lease,a.Placement,0,1));
        var tooSmall=new TileSceneBudget(high.PixelBytes-1);
        owner.SetRasterScale(1.75);
        Assert.Null(owner.TryAcquireGroupScene([a.Item()],tooSmall));
        Assert.Equal((0L,0),tooSmall.Used);
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly SkiaTileRenderer Renderer = new();
        internal readonly SkiaPreparedTile Prepared;
        internal readonly PreparedTileLease<SkiaPreparedTile> Lease;
        internal readonly TilePlacement Placement;
        internal int Pins, Acquired;
        internal int FailReleaseAt = -1;
        internal readonly Exception Fault = new InvalidOperationException("pin release");
        internal Fixture(int x = 1, bool empty = false)
        {
            var tile = new TileId(2,x,1);
            Placement = new(tile,0);
            var style = StyleCompiler.Compile("""
                {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
                {"id":"a","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"#ff0000"}},
                {"id":"b","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(0,0,255,0.5)"}},
                {"id":"empty","type":"fill","source":"s","source-layer":"none"},
                {"id":"symbol","type":"symbol","source":"s","source-layer":"land"}]}
                """);
            var drawables = new List<SkiaPreparedDrawable>();
            for (var i=0;i<4;i++)
            {
                var features = new List<SkiaPreparedFeature>();
                if (!empty && i<2)
                {
                    var path = new SKPath(); path.AddRect(new SKRect(64+i*64,64,448,448));
                    features.Add(new SkiaPreparedFeature(MvtGeometryKind.Polygon,[path],null,null));
                }
                drawables.Add(new(style.Layers[i],[new SkiaExtentBatch(512,features)]));
            }
            Prepared = new(new PreparedTileKey("s",tile,default,style.Revision,RenderBackendKind.Skia),drawables);
            Lease = new(Prepared.Key,_ =>
            {
                Pins++; var number = ++Acquired;
                return new LeaseDrawPin<SkiaPreparedTile>(Prepared,() => { Pins--; if(number==FailReleaseAt) throw Fault; });
            },static _=>{});
        }
        internal SkiaTileGroupLeaseItem Item(int first=0,int last=1,int wrap=0) => new(Lease,new(Placement.Tile,wrap),first,last);
        public void Dispose() { Lease.Dispose(); Prepared.Dispose(); Assert.Equal(0,Pins); }
    }

    [Fact]
    public void TwoTilesUseTwoImagesAndReversePanReusesOffscreenImages()
    {
        using var a=new Fixture(); using var b=new Fixture(2);
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:2*SkiaTileLayerImages.ImagePixelBytes);
        owner.PrepareBoundedGroupWorkingSet([a.Item(),b.Item()],retainOffscreen:true);
        Assert.True(owner.TryGetOrCreateSelectedGroup(a.Lease,a.Placement,0,1,out var ai));
        Assert.True(owner.TryGetOrCreateSelectedGroup(b.Lease,b.Placement,0,1,out var bi));
        Assert.Equal(2,owner.GeneratedImageCount);
        Assert.Equal(2*SkiaTileLayerImages.ImagePixelBytes,owner.RetainedPixelBytes);
        owner.PrepareBoundedGroupWorkingSet([b.Item()],retainOffscreen:true);
        owner.PrepareBoundedGroupWorkingSet([a.Item()],retainOffscreen:true);
        Assert.Same(ai,owner.GetOrCreateGroup(a.Lease,a.Placement,0,1));
        Assert.Same(bi,owner.GetOrCreateGroup(b.Lease,b.Placement,0,1));
        Assert.Equal(2,owner.GeneratedImageCount);
        using var expected=SkiaTileLayerRaster.CreateGroup(a.Renderer,a.Prepared,a.Placement,[0,1],2,1,SKColorType.Rgba8888);
        using var eb=SKBitmap.FromImage(expected); using var ab=SKBitmap.FromImage(ai!);
        Assert.Equal(eb.Bytes,ab.Bytes);
        owner.Dispose(); Assert.Equal(IntPtr.Zero,ai!.Handle); Assert.Equal(IntPtr.Zero,bi!.Handle);
    }

    [Fact]
    public void MissingGroupSceneRollsBackAcquiredReferencesAndReservation()
    {
        using var a=new Fixture(); using var b=new Fixture(2);
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888);
        var image=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        var budget=new TileSceneBudget(4*SkiaTileLayerImages.ImagePixelBytes);
        Assert.Null(owner.TryAcquireGroupScene([a.Item(),b.Item()],budget)); // Acquire A, then miss B.
        Assert.Equal((0L,0),budget.Used);
        owner.Dispose(); Assert.Equal(IntPtr.Zero,image.Handle); // No leaked scene ref to A.
    }

    [Theory]
    [InlineData("success")] [InlineData("draw")] [InlineData("obsolete")]
    public void GroupTemporaryFaultsReleasePixelsBeforeReturnAndDoNotHoldPinsDuringDraw(string mode)
    {
        using var a=new Fixture();
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:0);
        owner.PrepareBoundedGroupWorkingSet([a.Item()]);
        using var surface=SKSurface.Create(new SKImageInfo(512,512,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        var c=TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(a.Placement,512));
        var view=new ViewportSnapshot(new CameraState(c,2,0,Insets.Zero),new ViewportMetrics(new SizeD(512,512),1));
        var drawFault=new InvalidOperationException("draw"); var obsolete=new OperationCanceledException("obsolete");
        SKImage? temporary=null; var checks=0;
        var error=Record.Exception(()=>SkiaTileLayerPresentation.DrawGroups(surface.Canvas,view,owner,[a.Item()],
            ()=> { if(++checks==2) { Assert.Equal(0,a.Pins); if(mode=="obsolete")throw obsolete; } },
            hooks:new SkiaTilePresentationTestHooks
            {
                AfterTemporaryCreated=image=>temporary=image,
                BeforeDraw=()=>{ Assert.Equal(0,a.Pins); if(mode=="draw")throw drawFault; }
            }));
        if(mode=="success")Assert.Null(error); else Assert.Same(mode=="draw" ? (Exception)drawFault : obsolete,error);
        Assert.NotNull(temporary); Assert.Equal(IntPtr.Zero,temporary.Handle);
        Assert.Equal(0,a.Pins); Assert.Equal(0,owner.RetainedPixelBytes);
    }

    [Theory]
    [InlineData(false,0.0)] [InlineData(false,0.5)] [InlineData(false,0.25)]
    [InlineData(true,0.0)] [InlineData(true,0.5)] [InlineData(true,0.25)]
    public void GroupPresentationAndSceneAgreeAtHorizontalAndVerticalFractionalBoundaries(bool vertical,double offset)
    {
        using var a=new Fixture();
        // Reuse geometry at a distinct placement via a separate prepared identity.
        var tile=vertical ? new TileId(2,1,2) : new TileId(2,2,1);
        var style=StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"a","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"#ff0000"}},
            {"id":"b","type":"line","source":"s","source-layer":"land","paint":{"line-color":"rgba(0,0,255,0.5)","line-width":17}}]}
            """);
        SkiaPreparedTile Prepare(TileId id)
        {
            var fill=new SKPath(); fill.AddRect(new SKRect(-16,-16,528,528));
            var line=new SKPath(); line.MoveTo(-32,60.25f); line.LineTo(544,460.75f);
            return new(new PreparedTileKey("s",id,default,style.Revision,RenderBackendKind.Skia),[
                new(style.Layers[0],[new SkiaExtentBatch(512,[new SkiaPreparedFeature(MvtGeometryKind.Polygon,[fill],null,null)])]),
                new(style.Layers[1],[new SkiaExtentBatch(512,[new SkiaPreparedFeature(MvtGeometryKind.LineString,[line],null,null)])])]);
        }
        using var p0=Prepare(a.Placement.Tile); using var p1=Prepare(tile);
        using var l0=new PreparedTileLease<SkiaPreparedTile>(p0.Key,_=>new LeaseDrawPin<SkiaPreparedTile>(p0,static()=>{}),static _=>{});
        using var l1=new PreparedTileLease<SkiaPreparedTile>(p1.Key,_=>new LeaseDrawPin<SkiaPreparedTile>(p1,static()=>{}),static _=>{});
        SkiaTileGroupLeaseItem[] items=[new(l0,a.Placement,0,1),new(l1,new(tile,0),0,1)];
        var center=TileGrid.TileLocalToWorld(new TileLocalPoint(vertical ? 256+offset : 512+offset,
            vertical ? 512+offset : 256+offset),new TileGeometryContext(a.Placement,512));
        var view=new ViewportSnapshot(new CameraState(center,2,0,Insets.Zero),new ViewportMetrics(new SizeD(768,768),1));
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888);
        owner.PrepareBoundedGroupWorkingSet(items);
        using var actual=SKSurface.Create(new SKImageInfo(768,768,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        using var expected=SKSurface.Create(new SKImageInfo(768,768,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        actual.Canvas.Clear(SKColors.Transparent); expected.Canvas.Clear(SKColors.Transparent);
        SkiaTileLayerPresentation.DrawGroups(actual.Canvas,view,owner,items);
        foreach(var (raw,placement) in new[]{(p0,a.Placement),(p1,new TilePlacement(tile,0))})
        {
            using var tileSurface=SKSurface.Create(new SKImageInfo(512,512,SKColorType.Rgba8888,SKAlphaType.Premul))!;
            tileSurface.Canvas.Clear(SKColors.Transparent);
            var c=TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(placement,512));
            var tv=new ViewportSnapshot(new CameraState(c,2,0,Insets.Zero),new ViewportMetrics(new SizeD(512,512),1));
            using(var surface=SkiaRenderSurface.Borrow(tileSurface.Canvas,new SizeD(512,512),new PhysicalPoint(0,0)))
            using(var frame=a.Renderer.BeginFrame(surface,tv))
                foreach(var layer in new[]{0,1}) a.Renderer.DrawTileLayerSlice(frame,raw,placement,layer);
            using var image=tileSurface.Snapshot();
            var origin=new ScreenProjector(view).Project(new RenderInputPoint.World(TileGrid.TileLocalToWorld(
                new TileLocalPoint(0,0),new TileGeometryContext(placement,512))));
            expected.Canvas.DrawImage(image,(float)origin.X,(float)origin.Y);
        }
        using var ai=actual.Snapshot(); using var ei=expected.Snapshot();
        using var ab=SKBitmap.FromImage(ai); using var eb=SKBitmap.FromImage(ei);
        Assert.Equal(eb.Bytes,ab.Bytes);
        for(var t=180;t<580;t++) Assert.Equal(255,ab.GetPixel(vertical ? 384 : t,vertical ? t : 384).Alpha);
        var budget=new TileSceneBudget(); using var scene=Assert.IsType<SkiaTileImageScene>(owner.TryAcquireGroupScene(items,budget));
        owner.Dispose(); actual.Canvas.Clear(SKColors.Transparent); scene.Draw(actual.Canvas,view);
        using var si=actual.Snapshot(); using var sb=SKBitmap.FromImage(si); Assert.Equal(eb.Bytes,sb.Bytes);
        scene.Dispose(); Assert.Equal((0L,0),budget.Used);
    }

    [Fact]
    public void SingletonAliasesSingleLayerButOtherRangesPreparedAndWrapsDoNotAlias()
    {
        using var a=new Fixture(); using var sameValues=new Fixture();
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888);
        var single=owner.GetOrCreate(a.Lease,a.Placement,0);
        Assert.Same(single,owner.GetOrCreateGroup(a.Lease,a.Placement,0,0));
        var group=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        Assert.NotSame(single,group);
        Assert.NotSame(group,owner.GetOrCreateGroup(a.Lease,a.Placement,0,2)); // Empty tail retains range identity.
        Assert.NotSame(group,owner.GetOrCreateGroup(sameValues.Lease,sameValues.Placement,0,1));
        Assert.NotSame(group,owner.GetOrCreateGroup(a.Lease,new(a.Placement.Tile,1),0,1));
        Assert.Equal(5,owner.GeneratedImageCount);
        Assert.Equal(5*SkiaTileLayerImages.ImagePixelBytes,owner.RetainedPixelBytes);
    }

    [Fact]
    public void MixedBudgetReservesMissingCurrentImageAndKeepsMostRecentOffscreen()
    {
        using var a=new Fixture();
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:2*SkiaTileLayerImages.ImagePixelBytes);
        owner.PrepareBoundedGroupWorkingSet([a.Item(0,0),a.Item()]);
        var single=owner.GetOrCreate(a.Lease,a.Placement,0);
        var group=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        owner.PrepareBoundedGroupWorkingSet([a.Item()],retainOffscreen:true);
        owner.PrepareBoundedGroupWorkingSet([a.Item(1,1)],retainOffscreen:true);
        Assert.Equal(IntPtr.Zero,single.Handle); Assert.NotEqual(IntPtr.Zero,group.Handle);
        Assert.Equal(SkiaTileLayerImages.ImagePixelBytes,owner.RetainedPixelBytes);
        Assert.True(owner.TryGetOrCreateSelected(a.Lease,a.Placement,1,out var newSingle));
        Assert.Equal(3,owner.GeneratedImageCount);
        owner.PrepareBoundedGroupWorkingSet([a.Item(1,1),a.Item(),a.Item(0,0)]);
        Assert.False(owner.TryGetOrCreateSelectedGroup(a.Lease,a.Placement,0,0,out _));
        using(var temp=owner.CreateTemporaryGroup(a.Lease,a.Placement,0,0)) Assert.NotEqual(IntPtr.Zero,temp.Handle);
        Assert.Same(newSingle,owner.GetOrCreateGroup(a.Lease,a.Placement,1,1));
        Assert.Equal(1,owner.TemporaryImageCount);
        Assert.Equal(2*SkiaTileLayerImages.ImagePixelBytes,owner.RetainedPixelBytes);
    }

    [Theory]
    [InlineData(-1,0)] [InlineData(1,0)] [InlineData(0,3)] [InlineData(0,4)] [InlineData(0,int.MaxValue)]
    public void InvalidIncludingBudgetExcludedRangesCannotRetireExistingImages(int first,int last)
    {
        using var a=new Fixture();
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:SkiaTileLayerImages.ImagePixelBytes);
        owner.PrepareBoundedGroupWorkingSet([a.Item()]);
        var old=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        Assert.IsAssignableFrom<ArgumentException>(Record.Exception(()=>owner.PrepareBoundedGroupWorkingSet([a.Item(0,0),a.Item(first,last)])));
        Assert.True(owner.TryGetOrCreateSelectedGroup(a.Lease,a.Placement,0,1,out var same)); Assert.Same(old,same);
        Assert.IsAssignableFrom<ArgumentException>(Record.Exception(()=>owner.GetOrCreateGroup(a.Lease,a.Placement,first,last)));
        Assert.Equal(1,owner.GeneratedImageCount); Assert.Equal(0,a.Pins);
    }

    [Fact]
    public void FinalCurrentCheckFailureKeepsSelectionAndRecency()
    {
        using var a=new Fixture();
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:SkiaTileLayerImages.ImagePixelBytes);
        owner.PrepareBoundedGroupWorkingSet([a.Item()]);
        var old=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1); var calls=0;
        Assert.Throws<OperationCanceledException>(()=>owner.PrepareBoundedGroupWorkingSet([a.Item(0,0)],()=>{if(++calls==2)throw new OperationCanceledException();}));
        Assert.Equal(2,calls); Assert.True(owner.TryGetOrCreateSelectedGroup(a.Lease,a.Placement,0,1,out var same));
        Assert.Same(old,same); Assert.Equal(1,owner.GeneratedImageCount);
    }

    [Theory]
    [InlineData(0L,false)]
    [InlineData(1048575L,false)]
    [InlineData(1048576L,true)]
    public void GroupUsesWholeImageBudgetAndTemporaryRemainsCallerOwned(long bytes,bool selected)
    {
        using var a=new Fixture();
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:bytes);
        owner.PrepareBoundedGroupWorkingSet([a.Item()]);
        Assert.Equal(selected,owner.TryGetOrCreateSelectedGroup(a.Lease,a.Placement,0,1,out var retained));
        using var temporary=owner.CreateTemporaryGroup(a.Lease,a.Placement,0,1);
        Assert.NotSame(retained,temporary);
        Assert.Equal(selected ? SkiaTileLayerImages.ImagePixelBytes : 0,owner.RetainedPixelBytes);
        owner.Dispose();
        Assert.NotEqual(IntPtr.Zero,temporary.Handle);
        if(retained is not null) Assert.Equal(IntPtr.Zero,retained.Handle);
    }

    [Fact]
    public void EmptyGroupDoesNotReservePixelsButStandaloneReturnsTransparentImage()
    {
        using var a=new Fixture(empty:true);
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,maxRetainedPixelBytes:SkiaTileLayerImages.ImagePixelBytes);
        owner.PrepareBoundedGroupWorkingSet([a.Item()]);
        Assert.False(owner.TryGetOrCreateSelectedGroup(a.Lease,a.Placement,0,1,out _));
        var image=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        using var pixels=SKBitmap.FromImage(image); Assert.All(pixels.Bytes,b=>Assert.Equal(0,b));
        Assert.Equal(SkiaTileLayerImages.ImagePixelBytes,owner.RetainedPixelBytes);
        owner.PrepareBoundedGroupWorkingSet([a.Item()]);
        Assert.Equal(IntPtr.Zero,image.Handle); Assert.Equal(0,owner.RetainedPixelBytes);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void CandidateIsNotRegisteredWhenGenerationPinReleaseFails(bool temporary)
    {
        using var a=new Fixture();
        var diagnostics=new SkiaRenderSurfaceDiagnostics();
        using var owner=new SkiaTileLayerImages(a.Renderer,SKColorType.Rgba8888,diagnostics);
        a.FailReleaseAt=2; // validation pin then generation pin (after snapshot).
        Assert.Same(a.Fault,Record.Exception(()=>
        {
            if(temporary) owner.CreateTemporaryGroup(a.Lease,a.Placement,0,1);
            else owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        }));
        Assert.Equal(1,diagnostics.SnapshotCount); Assert.Equal(1,diagnostics.NativeDisposeCount);
        Assert.Equal(0,owner.RetainedPixelBytes); Assert.Equal(0,owner.GeneratedImageCount); Assert.Equal(0,owner.TemporaryImageCount);
        Assert.Equal(0,a.Pins);
        var recovery=owner.GetOrCreateGroup(a.Lease,a.Placement,0,1);
        Assert.NotEqual(IntPtr.Zero,recovery.Handle); Assert.Equal(1,owner.GeneratedImageCount);
    }
}
