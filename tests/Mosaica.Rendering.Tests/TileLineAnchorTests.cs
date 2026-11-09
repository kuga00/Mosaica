using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

[Collection("P0cD3Serial")]
public sealed class TileLineAnchorTests
{
    private static TileLocalPoint P(double x, double y = 2000) => new(x, y);

    [Theory]
    [InlineData("normal")]
    [InlineData("continued")]
    [InlineData("long")]
    [InlineData("no-fit")]
    [InlineData("middle")]
    [InlineData("angle")]
    [InlineData("clip")]
    [InlineData("overzoom")]
    [InlineData("half")]
    public void AnchorsMatchHandCalculatedTileFormulas(string name)
    {
        IReadOnlyList<TileLocalPoint> line = [P(1000), P(7000)];
        double width = 10, spacing = 100, over = 1;
        double[] xs = [1848, 3448, 5048, 6648];
        double[] ys = [2000, 2000, 2000, 2000];
        switch (name)
        {
            case "continued": line = [P(0), P(7000)]; xs = [800, 2400, 4000, 5600]; break;
            case "long": width = 120; xs = [2728, 5048]; ys = [2000, 2000]; break;
            case "no-fit": line = [P(0), P(1500)]; width = 100; xs = []; ys = []; break;
            case "middle": line = [P(1000), P(1500)]; xs = [1250]; ys = [2000]; break;
            case "angle":
                line = [P(1000, 1000), P(3000, 1000), P(3000, 3000)]; width = 40; spacing = 50;
                xs = [2088, 3000, 3000]; ys = [1000, 1768, 2608]; break;
            case "clip":
                line = Assert.Single(TileLineAnchors.Clip([new[] { P(-500), P(8500) }], 8192));
                Assert.Equal(new[] { P(0), P(8192) }, line); xs = [800, 2400, 4000, 5600, 7200]; ys = [2000, 2000, 2000, 2000, 2000]; break;
            case "overzoom": over = 4; line = [P(1000), P(2300)]; xs = [1048, 1448, 1848, 2248]; break;
            case "half": width = 10.0625; xs = [1849, 3449, 5049, 6649]; break;
        }
        // At overscaling 1: ratio=16, boxScale=16, spacing=1600.
        // Ordinary offset=(10/2+48)*16=848; long spacing=1920+400=2320.
        var actual = TileLineAnchors.Build(line, spacing, width, 24, over, true, 45, 512);
        Assert.Equal(xs, actual.Anchors.Select(a => a.Point.X));
        Assert.Equal(ys, actual.Anchors.Select(a => a.Point.Y));
    }

