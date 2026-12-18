using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed partial class TileGroupCacheTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void M4_DisposedPreparedLeavesAllIndexesAndIsCollectedWithLiveCache(bool required)
    {
        using var cache = new SkiaTileLayerImages(new SkiaTileRenderer(), SKColorType.Rgba8888);
        var weak = RetireWithSceneThenClean(cache, required);
        for (var i=0;i<3 && weak.IsAlive;i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        Assert.False(weak.IsAlive);
        foreach (var name in new[]{"_images","_recency","_boundedSelection"})
            Assert.Empty((IEnumerable)typeof(SkiaTileLayerImages).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(cache)!);
        Assert.Equal(0,cache.RetainedPixelBytes);
        GC.KeepAlive(cache);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RetireWithSceneThenClean(SkiaTileLayerImages cache,bool required)
    {
        var fixture=new Fixture();
        cache.PrepareBoundedGroupWorkingSet([fixture.Item()]);
        cache.GetOrCreateGroup(fixture.Lease,fixture.Placement,0,1);
        using var scene=cache.TryAcquireGroupScene([fixture.Item()],new TileSceneBudget())!;
        var weak=new WeakReference(fixture.Prepared);
        // Save only keys when testing the required-list path, then release all
        // fixture/lease/pin references before returning to the GC assertion.
        var selection=typeof(SkiaTileLayerImages).GetField("_boundedSelection",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(cache)!;
        fixture.Dispose();
        if(required)
        {
            var keyType=selection.GetType().GetGenericArguments()[0];
            var list=Activator.CreateInstance(typeof(List<>).MakeGenericType(keyType),selection)!;
            typeof(SkiaTileLayerImages).GetMethod("ApplyWorkingSet",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(cache,[list,true,null,true]);
        }
        else cache.PrepareBoundedGroupWorkingSet([],retainOffscreen:true);
        return weak;
    }

    [Fact]
    public void M4_CleaningCacheKeepsSceneImageUntilFinalSceneReference()
    {
        using var fixture=new Fixture();
        using var cache=new SkiaTileLayerImages(fixture.Renderer,SKColorType.Rgba8888);
        cache.PrepareBoundedGroupWorkingSet([fixture.Item()]);
        var image=cache.GetOrCreateGroup(fixture.Lease,fixture.Placement,0,1);
        var budget=new TileSceneBudget();
        using var scene=cache.TryAcquireGroupScene([fixture.Item()],budget)!;
        using var last=scene.AcquireReference();
        fixture.Dispose();
        cache.PrepareBoundedGroupWorkingSet([],retainOffscreen:true);
        Assert.Equal(0,cache.RetainedPixelBytes);
        Assert.Equal((SkiaTileLayerImages.ImagePixelBytes,1),budget.Used);
        Assert.NotEqual(IntPtr.Zero,image.Handle);
        var center=TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(fixture.Placement,512));
        using var surface=SKSurface.Create(new SKImageInfo(512,512));
        scene.Draw(surface.Canvas,new(new CameraState(center,2,0,Insets.Zero),new ViewportMetrics(new SizeD(512,512),1)));
        using(var pixels=surface.Snapshot())using(var bitmap=SKBitmap.FromImage(pixels)) Assert.NotEqual(0,bitmap.GetPixel(256,256).Alpha);
        scene.Dispose();
        Assert.NotEqual(IntPtr.Zero,image.Handle);
        last.Dispose();
        Assert.Equal(IntPtr.Zero,image.Handle);
        Assert.Equal((0L,0),budget.Used);
        last.Dispose();scene.Dispose();
        Assert.Equal(IntPtr.Zero,image.Handle);
        Assert.Equal((0L,0),budget.Used);
    }

    [Fact]
    public void M4_LiveOffscreenAndLeaseProtectedPreparedRemainCacheHits()
    {
        using var fixture=new Fixture();
        using var cache=new SkiaTileLayerImages(fixture.Renderer,SKColorType.Rgba8888);
        cache.PrepareBoundedGroupWorkingSet([fixture.Item()]);
        var image=cache.GetOrCreateGroup(fixture.Lease,fixture.Placement,0,1);
        using var pin=fixture.Lease.AcquireDrawPin();
        cache.PrepareBoundedGroupWorkingSet([],retainOffscreen:true);
        Assert.False(fixture.Prepared.IsDisposed);
        Assert.NotEqual(IntPtr.Zero,image.Handle);
        cache.PrepareBoundedGroupWorkingSet([fixture.Item()],retainOffscreen:true);
        Assert.Same(image,cache.GetOrCreateGroup(fixture.Lease,fixture.Placement,0,1));
        Assert.Equal(1,cache.GeneratedImageCount);
    }
}
