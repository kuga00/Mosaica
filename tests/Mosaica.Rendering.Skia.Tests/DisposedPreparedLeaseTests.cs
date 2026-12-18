using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;
public sealed partial class TilePanReuseTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task M4_CoordinatorRetiredTileRemainsReusableUntilLeaseAndPinRelease()
    {
        var tile=new TileId(14,8192,8192);
        var placement=new TilePlacement(tile,0);
        var renderer=new SkiaTileRenderer();
        var style=StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"red","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"#ff0000"}}]}
            """);
        await using var coordinator=new TileLoadCoordinator<SkiaPreparedTile>(new RetainedLayerSource(),renderer,
            new TileLoadCoordinatorOptions(1,1,2){Decoder=static _=>Geometry(256)});
        var handle=coordinator.SubmitSnapshot([new TileSnapshotItem(placement,0)],style);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await handle.WaitForOutcomeAsync(tile,timeout.Token);
        using var lease=handle.TryAcquire(tile).Lease!;
        using var pin=lease.AcquireDrawPin();
        var prepared=pin.Raw;
        // No await until the thread-affine cache is disposed.
        using var cache=new SkiaTileLayerImages(renderer,SKColorType.Rgba8888);
        SkiaTileLayerLeasePresentationItem[] items=[new(lease,placement,0)];
        cache.PrepareBoundedWorkingSet(items);
        var image=cache.GetOrCreate(lease,placement,0);
        coordinator.SubmitSnapshot(Array.Empty<TileSnapshotItem>(),style); // Retire in the actual coordinator.
        Assert.False(prepared.IsDisposed);
        cache.PrepareBoundedWorkingSet([],retainOffscreen:true);
        Assert.True(ReferenceEquals(image,cache.GetOrCreate(lease,placement,0)));
        lease.Dispose(); // Draw pin still protects the retired prepared tile.
        Assert.False(prepared.IsDisposed);
        cache.PrepareBoundedWorkingSet([],retainOffscreen:true);
        Assert.True(ReferenceEquals(image,cache.GetOrCreate(prepared,placement,0)));
        Assert.Equal(1,cache.GeneratedImageCount);
        pin.Dispose();
        Assert.True(prepared.IsDisposed);
        cache.PrepareBoundedWorkingSet([],retainOffscreen:true);
        Assert.Equal(IntPtr.Zero,image.Handle);
        Assert.Equal(0,cache.RetainedPixelBytes);
    }
}