    [Fact]
    public void ClipPreservesSplitPartOrderAndRoundsIntersections()
    {
        var parts = TileLineAnchors.Clip([new[] { P(1000), P(9000), P(1000, 4000) }], 8192);
        Assert.Equal(2, parts.Count);
        Assert.Equal(new[] { P(1000), P(8192) }, parts[0]);
        Assert.Equal(new[] { P(8192, 2202), P(1000, 4000) }, parts[1]);
        Assert.Equal(3, TileLineAnchors.Round(2.5));
        Assert.Equal(-2, TileLineAnchors.Round(-2.5));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.5)]
    public async Task PrepareFrameWaitsForGlyphThenUsesSizeAtZoom18AndTileProjection(double zoom)
    {
        var ready = false;
        await using var runtime = Runtime(sizeJson: "{\"stops\":[[0,16],[18,24]]}", glyph: cp => ready ? Glyph(cp, 24) : null);
        using var prepared = Prepare(runtime, false);
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        Assert.Empty(planner.PrepareFrame(visible, Viewport(zoom)).Candidates);
        ready = true;
        var result = planner.PrepareFrame(visible, Viewport(zoom));
        // Width=24/em, size18=24: offset=(12+48)*16=960, tile x=1960.
        var xs = new[] { 122.5, 222.5, 322.5, 422.5 }.Select(x => 256 + (x - 256) * Math.Pow(2, zoom)).ToArray();
        Assert.Equal(4, result.Candidates.Count);
        Assert.Equal(xs, result.Candidates.OrderBy(c => c.Layout.RepeatOrdinal).Select(c => c.Candidate.ScreenAnchor.X), new Approximate());
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public async Task IconDisplayWidthIgnoresPixelDensityAndIconSizeForAnchorCalculation(int density, int iconSize)
    {
        await using var runtime = Runtime(icon: true, density: density, iconSize: iconSize);
        using var prepared = Prepare(runtime, false);
        var view = new ViewportSnapshot(Viewport(0).Camera, new ViewportMetrics(new SizeD(512, 512), density));
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], view);
        // Display width 24 for both 24@1x and 48@2x; size18=24 -> offset960.
        // icon-size changes the later Mosaica fit test, not the anchor formula.
        var expected = iconSize == 2 ? new[] { 122.5, 222.5, 322.5 } : new[] { 122.5, 222.5, 322.5, 422.5 };
        Assert.Equal(expected, result.IconCandidates.OrderBy(c => c.Candidate.StableGroupOrderKey.LabelInstanceOrdinal)
            .Select(c => c.Candidate.ScreenAnchor.X), new Approximate());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FractionalZoomTileRepeatDistanceAndRealRetryRecomputeAllBatches(bool retry)
    {
        var advance = 10;
        await using var runtime = Runtime(glyph: cp => Glyph(cp, advance));
        using var prepared = Prepare(runtime, true);
        var view = Viewport(0.5);
        var token = new LinePhasePresentationToken(91, runtime.RuntimeGeneration, 1);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out var attempt));
        var build = new LineRepeatPhaseBuildContext(token, Assert.IsType<LinePhaseBuildPermitOwner>(owner), attempt, runtime.LineLabelPrerequisiteRevision);
        using var scope = runtime.EnterLineRepeatPhaseBuildContext(build);
        var snapshots = new List<LineRepeatPhaseDescriptor[]>();
        var changed = false;
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            BeforeLineRepeatCommit = () =>
            {
                if (!retry || changed) return;
                changed = true; advance = 20; runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
            },
            LineRepeatAttemptSnapshotBuilt = (_, ds, _) => snapshots.Add(ds.ToArray()),
        });
        var result = planner.PrepareFrame([new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], view,
            HostingFrameId.Create(91, 1, 1, view));
        Assert.Equal(retry ? 2 : 1, snapshots.Count);
        foreach (var ds in snapshots)
        {
            Assert.Equal(4, ds.Length);
            Assert.All(ds, d => Assert.Equal(0, d.PreparedIdentity.FeatureStableOrdinal));
        }
        // Two parallel lines 640 units=40px apart at integer zoom. At z.5
        // separation=56.568px, but normalized repeat distance stays800 units.
        var firstX = 256 + (115.5 - 256) * Math.Sqrt(2);
        Assert.Equal(firstX, snapshots[0][0].Support.AnchorScreen.X, 6);
        if (retry) Assert.Equal(256 + (120.5 - 256) * Math.Sqrt(2), snapshots[1][0].Support.AnchorScreen.X, 6);
        Assert.Equal(4, result.Candidates.Count);
        Assert.Equal(0, token.BuildPermitCount); Assert.Equal(0, token.CommitClaimCount);
        build.ReleaseUnconsumed();
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(2.5)]
    public async Task SplitFrameProjectsChildAnchorsAndKeepsParentOwner(double zoom)
    {
        await using var runtime = Runtime();
        using var prepared = runtime.PrepareTile("src", new TileId(0,0,0),
            new DecodedVectorTile([new DecodedLayer("roads",2,8192,[new DecodedFeature(null,
                new MvtLineGeometry([[new(0,4200),new(8192,4200)]]),new Dictionary<string,MvtValue>())])]),
            new TileContentRevision(1));
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared,new TilePlacement(prepared.Tile,0),sourceMaxZoom:0)],Viewport(zoom));
        // z2 childrenX1/2,Y2 intersect this512px viewport. Each child is512px:
        // continued offset50, spacing100 -> x50,150,250,350,450. Their screen
        // origins are-256 and256. At fractional zoom project that same lattice
        // about viewport center256; do not resample in screen pixels.
        var scale=Math.Pow(2,zoom-2);
        var expected = new[]{-206d,-106,-6,94,194,306,406,506,606,706}
            .Select(x=>256+(x-256)*scale).ToArray();
        Assert.Equal(expected,result.Candidates.Select(c=>c.Candidate.ScreenAnchor.X).Order().ToArray(),new Approximate());
        Assert.All(result.Candidates,c=>
        {
            Assert.Equal(prepared.Tile,c.Layout.LabelIdentity.Tile);
            Assert.Equal(prepared.Tile,c.Candidate.StableGroupOrderKey.TilePlacement.Tile);
            Assert.Equal(2,c.Candidate.StableGroupOrderKey.LineLayoutPlacement!.Value.Tile.Z);
        });
        Assert.Equal(10,result.Candidates.Select(c=>c.Candidate.GroupId).Distinct().Count());
        Assert.Single(prepared.UnmergedLineLabels);
        Assert.Equal(1,prepared.RequestCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SplitChildrenKeepSeparateRepeatBucketsAndDescendingCollisionOrderAfterRetry(bool retry, bool vertical)
    {
        await using var runtime=Runtime(extraLayout:",\"text-padding\":30");
        // Two lines80 grid units either side of the childY or childX seam.
        // Different feature owners, same text. Per-child thinning keeps one
        // in each child; a parent-wide bucket would incorrectly remove one.
        TileLocalPoint Posed(double x,double y)=>vertical?new(y,x):new(x,y);
        using var prepared=runtime.PrepareTile("src",new TileId(0,0,0),new DecodedVectorTile([
            new DecodedLayer("roads",2,8192,[
                new DecodedFeature(null,new MvtLineGeometry([[Posed(0,4016),Posed(8192,4016)]]),new Dictionary<string,MvtValue>()),
                new DecodedFeature(null,new MvtLineGeometry([[Posed(0,4176),Posed(8192,4176)]]),new Dictionary<string,MvtValue>())])]),new TileContentRevision(1));
        var view=Viewport(2);
        var token=new LinePhasePresentationToken(99,runtime.RuntimeGeneration,1);
        Assert.True(token.TryAcquireBuildAttempt(out var owner,out var attempt));
        var build=new LineRepeatPhaseBuildContext(token,Assert.IsType<LinePhaseBuildPermitOwner>(owner),attempt,runtime.LineLabelPrerequisiteRevision);
        using var scope=runtime.EnterLineRepeatPhaseBuildContext(build);
        var changed=false;
        var planner=new PointLabelCandidatePlanner(runtime,new PointLabelCandidatePlannerTestHooks {
            BeforeLineRepeatCommit=()=>{if(retry&&!changed){changed=true;runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();}}
        });
        var result=planner.PrepareFrame([new VisiblePreparedSymbolTile(prepared,new TilePlacement(prepared.Tile,0),sourceMaxZoom:0)],
            view,HostingFrameId.Create(99,1,1,view));
        var resolved=LabelCandidateResolver.Resolve(result.AllCandidates,new LabelCollisionIndex());
        // Separation40px avoids seam registry's8px alias threshold, while
        // padding30 makes the collision boxes overlap. x children1/2,
        // y children1/2:20 raw candidates,10 survivors. Lower
        // childY2 wins the overlapping ink. Resolver must preserve child order.
        Assert.Equal(20,result.Candidates.Count);
        Assert.Equal(10,resolved.Count);
        // Horizontal: childY2 wins. Vertical: equal childY, childX2 wins.
        Assert.All(resolved,p=>Assert.Equal(2,vertical
            ?p.Candidate.StableGroupOrderKey.LineLayoutPlacement!.Value.Tile.X
            :p.Candidate.StableGroupOrderKey.LineLayoutPlacement!.Value.Tile.Y));
        Assert.Equal(2,resolved[0].Candidate.StableGroupOrderKey.LineLayoutPlacement!.Value.Tile.X);
        Assert.Equal(20,result.Candidates.Select(c=>c.Candidate.GroupId).Distinct().Count());
        Assert.Equal(0,token.BuildPermitCount);
        Assert.Equal(0,token.CommitClaimCount);
        build.ReleaseUnconsumed();
    }

    [Fact]
    public async Task SplitFrameRecomputesCoverageForPanResizeAndWrap()
    {
        await using var runtime=Runtime();
        using var prepared=runtime.PrepareTile("src",new TileId(0,0,0),new DecodedVectorTile([
            new DecodedLayer("roads",2,8192,[new DecodedFeature(null,
                new MvtLineGeometry([[new(0,4200),new(8192,4200)]]),new Dictionary<string,MvtValue>())])]),new TileContentRevision(1));
        var planner=new PointLabelCandidatePlanner(runtime);
        PointLabelFrameResult Frame(double longitude,int width,int wrap)=>planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared,new TilePlacement(prepared.Tile,wrap),sourceMaxZoom:0)],
            new ViewportSnapshot(new CameraState(WebMercator.Project(new LngLat(longitude,0)),2,0,Insets.Zero),
                new ViewportMetrics(new SizeD(width,512),1)));
        int[] Xs(PointLabelFrameResult result)=>result.Candidates.Select(c=>
            c.Candidate.StableGroupOrderKey.LineLayoutPlacement!.Value.Tile.X).Distinct().Order().ToArray();
        // z2 each tile covers90 degrees. Center0,width512 coversX1/2;
        // center90 coversX2/3; width2048 at0 covers the whole z2 world.
        Assert.Equal(new[]{1,2},Xs(Frame(0,512,0)));
        Assert.Equal(new[]{2,3},Xs(Frame(90,512,0)));
        Assert.Equal(new[]{0,1,2,3},Xs(Frame(0,2048,0)));
        // Crossing180 requires two world copies. Canonical X3/wrap0 and
        // X0/wrap1 come from the same data tile but have different placements.
        Assert.Equal(new[]{3},Xs(Frame(180,512,0)));
        Assert.Equal(new[]{0},Xs(Frame(180,512,1)));
    }

    [Fact]
    public async Task SplitMergesAfterClippingAndKeepsTheChildFeatureOwner()
    {
        await using var runtime=Runtime();
        using var prepared=runtime.PrepareTile("src",new TileId(0,0,0),new DecodedVectorTile([
            new DecodedLayer("roads",2,8192,[
                new DecodedFeature(null,new MvtLineGeometry([[new(0,4200),new(5000,4200)]]),
                    new Dictionary<string,MvtValue>{["owner"]=MvtValue.FromString("first")}),
                new DecodedFeature(null,new MvtLineGeometry([
                    [new(5000,4200),new(8192,4200)],
                    [new(6200,5000),new(8000,5000)]]),
                    new Dictionary<string,MvtValue>{["owner"]=MvtValue.FromString("second")})])]),new TileContentRevision(1));
        // Parent merge absorbs feature1 into feature0 (only its first part).
        Assert.Single(prepared.Labels);
        Assert.Equal(2,prepared.UnmergedLineLabels.Count);
        var view=new ViewportSnapshot(new CameraState(WebMercator.Project(new LngLat(90,0)),2,0,Insets.Zero),
            new ViewportMetrics(new SizeD(512,512),1));
        var result=new PointLabelCandidatePlanner(runtime).PrepareFrame([
            new VisiblePreparedSymbolTile(prepared,new TilePlacement(prepared.Tile,0),sourceMaxZoom:0)],view);
        // ChildX2 covers4096..6144: both meet at5000 -> owner0.
        // ChildX3 buffered lower bound=6144-256/4=6080: feature0 ends5000
        // and disappears. Owner1 survives with BOTH original line parts.
        var right=result.Candidates.Where(c=>c.Candidate.StableGroupOrderKey.LineLayoutPlacement!.Value.Tile.X==3).ToArray();
        Assert.NotEmpty(right);
        Assert.All(right,c=>Assert.Equal(1,c.Layout.LabelIdentity.FeatureStableOrdinal));
        Assert.Equal(2,right.Select(c=>Math.Round(c.Candidate.ScreenAnchor.Y,6)).Distinct().Count());
        Assert.All(result.Candidates.Where(c=>c.Candidate.StableGroupOrderKey.LineLayoutPlacement!.Value.Tile.X==2),
            c=>Assert.Equal(0,c.Layout.LabelIdentity.FeatureStableOrdinal));
    }

    private static GlyphRecord Glyph(int cp, int advance) => new((uint)cp, new byte[] { 255 }, 1, 1, 8, 12, 0, 10, (uint)advance);
    private static ViewportSnapshot Viewport(double zoom) => new(new CameraState(new WorldXY(0, 0), zoom, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(512, 512), 1));
    private static PreparedSymbolTileData Prepare(SymbolPreparationRuntime runtime, bool parallel)
    {
        var features = Enumerable.Range(0, parallel ? 2 : 1).Select(i => new DecodedFeature(null,
            new MvtLineGeometry(new[] { (IReadOnlyList<TileLocalPoint>)new[] { P(1000, 2000 + i * 640), P(7000, 2000 + i * 640) } }),
            new Dictionary<string, MvtValue>())).ToArray();
        return runtime.PrepareTile("src", new TileId(0, 0, 0), new DecodedVectorTile(new[] { new DecodedLayer("roads", 2, 8192, features) }), new TileContentRevision(1));
    }
    [Theory]
    [InlineData(2.75, false)]
    [InlineData(3.0, true)]
    [InlineData(3.75, true)]
    [InlineData(4.0, false)]
    public async Task ZoomFilterIsAppliedBeforeChildLineMergeAndDoesNotRemoveParent(double zoom, bool expected)
    {
        await using var runtime = Runtime(filter: """["all",[">=",["zoom"],3],["<",["zoom"],3.5]]""");
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0),
            new DecodedVectorTile([new DecodedLayer("roads", 2, 8192, [new DecodedFeature(null,
                new MvtLineGeometry([[new(0, 4200), new(8192, 4200)]]), new Dictionary<string, MvtValue>())])]), new TileContentRevision(1));
        Assert.NotEmpty(prepared.Labels);
        var planner = new PointLabelCandidatePlanner(runtime);
        PointLabelFrameResult Frame(double z) => planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0), sourceMaxZoom: 0)], Viewport(z));
        Assert.Equal(expected, Frame(zoom).Candidates.Count > 0);
        Assert.NotEmpty(Frame(3).Candidates);
        Assert.Empty(Frame(2).Candidates);
        Assert.NotEmpty(Frame(3).Candidates);
    }

    private static SymbolPreparationRuntime Runtime(string sizeJson = "24", Func<int, GlyphRecord?>? glyph = null,
        bool icon = false, int density = 1, int iconSize = 1, string extraLayout = "", string filter = "true")
    {
        var json = $$$"""
            {"version":8,"glyphs":"glyphs","sprite":"sprite","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"line","type":"symbol","source":"src","source-layer":"roads","filter":{{{filter}}},"layout":{
            "symbol-placement":"line","symbol-spacing":100,"text-field":"{{{(icon ? "" : "A")}}}","text-font":["A"],
            "text-size":{{{sizeJson}}},"text-max-width":0,"text-rotation-alignment":"viewport",
            "icon-image":"{{{(icon ? "shield" : "")}}}","icon-size":{{{iconSize}}},"icon-rotation-alignment":"viewport"{{{extraLayout}}}
            }}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new Resolver();
        return new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, cp) => glyph?.Invoke(cp) ?? (glyph is null ? Glyph(cp, 10) : null),
            EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio)),
            TryGetSprite = (ratio, id) => new SpriteImageSlice(id, ratio, density, 24 * density, 12 * density, new byte[24 * density * 12 * density * 4], false),
        });
    }
    private sealed class Approximate : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) < 0.000001;
        public int GetHashCode(double x) => 0;
    }
    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest r, CancellationToken c) => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest r, CancellationToken c) => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
