using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class TileGeometryGroupTests
{
    [Theory]
    [InlineData("same")]
    [InlineData("reverse-order")]
    [InlineData("gap")]
    [InlineData("missing-placement")]
    [InlineData("source")]
    [InlineData("duplicate")]
    [InlineData("symbol")]
    [InlineData("other-prepared")]
    [InlineData("parent")]
    [InlineData("wrap")]
    public void GroupsOnlyCommuteNonoverlappingTileCoresAndKeepDocumentBoundaries(string mode)
    {
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"a","type":"fill","source":"s","source-layer":"land"},
            {"id":"b","type":"fill","source":"s","source-layer":"land"},
            {"id":"c","type":"fill","source":"s","source-layer":"land"},
            {"id":"text","type":"symbol","source":"s","source-layer":"land"}]}
            """);
        var tiles=new[]{new TileId(2,1,1), mode=="parent" ? new TileId(1,0,0) : new TileId(2,2,1)};
        var prepared=new List<SkiaPreparedTile>(); var leases=new List<PreparedTileLease<SkiaPreparedTile>>();
        var source=new CompositeSourceIdentity(Guid.NewGuid(),"s");
        var otherSource=new CompositeSourceIdentity(Guid.NewGuid(),"s"); // Same SourceId is not same binding.
        try
        {
            foreach(var tile in tiles.Append(tiles[0]))
            {
                // Empty geometry is intentional: no-op layers must still split runs.
                var drawables=style.Layers.Select(layer=>new SkiaPreparedDrawable(layer,[new SkiaExtentBatch(512,[])])).ToArray();
                var p=new SkiaPreparedTile(new PreparedTileKey("s",tile,default,style.Revision,RenderBackendKind.Skia),drawables);
                prepared.Add(p); leases.Add(new(p.Key,_=>new LeaseDrawPin<SkiaPreparedTile>(p,static()=>{}),static _=>{}));
            }
            SourceLayerFrameItem<SkiaPreparedTile> Item(int tile,int layer) => new(
                new CompositePreparedTileKey(mode=="source" && tile==1 ? otherSource : source,prepared[tile].Key),
                layer,new TilePlacement(tiles[tile],mode=="wrap" ? 1 : 0),leases[tile]);
            var second=mode=="gap" ? 2 : mode=="symbol" ? 3 : 1;
            var items=new List<SourceLayerFrameItem<SkiaPreparedTile>>{Item(0,0),Item(1,0)};
            var later=new[]{Item(0,second),Item(1,second)};
            if(mode=="reverse-order") Array.Reverse(later);
            items.AddRange(mode=="missing-placement" ? later.Take(1) : later);
            if(mode=="duplicate") items.Insert(1,items[0]);
            if(mode=="other-prepared") items[2]=items[2] with { Lease=leases[2] };
            var groups=TileGeometryGroups.TryCreate(items);
            if(mode is "source" or "duplicate" or "symbol" or "other-prepared" or "parent") { Assert.Null(groups); return; }
            Assert.NotNull(groups);
            Assert.Equal(mode is "gap" ? 4 : mode is "missing-placement" ? 3 : 2,groups.Length);
            if(mode is "same" or "reverse-order" or "wrap")
            {
                Assert.Equal(new[]{items[0].Placement,items[1].Placement},groups.Select(g=>g.Placement));
                Assert.All(groups,g=>{Assert.Equal(0,g.FirstLayer); Assert.Equal(1,g.LastLayer);});
            }
            else Assert.All(groups,g=>Assert.Equal(g.FirstLayer,g.LastLayer));
        }
        finally { foreach(var lease in leases)lease.Dispose(); foreach(var p in prepared)p.Dispose(); }
    }
}
