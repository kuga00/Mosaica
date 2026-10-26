using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileGroupCacheTests
{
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
