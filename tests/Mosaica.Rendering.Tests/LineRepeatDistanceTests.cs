using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

[Collection("P0cD3Serial")]
public sealed class LineRepeatDistanceTests
{
    [Theory]
    [InlineData("near", 2)]
    [InlineData("far", 4)]
    [InlineData("different", 4)]
    [InlineData("icon", 4)]
    [InlineData("tile", 3)]
    [InlineData("layer", 4)]
    [InlineData("boundary", 4)]
    [InlineData("spacing80", 8)]
    [InlineData("center", 2)]
    [InlineData("fold", 3)]
    [InlineData("retry", 2)]
    public async Task TileDistanceThinsOnlySameBucketTextOnEveryAttempt(string name, int expectedCount)
    {
        var spacing = name == "spacing80" ? 80 : 200;
        var placement = name == "center" ? "line-center" : "line";
        var text = name == "icon" ? "" : "{name}";
        var layer = $$$"""
            {"id":"road","type":"symbol","source":"src","source-layer":"roads","layout":{
            "symbol-placement":"{{{placement}}}","symbol-spacing":{{{spacing}}},"text-field":"{{{text}}}",
            "text-font":["A"],"text-size":24,"text-max-width":0,"text-rotation-alignment":"viewport",
            "icon-image":"shield","icon-rotation-alignment":"viewport"}}
            """;
        var layers = name == "layer" ? layer + "," + layer.Replace("\"road\"", "\"other\"", StringComparison.Ordinal) : layer;
        var json = "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprite\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[" + layers + "]}";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        Assert.Empty(context.Style.Diagnostics);
        var resolver = new Resolver();
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0,0),
            static () => { }, testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_,_) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_,cp) => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty,8,12,8,12,0,10,8),
                EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(new SpriteAtlasIdentity(resolver,context.Base,context.Style.Sprite!,ratio)),
                TryGetSprite = (ratio,id) => new SpriteImageSlice(id,ratio,1,8,4,Enumerable.Repeat((byte)255,128).ToArray(),false),
            });
        // At z0, extent8192/512=16: width8 gives offset=(8/2+48)*16=832,
        // or 52 screen pixels from the noncontinued start. The first line
        // therefore has x152,352 (spacing200), or 152,232,312,392 (spacing80).
        // Repeat exclusion distance is spacing/2 in the tile grid. Different
        // text/layer/tile buckets and icon-only labels remain independent.
        // For the z1 tile at z0, x350/2 + 52/2=201; the next anchor cannot fit.
        var gap = name is "boundary" ? 100 : name == "far" ? 150 : name == "spacing80" ? 80 : 50;
        var paths = name == "fold"
            ? new[] { Line((50,200),(450,200),(450,220),(50,220)) }
            : new[] { Line((100,200),(400,200)), Line((100,200+gap),(400,200+gap)) };
        // z1 is projected at half scale: keep its midpoint at screen (250,250).
        if (name == "tile") paths[1] = Line((350,500),(650,500));
        DecodedFeature Feature(MvtLineGeometry path, int i) => new(null, path,
            new Dictionary<string,MvtValue> { ["name"] = MvtValue.FromString(name == "different" && i == 1 ? "B" : "A") });
        PreparedSymbolTileData Prepare(TileId tile, int first, int count) => runtime.PrepareTile("src",tile,
            new DecodedVectorTile(new[] { new DecodedLayer("roads",2,4096,
                paths.Skip(first).Take(count).Select((p,i)=>Feature(p,first+i)).ToArray()) }),new TileContentRevision(1));
        using var prepared = Prepare(new TileId(0,0,0),0,name == "tile" ? 1 : paths.Length);
        using var second = name == "tile" ? Prepare(new TileId(1,0,0),1,1) : null;
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0,0),0,0,Insets.Zero),
            new ViewportMetrics(new SizeD(512,512),1));
        var visible = new List<VisiblePreparedSymbolTile> { new(prepared,new TilePlacement(prepared.Tile,0)) };
        if (second is not null) visible.Add(new(second,new TilePlacement(second.Tile,0)));
        var token = new LinePhasePresentationToken(77,runtime.RuntimeGeneration,1);
        Assert.True(token.TryAcquireBuildAttempt(out var owner,out var attempt));
        var build = new LineRepeatPhaseBuildContext(token,Assert.IsType<LinePhaseBuildPermitOwner>(owner),attempt,
            runtime.LineLabelPrerequisiteRevision);
        using var scope = runtime.EnterLineRepeatPhaseBuildContext(build);
        var snapshots = new List<LineRepeatPhaseDescriptor[]>();
        var changed = false;
        var planner = new PointLabelCandidatePlanner(runtime,new PointLabelCandidatePlannerTestHooks
        {
            BeforeLineRepeatCommit = () =>
            {
                if (name != "retry" || changed) return;
                changed = true;
                runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
            },
            LineRepeatAttemptSnapshotBuilt = (_,ds,_) => snapshots.Add(ds.ToArray()),
        });
        var frame = planner.PrepareFrame(visible,viewport,HostingFrameId.Create(77,1,1,viewport));
        Assert.Equal(name == "retry" ? 2 : 1,snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            Assert.Equal(expectedCount,snapshot.Length);
            if (name is "near" or "retry")
            {
                Assert.Equal(new[] { 152d, 352d }, snapshot.Select(d => d.Support.AnchorScreen.X).ToArray());
                Assert.All(snapshot, d => Assert.Equal(200, d.Support.AnchorScreen.Y, 6));
            }
            if (name == "fold")
            {
                var anchors = snapshot.Select(d=>d.Support.AnchorScreen).OrderBy(p=>p.X).ToArray();
                // Arc distances52,252,452,652: x102,302,418,218. The last
                // is within100 of x302,y200, so is excluded. At d452 the
                // two right-angle corners are32 and52 away, outside the
                // width8 angle span. Thus the three retained positions below.
                Assert.Equal(new[] {102.0,302.0,418.0},anchors.Select(p=>Math.Round(p.X,6)));
                Assert.Equal(new[] {200.0,200.0,220.0},anchors.Select(p=>Math.Round(p.Y,6)));
            }
        }
        Assert.Equal(expectedCount,frame.IconCandidates.Count);
        Assert.Equal(name == "icon" ? 0 : expectedCount,frame.Candidates.Count);
        Assert.Equal(0,token.BuildPermitCount);
        Assert.Equal(0,token.CommitClaimCount);
        build.ReleaseUnconsumed();
    }

    private static MvtLineGeometry Line(params (int X,int Y)[] points) => new(new[] {
        (IReadOnlyList<TileLocalPoint>)points.Select(p=>new TileLocalPoint(p.X*8,p.Y*8)).ToArray() });
    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest r,CancellationToken c) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest r,CancellationToken c) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
