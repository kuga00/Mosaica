using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed partial class PointLabelCandidateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverflowingRadialOffsetSkipsOnlyUnrepresentableCandidates(bool includeCenter)
    {
        var json = VariableStyle("ABC", "24", "1e308");
        if (includeCenter)
            json = json.Replace("[\"top\",\"bottom\",\"left\",\"right\"]",
                "[\"top\",\"bottom\",\"left\",\"right\",\"center\"]", StringComparison.Ordinal);
        Assert.Empty(StyleCompiler.Compile(json).Diagnostics);
        await using var runtime = CreateRuntimeFromStyle(json, glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var frame = VariableFrame(runtime, tile);
        if (includeCenter) Assert.Equal(4, Assert.Single(frame.Candidates).Candidate.VariantId);
        else Assert.Empty(frame.Candidates);
        Assert.All(frame.Candidates, text =>
        {
            var box = text.Candidate.CollisionBounds;
            Assert.True(double.IsFinite(box.Left) && double.IsFinite(box.Top)
                && double.IsFinite(box.Right) && double.IsFinite(box.Bottom));
            var draw = text.Layout.UnrotatedBounds!.Value;
            Assert.True(double.IsFinite(draw.Left) && double.IsFinite(draw.Top)
                && double.IsFinite(draw.Right) && double.IsFinite(draw.Bottom));
            Assert.All(text.Layout.Glyphs, glyph =>
                Assert.True(double.IsFinite(glyph.BaselineX) && double.IsFinite(glyph.BaselineY)));
        });
    }

    [Theory]
    [InlineData(24, "0.5", 19, 50)]
    [InlineData(12, "0.5", 9.5, 25)]
    [InlineData(24, "0", 7, 38)]
    [InlineData(24, null, 7, 38)]
    [InlineData(24, "-1", 7, 38)]
    public async Task VariableAnchorOffsetsUseLayoutPaddingAndScaledBaseline(double displaySize, string? radial, double top, double left)
    {
        // At zoom 0.5, render size varies but the collision/layout size is always 24.
        var size = displaySize == 24 ? "24" : "[\"interpolate\",[\"linear\"],[\"zoom\"],0,0,1,24]";
        await using var runtime = CreateRuntimeFromStyle(VariableStyle("ABC", size, radial), glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var frame = VariableFrame(runtime, tile);
        Assert.Equal(new[] { 0, 1, 2, 3 }, frame.Candidates.Select(c => c.Candidate.VariantId));
        var expected = new[] { (0d, top), (0d, -top), (left, 0d), (-left, 0d) };
        for (var i = 0; i < 4; i++)
        {
            var text = frame.Candidates[i];
            var bounds = text.Candidate.CollisionBounds;
            var anchor = text.Candidate.ScreenAnchor;
            var (x, y) = expected[i];
            Assert.Equal(x * 24 / displaySize, (bounds.Left + bounds.Right) / 2 - anchor.X, 8);
            Assert.Equal(y * 24 / displaySize, (bounds.Top + bounds.Bottom) / 2 - anchor.Y, 8);
            Assert.Equal(76, bounds.Right - bounds.Left, 8);
            Assert.Equal(28, bounds.Bottom - bounds.Top, 8);
            Assert.Equal(-1.5 * displaySize + x, text.Layout.Glyphs[0].BaselineX, 8);
            Assert.Equal(-17 * displaySize / 24 + y, text.Layout.Glyphs[0].BaselineY, 8);
            var draw = text.Layout.UnrotatedBounds!.Value;
            Assert.Equal(-1.5 * displaySize + x, draw.Left, 8);
            Assert.Equal(1.5 * displaySize + x, draw.Right, 8);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task VariableAnchorsChooseTheFirstUnblockedVariant(int blocked)
    {
        await using var runtime = CreateRuntimeFromStyle(VariableStyle("ABC", "24", "0.5"), glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var frame = VariableFrame(runtime, tile);
        var index = new LabelCollisionIndex(frame.Candidates.Take(blocked).Select(c => CenterBlock(c.Candidate.CollisionBounds)));
        var result = LabelCandidateResolver.Resolve(frame.Candidates.Select(c => c.Candidate).ToArray(), index);
        if (blocked == 4) Assert.Empty(result);
        else Assert.Equal(blocked, Assert.Single(result).Candidate.VariantId);
    }

    [Theory]
    [InlineData(null, 64.4)]
    [InlineData("0", 38)]
    [InlineData("0.5", 50)]
    public async Task VariableOffsetFollowsAnchorUnlessRadiusSpecified(string? radial, double distance)
    {
        var json = VariableStyle("ABC", "24", radial, "\"text-offset\":[-1.1,0]");
        await using var runtime = CreateRuntimeFromStyle(json, glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var frame = VariableFrame(runtime, tile);
        Assert.Equal(distance - 36, frame.Candidates[2].Layout.Glyphs[0].BaselineX, 8);
        Assert.Equal(-distance - 36, frame.Candidates[3].Layout.Glyphs[0].BaselineX, 8);
    }

    [Theory]
    [InlineData("left", "0", -24, 48)]
    [InlineData("left", "0.5", 12, 0)]
    [InlineData("top", "0.5", -36, 17)]
    [InlineData("center", "0.2", -36, 0)]
    public async Task FixedAnchorUsesSignedOffsetOnlyAtZeroRadius(string anchor, string radius, double x, double y)
    {
        var json = VariableStyle("ABC", "24", radius, "\"text-offset\":[-1,2]")
            .Replace("\"text-variable-anchor\":[\"top\",\"bottom\",\"left\",\"right\"]", $"\"text-anchor\":\"{anchor}\"");
        await using var runtime = CreateRuntimeFromStyle(json, glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var candidate = Assert.Single(VariableFrame(runtime, tile).Candidates);
        Assert.Equal(x, candidate.Layout.Glyphs[0].BaselineX, 8);
        Assert.Equal(y - 17, candidate.Layout.Glyphs[0].BaselineY, 8);
    }

    [Theory]
    [InlineData(1, 9, 9, 2, 1, 1)]
    [InlineData(2, 1, 9, 2, 2, 1)]
    [InlineData(2, 2, 1, 2, 2, 2)]
    [InlineData(2, 2, 2, 2, 2, 2)]
    public async Task AnchorHistoryComparesHostingFrameBeforeStartOrder(
        long g1, long s1, long p1, long g2, long s2, long p2)
    {
        await using var runtime = CreateRuntimeFromStyle(VariableStyle("ABC", "24", "0.5"), glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var variants = VariableFrame(runtime, tile).Candidates.Select(c => c.Candidate).ToArray();
        var first = LabelCandidateResolver.Resolve(variants, new LabelCollisionIndex());
        var second = LabelCandidateResolver.Resolve(variants,
            new LabelCollisionIndex([CenterBlock(variants[0].CollisionBounds)]));
        var history = runtime.AnchorHistory;
        var older = new HostingFrameId(g1, s1, p1, "camera", "viewport");
        var newer = new HostingFrameId(g2, s2, p2, "camera", "viewport");
        // Reverse start order except for equal revisions, where start order breaks the tie.
        var early = history.Begin(older == newer ? older : newer);
        var late = history.Begin(older == newer ? newer : older);
        history.Commit(older == newer ? late : early, second);
        history.Commit(older == newer ? early : late, first);
        Assert.Equal(SymbolAnchor.Bottom, Assert.Single(history.Snapshot()!).Value);
    }

    [Fact]
    public async Task AnchorHistoryUsesOnlyResolvedWinnersAndRejectsOlderFrames()
    {
        var json = VariableStyle("ABC", "24", "0.5").Replace("[\"top\",\"bottom\",\"left\",\"right\"]",
            """["step",["zoom"],["literal",["top","bottom"]],8,["literal",["center"]]]""");
        await using var runtime = CreateRuntimeFromStyle(json, glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var candidates = VariableFrame(runtime, tile).Candidates.Select(c => c.Candidate).ToArray();
        Assert.Equal(2, candidates.Length);
        var history = runtime.AnchorHistory;
        IReadOnlyList<ResolvedLabelPlacement> Resolve(int? blocked) =>
            LabelCandidateResolver.Resolve(candidates, blocked is int i
                ? new LabelCollisionIndex([CenterBlock(candidates[i].CollisionBounds)]) : new LabelCollisionIndex(),
                previous: history.Snapshot());
        var old = history.Begin(null);
        var second = Resolve(0);
        Assert.Equal(1, Assert.Single(second).Candidate.VariantId);
        Assert.Equal(0, Assert.Single(Resolve(null)).Candidate.VariantId);
        history.Commit(history.Begin(null), second);
        Assert.Equal(1, Assert.Single(Resolve(null)).Candidate.VariantId);
        var first = Resolve(1);
        Assert.Equal(0, Assert.Single(first).Candidate.VariantId);
        Assert.Equal(1, Assert.Single(Resolve(null)).Candidate.VariantId);
        history.Commit(history.Begin(null), first);
        history.Commit(old, second);
        Assert.Equal(0, Assert.Single(Resolve(null)).Candidate.VariantId);
        var high = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(tile, new(tile.Tile, 0))], Viewport(8, new(0, 0)));
        Assert.Equal(SymbolAnchor.Center, Assert.Single(high.Candidates).Candidate.VariableAnchor);
    }

    [Fact]
    public async Task UnselectedAnchorDoesNotReserveSpace()
    {
        await using var runtime = CreateRuntimeFromStyle(VariableStyle("ABC", "24", "0.5"), glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var frame = VariableFrame(runtime, tile);
        var first = frame.Candidates[0].Candidate;
        var later = frame.Candidates[1].Candidate with
        {
            GroupId = "later", VariantId = 0, LayerIndex = -1,
            StableGroupOrderKey = first.StableGroupOrderKey with { FeatureStableOrdinal = 1 },
        };
        var index = new LabelCollisionIndex();
        var result = LabelCandidateResolver.Resolve(frame.Candidates.Select(c => c.Candidate).Append(later).ToArray(), index);
        Assert.Equal(2, result.Count);
        Assert.Contains(result, c => c.Candidate.GroupId == "later");
        Assert.Equal(2, index.Count);
        Assert.Contains(result, item => item.Candidate == first);
    }

    [Fact]
    public async Task MultilineAutoJustificationUsesEachAnchorWithoutReacquiringGlyphs()
    {
        var lookups = 0;
        var requests = 0;
        await using var runtime = CreateRuntimeFromStyle(VariableStyle("ABC\\nA", "24", "0.5", "\"text-justify\":\"auto\""),
            glyphFactory: cp => { lookups++; return VariableGlyph(cp); },
            ensure: (_, _) => { requests++; return GlyphEnsureResult.Accepted; });
        using var tile = VariableTile(runtime);
        var frame = VariableFrame(runtime, tile);
        Assert.Equal(4, frame.Candidates.Count);
        var first = frame.Candidates[0].Layout;
        var secondLine = first.Glyphs.Single(g => g.LineIndex == 1);
        Assert.Equal(-12, secondLine.BaselineX, 8);
        Assert.Equal(-36 + 50, frame.Candidates[2].Layout.Glyphs.Single(g => g.LineIndex == 1).BaselineX, 8);
        Assert.Equal(12 - 50, frame.Candidates[3].Layout.Glyphs.Single(g => g.LineIndex == 1).BaselineX, 8);
        Assert.Equal(31, (frame.Candidates[0].Candidate.CollisionBounds.Top + frame.Candidates[0].Candidate.CollisionBounds.Bottom) / 2
            - frame.Candidates[0].Candidate.ScreenAnchor.Y, 8);
        // Four glyphs are looked up once for the shared shape, not once per anchor.
        Assert.Equal(4, lookups);
        var singleRequests = 0;
        await using var single = CreateRuntimeFromStyle(VariableStyle("ABC\\nA", "24", "0.5")
                .Replace("[\"top\",\"bottom\",\"left\",\"right\"]", "[\"top\"]", StringComparison.Ordinal),
            glyphFactory: VariableGlyph, ensure: (_, _) => { singleRequests++; return GlyphEnsureResult.Accepted; });
        using var singleTile = VariableTile(single);
        Assert.Single(VariableFrame(single, singleTile).Candidates);
        Assert.True(requests > 0);
        Assert.Equal(singleRequests, requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VariableIconsStayFixedAndRemainRequired(bool blockedIcon)
    {
        var atlasRequests = 0;
        var json = VariableStyle("ABC", "24", "0.5", "\"icon-image\":\"marker\",\"icon-offset\":[3,4]");
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new NoopResolver();
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0),
            static () => { }, testHooks: new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, cp) => VariableGlyph(cp),
            EnsureAtlasRequested = ratio =>
            {
                atlasRequests++;
                return SpriteEnsureResult.Accepted(new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio));
            },
            TryGetSprite = (ratio, id) => new SpriteImageSlice(id, ratio, 1, 2, 2, new byte[16], false),
        });
        using var tile = VariableTile(runtime);
        var frame = VariableFrame(runtime, tile);
        Assert.Equal(4, frame.Candidates.Count);
        Assert.Equal(4, frame.IconCandidates.Count);
        var icon = frame.IconCandidates[0];
        Assert.All(frame.IconCandidates, other =>
        {
            Assert.Equal(icon.Candidate.CollisionBounds, other.Candidate.CollisionBounds);
            Assert.Same(icon.Layout, other.Layout);
            Assert.Equal(frame.Candidates[0].Candidate.ScreenAnchor, other.Candidate.ScreenAnchor);
        });
        Assert.Equal(1, atlasRequests);
        var occupied = blockedIcon ? new[] { CenterBlock(icon.Candidate.CollisionBounds) } : [];
        var winners = LabelCandidateResolver.Resolve(frame.Candidates.Select(c => c.Candidate)
            .Concat(frame.IconCandidates.Select(c => c.Candidate)).ToArray(), new LabelCollisionIndex(occupied));
        if (blockedIcon) Assert.Empty(winners);
        else
        {
            Assert.Equal(2, winners.Count);
            Assert.All(winners, winner => Assert.Equal(0, winner.Candidate.VariantId));
        }
    }

    [Fact]
    public async Task EmptyIconNameLeavesTextOnlyVariants()
    {
        await using var runtime = CreateRuntimeFromStyle(VariableStyle("ABC", "24", "0.5", "\"icon-image\":\"\""),
            glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var frame = VariableFrame(runtime, tile);
        Assert.Equal(4, frame.Candidates.Count);
        Assert.Empty(frame.IconCandidates);
        Assert.Single(LabelCandidateResolver.Resolve(frame.Candidates.Select(c => c.Candidate).ToArray(), new LabelCollisionIndex()));
    }

    [Theory]
    [InlineData("center", 0, 0)]
    [InlineData("top-left", 46.48528137423857, 15.48528137423857)]
    [InlineData("top-right", -46.48528137423857, 15.48528137423857)]
    [InlineData("bottom-left", 46.48528137423857, -15.48528137423857)]
    [InlineData("bottom-right", -46.48528137423857, -15.48528137423857)]
    public async Task DiagonalAnchorsUseRadialDistanceAndCenterHasNoOffset(string anchor, double x, double y)
    {
        await using var runtime = CreateRuntimeFromStyle(VariableStyle("ABC", "24", "0.5")
            .Replace("[\"top\",\"bottom\",\"left\",\"right\"]", $"[\"{anchor}\"]", StringComparison.Ordinal), glyphFactory: VariableGlyph);
        using var tile = VariableTile(runtime);
        var text = Assert.Single(VariableFrame(runtime, tile).Candidates);
        var bounds = text.Candidate.CollisionBounds;
        Assert.Equal(x, (bounds.Left + bounds.Right) / 2 - text.Candidate.ScreenAnchor.X, 8);
        Assert.Equal(y, (bounds.Top + bounds.Bottom) / 2 - text.Candidate.ScreenAnchor.Y, 8);
    }

    private static GlyphRecord VariableGlyph(int cp) => new((uint)cp, ReadOnlyMemory<byte>.Empty, 24, 24, 24, 24, 0, 17, 24);

    private static string VariableStyle(string text, string size, string? radial, string extra = "") => $$$"""
        {"version":8,"glyphs":"glyphs","sprite":"sprite","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
        {"id":"label","type":"symbol","source":"src","source-layer":"places","layout":{
        "text-field":"{{{text}}}","text-font":["Font A"],"text-size":{{{size}}},"text-line-height":1,"text-padding":2,
        "text-variable-anchor":["top","bottom","left","right"]{{{(radial is null ? "" : ",\"text-radial-offset\":" + radial)}}}{{{(extra.Length == 0 ? "" : "," + extra)}}}}}]}
        """;

    private static PreparedSymbolTileData VariableTile(SymbolPreparationRuntime runtime) => runtime.PrepareTile("src", new(0, 0, 0),
        new DecodedVectorTile([new DecodedLayer("places", 2, 512, [new DecodedFeature(null,
            new MvtPointGeometry([new TileLocalPoint(256, 256)]), new Dictionary<string, MvtValue>())])]), new(1));

    private static PointLabelFrameResult VariableFrame(SymbolPreparationRuntime runtime, PreparedSymbolTileData tile) =>
        new PointLabelCandidatePlanner(runtime).PrepareFrame([new VisiblePreparedSymbolTile(tile, new(tile.Tile, 0))], Viewport(0.5, new(0, 0)));

    private static CollisionBounds CenterBlock(CollisionBounds b) => new((b.Left + b.Right) / 2 - 0.01,
        (b.Top + b.Bottom) / 2 - 0.01, (b.Left + b.Right) / 2 + 0.01, (b.Top + b.Bottom) / 2 + 0.01);
}
