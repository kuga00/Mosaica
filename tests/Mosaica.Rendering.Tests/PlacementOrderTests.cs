using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

[Collection("P0cD3Serial")]
public sealed class PlacementOrderTests
{
    public static IEnumerable<object[]> OrderTable => new[] { "auto", "viewport-y", "source" }
        .SelectMany(z => new[] { "none", "text-allow-overlap", "icon-allow-overlap", "text-ignore-placement", "icon-ignore-placement" }
            .SelectMany(flag => new[] { new object[] { z,flag,false }, new object[] { z,flag,true } }));

    [Theory]
    [MemberData(nameof(OrderTable))]
    public async Task PlacementAndFinalDrawingFollowIndependentTable(string z,string flag,bool constant)
    {
        var result=await Run(z,flag,constant,[(250,200),(250,100)]);
        var drawY=z!="source" && flag!="none";
        Assert.Equal(2,result.Candidates.Length);
        foreach(var c in result.Candidates)
        {
            Assert.Equal(z=="viewport-y" ? -c.Candidate.ScreenAnchor.Y : (double?)null,c.Candidate.SortKey);
            Assert.Equal(z=="viewport-y",c.Candidate.ViewportYPlacement);
            Assert.Equal(drawY?PointLabelOrderMode.ViewportY:PointLabelOrderMode.Source,c.Layout.OrderMode);
            Assert.Equal(drawY?c.Candidate.ScreenAnchor.Y:(double?)null,c.Layout.ViewportYDrawOrder);
        }
        Assert.Equal(drawY?new[]{100.0,200.0}:new[]{200.0,100.0},result.Placements.Select(p=>Math.Round(p.ScreenPosition.Y,6)));
    }

    [Theory]
    [InlineData("auto",false,0)]
    [InlineData("auto",true,0)]
    [InlineData("viewport-y",false,1)]
    [InlineData("viewport-y",true,0)]
    [InlineData("source",false,0)]
    public async Task CollisionWinnerUsesPlacementOrder(string z,bool firstLower,int expected)
    {
        var result=await Run(z,"none",false,firstLower?[(250,255),(250,250)]:[(250,250),(250,255)]);
        var winner=Assert.Single(LabelCandidateResolver.Resolve(result.Candidates.Select(c=>c.Candidate).ToArray(),new LabelCollisionIndex()));
        Assert.Equal(expected,winner.Candidate.StableGroupOrderKey.FeatureStableOrdinal);
        Assert.Single(result.Placements);
    }

    [Fact]
    public async Task AutoMultiPointUsesPointOrder()
    {
        var result=await Run("auto","none",false,[(100,250),(105,250),(200,250),(205,250),(300,250)],multi:true);
        var winners=LabelCandidateResolver.Resolve(result.Candidates.Select(c=>c.Candidate).ToArray(),new LabelCollisionIndex());
        Assert.Equal(new[]{0,2,4},winners.Select(w=>w.Candidate.StableGroupOrderKey.LabelInstanceOrdinal));
        Assert.Equal(new[]{100.0,200.0,300.0},result.Placements.Select(p=>Math.Round(p.ScreenPosition.X,6)));
    }

    [Fact]
    public async Task ViewportSameYMultiPointPlacesLaterPointFirst()
    {
        var result=await Run("viewport-y","none",false,[(250,250),(255,250)],multi:true);
        var winner=Assert.Single(LabelCandidateResolver.Resolve(result.Candidates.Select(c=>c.Candidate).ToArray(),new LabelCollisionIndex()));
        Assert.Equal(1,winner.Candidate.StableGroupOrderKey.LabelInstanceOrdinal);
        Assert.Equal(255,Assert.Single(result.Placements).ScreenPosition.X,6);
    }

    [Fact]
    public async Task SameYDrawingUsesDescendingFeatureThenAscendingPoint()
    {
        var features=await Run("auto","text-allow-overlap",false,[(100,250),(200,250)]);
        Assert.Equal(new[]{200.0,100.0},features.Placements.Select(p=>Math.Round(p.ScreenPosition.X,6)));
        var points=await Run("auto","text-allow-overlap",false,[(100,250),(200,250)],multi:true);
        Assert.Equal(new[]{100.0,200.0},points.Placements.Select(p=>Math.Round(p.ScreenPosition.X,6)));
    }

