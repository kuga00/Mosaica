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
    private static SymbolPreparationRuntime Runtime(string sizeJson = "24", Func<int, GlyphRecord?>? glyph = null,
        bool icon = false, int density = 1, int iconSize = 1)
    {
        var json = $$$"""
            {"version":8,"glyphs":"glyphs","sprite":"sprite","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"line","type":"symbol","source":"src","source-layer":"roads","layout":{
            "symbol-placement":"line","symbol-spacing":100,"text-field":"{{{(icon ? "" : "A")}}}","text-font":["A"],
            "text-size":{{{sizeJson}}},"text-max-width":0,"text-rotation-alignment":"viewport",
            "icon-image":"{{{(icon ? "shield" : "")}}}","icon-size":{{{iconSize}}},"icon-rotation-alignment":"viewport"}}]}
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