    [Fact]
    public async Task SameYViewportDifferentFeaturesPlacesLowerFeatureIndexFirst()
    {
        var result=await Run("viewport-y","none",false,[(250,250),(255,250)]);
        Assert.Equal(250,Assert.Single(result.Placements).ScreenPosition.X,6);
    }

    [Theory]
    [InlineData("auto","text-allow-overlap")]
    [InlineData("viewport-y","none")]
    public async Task LineLabelsReachFinalPlanWithIndependentOrderKeys(string z,string flag)
    {
        var result=await Run(z,flag,false,[(250,200),(250,100)],line:true);
        Assert.Equal(2,result.Placements.Length);
        Assert.Equal(z=="auto"?new[]{100.0,200.0}:new[]{200.0,100.0},result.Placements.Select(p=>Math.Round(p.ScreenPosition.Y,6)));
    }

    private static async Task<(PointTextCandidate[] Candidates,LabelPlacementResult[] Placements)> Run(
        string z,string flag,bool constant,(int X,int Y)[] points,bool multi=false,bool line=false)
    {
        var extra=flag=="none"?"":$",\"{flag}\":true";
        if(constant) extra+=",\"symbol-sort-key\":7";
        var json=$$$"""
            {"version":8,"glyphs":"glyphs","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"label","type":"symbol","source":"src","source-layer":"labels","layout":{
            "symbol-z-order":"{{{z}}}","symbol-placement":"{{{(line?"line-center":"point")}}}",
            "text-field":"A","text-font":["A"],"text-size":24,"text-padding":2,"text-max-width":0,
            "text-rotation-alignment":"viewport"{{{extra}}}}}]}
            """;
        var context=StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json),new StyleBaseLocation("base"));
        Assert.Empty(context.Style.Diagnostics);
        await using var runtime=new SymbolPreparationRuntime(context,new Resolver(),GlyphBitmapLayout.Create(0,0),static()=>{},
            testHooks:new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested=(_,_)=>GlyphEnsureResult.Accepted,
                TryGetGlyph=(_,cp)=>new GlyphRecord((uint)cp,ReadOnlyMemory<byte>.Empty,8,12,8,12,0,10,8),
            });
        TileLocalPoint Point((int X,int Y) p)=>new(p.X*8,p.Y*8);
        DecodedFeature Feature(MvtGeometry geometry)=>new(null,geometry,new Dictionary<string,MvtValue>());
        var features=multi?new[]{Feature(new MvtPointGeometry(points.Select(Point).ToArray()))}
            :points.Select(p=>Feature(line?new MvtLineGeometry(new[]{(IReadOnlyList<TileLocalPoint>)new[]{Point((p.X-80,p.Y)),Point((p.X+80,p.Y))}})
                :new MvtPointGeometry(new[]{Point(p)}))).ToArray();
        var tile=new TileId(0,0,0);
        using var prepared=runtime.PrepareTile("src",tile,new DecodedVectorTile(new[]{new DecodedLayer("labels",2,4096,features)}),new TileContentRevision(1));
        var viewport=new ViewportSnapshot(new CameraState(new WorldXY(0,0),0,0,Insets.Zero),new ViewportMetrics(new SizeD(512,512),1));
        var candidatePlanner=new PointLabelCandidatePlanner(runtime);
        var candidates=candidatePlanner.PrepareFrame([new VisiblePreparedSymbolTile(prepared,new TilePlacement(tile,0))],viewport).Candidates.ToArray();
        var raw=new FakeTile(new PreparedTileKey("src",tile,new TileContentRevision(1),1,RenderBackendKind.Skia));
        using var lease=new PreparedTileLease<FakeTile>(raw.Key,_=>new LeaseDrawPin<FakeTile>(raw,static()=>{}),static _=>{});
        var planner=new PointTextLabelFramePlanner<FakeTile>(candidatePlanner,_=>prepared);
        using var plan=planner.PrepareFrame([new LabelFrameItem<FakeTile>(new TilePlacement(tile,0),lease)],viewport,CancellationToken.None);
        return (candidates,plan.Placements.ToArray());
    }

    private sealed class FakeTile(PreparedTileKey key):IPreparedTile
    {
        public PreparedTileKey Key=>key;
        public IReadOnlyList<IPreparedDrawable> Drawables=>Array.Empty<IPreparedDrawable>();
        public void Dispose(){}
    }
    private sealed class Resolver:IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest r,CancellationToken c)=>ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest r,CancellationToken c)=>ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
