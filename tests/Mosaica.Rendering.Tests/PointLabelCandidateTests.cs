using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Reflection;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

[Collection("P0cD3Serial")]
public sealed partial class PointLabelCandidateTests
{
    [Fact]
    public async Task TextPaddingReusesPreparedTileAcrossIntegerZoomBuckets()
    {
        var style = StyleJson("A", "", extraLayout:
            """ "text-anchor":"left","text-padding":["interpolate",["linear"],["zoom"],15,2,16,20] """);
        await using var runtime = CreateRuntimeFromStyle(style,
            glyphFactory: cp => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 24));
        using var prepared = runtime.PrepareTile("src", new(0, 0, 0), new DecodedVectorTile(
            [new DecodedLayer("roads", 2, 512, [new DecodedFeature(null,
                new MvtPointGeometry([new TileLocalPoint(256, 256)]), new Dictionary<string, MvtValue>())])]), new(1));
        var planner = new PointLabelCandidatePlanner(runtime);
        foreach (var (zoom, expected) in new[] { (15.0, 2), (15.5, 2), (16.0, 20), (15.75, 2) })
        {
            var candidate = Assert.Single(planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(zoom, new WorldXY(0, 0))).Candidates).Candidate;
            Assert.Equal(expected, candidate.ScreenAnchor.X - candidate.CollisionBounds.Left, 8);
        }
    }

    [Theory]
    [InlineData(12.25, 1, true)]
    [InlineData(12.75, 1, true)]
    [InlineData(13, 2, false)]
    public async Task CameraLayoutUsesIntegerBucketAcrossFractionalStop(double zoom, double expectedKey, bool anchorsLeft)
    {
        const string style = """
            {"version":8,"glyphs":"glyphs","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"symbol","type":"symbol","source":"src","source-layer":"places","layout":{
              "text-field":"A","text-font":["Font A"],"text-padding":0,
              "text-anchor":["step",["zoom"],"left",12.5,"right"],
              "symbol-sort-key":["step",["zoom"],1,12.5,2]}}]}
            """;
        await using var runtime = CreateRuntimeFromStyle(style,
            glyphFactory: cp => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 24));
        using var prepared = runtime.PrepareTile("src", new(0, 0, 0), new DecodedVectorTile(
            [new DecodedLayer("places", 2, 512, [new DecodedFeature(null,
                new MvtPointGeometry([new TileLocalPoint(256, 256)]), new Dictionary<string, MvtValue>())])]), new(1));
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(zoom, new WorldXY(0, 0))).Candidates);
        Assert.Equal(expectedKey, candidate.Candidate.SortKey);
        var bounds = candidate.Candidate.CollisionBounds;
        var anchor = candidate.Candidate.ScreenAnchor;
        Assert.Equal(anchor.X, anchorsLeft ? bounds.Left : bounds.Right, 8);
    }

    [Fact]
    public async Task ExpressionsCarryFeatureValuesToLayoutAndUseBucketCollisionSize()
    {
        const string style = """
            {"version":8,"glyphs":"glyphs","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"symbol","type":"symbol","source":"src","source-layer":"places","layout":{
              "text-field":["to-string",["round",["get","text"]]],
              "text-font":["match",["get","rank"],1,["literal",["Font A"]],["literal",["Font B"]]],
              "text-size":["interpolate",["linear"],["zoom"],0,["get","size"],1,["*",2,["get","size"]]],
              "symbol-sort-key":["get","rank"]},
             "paint":{"text-color":["match",["get","rank"],1,"#ff0000","#0000ff"]}}]}
            """;
        await using var runtime = CreateRuntimeFromStyle(style,
            glyphFactory: cp => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 24));
        DecodedFeature Feature(double x, int rank, double size, double value) => new(null,
            new MvtPointGeometry([new TileLocalPoint(x, 256)]), new Dictionary<string, MvtValue>
            {
                ["rank"] = MvtValue.FromDouble(rank), ["size"] = MvtValue.FromDouble(size),
                ["text"] = MvtValue.FromDouble(value)
            });
        using var prepared = runtime.PrepareTile("src", new(0, 0, 0), new DecodedVectorTile(
            [new DecodedLayer("places", 2, 512, [Feature(249, 2, 20, 2.5), Feature(263, 1, 10, 1.5)])]), new(1));
        var candidates = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0.5, new WorldXY(0, 0))).Candidates;
        Assert.Equal(2, candidates.Count);
        var first = Assert.Single(candidates, item => item.Candidate.SortKey == 1);
        var second = Assert.Single(candidates, item => item.Candidate.SortKey == 2);
        Assert.Equal("2", first.Layout.Text);
        Assert.Equal("3", second.Layout.Text);
        Assert.Equal("Font A", Assert.Single(first.Layout.FontStack));
        Assert.Equal("Font B", Assert.Single(second.Layout.FontStack));
        Assert.Equal(15, first.Layout.TextSizeLogical, 8);
        Assert.Equal(30, second.Layout.TextSizeLogical, 8);
        Assert.Equal((byte)255, first.Layout.Color.R);
        Assert.Equal((byte)255, second.Layout.Color.B);
        var bounds = first.Candidate.CollisionBounds;
        Assert.Equal(24, bounds.Right - bounds.Left, 8); // bucket+1 size 20, two 2px paddings
        var winner = Assert.Single(LabelCandidateResolver.Resolve(
            candidates.Select(item => item.Candidate).ToArray(), new LabelCollisionIndex()));
        Assert.Equal(1, winner.Candidate.SortKey);
    }

    [Theory]
    [InlineData(false, 0.75, "A", "B")]
    [InlineData(true, 0.75, "A", "B")]
    [InlineData(true, 1, "C", "D")]
    public async Task IconExpressionsResolveNameSizeAngleAndOpacityPerFeature(bool composite, double zoom, string a, string b)
    {
        var data = """["get","name"]""";
        var name = composite ? """["step",["zoom"],["get","name"],1,["get","next"]]""" : data;
        var json = $$$"""
            {"version":8,"sprite":"sprite","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"symbol","type":"symbol","source":"src","source-layer":"places","layout":{
              "icon-image":{{{name}}},"icon-size":["get","size"],"icon-rotate":["get","angle"]},
             "paint":{"icon-opacity":["get","opacity"]}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new NoopResolver();
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio)),
                TryGetSprite = (ratio, id) => new SpriteImageSlice(id, ratio, 1, 2, 2, new byte[16], false),
            });
        DecodedFeature Feature(double x, string first, string next, double size, double angle, double opacity) => new(null,
            new MvtPointGeometry([new TileLocalPoint(x, 256)]), new Dictionary<string, MvtValue>
            {
                ["name"] = MvtValue.FromString(first), ["next"] = MvtValue.FromString(next),
                ["size"] = MvtValue.FromDouble(size), ["angle"] = MvtValue.FromDouble(angle),
                ["opacity"] = MvtValue.FromDouble(opacity)
            });
        using var prepared = runtime.PrepareTile("src", new(0, 0, 0), new DecodedVectorTile(
            [new DecodedLayer("places", 2, 512, [Feature(240, "A", "C", 2, 10, 0.5), Feature(272, "B", "D", 3, 25, 0.75)])]), new(1));
        var icons = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(zoom, new WorldXY(0, 0))).IconCandidates;
        Assert.Equal(2, icons.Count);
        var first = Assert.Single(icons, item => item.Layout.Name == a).Layout;
        var second = Assert.Single(icons, item => item.Layout.Name == b).Layout;
        Assert.Equal((4d, 10d, 0.5), (first.WidthLogical, first.RotationDegreesScreen, first.Opacity));
        Assert.Equal((6d, 25d, 0.75), (second.WidthLogical, second.RotationDegreesScreen, second.Opacity));
    }

    [Theory]
    [InlineData("A", 10, 1.2, "center", "auto", "AA", 13, 0, -7.0833333333, -5.4166666667, 0)]
    [InlineData("B", 16, 2, "left", "auto", "A", 24, 1, -11.3333333333, 16, 0)]
    [InlineData("C", 24, 1.2, "top", "center", "AA\nA", 24, 0, -2.6, -24, 26.2)]
    [InlineData("D", 24, 1.2, "bottom", "center", "AA\nA", 24, 0, -60.2, -24, -31.4)]
    [InlineData("E", 24, 1.2, "right", "auto", "AA", 24, 0, -17, -48, 0)]
    public async Task BaselineTableMatchesMapLibre(string example, double size, double height, string anchor,
        string justify, string text, uint advance, double offset, double expectedY, double expectedX, double secondY)
    {
        _ = example;
        var style = StyleJson(text, "", extraLayout: $"\"text-anchor\":\"{anchor}\",\"text-justify\":\"{justify}\",\"text-offset\":[{offset},0]",
            textSizeJson: size.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("\"text-line-height\":1,", $"\"text-line-height\":{height.ToString(System.Globalization.CultureInfo.InvariantCulture)},", StringComparison.Ordinal);
        await using var runtime = CreateRuntimeWithHooks(style, new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, cp) => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, advance),
        });
        using var prepared = Prepare(runtime, text);
        var layout = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], Viewport(0, new WorldXY(0, 0))).Candidates).Layout;
        Assert.Equal(expectedY, layout.Glyphs[0].BaselineY, 8);
        Assert.Equal(expectedX, layout.Glyphs[0].BaselineX, 8);
        if (text.Contains('\n'))
        {
            Assert.Equal(secondY, layout.Glyphs[2].BaselineY, 8);
            Assert.Equal(-12, layout.Glyphs[2].BaselineX, 8);
        }
    }

    [Fact]
    public async Task BaselineOverhangDoesNotMovePenOrLogicalCollisionBox()
    {
        await using var runtime = CreateRuntimeWithHooks(StyleJson("A", ""), new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, cp) => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 20, 40, 20, 40, -3, 30, 24),
        });
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(-12, candidate.Layout.Glyphs[0].BaselineX);
        Assert.Equal(-17, candidate.Layout.Glyphs[0].BaselineY);
        var bounds = candidate.Candidate.CollisionBounds;
        Assert.Equal(24, bounds.Right - bounds.Left - 4);
        Assert.Equal(24, bounds.Bottom - bounds.Top - 4);
        var anchor = candidate.Candidate.ScreenAnchor;
        Assert.Equal(new CollisionBounds(anchor.X - 14, anchor.Y - 14, anchor.X + 14, anchor.Y + 14), bounds);
        Assert.Equal(new CollisionBounds(-15, -47, 12, 12), candidate.Layout.UnrotatedBounds);
    }

    [Fact]
    public async Task ZoomExclusionPreservesCandidatesAndDemandsWithOrWithoutHostedDiagnostics()
    {
        LabelSemanticProjection[]? expected = null;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(ZoomExclusionStyle(2)), new StyleBaseLocation("base"));
        foreach (var mode in new[] { "disabled", "enabled", "unhosted" })
        {
            var sink = new Sink();
            var collector = new LabelPathDiagnosticCollector();
            LabelPathDiagnosticRegistrationToken? token = null;
            try
            {
                if (mode == "enabled")
                {
                    Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var attached));
                    token = attached;
                }
                var demands = new List<int>();
                await using var runtime = CreateRuntimeFromContext(context,
                    ensure: (_, point) => { demands.Add(point); return GlyphEnsureResult.Accepted; }, sink: sink);
                Assert.Equal(mode == "enabled", runtime.LabelPathCollector is not null);
                using var prepared = Prepare(runtime, "A");
                Assert.Equal(3, prepared.Labels.Count);
                var viewport = Viewport(4, new WorldXY(0, 0));
                var frame = HostingFrameId.Create(1, 1, 1, viewport);
                using var presentation = mode == "enabled" ? collector.BeginPresentation(frame) : null;
                var placements = new[] { new TilePlacement(prepared.Tile, 0), new TilePlacement(prepared.Tile, 1) };
                var items = placements.Select((placement, index) => new VisiblePreparedSymbolTile(prepared, placement,
                    index == 0 ? MapPresentationOrigin.Target : MapPresentationOrigin.StableFallback)).ToArray();
                var planner = new PointLabelCandidatePlanner(runtime);
                var result = mode == "unhosted" ? planner.PrepareFrame(items, viewport) : planner.PrepareFrame(items, viewport, frame);
                Assert.Equal(2, result.Candidates.Count);
                Assert.All(result.Candidates, candidate => Assert.Equal("A", candidate.Layout.Text));
                Assert.NotEmpty(demands);
                Assert.All(demands, point => Assert.Equal(65, point));
                var projected = result.AllCandidates.Select(ProjectCandidate).ToArray();
                if (expected is null) expected = projected;
                else Assert.Equal(expected, projected);
                if (presentation is not null)
                {
                    presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
                    var exclusions = collector.GetSnapshot().SelectMany(snapshot => snapshot.Events)
                        .Where(value => value.Reason == LabelDiagnosticReason.ExpectedZoomExclusion).ToArray();
                    Assert.Equal(4, exclusions.Length);
                    foreach (var item in items)
                    foreach (var label in prepared.Labels.Where(label => !label.Layer.IsVisibleAt(4)))
                    {
                        var recorded = Assert.Single(exclusions, value => value.Label?.Prepared == label.Identity
                            && value.Label?.Placement == item.Placement);
                        Assert.Equal(LabelDiagnosticOutcome.Terminal, recorded.Outcome);
                        Assert.Equal(item.Origin, recorded.Label?.PresentationOrigin);
                        Assert.Equal(LabelRole.Text, recorded.Label?.Role);
                        Assert.Equal($"layer={label.Identity.DocumentLayerIndex};feature={label.Identity.FeatureStableOrdinal}", recorded.Detail);
                    }
                }
            }
            finally
            {
                if (token is { } attached) Assert.True(LabelPathDiagnosticRegistry.Detach(attached));
                collector.Retire();
            }
        }
    }

    private static string ZoomExclusionStyle(int excludedCount)
    {
        var layers = Enumerable.Range(0, excludedCount).Select(index => ($"excluded-{index}", "Ā"))
            .Append(("visible", "A")).ToArray();
        var style = System.Text.Json.Nodes.JsonNode.Parse(LayeredStyle(layers))!;
        for (var index = 0; index < excludedCount; index++) style["layers"]![index]!["minzoom"] = 20;
        return style.ToJsonString();
    }

    [Fact]
    public async Task GlyphBundleGroupId_IsDeferredUntilOrdinalTieAndCachedWithoutChangingOrder()
    {
        await using var runtime = CreateRuntimeFromStyle(LayeredStyle(("one", "A"), ("two", "A")));
        using var prepared = Prepare(runtime, "A");
        using var revised = Prepare(runtime, "A", contentRevision: new TileContentRevision(2));
        var planner = typeof(PointLabelCandidatePlanner);
        var bundleType = planner.GetNestedType("TextGlyphBundle", BindingFlags.NonPublic)!;
        var keyType = planner.GetNestedType("TextBundleKey", BindingFlags.NonPublic)!;
        var comparerType = planner.GetNestedType("TextGlyphBundleComparer", BindingFlags.NonPublic)!;
        var encoderType = planner.GetNestedType("GroupIdEncoder", BindingFlags.NonPublic)!;
        var encode = encoderType.GetMethod("Encode", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(PreparedLabelIdentity), typeof(TilePlacement)], null)!;
        var comparer = comparerType.GetProperty("Instance", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
        var compare = comparerType.GetMethod("Compare")!;
        var groupId = bundleType.GetProperty("GroupId", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cached = Assert.Single(bundleType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic),
            f => f.FieldType == typeof(string));
        object Bundle(PreparedSymbolTileData tile, int labelIndex, double? sort, int wrap = 0)
        {
            var label = tile.Labels[labelIndex];
            var placement = new TilePlacement(tile.Tile, wrap);
            var key = Activator.CreateInstance(keyType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, [tile, label, placement], null)!;
            var stable = new StableGroupOrderKey(label.Identity.SourceId, label.Identity.StyleLayerId,
                placement, label.Identity.FeatureStableOrdinal, label.Identity.LabelInstanceOrdinal);
            var ctor = Assert.Single(bundleType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));
            return ctor.Invoke([key, stable, sort]);
        }
        int Compare(object? a, object? b) => (int)compare.Invoke(comparer, [a, b])!;
        var a = Bundle(prepared, 0, 0);
        var layer = Bundle(prepared, 1, 0);
        var sort = Bundle(prepared, 0, 1);
        var stable = Bundle(prepared, 0, 0, 1);
        Assert.Equal(0, Compare(a, a));
        Assert.True(Compare(null, a) < 0);
        Assert.True(Compare(a, null) > 0);
        Assert.True(Compare(a, layer) > 0);
        Assert.True(Compare(a, sort) < 0);
        Assert.NotEqual(0, Compare(a, stable));
        foreach (var bundle in new[] { a, layer, sort, stable }) Assert.Null(cached.GetValue(bundle));
        var tie = Bundle(revised, 0, 0);
        var placement0 = new TilePlacement(prepared.Tile, 0);
        var expectedA = (string)encode.Invoke(null, [prepared.Labels[0].Identity, placement0])!;
        var expectedB = (string)encode.Invoke(null, [revised.Labels[0].Identity, placement0])!;
        Assert.NotEqual(expectedA, expectedB);
        Assert.Equal(Math.Sign(StringComparer.Ordinal.Compare(expectedA, expectedB)), Math.Sign(Compare(a, tie)));
        Assert.Equal(expectedA, groupId.GetValue(a));
        Assert.Equal(expectedB, groupId.GetValue(tie));
        var first = groupId.GetValue(a);
        var second = groupId.GetValue(tie);
        Compare(a, tie);
        Assert.Same(first, groupId.GetValue(a));
        Assert.Same(second, groupId.GetValue(tie));
    }

    [Fact]
    public async Task FrameStyleEvaluation_IsSharedWithinInvocationAndReevaluatedForNextFrameAndZoom()
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(StyleJson("A", "", textSizeJson:
            "{\"stops\":[[0,16],[1,32]]}")), new StyleBaseLocation("base"));
        await using var runtime = CreateRuntimeFromContext(context);
        using var prepared = PreparePoints(runtime,
            new TileLocalPoint(1024, 2048), new TileLocalPoint(2048, 2048), new TileLocalPoint(3072, 2048));
        var evaluations = new List<int>();
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            BeforeFrameStyleEvaluation = () => evaluations.Add(1),
        });
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var first = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(3, first.Candidates.Count);
        Assert.Single(evaluations);
        Assert.All(first.Candidates, c => Assert.Equal(16, c.Layout.TextSizeLogical));
        evaluations.Clear();
        var same = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
        Assert.Single(evaluations);
        Assert.Equal(first.AllCandidates.Select(ProjectCandidate), same.AllCandidates.Select(ProjectCandidate));
        for (var i = 0; i < first.Candidates.Count; i++)
        {
            var a = first.Candidates[i].Layout;
            var b = same.Candidates[i].Layout;
            Assert.Equal(
                a.Glyphs.Select(g => (g.CodePoint, g.BaselineX, g.BaselineY, g.LineIndex, g.LogicalCell)),
                b.Glyphs.Select(g => (g.CodePoint, g.BaselineX, g.BaselineY, g.LineIndex, g.LogicalCell)));
            Assert.Equal(a.Color, b.Color);
            Assert.Equal(a.HaloColor, b.HaloColor);
            Assert.Equal(a.HaloWidth, b.HaloWidth);
            Assert.Equal(a.HaloBlur, b.HaloBlur);
            Assert.Equal(a.Opacity, b.Opacity);
        }
        evaluations.Clear();
        var zoomed = planner.PrepareFrame(visible, Viewport(1, new WorldXY(0, 0)));
        Assert.Single(evaluations);
        Assert.Equal(3, zoomed.Candidates.Count);
        Assert.All(zoomed.Candidates, c => Assert.Equal(32, c.Layout.TextSizeLogical));
    }

    [Fact]
    public async Task FrameStyleEvaluation_DistinctSymbolReferencesAreNotMerged()
    {
        await using var runtime = CreateRuntimeFromStyle(LayeredStyle(("one", "A"), ("two", "A")));
        using var prepared = PreparePoints(runtime, new TileLocalPoint(2048, 2048), new TileLocalPoint(2400, 2048));
        var evaluations = 0;
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            BeforeFrameStyleEvaluation = () => evaluations++,
        });
        var frame = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(4, frame.Candidates.Count);
        Assert.Equal(2, evaluations);
        Assert.Equal(2, frame.Candidates.Select(c => c.Layout.LabelIdentity.StyleLayerId).Distinct().Count());
    }

    [Fact]
    public async Task P94c_A1_FrameDiagnosticsSeparateCandidateAndCollisionStagesAndDiagnosticsOffIsEquivalent()
    {
        var style = string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprites\",",
            "\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            "{\"id\":\"point\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"symbol-placement\":\"point\",\"text-field\":\"A\",\"text-font\":[\"A\"],",
            "\"text-size\":16,\"text-line-height\":1,\"text-max-width\":0,\"icon-image\":\"marker\",",
            "\"icon-size\":1,\"text-allow-overlap\":true,\"icon-allow-overlap\":true}},",
            "{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"symbol-placement\":\"line-center\",\"symbol-spacing\":100,\"text-field\":\"B\",",
            "\"text-font\":[\"A\"],\"text-size\":16,\"text-line-height\":1,\"text-max-width\":0,",
            "\"icon-image\":\"\",\"text-allow-overlap\":true,\"text-ignore-placement\":true}}]}");
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(style),
            new StyleBaseLocation("base"));

        async Task<(
            LabelSemanticProjection[] Candidates,
            WinnerSemanticProjection[] Winners,
            LinePhaseAttemptResult LinePhase,
            LabelFrameDiagnosticsSnapshot Snapshot)> RunAsync(
            bool diagnosticsEnabled)
        {
            var resolver = new NoopResolver();
            var diagnostics = diagnosticsEnabled ? new LabelFrameDiagnostics() : null;
            var slice = new SpriteImageSlice(
                "marker",
                SpritePixelRatio.OneX,
                1,
                1,
                1,
                new byte[] { 255, 255, 255, 255 },
                isSdf: false);
            var hooks = new SymbolPreparationRuntimeTestHooks
            {
                RuntimeGeneration = 700,
                FrameDiagnostics = diagnostics,
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, codePoint) => new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8),
                EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(
                    new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio)),
                TryGetSprite = (_, name) => name == "marker" ? slice : null,
            };
            await using var runtime = new SymbolPreparationRuntime(
                context,
                resolver,
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                testHooks: hooks);
            var point = new DecodedFeature(
                null,
                new MvtPointGeometry([new TileLocalPoint(2048, 2048)]),
                new Dictionary<string, MvtValue>());
            var line = new DecodedFeature(
                null,
                new MvtLineGeometry([
                    (IReadOnlyList<TileLocalPoint>)[
                        new TileLocalPoint(0, 3500),
                        new TileLocalPoint(4096, 3500),
                    ],
                ]),
                new Dictionary<string, MvtValue>());
            using var prepared = runtime.PrepareTile(
                "src",
                new TileId(0, 0, 0),
                new DecodedVectorTile([
                    new DecodedLayer("roads", 2, 4096, [point, line]),
                ]),
                new TileContentRevision(1));
            var visible = new[]
            {
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
            };
            var frameStyleEvaluations = 0;
            var frame = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
            {
                BeforeFrameStyleEvaluation = () => frameStyleEvaluations++,
            }).PrepareFrame(
                visible,
                Viewport(0, new WorldXY(0, 0)));
            Assert.Equal(2, frameStyleEvaluations);
            var winners = LabelCandidateResolver.Resolve(
                frame.AllCandidates,
                new LabelCollisionIndex(),
                diagnostics: diagnostics);
            return (
                frame.AllCandidates.Select(ProjectCandidate).ToArray(),
                winners.Select(ProjectWinner).ToArray(),
                frame.LinePhaseAttempt,
                diagnostics?.GetSnapshot()
                    ?? new LabelFrameDiagnosticsSnapshot(0, 0, 0, 0, 0, 0, 0, 0));
        }

        var enabled = await RunAsync(diagnosticsEnabled: true);
        var disabled = await RunAsync(diagnosticsEnabled: false);
        Assert.Equal(enabled.Candidates, disabled.Candidates);
        Assert.Equal(enabled.Winners, disabled.Winners);
        Assert.Equal(enabled.LinePhase, disabled.LinePhase);
        Assert.Equal(1, enabled.Snapshot.CandidatePasses);
        Assert.Equal(2, enabled.Snapshot.PointCandidates);
        Assert.Equal(1, enabled.Snapshot.LineCandidates);
        Assert.Equal(1, enabled.Snapshot.LinePhaseAttempts);
        Assert.Equal(0, enabled.Snapshot.LinePhaseReplays);
        Assert.Equal(1, enabled.Snapshot.CollisionPasses);
        Assert.Equal(3, enabled.Snapshot.CollisionEvaluations);
        Assert.Equal(3, enabled.Snapshot.CollisionWinners);
    }

    [Fact]
    public async Task P94c_A5_CrossTileRepeatedLineAndPointCandidatesAreInputOrderInvariant()
    {
        var style = string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            "{\"id\":\"point\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"symbol-placement\":\"point\",\"text-field\":\"P\",\"text-font\":[\"A\"],",
            "\"text-size\":16,\"text-line-height\":1,\"text-max-width\":0,\"icon-image\":\"\"}},",
            "{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"symbol-placement\":\"line-center\",\"symbol-spacing\":100,\"text-field\":\"L\",",
            "\"text-font\":[\"A\"],\"text-size\":16,\"text-line-height\":1,\"text-max-width\":0,",
            "\"icon-image\":\"\"}}]}");
        await using var runtime = CreateRuntimeWithHooks(
            style,
            new SymbolPreparationRuntimeTestHooks
            {
                RuntimeGeneration = 800,
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, codePoint) => new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8),
            });
        var competingPoint = new DecodedFeature(
            null,
            new MvtPointGeometry([new TileLocalPoint(2048, 2048)]),
            new Dictionary<string, MvtValue>());
        var nonCompetingPoint = new DecodedFeature(
            null,
            new MvtPointGeometry([new TileLocalPoint(2048, 256)]),
            new Dictionary<string, MvtValue>());
        var leftLine = new DecodedFeature(
            null,
            new MvtLineGeometry([
                (IReadOnlyList<TileLocalPoint>)[
                    new TileLocalPoint(3800, 2048),
                    new TileLocalPoint(4300, 2048),
                ],
            ]),
            new Dictionary<string, MvtValue>());
        var rightLine = new DecodedFeature(
            null,
            new MvtLineGeometry([
                (IReadOnlyList<TileLocalPoint>)[
                    new TileLocalPoint(-296, 2048),
                    new TileLocalPoint(204, 2048),
                ],
            ]),
            new Dictionary<string, MvtValue>());
        using var left = runtime.PrepareTile(
            "src",
            new TileId(1, 0, 0),
            new DecodedVectorTile([
                new DecodedLayer("roads", 2, 4096, [leftLine, competingPoint]),
            ]),
            new TileContentRevision(1));
        using var right = runtime.PrepareTile(
            "src",
            new TileId(1, 1, 0),
            new DecodedVectorTile([
                new DecodedLayer("roads", 2, 4096, [rightLine, nonCompetingPoint]),
            ]),
            new TileContentRevision(1));
        var viewport = Viewport(1, new WorldXY(0, 0));
        var hosting = HostingFrameId.Create(1, 1, 1, viewport);
        var planner = new PointLabelCandidatePlanner(runtime);
        var leftVisible = new VisiblePreparedSymbolTile(left, new TilePlacement(left.Tile, 0));
        var rightVisible = new VisiblePreparedSymbolTile(right, new TilePlacement(right.Tile, 0));

        (LabelSemanticProjection[] Candidates, WinnerSemanticProjection[] Winners) Run(
            bool reverseResolverInput,
            params VisiblePreparedSymbolTile[] visible)
        {
            var frame = planner.PrepareFrame(visible, viewport, hosting);
            try
            {
                var resolverInput = reverseResolverInput
                    ? frame.AllCandidates.Reverse().ToArray()
                    : frame.AllCandidates;
                var winners = LabelCandidateResolver.Resolve(resolverInput, new LabelCollisionIndex());
                return (
                    frame.AllCandidates.Select(ProjectCandidate).ToArray(),
                    winners.Select(ProjectWinner).ToArray());
            }
            finally
            {
                frame.ReleaseLineRepeatPhasePermit();
            }
        }

        var forward = Run(false, leftVisible, rightVisible);
        var reverse = Run(true, rightVisible, leftVisible);
        Assert.Equal(forward.Candidates, reverse.Candidates);
        Assert.Equal(forward.Winners, reverse.Winners);
        Assert.Contains(forward.Candidates, static candidate => candidate.LineRepeatDisplayIdentity is not null);
        var points = forward.Candidates
            .Where(static candidate => candidate.LineRepeatDisplayIdentity is null)
            .ToArray();
        Assert.Equal(2, points.Length);
        Assert.NotEqual(points[0].ScreenAnchor, points[1].ScreenAnchor);
        Assert.Contains(forward.Candidates, static candidate => candidate.LineRepeatDisplayIdentity is null);
        Assert.Equal(
            forward.Candidates
                .Where(static candidate => candidate.LineRepeatDisplayIdentity is not null)
                .Select(static candidate => (candidate.LineRepeatDisplayIdentity, candidate.ScreenAnchor, candidate.StableGroupOrderKey)),
            reverse.Candidates
                .Where(static candidate => candidate.LineRepeatDisplayIdentity is not null)
                .Select(static candidate => (candidate.LineRepeatDisplayIdentity, candidate.ScreenAnchor, candidate.StableGroupOrderKey)));
        Assert.Contains(forward.Winners, static winner => winner.Candidate.LineRepeatDisplayIdentity is null);
        Assert.Contains(forward.Winners, static winner => winner.Candidate.LineRepeatDisplayIdentity is not null);
    }

    [Fact]
    public async Task P94c_A4_LinePhaseDiagnosticsRecordResolveReplayAndRevisionChange()
    {
        var diagnostics = new LabelFrameDiagnostics();
        await using var runtime = CreateRuntimeWithHooks(
            StyleJson(
                "A",
                "",
                extraLayout: "\"symbol-placement\":\"line-center\""),
            new SymbolPreparationRuntimeTestHooks
            {
                FrameDiagnostics = diagnostics,
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, codePoint) => new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8),
            });
        using var prepared = Prepare(runtime, "A", geometry: new MvtLineGeometry([
            (IReadOnlyList<TileLocalPoint>)[
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            ],
        ]));
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
        };
        var viewport = Viewport(0, new WorldXY(0, 0));
        var hosting = HostingFrameId.Create(1, 1, 1, viewport);
        var planner = new PointLabelCandidatePlanner(runtime);
        PointLabelFrameResult PrepareCommitted(ulong tokenIdentity)
        {
            var token = new LinePhasePresentationToken(
                tokenIdentity,
                runtime.RuntimeGeneration,
                promotionGeneration: 1);
            Assert.True(token.TryAcquireBuildAttempt(out var owner, out var attempt));
            var context = new LineRepeatPhaseBuildContext(
                token,
                Assert.IsType<LinePhaseBuildPermitOwner>(owner),
                attempt,
                runtime.LineLabelPrerequisiteRevision);
            using var scope = runtime.EnterLineRepeatPhaseBuildContext(context);
            var result = planner.PrepareFrame(visible, viewport, hosting);
            context.ReleaseUnconsumed();
            return result;
        }

        var first = PrepareCommitted(1);
        var second = PrepareCommitted(2);
        Assert.NotEmpty(first.Candidates);
        Assert.NotEmpty(second.Candidates);
        Assert.Equal(2, diagnostics.GetSnapshot().LinePhaseAttempts);
        Assert.Equal(1, diagnostics.GetSnapshot().LinePhaseReplays);
        first.ReleaseLineRepeatPhasePermit();
        second.ReleaseLineRepeatPhasePermit();

        runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
        var changed = PrepareCommitted(3);
        Assert.NotEmpty(changed.Candidates);
        Assert.Equal(3, diagnostics.GetSnapshot().LinePhaseAttempts);
        Assert.Equal(1, diagnostics.GetSnapshot().LinePhaseReplays);
        changed.ReleaseLineRepeatPhasePermit();
    }

    [Fact]
    public async Task P94c_A3_PointAndLineDiagnosticsRemainGeometryExclusive()
    {
        static async Task<LabelFrameDiagnosticsSnapshot> RunAsync(
            string placement,
            MvtGeometry geometry)
        {
            var diagnostics = new LabelFrameDiagnostics();
            await using var runtime = CreateRuntimeWithHooks(
                StyleJson(
                    "A",
                    "",
                    extraLayout: $"\"symbol-placement\":\"{placement}\""),
                new SymbolPreparationRuntimeTestHooks
                {
                    FrameDiagnostics = diagnostics,
                    EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                    TryGetGlyph = (_, codePoint) => new GlyphRecord(
                        (uint)codePoint,
                        ReadOnlyMemory<byte>.Empty,
                        8,
                        12,
                        8,
                        12,
                        0,
                        10,
                        8),
                });
            using var prepared = Prepare(runtime, "A", geometry: geometry);
            _ = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, new WorldXY(0, 0)));
            return diagnostics.GetSnapshot();
        }

        var point = await RunAsync(
            "point",
            new MvtPointGeometry([new TileLocalPoint(2048, 2048)]));
        Assert.Equal(1, point.PointCandidates);
        Assert.Equal(0, point.LineCandidates);

        var line = await RunAsync(
            "line-center",
            new MvtLineGeometry([
                (IReadOnlyList<TileLocalPoint>)[
                    new TileLocalPoint(0, 2048),
                    new TileLocalPoint(4096, 2048),
                ],
            ]));
        Assert.Equal(0, line.PointCandidates);
        Assert.Equal(1, line.LineCandidates);

        var polygon = await RunAsync(
            "line-center",
            new MvtPolygonGeometry([
                new MvtPolygon(
                    [
                        new TileLocalPoint(512, 512),
                        new TileLocalPoint(3584, 512),
                        new TileLocalPoint(3584, 3584),
                        new TileLocalPoint(512, 3584),
                    ],
                    []),
            ]));
        Assert.Equal(0, polygon.PointCandidates);
        Assert.True(polygon.LineCandidates > 0);
    }

    [Fact]
    public async Task P94c_A7_ViewportChangeRebuildsCandidatesWithNewScreenAnchor()
    {
        var diagnostics = new LabelFrameDiagnostics();
        await using var runtime = CreateRuntimeWithHooks(
            StyleJson("A", ""),
            new SymbolPreparationRuntimeTestHooks
            {
                FrameDiagnostics = diagnostics,
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, codePoint) => new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8),
            });
        using var prepared = Prepare(runtime, "A", anchor: new TileLocalPoint(1024, 2048));
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
        };
        var planner = new PointLabelCandidatePlanner(runtime);
        var first = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
        var firstWinner = Assert.Single(LabelCandidateResolver.Resolve(
            first.AllCandidates,
            new LabelCollisionIndex(),
            diagnostics: diagnostics));
        var second = planner.PrepareFrame(visible, Viewport(1, new WorldXY(0, 0)));
        var secondWinner = Assert.Single(LabelCandidateResolver.Resolve(
            second.AllCandidates,
            new LabelCollisionIndex(),
            diagnostics: diagnostics));

        Assert.NotEqual(firstWinner.ScreenPosition, secondWinner.ScreenPosition);
        var snapshot = diagnostics.GetSnapshot();
        Assert.Equal(2, snapshot.CandidatePasses);
        Assert.Equal(2, snapshot.PointCandidates);
        Assert.Equal(0, snapshot.LineCandidates);
        Assert.Equal(2, snapshot.CollisionPasses);
        Assert.Equal(2, snapshot.CollisionEvaluations);
        Assert.Equal(2, snapshot.CollisionWinners);
    }

    [Fact]
    public async Task P94c_A2_ReadinessReusesPreparedLabelsAndOnlyChangesFrameCandidates()
    {
        var glyphReady = false;
        var preparation = new SymbolPreparationDiagnostics();
        var diagnostics = new LabelFrameDiagnostics();
        await using var runtime = CreateRuntimeWithHooks(
            StyleJson("A", ""),
            new SymbolPreparationRuntimeTestHooks
            {
                PreparationDiagnostics = preparation,
                FrameDiagnostics = diagnostics,
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.AlreadyTracked,
                TryGetGlyph = (_, codePoint) => glyphReady && codePoint == 65
                    ? new GlyphRecord(
                        65,
                        ReadOnlyMemory<byte>.Empty,
                        8,
                        12,
                        8,
                        12,
                        0,
                        10,
                        8)
                    : null,
            });
        using var prepared = Prepare(runtime, "A");
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
        };
        var viewport = Viewport(0, new WorldXY(0, 0));
        var planner = new PointLabelCandidatePlanner(runtime);
        var pending = planner.PrepareFrame(visible, viewport);
        _ = LabelCandidateResolver.Resolve(
            pending.AllCandidates,
            new LabelCollisionIndex(),
            diagnostics: diagnostics);
        Assert.Empty(pending.Candidates);
        var before = preparation.GetSnapshot();
        var identity = Assert.Single(prepared.Labels).Identity;

        glyphReady = true;
        var ready = planner.PrepareFrame(visible, viewport);
        var winners = LabelCandidateResolver.Resolve(
            ready.AllCandidates,
            new LabelCollisionIndex(),
            diagnostics: diagnostics);

        Assert.Single(ready.Candidates);
        Assert.Single(winners);
        Assert.Equal(identity, Assert.Single(ready.Candidates).Layout.LabelIdentity);
        var after = preparation.GetSnapshot();
        Assert.Equal(before.BuildStarts, after.BuildStarts);
        Assert.Equal(before.PointPrepares, after.PointPrepares);
        Assert.Equal(before.LinePrepares, after.LinePrepares);
        Assert.Equal(before.Publishes, after.Publishes);

        var snapshot = diagnostics.GetSnapshot();
        Assert.Equal(2, snapshot.CandidatePasses);
        Assert.Equal(1, snapshot.PointCandidates);
        Assert.Equal(0, snapshot.LineCandidates);
        Assert.Equal(2, snapshot.CollisionPasses);
        Assert.Equal(1, snapshot.CollisionEvaluations);
        Assert.Equal(1, snapshot.CollisionWinners);
    }

    [Fact]
    public async Task PrepareFrame_CollectsVisibleGlyphDemandOnlyAndIsOrderIndependent()
    {
        var hiddenText = string.Concat(Enumerable.Range(0, 80)
            .Select(index => char.ConvertFromUtf32(0x100 + (index * 256))));
        var calls = new List<string>();
        var tracked = new HashSet<string>(StringComparer.Ordinal);
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                var range = GlyphAssetManager.GenerateRange(codePoint);
                lock (calls) calls.Add(range);
                return tracked.Add(range)
                    ? GlyphEnsureResult.Accepted
                    : GlyphEnsureResult.AlreadyTracked;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            MultiLayerStyle(hiddenText, "A", hiddenFirst: true),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 128));
        using var prepared = Prepare(runtime, "ignored");

        Assert.Empty(calls);
        var hiddenRetryIndex = Enumerable.Range(0, prepared.RequestCount)
            .Single(index => prepared.GetRequest(index).Range == "256-511");
        Assert.True(prepared.TrySetRetryRequired(hiddenRetryIndex));
        var planner = new PointLabelCandidatePlanner(runtime);
        var z14 = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(14, new WorldXY(0, 0)));
        Assert.Single(z14.Candidates);
        Assert.Equal(new[] { "0-255" }, calls.Distinct(StringComparer.Ordinal));
        Assert.True(prepared.IsRetryRequired(hiddenRetryIndex));

        calls.Clear();
        var z142 = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(14.2, new WorldXY(0, 0)));
        Assert.Equal(2, z142.Candidates.Count);
        Assert.Contains("256-511", calls, StringComparer.Ordinal);
        Assert.False(prepared.IsRetryRequired(hiddenRetryIndex));

        calls.Clear();
        var backTo14 = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(14, new WorldXY(0, 0)));
        Assert.Single(backTo14.Candidates);
        Assert.DoesNotContain(calls, range => range != "0-255");
    }

    [Fact]
    public async Task A1_TextWorkingSetAdmitsOnlyWholeBundlesAndChargesSharedRangesOnce()
    {
        var threeRanges = string.Concat(
            char.ConvertFromUtf32(65),
            char.ConvertFromUtf32(256),
            char.ConvertFromUtf32(512));

        static GlyphRecord Glyph(int codePoint) => new(
            (uint)codePoint,
            ReadOnlyMemory<byte>.Empty,
            8,
            12,
            8,
            12,
            0,
            10,
            8);

        static async Task<(string[] Ensures, int Candidates)> RunAsync(
            string text,
            int capacity)
        {
            var ensures = new List<string>();
            var hooks = new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_, codePoint) =>
                {
                    ensures.Add(GlyphAssetManager.GenerateRange(codePoint));
                    return GlyphEnsureResult.Accepted;
                },
                TryGetGlyph = (_, codePoint) => Glyph(codePoint),
            };
            await using var runtime = CreateRuntimeWithHooks(
                StyleJson(text, ""),
                hooks,
                GlyphAssetManagerOptions.Create(maxReadyEntries: capacity));
            using var prepared = Prepare(runtime, text);
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, new WorldXY(0, 0)));
            return (ensures.ToArray(), result.Candidates.Count);
        }

        var excluded = await RunAsync(threeRanges, capacity: 2);
        Assert.Empty(excluded.Ensures);
        Assert.Equal(0, excluded.Candidates);

        var admitted = await RunAsync(threeRanges, capacity: 3);
        Assert.Equal(3, admitted.Ensures.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(3, admitted.Ensures.Length);
        Assert.Equal(1, admitted.Candidates);

        var duplicate = await RunAsync("AA", capacity: 1);
        Assert.Equal(new[] { "0-255" }, duplicate.Ensures.Distinct(StringComparer.Ordinal));
        Assert.Equal(1, duplicate.Candidates);
    }

    [Fact]
    public async Task A2_OversizeBundleIsExcludedWithoutEnsureAndDiagnosticIsBounded()
    {
        var text = string.Concat(Enumerable.Range(0, 65)
            .Select(index => char.ConvertFromUtf32(65 + (index * 256))));
        var ensures = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                lock (ensures) ensures.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntimeWithHooks(
                StyleJson(text, ""),
                hooks,
                GlyphAssetManagerOptions.Create(maxReadyEntries: 64),
                sink);
            using var prepared = Prepare(runtime, text);
            var viewport = Viewport(14, new WorldXY(0, 0));
            var frame = HostingFrameId.Create(2, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            var planner = new PointLabelCandidatePlanner(runtime);
            var item = new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0));

            var first = planner.PrepareFrame([item], viewport, frame);
            var second = planner.PrepareFrame([item], viewport, frame);

            Assert.Empty(first.Candidates);
            Assert.Empty(second.Candidates);
            Assert.Empty(ensures);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            var capacityEvents = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event =>
                    @event.Reason == LabelDiagnosticReason.TextWorkingSetCapacityExcluded)
                .ToArray();
            Assert.Single(capacityEvents);
            Assert.Equal(LabelDiagnosticStage.D5bFrameAsset, capacityEvents[0].Stage);
            Assert.Equal(LabelRole.Text, capacityEvents[0].Label?.Role);
            Assert.DoesNotContain(
                collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events),
                static @event => @event.Reason == LabelDiagnosticReason.MissingGlyph);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A7_CapacityExclusionFollowsPreparedLabelLifecycleWithoutFifoReadd()
    {
        var ensures = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensures);
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntimeWithHooks(
                StyleJson("{name}", ""),
                hooks,
                GlyphAssetManagerOptions.Create(maxReadyEntries: 1),
                sink);
            using var prepared = PrepareMany(runtime, 258, new TileContentRevision(1));
            var planner = new PointLabelCandidatePlanner(runtime);
            var viewport = Viewport(0, new WorldXY(0, 0));

            RunHostedFrame(planner, prepared, collector, viewport, 20);
            var first = CapacityEvents(collector);
            Assert.Equal(257, first.Length);
            Assert.Equal(257, first.Select(static @event => @event.Label?.Prepared).Distinct().Count());
            Assert.Equal(1, ensures);

            RunHostedFrame(planner, prepared, collector, viewport, 21);
            var second = CapacityEvents(collector);
            Assert.Equal(first.Length, second.Length);
            Assert.All(second.GroupBy(static @event => @event.Label?.Prepared), group => Assert.Single(group));

            prepared.Dispose();
            using var replacement = PrepareMany(runtime, 258, new TileContentRevision(2));
            RunHostedFrame(planner, replacement, collector, viewport, 22);
            var third = CapacityEvents(collector);
            Assert.Equal(514, third.Length);
            Assert.Equal(2, third
                .Select(static @event => @event.Label!.Value.Prepared.ContentRevision)
                .Distinct()
                .Count());
            Assert.All(third.GroupBy(static @event => @event.Label!.Value.Prepared), group => Assert.Single(group));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }

        static LabelPathDiagnosticEvent[] CapacityEvents(LabelPathDiagnosticCollector collector) =>
            collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Reason == LabelDiagnosticReason.TextWorkingSetCapacityExcluded)
                .ToArray();
    }

    [Fact]
    public async Task A2_ConfiguredCapacityAndCollisionPriorityAreStableAcrossInputOrder()
    {
        var ensures = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                lock (ensures) ensures.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            StyleJson("{name}", "", extraLayout: "\"symbol-z-order\":\"source\""),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var first = Prepare(
            runtime,
            "{name}",
            new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") },
            tile: new TileId(1, 0, 0));
        using var second = Prepare(
            runtime,
            "{name}",
            new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("Ā") },
            tile: new TileId(1, 1, 0));
        Assert.True(second.TrySetRetryRequired(0));
        var firstItem = new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0));
        var secondItem = new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0));
        var planner = new PointLabelCandidatePlanner(runtime);

        var reverse = planner.PrepareFrame(
            [secondItem, firstItem],
            Viewport(0, new WorldXY(0, 0)));
        var forward = planner.PrepareFrame(
            [firstItem, secondItem],
            Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(new[] { "0-255" }, ensures.Distinct(StringComparer.Ordinal));
        Assert.Single(reverse.Candidates);
        Assert.Single(forward.Candidates);
        Assert.Equal("A", reverse.Candidates[0].Layout.Text);
        Assert.Equal("A", forward.Candidates[0].Layout.Text);
        Assert.True(second.IsRetryRequired(0));
    }

    [Fact]
    public async Task A2_MultiBundleSelectionConvergesWithoutRefetchingTheExcludedBundle()
    {
        var calls = new List<string>();
        var tracked = new HashSet<string>(StringComparer.Ordinal);
        var ensureInvocations = 0;
        static GlyphRecord Glyph(int codePoint) => new(
            (uint)codePoint,
            ReadOnlyMemory<byte>.Empty,
            8,
            12,
            8,
            12,
            0,
            10,
            8);

        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                ensureInvocations++;
                var range = GlyphAssetManager.GenerateRange(codePoint);
                if (!tracked.Add(range)) return GlyphEnsureResult.AlreadyTracked;
                calls.Add(range);
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => tracked.Contains(GlyphAssetManager.GenerateRange(codePoint))
                ? Glyph(codePoint)
                : null,
        };
        await using var runtime = CreateRuntimeWithHooks(
            LayeredStyle(("lower", "A"), ("higher", "Ā")),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var prepared = Prepare(runtime, "ignored");
        var item = new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0));
        var planner = new PointLabelCandidatePlanner(runtime);

        var first = planner.PrepareFrame([item], Viewport(0, new WorldXY(0, 0)));
        var firstCalls = calls.ToArray();
        var firstInvocations = ensureInvocations;
        var second = planner.PrepareFrame([item], Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(new[] { "256-511" }, firstCalls);
        Assert.Equal(firstCalls, calls);
        Assert.Equal(1, firstInvocations);
        Assert.Equal(2, ensureInvocations);
        Assert.Equal(new[] { "higher:Ā" }, first.Candidates.Select(candidate =>
            candidate.Layout.LabelIdentity.StyleLayerId + ":" + candidate.Layout.Text));
        Assert.Equal(
            first.Candidates.Select(candidate => candidate.Candidate.GroupId),
            second.Candidates.Select(candidate => candidate.Candidate.GroupId));
    }

    [Theory]
    [InlineData(false, false, true, true, "ViewportY")]
    [InlineData(true, false, true, true, "ViewportY")]
    [InlineData(false, true, true, true, "ViewportY")]
    [InlineData(false, false, false, true, "ViewportY")]
    public async Task A4_AutoWorkingSetStaysInDataOrderWhileFlagsSelectDrawingOrder(
        bool textAllowOverlap,
        bool iconAllowOverlap,
        bool textIgnorePlacement,
        bool iconIgnorePlacement,
        string expectedOrderMode)
    {
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        var style = StyleJson(
            "{name}",
            "",
            extraLayout: string.Join(',',
                $"\"symbol-z-order\":\"auto\"",
                $"\"text-allow-overlap\":{textAllowOverlap.ToString().ToLowerInvariant()}",
                $"\"icon-allow-overlap\":{iconAllowOverlap.ToString().ToLowerInvariant()}",
                $"\"text-ignore-placement\":{textIgnorePlacement.ToString().ToLowerInvariant()}",
                $"\"icon-ignore-placement\":{iconIgnorePlacement.ToString().ToLowerInvariant()}"));
        await using var runtime = CreateRuntimeWithHooks(
            style,
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var source = Prepare(
            runtime,
            "ignored",
            properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") },
            tile: new TileId(1, 0, 0),
            anchor: new TileLocalPoint(2048, 2048));
        using var viewport = Prepare(
            runtime,
            "ignored",
            properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("Ā") },
            tile: new TileId(1, 1, 0),
            anchor: new TileLocalPoint(2048, 3072));

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [
                new VisiblePreparedSymbolTile(source, new TilePlacement(source.Tile, 0)),
                new VisiblePreparedSymbolTile(viewport, new TilePlacement(viewport.Tile, 0)),
            ],
            Viewport(0, new WorldXY(0, 0)));
        var winner = Assert.Single(result.Candidates);
        Assert.Equal(Enum.Parse<PointLabelOrderMode>(expectedOrderMode), winner.Layout.OrderMode);
        Assert.Equal("A", winner.Layout.Text);
        Assert.Null(winner.Candidate.SortKey);
    }

    [Fact]
    public async Task A4_StablePriorityCapturesAllCanonicalIdentityTieFields()
    {
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            StyleJson("A", "", extraLayout: "\"symbol-z-order\":\"source\"").Replace(
                "\"src\"",
                "\"source-ordinal\"",
                StringComparison.Ordinal),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var prepared = Prepare(
            runtime,
            "A",
            tile: new TileId(2, 1, 2),
            anchor: new TileLocalPoint(2048, 2048),
            sourceId: "source-ordinal");
        var placement = new TilePlacement(prepared.Tile, -1);
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, placement)],
            Viewport(0, new WorldXY(0, 0))).Candidates);
        var stable = candidate.Candidate.StableGroupOrderKey;
        Assert.Equal(new StableSourceLayerIdentity("source-ordinal", "label"), stable.SourceLayerIdentity);
        Assert.Equal(new TileId(2, 1, 2), stable.TilePlacement.Tile);
        Assert.Equal(-1, stable.TilePlacement.Wrap);
        Assert.Equal(0, stable.FeatureStableOrdinal);
        Assert.Equal(0, stable.LabelInstanceOrdinal);
        Assert.Equal(prepared.Tile, candidate.Layout.LabelIdentity.Tile);
        Assert.Equal("label", candidate.Layout.LabelIdentity.StyleLayerId);
        Assert.Equal(0, candidate.Layout.LabelIdentity.DocumentLayerIndex);
        Assert.Equal(PointLabelOrderMode.Source, candidate.Layout.OrderMode);
        Assert.Null(candidate.Candidate.SortKey);
    }

    [Fact]
    public void A4_CandidatePriorityUsesLayerThenFiniteSortAndNumericAscendingOrder()
    {
        static FrameLabelCandidate Candidate(
            string groupId,
            int layer,
            double? sortKey,
            string styleLayerId,
            long featureOrdinal)
        {
            var stable = new StableGroupOrderKey(
                "source",
                styleLayerId,
                new TilePlacement(new TileId(3, 2, 3), 0),
                featureOrdinal,
                0);
            return new FrameLabelCandidate(
                groupId,
                0,
                LabelRole.Text,
                new WorldXY(featureOrdinal, 0),
                new ScreenPoint(featureOrdinal, 0),
                new CollisionBounds(featureOrdinal, 0, featureOrdinal + 1, 1),
                sortKey,
                layer,
                stable,
                Optional: false,
                AllowOverlap: true,
                IgnorePlacement: true);
        }

        var candidates = new[]
        {
            Candidate("null-sort", layer: 0, sortKey: null, styleLayerId: "null", featureOrdinal: 3),
            Candidate("numeric-high", layer: 0, sortKey: 2, styleLayerId: "numeric-high", featureOrdinal: 2),
            Candidate("numeric-low", layer: 0, sortKey: 1, styleLayerId: "numeric-low", featureOrdinal: 1),
            Candidate("higher-layer", layer: 1, sortKey: 99, styleLayerId: "higher", featureOrdinal: 0),
        };

        var resolved = LabelCandidateResolver.Resolve(candidates, new LabelCollisionIndex());
        Assert.Equal(
            new[] { "higher-layer", "numeric-low", "numeric-high", "null-sort" },
            resolved.Select(static placement => placement.Candidate.GroupId));
        Assert.Equal(
            new double?[] { 99, 1, 2, null },
            resolved.Select(static placement => placement.Candidate.SortKey));
    }

    [Fact]
    public async Task A4_WorkingSetUsesFiniteSortKeyBeforeNullWithinOneLayerAndIgnoresInputPermutation()
    {
        var ensured = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                ensured.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            WorkingSetComparatorStyle(),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var seed = Prepare(runtime, "A");
        var layers = runtime.Style.Layers
            .Where(static layer => layer.Type == StyleLayerType.Symbol)
            .ToArray();
        Assert.Equal(3, layers.Length);

        using var low = ManualWorkingSetTile(
            seed.OwnerToken!,
            layers[0],
            new TileId(2, 0, 0),
            "A",
            65,
            "same");
        using var high = ManualWorkingSetTile(
            seed.OwnerToken!,
            layers[1],
            new TileId(2, 1, 0),
            "Ā",
            0x100,
            "same");
        using var nullSort = ManualWorkingSetTile(
            seed.OwnerToken!,
            layers[2],
            new TileId(2, 2, 0),
            "א",
            0x5D0,
            "same");
        var lowItem = new VisiblePreparedSymbolTile(low, new TilePlacement(low.Tile, 0));
        var highItem = new VisiblePreparedSymbolTile(high, new TilePlacement(high.Tile, 0));
        var nullItem = new VisiblePreparedSymbolTile(nullSort, new TilePlacement(nullSort.Tile, 0));
        var planner = new PointLabelCandidatePlanner(runtime);

        var first = planner.PrepareFrame(
            [nullItem, highItem, lowItem],
            Viewport(0, new WorldXY(0, 0)));
        var firstSelected = first.Candidates
            .Select(static candidate => candidate.Layout.Text)
            .ToArray();
        var firstEnsured = ensured.ToArray();

        ensured.Clear();
        var second = planner.PrepareFrame(
            [highItem, lowItem, nullItem],
            Viewport(0, new WorldXY(0, 0)));
        var secondSelected = second.Candidates
            .Select(static candidate => candidate.Layout.Text)
            .ToArray();

        Assert.Equal(new[] { "A" }, firstSelected);
        Assert.Equal(firstSelected, secondSelected);
        Assert.Equal(new[] { "0-255" }, firstEnsured);
        Assert.Equal(firstEnsured, ensured);
        Assert.Equal("same", Assert.Single(first.Candidates).Layout.LabelIdentity.StyleLayerId);
        Assert.Equal(0, Assert.Single(first.Candidates).Layout.LabelIdentity.DocumentLayerIndex);
    }

    [Theory]
    [InlineData("SourceId")]
    [InlineData("StyleLayerId")]
    [InlineData("FeatureStableOrdinal")]
    [InlineData("LabelInstanceOrdinal")]
    [InlineData("GroupId")]
    public async Task A4_WorkingSetSelectionUsesEveryStableTieBreakField(
        string tieBreakField)
    {
        var ensured = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                lock (ensured) ensured.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            StyleJson("A", ""),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var seed = Prepare(runtime, "A");
        var layer = Assert.Single(runtime.Style.Layers, static candidate => candidate.Type == StyleLayerType.Symbol);
        var (low, high) = tieBreakField switch
        {
            "SourceId" =>
                (ManualWorkingSetTile(seed.OwnerToken!, layer, new TileId(3, 2, 1), "A", 65, "same", sourceId: "a"),
                 ManualWorkingSetTile(seed.OwnerToken!, layer, new TileId(3, 2, 1), "Ā", 0x100, "same", sourceId: "b")),
            "StyleLayerId" =>
                (ManualWorkingSetTile(seed.OwnerToken!, layer, new TileId(3, 2, 1), "A", 65, "a"),
                 ManualWorkingSetTile(seed.OwnerToken!, layer, new TileId(3, 2, 1), "Ā", 0x100, "b")),
            "FeatureStableOrdinal" =>
                (ManualWorkingSetTile(seed.OwnerToken!, layer, new TileId(3, 2, 1), "A", 65, "same", featureStableOrdinal: 0),
                 ManualWorkingSetTile(seed.OwnerToken!, layer, new TileId(3, 2, 1), "Ā", 0x100, "same", featureStableOrdinal: 1)),
            "LabelInstanceOrdinal" =>
                (ManualWorkingSetTile(seed.OwnerToken!, layer, new TileId(3, 2, 1), "A", 65, "same", labelInstanceOrdinal: 0),
                 ManualWorkingSetTile(seed.OwnerToken!, layer, new TileId(3, 2, 1), "Ā", 0x100, "same", labelInstanceOrdinal: 1)),
            "GroupId" =>
                (ManualWorkingSetTile(
                    seed.OwnerToken!, layer, new TileId(3, 2, 1), "A", 65, "same",
                    sourceLayer: "a", styleRevision: 1, contentRevision: new TileContentRevision(1)),
                 ManualWorkingSetTile(
                    seed.OwnerToken!, layer, new TileId(3, 2, 1), "Ā", 0x100, "same",
                    sourceLayer: "b", styleRevision: 2, contentRevision: new TileContentRevision(2))),
            _ => throw new ArgumentOutOfRangeException(nameof(tieBreakField), tieBreakField, "Unknown tie-break field."),
        };
        using (low)
        using (high)
        {
            var lowItem = new VisiblePreparedSymbolTile(low, new TilePlacement(low.Tile, 0));
            var highItem = new VisiblePreparedSymbolTile(high, new TilePlacement(high.Tile, 0));
            var planner = new PointLabelCandidatePlanner(runtime);
            var first = planner.PrepareFrame(
                [highItem, lowItem],
                Viewport(0, new WorldXY(0, 0)));
            Assert.Equal("A", Assert.Single(first.Candidates).Layout.Text);
            Assert.Equal(new[] { "0-255" }, ensured.Distinct(StringComparer.Ordinal));

            ensured.Clear();
            var second = planner.PrepareFrame(
                [lowItem, highItem],
                Viewport(0, new WorldXY(0, 0)));
            Assert.Equal("A", Assert.Single(second.Candidates).Layout.Text);
            Assert.Equal(new[] { "0-255" }, ensured.Distinct(StringComparer.Ordinal));
        }
    }

    [Theory]
    [InlineData("z")]
    [InlineData("x")]
    [InlineData("y")]
    public async Task A4_StablePriorityUsesCanonicalTileCoordinatesBeforeInputOrder(string coordinate)
    {
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            StyleJson("{name}", "", extraLayout: "\"symbol-z-order\":\"source\""),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        var firstTile = coordinate switch
        {
            "z" => new TileId(1, 0, 0),
            "x" => new TileId(2, 0, 0),
            _ => new TileId(2, 1, 0),
        };
        var secondTile = coordinate switch
        {
            "z" => new TileId(2, 0, 0),
            "x" => new TileId(2, 1, 0),
            _ => new TileId(2, 1, 1),
        };
        using var first = Prepare(
            runtime,
            "ignored",
            properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") },
            tile: firstTile);
        using var second = Prepare(
            runtime,
            "ignored",
            properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("Ā") },
            tile: secondTile);
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [
                new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
                new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
            ],
            Viewport(0, new WorldXY(0, 0)));
        Assert.Equal("A", Assert.Single(result.Candidates).Layout.Text);
    }

    [Fact]
    public async Task A4_StablePriorityUsesWrapAndExposesFeatureAndLabelOrdinals()
    {
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            StyleJson("{name}", ""),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var wrappedFirst = Prepare(
            runtime,
            "ignored",
            properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") },
            tile: new TileId(1, 0, 0),
            contentRevision: new TileContentRevision(1));
        using var wrappedSecond = Prepare(
            runtime,
            "ignored",
            properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("Ā") },
            tile: new TileId(1, 0, 0),
            contentRevision: new TileContentRevision(2));
        var wrapped = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [
                new VisiblePreparedSymbolTile(wrappedSecond, new TilePlacement(wrappedSecond.Tile, 0)),
                new VisiblePreparedSymbolTile(wrappedFirst, new TilePlacement(wrappedFirst.Tile, -1)),
            ],
            Viewport(0, new WorldXY(0, 0)));
        Assert.Equal("A", Assert.Single(wrapped.Candidates).Layout.Text);
        Assert.Equal(-1, wrapped.Candidates[0].Candidate.StableGroupOrderKey.TilePlacement.Wrap);

        await runtime.DisposeAsync();
        await using var ordinalRuntime = CreateRuntime("A");
        using var ordinalPrepared = PreparePoints(
            ordinalRuntime,
            new TileLocalPoint(1024, 1024),
            new TileLocalPoint(2048, 2048));
        var ordinalCandidates = new PointLabelCandidatePlanner(ordinalRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(ordinalPrepared, new TilePlacement(ordinalPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates;
        Assert.Equal(new long[] { 0, 1 }, ordinalCandidates
            .Select(static candidate => candidate.Candidate.StableGroupOrderKey.FeatureStableOrdinal)
            .ToArray());
        Assert.Equal(new[] { 0, 0 }, ordinalCandidates
            .Select(static candidate => candidate.Candidate.StableGroupOrderKey.LabelInstanceOrdinal)
            .ToArray());
        Assert.All(ordinalCandidates, candidate =>
            Assert.Equal(candidate.Candidate.GroupId, candidate.Layout.GroupId));
    }

    [Fact]
    public async Task A3_PointTransitVerticalSliceKeepsSourceFlagsAndRecoversForFilterOrSharedGlyphs()
    {
        static SymbolPreparationRuntimeTestHooks Hooks(List<string> ensured) => new()
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                ensured.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };

        var ensured = new List<string>();
        var overCapacityStyle = LayeredStyle(("base", "A"), ("transit", "Ā"))
            .Replace(
                "\"icon-image\":\"\"",
                "\"icon-image\":\"\",\"symbol-z-order\":\"source\",\"text-allow-overlap\":true",
                StringComparison.Ordinal);
        await using var overCapacityRuntime = CreateRuntimeWithHooks(
            overCapacityStyle,
            Hooks(ensured),
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var overCapacityPrepared = Prepare(overCapacityRuntime, "ignored");
        var overCapacity = new PointLabelCandidatePlanner(overCapacityRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(overCapacityPrepared, new TilePlacement(overCapacityPrepared.Tile, 0))],
            Viewport(14, new WorldXY(0, 0)));
        var transit = Assert.Single(overCapacity.Candidates);
        Assert.Equal("transit", transit.Layout.LabelIdentity.StyleLayerId);
        Assert.Equal("src", transit.Layout.LabelIdentity.SourceId);
        Assert.Equal(PointLabelOrderMode.Source, transit.Layout.OrderMode);
        Assert.Equal(new[] { "256-511" }, ensured.Distinct(StringComparer.Ordinal));

        ensured.Clear();
        var filterStyle = overCapacityStyle.Replace(
            "\"id\":\"transit\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"id\":\"transit\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"filter\":[\"==\",\"kind\",\"not-transit\"],",
            StringComparison.Ordinal);
        await using var filterRuntime = CreateRuntimeWithHooks(
            filterStyle,
            Hooks(ensured),
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var filterPrepared = Prepare(filterRuntime, "ignored");
        var filtered = new PointLabelCandidatePlanner(filterRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(filterPrepared, new TilePlacement(filterPrepared.Tile, 0))],
            Viewport(14, new WorldXY(0, 0)));
        var baseCandidate = Assert.Single(filtered.Candidates);
        Assert.Equal("base", baseCandidate.Layout.LabelIdentity.StyleLayerId);
        Assert.Equal("A", baseCandidate.Layout.Text);
        Assert.Equal(new[] { "0-255" }, ensured.Distinct(StringComparer.Ordinal));

        var reducedEnsures = new List<string>();
        await using var reducedRuntime = CreateRuntimeWithHooks(
            LayeredStyle(("base", "A"), ("transit", "A")).Replace(
                "\"icon-image\":\"\"",
                "\"icon-image\":\"\",\"symbol-z-order\":\"source\",\"text-allow-overlap\":true",
                StringComparison.Ordinal),
            Hooks(reducedEnsures),
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var reducedPrepared = Prepare(reducedRuntime, "ignored");
        var reduced = new PointLabelCandidatePlanner(reducedRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(reducedPrepared, new TilePlacement(reducedPrepared.Tile, 0))],
            Viewport(14, new WorldXY(0, 0)));
        Assert.Equal(2, reduced.Candidates.Count);
        Assert.Equal(new[] { "0-255" }, reducedEnsures.Distinct(StringComparer.Ordinal));
        Assert.All(reduced.Candidates, candidate =>
        {
            Assert.Equal("src", candidate.Layout.LabelIdentity.SourceId);
            Assert.Equal(PointLabelOrderMode.Source, candidate.Layout.OrderMode);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_ProductionManagerPlannerRetainsCompletedPresentationAndConvergesAcrossViews()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var resolver = new GatedGlyphResolver();
        try
        {
            var context = StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(TransitionStyle()),
                new StyleBaseLocation("base"));
            await using var runtime = new SymbolPreparationRuntime(
                context,
                resolver,
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink,
                options: GlyphAssetManagerOptions.Create(
                     maxPendingFlights: 2,
                     maxReadyEntries: 6,
                     maxFailureStates: 4,
                    maxSuppressedKeys: 8));
            using var prepared = PrepareTransitionTile(runtime);
            var planner = new PointLabelCandidatePlanner(runtime);
            var lowView = Viewport(0, new WorldXY(0, 0));
            var highView = Viewport(10, new WorldXY(0, 0));

            var initial = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                lowView);
            Assert.Empty(initial.Candidates);
            await WaitUntilAsync(() => resolver.RequestedRanges.Count == 2);
            Assert.Equal(
                new[] { "0-255", "256-511" },
                resolver.RequestedRanges.Take(2)
                    .OrderBy(static range => range, StringComparer.Ordinal)
                    .ToArray());

            resolver.Complete("256-511");
            await WaitUntilAsync(() => runtime.TryGetGlyph(prepared, ["A"], 0x100, out _));
            var frameA = RunHostedFrame(planner, prepared, collector, lowView, 1);
            var baselineGroups = frameA.Candidates
                .Select(static candidate => candidate.Candidate.GroupId)
                .ToArray();
            Assert.Equal(new[] { 1 }, new[] { baselineGroups.Length });
            Assert.Contains("Ā", frameA.Candidates.Select(static candidate => candidate.Layout.Text));
            var baselineBundle = Assert.Single(collector.GetExport().PresentationFrameBundles);
            Assert.Contains(
                baselineBundle.PresentationSnapshot.Events,
                @event => @event.Reason == LabelDiagnosticReason.CandidateBuilt
                    && @event.Label is { Role: LabelRole.Text });

            // The view changes while the remaining old flight and its queued
            // demand are still unresolved.  The new layer has no ready glyph,
            // but the collector must retain the completed view-A presentation.
            var transition = RunHostedFrame(planner, prepared, collector, highView, 2);
            Assert.Empty(transition.Candidates);
            var transitionExport = collector.GetExport();
            Assert.Contains(
                transitionExport.PresentationFrameBundles,
                bundle => bundle.HostingFrame.Generation == 1
                    && bundle.PresentationSnapshot.Events.Any(
                        @event => @event.Reason == LabelDiagnosticReason.CandidateBuilt));

            resolver.Complete("0-255");
            await WaitUntilAsync(() => resolver.RequestedRanges.Contains("768-1023", StringComparer.Ordinal));
            var lowAfterFirstArrival = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], lowView);
            Assert.All(baselineGroups, group => Assert.Contains(group,
                lowAfterFirstArrival.Candidates.Select(candidate => candidate.Candidate.GroupId)));
            resolver.Complete("512-767");
            await WaitUntilAsync(() => resolver.RequestedRanges.Contains("1024-1279", StringComparer.Ordinal));
            var lowAfterSecondArrival = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], lowView);
            Assert.All(lowAfterFirstArrival.Candidates, candidate => Assert.Contains(candidate.Candidate.GroupId,
                lowAfterSecondArrival.Candidates.Select(value => value.Candidate.GroupId)));
            resolver.Complete("1024-1279");
            await WaitUntilAsync(() => resolver.RequestedRanges.Contains("1280-1535", StringComparer.Ordinal));
            resolver.Complete("768-1023");
            resolver.Complete("1280-1535");
            await WaitUntilAsync(() =>
                runtime.TryGetGlyph(prepared, ["A"], 0x300, out _)
                && runtime.TryGetGlyph(prepared, ["A"], 0x400, out _)
                && runtime.TryGetGlyph(prepared, ["A"], 0x500, out _));

            var lowSettled = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                lowView);
            var lowStableGroups = lowSettled.Candidates
                .Select(static candidate => candidate.Candidate.GroupId)
                .OrderBy(static value => value, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(3, lowStableGroups.Length);

            var final = RunHostedFrame(planner, prepared, collector, highView, 3);
            var finalGroups = final.Candidates
                .Select(static candidate => candidate.Candidate.GroupId)
                .OrderBy(static value => value, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(
                new[]
                {
                    char.ConvertFromUtf32(0x300),
                    char.ConvertFromUtf32(0x400),
                    char.ConvertFromUtf32(0x500),
                },
                final.Candidates.Select(static candidate => candidate.Layout.Text)
                    .OrderBy(static value => value, StringComparer.Ordinal));
            Assert.Equal(6, resolver.RequestedRanges.Count);

            var settled = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                highView);
            Assert.Equal(finalGroups, settled.Candidates
                .Select(static candidate => candidate.Candidate.GroupId)
                .OrderBy(static value => value, StringComparer.Ordinal));
            Assert.Equal(6, resolver.RequestedRanges.Count);

            // Fixed viewport, prepared tiles and ready assets: compare both
            // candidate identity and position, not merely the final count.
            var expectedStatic = settled.Candidates.Select(candidate =>
                (candidate.Candidate.GroupId, candidate.Candidate.ScreenAnchor, candidate.Layout.Text)).ToArray();
            for (var pass = 0; pass < 3; pass++)
            {
                var staticFrame = planner.PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], highView);
                Assert.Equal(expectedStatic, staticFrame.Candidates.Select(candidate =>
                    (candidate.Candidate.GroupId, candidate.Candidate.ScreenAnchor, candidate.Layout.Text)));
                Assert.Equal(6, resolver.RequestedRanges.Count);
            }

            // A small drag changes screen coordinates but not the stable
            // identity set, and therefore must not refetch or replace labels.
            var dragged = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(10, new WorldXY(0.25, 0.25)));
            Assert.Equal(finalGroups, dragged.Candidates
                .Select(static candidate => candidate.Candidate.GroupId)
                .OrderBy(static value => value, StringComparer.Ordinal));
            Assert.Equal(6, resolver.RequestedRanges.Count);

            // Switching the visible layer and returning to the original zoom
            // reproduces the original stable group set.
            var returned = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                lowView);
            Assert.Equal(
                lowStableGroups,
                returned.Candidates
                    .Select(static candidate => candidate.Candidate.GroupId)
                    .OrderBy(static value => value, StringComparer.Ordinal));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_ProductionManagerPlannerConvergesWithTwoReadyAndPendingSlots()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var resolver = new GatedGlyphResolver();
        try
        {
            var context = StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(CapacityTwoStyle()),
                new StyleBaseLocation("base"));
            await using var runtime = new SymbolPreparationRuntime(
                context,
                resolver,
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink,
                options: GlyphAssetManagerOptions.Create(
                    maxPendingFlights: 2,
                    maxReadyEntries: 2,
                    maxFailureStates: 4,
                    maxSuppressedKeys: 4));
            using var prepared = Prepare(runtime, "ignored", tile: new TileId(4, 0, 0));
            var item = new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0));
            var planner = new PointLabelCandidatePlanner(runtime);
            var seedView = Viewport(0, new WorldXY(0, 0));
            var viewA = Viewport(1, new WorldXY(0, 0));
            var viewB = Viewport(2, new WorldXY(0, 0));
            var viewC = Viewport(3, new WorldXY(0, 0));

            // Warm a completed presentation with one seed range.  The seed is
            // deliberately different from A/B/C so A can occupy both Pending
            // slots while the last completed presentation remains available.
            var seed = RunHostedFrame(planner, prepared, collector, seedView, 1);
            Assert.Empty(seed.Candidates);
            await WaitUntilAsync(() => resolver.RequestedRanges.Contains("512-767", StringComparer.Ordinal));
            resolver.Complete("512-767");
            await WaitUntilAsync(() => runtime.TryGetGlyph(prepared, ["A"], 0x200, out _));
            var completedSeed = RunHostedFrame(planner, prepared, collector, seedView, 2);
            Assert.Single(completedSeed.Candidates);
            var seedGroup = Assert.Single(completedSeed.Candidates).Candidate.GroupId;

            // View A starts two flights (0-255 and 256-511).  Neither is
            // completed before B/C are requested, so both Pending slots stay
            // occupied and B then C enter the manager FIFO suppression queue.
            var aPending = RunHostedFrame(planner, prepared, collector, viewA, 3);
            Assert.Empty(aPending.Candidates);
            await WaitUntilAsync(() => resolver.RequestedRanges.Contains("0-255", StringComparer.Ordinal)
                && resolver.RequestedRanges.Contains("256-511", StringComparer.Ordinal));

            var bSuppressed = RunHostedFrame(planner, prepared, collector, viewB, 4);
            var cSuppressed = RunHostedFrame(planner, prepared, collector, viewC, 5);
            Assert.Empty(bSuppressed.Candidates);
            Assert.Empty(cSuppressed.Candidates);
            var pendingEvents = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState
                    && @event.Reason == LabelDiagnosticReason.Pending)
                .ToArray();
            Assert.Contains(pendingEvents, @event => @event.AssetRequest?.EndsWith("/768-1023", StringComparison.Ordinal) == true);
            Assert.Contains(pendingEvents, @event => @event.AssetRequest?.EndsWith("/1024-1279", StringComparison.Ordinal) == true);
            Assert.Contains(pendingEvents, @event => @event.AssetRequest?.EndsWith("/1280-1535", StringComparison.Ordinal) == true);
            Assert.Contains(pendingEvents, @event => @event.AssetRequest?.EndsWith("/1536-1791", StringComparison.Ordinal) == true);
            Assert.DoesNotContain(resolver.RequestedRanges, range =>
                range is "768-1023" or "1024-1279" or "1280-1535" or "1536-1791");

            // Release A in reverse order.  Each completion drains one stale
            // FIFO entry, evicting older Ready identities as required by the
            // two-entry bound.  B is released in reverse order as well, then
            // C is released in reverse order after it reaches the queue.
            resolver.Complete("256-511");
            resolver.Complete("0-255");
            await WaitUntilAsync(() => resolver.RequestedRanges.Contains("768-1023", StringComparer.Ordinal));
            await WaitUntilAsync(() => resolver.RequestedRanges.Contains("1024-1279", StringComparer.Ordinal));
            resolver.Complete("1024-1279");
            resolver.Complete("768-1023");
            await WaitUntilAsync(() => resolver.RequestedRanges.Contains("1280-1535", StringComparer.Ordinal));
            await WaitUntilAsync(() => resolver.RequestedRanges.Contains("1536-1791", StringComparer.Ordinal));
            resolver.Complete("1536-1791");
            resolver.Complete("1280-1535");
            await WaitUntilAsync(() => runtime.TryGetGlyph(prepared, ["A"], 0x500, out _)
                && runtime.TryGetGlyph(prepared, ["A"], 0x600, out _));

            var final = RunHostedFrame(planner, prepared, collector, viewC, 6);
            var finalGroups = final.Candidates
                .Select(static candidate => candidate.Candidate.GroupId)
                .ToArray();
            Assert.Single(finalGroups);
            Assert.Equal(
                string.Concat(char.ConvertFromUtf32(0x500), char.ConvertFromUtf32(0x600)),
                Assert.Single(final.Candidates).Layout.Text);
            Assert.Equal(2, Assert.Single(final.Candidates).Layout.Glyphs.Count);
            Assert.False(runtime.TryGetGlyph(prepared, ["A"], 65, out _));
            Assert.False(runtime.TryGetGlyph(prepared, ["A"], 0x100, out _));
            Assert.DoesNotContain(finalGroups, group => group == seedGroup);

            var callsAfterConvergence = resolver.RequestedRanges.Count;
            var repeated = RunHostedFrame(planner, prepared, collector, viewC, 7);
            Assert.Equal(finalGroups, repeated.Candidates
                .Select(static candidate => candidate.Candidate.GroupId)
                .ToArray());
            Assert.Equal(callsAfterConvergence, resolver.RequestedRanges.Count);
            Assert.Contains(
                collector.GetExport().PresentationFrameBundles,
                bundle => bundle.HostingFrame.Generation == 2
                    && bundle.PresentationSnapshot.Events.Any(
                        @event => @event.Reason == LabelDiagnosticReason.CandidateBuilt
                            && @event.Label?.Role == LabelRole.Text));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A1_SharedIdentityAcrossBundlesIsChargedOnce()
    {
        var ensures = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                ensures.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            LayeredStyle(("lower", "A"), ("higher", "A")),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var prepared = Prepare(runtime, "ignored");

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(new[] { "0-255" }, ensures);
        Assert.Equal(2, result.Candidates.Count);
    }

    [Fact]
    public async Task A5_KnownFailureBundleConsumesNoCapacityAndBackfillsLowerPriorityText()
    {
        var ensures = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                lock (ensures) ensures.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyphFailure = (_, codePoint) => codePoint < 256
                ? new GlyphFailureSnapshot(
                    AssetRequestIdentity.Create(["A"], "0-255"),
                    new FailureInfo("known terminal failure"),
                    StyleAssetRetryDisposition.Terminal,
                    1,
                    false)
                : null,
            TryGetGlyph = (_, codePoint) => codePoint < 256
                ? null
                : new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            LayeredStyle(("healthy", "Ā"), ("failed", "A")),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var prepared = Prepare(runtime, "ignored");

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(new[] { "256-511" }, ensures.Distinct(StringComparer.Ordinal));
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("Ā", candidate.Layout.Text);
    }

    [Theory]
    [InlineData("Terminal", false)]
    [InlineData("Transient", false)]
    [InlineData("NotFound", true)]
    public async Task A5_KnownFailureKindsSkipTextProbeAndKeepOptionalIcon(
        string failureKind,
        bool isNotFound)
    {
        var styleJson = StyleJson(
                "{name}",
                "marker",
                extraLayout: "\"text-optional\":true")
            .Replace(
                "{\"version\":8,",
                "{\"version\":8,\"sprite\":\"opaque-sprite\",",
                StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(styleJson),
            new StyleBaseLocation("base"));
        SpriteAtlasIdentity? atlasIdentity = null;
        var slice = new SpriteImageSlice(
            "marker",
            SpritePixelRatio.OneX,
            1,
            1,
            1,
            new byte[] { 255, 255, 255, 255 },
            isSdf: false);
        var ensured = new List<string>();
        var glyphLookups = new List<int>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                lock (ensured) ensured.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyphFailure = (_, codePoint) => codePoint == 65
                ? new GlyphFailureSnapshot(
                    AssetRequestIdentity.Create(["A"], "0-255"),
                    new FailureInfo($"known {failureKind.ToLowerInvariant()}"),
                    failureKind == "Transient"
                        ? StyleAssetRetryDisposition.Transient
                        : StyleAssetRetryDisposition.Terminal,
                    7,
                    isNotFound)
                : null,
            TryGetGlyph = (_, codePoint) =>
            {
                lock (glyphLookups) glyphLookups.Add(codePoint);
                return new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8);
            },
            EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(atlasIdentity!),
            TryGetSprite = (_, name) => name == "marker" ? slice : null,
        };
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = new SymbolPreparationRuntime(
                context,
                new NoopResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink,
                options: GlyphAssetManagerOptions.Create(maxReadyEntries: 2),
                testHooks: hooks);
            atlasIdentity = new SpriteAtlasIdentity(
                new object(),
                context.Base,
                context.Style.Sprite!,
                SpritePixelRatio.OneX);
            using var failed = Prepare(
                runtime,
                "ignored",
                properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("AĀ") },
                tile: new TileId(1, 0, 0));
            using var healthy = Prepare(
                runtime,
                "ignored",
                properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("ā") },
                tile: new TileId(1, 1, 0));
            var viewport = Viewport(0, new WorldXY(0, 0));
            var frame = HostingFrameId.Create(30, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [
                    new VisiblePreparedSymbolTile(failed, new TilePlacement(failed.Tile, 0)),
                    new VisiblePreparedSymbolTile(healthy, new TilePlacement(healthy.Tile, 0)),
                ],
                viewport,
                frame);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            Assert.Equal(new[] { "256-511" }, ensured.Distinct(StringComparer.Ordinal));
            Assert.DoesNotContain(65, glyphLookups);
            Assert.Contains(result.Candidates, candidate => candidate.Layout.Text == "ā");
            Assert.Contains(result.IconCandidates, candidate => candidate.Layout.LabelIdentity.Tile == failed.Tile);
            Assert.True(runtime.TryGetGlyphFailure(failed.GetRequest(0), out var failure));
            Assert.Equal(7UL, failure.FailureEpoch);
            Assert.Equal(isNotFound, failure.IsNotFound);
            Assert.Equal(
                isNotFound ? StyleAssetRetryDisposition.Terminal : failureKind == "Transient"
                    ? StyleAssetRetryDisposition.Transient
                    : StyleAssetRetryDisposition.Terminal,
                failure.RetryDisposition);
            Assert.Equal($"known {failureKind.ToLowerInvariant()}", failure.Failure.Message);
            var events = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .ToArray();
            // TryGetGlyphFailure is an observation-only test seam and does
            // not represent a manager failure transition.  D5a transition
            // ownership is covered by the production-manager tests below.
            Assert.Contains(events, static @event =>
                @event.Stage == LabelDiagnosticStage.D6Candidate
                && @event.Reason == LabelDiagnosticReason.CandidateBuilt
                && @event.Label?.Role == LabelRole.Icon);
            Assert.DoesNotContain(events, static @event =>
                @event.Reason is LabelDiagnosticReason.TextWorkingSetCapacityExcluded or LabelDiagnosticReason.MissingGlyph);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_ProductionManagerFailureOccurrenceRetainsPayloadAndAdvancesAfterInvalidate()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        using var resolver = new ProductionFailureResolver();
        try
        {
            var context = StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(ProductionFailureStyle()),
                new StyleBaseLocation("base"));
            await using var runtime = new SymbolPreparationRuntime(
                context,
                resolver,
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink,
                options: GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
            using var prepared = Prepare(runtime, "ignored");
            var item = new VisiblePreparedSymbolTile(
                prepared,
                new TilePlacement(prepared.Tile, 0));
            var planner = new PointLabelCandidatePlanner(runtime);
            var zoom0 = Viewport(0, new WorldXY(0, 0));

            // At zoom 0 only the failed layer is visible.  The real manager
            // flight is held in the resolver so the first frame cannot observe
            // a completion synchronously.
            var initial = planner.PrepareFrame([item], zoom0);
            Assert.Empty(initial.Candidates);
            await resolver.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Empty(runtime.Collector.GetOccurrenceSnapshot());
            resolver.FirstFailureGate.Set();
            await WaitUntilAsync(() => runtime.TryGetGlyphFailure(
                prepared.GetRequest(0),
                out var failure)
                && failure.FailureEpoch == 1UL);

            // Selection sees the known failure and excludes it from the
            // working-set budget; ObserveGlyphFailures owns the epoch ledger,
            // full occurrence payload, and D5a state.
            var observed = planner.PrepareFrame([item], zoom0);
            Assert.Empty(observed.Candidates);
            var firstOccurrences = GlyphOccurrences(runtime);
            var firstOccurrence = Assert.Single(firstOccurrences);
            Assert.Equal(2, firstOccurrence.OccurrenceCount);
            Assert.Equal("production failure 1", firstOccurrence.Failure!.Message);
            Assert.Equal(StyleAssetRetryDisposition.Terminal, firstOccurrence.RetryDisposition);
            Assert.Equal(1UL, firstOccurrence.FailureEpoch);
            Assert.False(firstOccurrence.IsNotFound);
            Assert.Single(FailureStates(collector));

            // Repeated frames do not consume the same epoch twice.
            _ = planner.PrepareFrame([item], zoom0);
            Assert.Single(GlyphOccurrences(runtime));
            Assert.Equal(2, GlyphOccurrences(runtime)[0].OccurrenceCount);
            Assert.Single(FailureStates(collector));

            // A healthy layer is admitted at a larger zoom even though the
            // manager has only one Ready slot: the sticky failure does not
            // consume Ready capacity, and the result is not misclassified as
            // capacity exclusion or MissingGlyph.
            var zoom10 = Viewport(10, new WorldXY(0, 0));
            _ = planner.PrepareFrame([item], zoom10);
            await resolver.HealthyEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => runtime.TryGetGlyph(prepared, ["A"], 256, out _));
            var healthy = planner.PrepareFrame([item], zoom10);
            Assert.Contains(healthy.Candidates, candidate => candidate.Layout.Text == "Ā");
            Assert.DoesNotContain(
                collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events),
                static @event => @event.Reason is LabelDiagnosticReason.TextWorkingSetCapacityExcluded
                    or LabelDiagnosticReason.MissingGlyph);

            // Invalidate removes the old per-key failure.  The next explicit
            // demand gets a new epoch and a second occurrence, while the
            // repeated post-completion frame remains deduplicated.
            InvalidateGlyph(runtime, ["A"], 65);
            var retryStart = planner.PrepareFrame([item], zoom0);
            Assert.Empty(retryStart.Candidates);
            await resolver.SecondEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Single(GlyphOccurrences(runtime));
            resolver.SecondFailureGate.Set();
            await WaitUntilAsync(() => runtime.TryGetGlyphFailure(
                prepared.GetRequest(0),
                out var failure)
                && failure.FailureEpoch == 2UL);
            _ = planner.PrepareFrame([item], zoom0);

            var occurrences = GlyphOccurrences(runtime)
                .OrderBy(static occurrence => occurrence.FailureEpoch)
                .ToArray();
            var occurrence = Assert.Single(occurrences);
            Assert.Equal(4, occurrence.OccurrenceCount);
            Assert.Equal(1UL, occurrence.FailureEpoch);
            Assert.Equal("production failure 1", occurrence.Failure!.Message);
            Assert.Equal(StyleAssetRetryDisposition.Terminal, occurrence.RetryDisposition);
            Assert.False(occurrence.IsNotFound);
            Assert.True(runtime.TryGetGlyphFailure(prepared.GetRequest(0), out var secondFailure));
            Assert.Equal(2UL, secondFailure.FailureEpoch);
            Assert.Equal("production failure 2", secondFailure.Failure.Message);
            Assert.Equal(StyleAssetRetryDisposition.Terminal, secondFailure.RetryDisposition);
            var states = FailureStates(collector)
                .OrderBy(static @event => @event.Detail, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(2, states.Length);
            Assert.Equal(new[] { "1", "2" }, states.Select(static @event => @event.Detail));
            Assert.DoesNotContain(
                collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events),
                static @event => @event.Reason is LabelDiagnosticReason.TextWorkingSetCapacityExcluded
                    or LabelDiagnosticReason.MissingGlyph);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }

        static RuntimeDiagnosticOccurrenceSnapshot[] GlyphOccurrences(SymbolPreparationRuntime runtime) =>
            runtime.Collector.GetOccurrenceSnapshot()
                .Where(static occurrence => occurrence.AssetKey is RuntimeDiagnosticAssetKey.GlyphKey)
                .ToArray();

        static LabelPathDiagnosticEvent[] FailureStates(LabelPathDiagnosticCollector collector) =>
            collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState
                    && @event.Reason == LabelDiagnosticReason.Failure
                    && @event.AssetRequest?.EndsWith("/0-255", StringComparison.Ordinal) == true)
                .ToArray();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_ProductionManagerFailureStateDedupesAcrossIdentityEpochUpdates()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        using var resolver = new SharedIdentityFailureResolver();
        try
        {
            var context = StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(SharedIdentityFailureStyle()),
                new StyleBaseLocation("base"));
            await using var runtime = new SymbolPreparationRuntime(
                context,
                resolver,
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink,
                options: GlyphAssetManagerOptions.Create(
                    maxPendingFlights: 2,
                    maxReadyEntries: 2,
                    maxFailureStates: 2,
                    maxSuppressedKeys: 4));
            using var prepared = Prepare(runtime, "ignored");
            var item = new VisiblePreparedSymbolTile(
                prepared,
                new TilePlacement(prepared.Tile, 0));
            var planner = new PointLabelCandidatePlanner(runtime);
            var viewport = Viewport(0, new WorldXY(0, 0));

            // Two labels share A/0-255 while a third label requests B/256-511.
            // The manager owns two sticky failures, while frame observation
            // reports two A occurrences and one B occurrence.
            Assert.Empty(planner.PrepareFrame([item], viewport).Candidates);
            await WaitUntilAsync(() => resolver.CallCount("0-255") == 1
                && resolver.CallCount("256-511") == 1);
            await WaitUntilAsync(() => runtime.TryGetGlyphFailure(
                prepared.GetRequest(0),
                out _)
                && runtime.TryGetGlyphFailure(prepared.GetRequest(1), out _));
            Assert.True(runtime.TryGetGlyphFailure(prepared.GetRequest(0), out var firstA));
            Assert.True(runtime.TryGetGlyphFailure(prepared.GetRequest(1), out var firstB));
            Assert.Equal(
                new[] { 1UL, 2UL },
                new[] { firstA.FailureEpoch, firstB.FailureEpoch }.OrderBy(static epoch => epoch));

            _ = planner.PrepareFrame([item], viewport);
            // The manager publishes failures before the diagnostic callbacks run.
            await WaitUntilAsync(() => FailureStates(collector).Length >= 2);
            var initialStates = FailureStates(collector);
            Assert.Equal(2, initialStates.Length);
            Assert.Contains(initialStates, @event =>
                @event.AssetRequest?.EndsWith("/0-255", StringComparison.Ordinal) == true
                && @event.Detail == firstA.FailureEpoch.ToString(CultureInfo.InvariantCulture));
            Assert.Contains(initialStates, @event =>
                @event.AssetRequest?.EndsWith("/256-511", StringComparison.Ordinal) == true
                && @event.Detail == firstB.FailureEpoch.ToString(CultureInfo.InvariantCulture));

            var initialOccurrences = GlyphOccurrences(runtime);
            Assert.Equal(2, initialOccurrences.Length);
            Assert.Equal(2, Assert.Single(initialOccurrences, occurrence =>
                occurrence.AssetKey is RuntimeDiagnosticAssetKey.GlyphKey key
                && key.Identity.Range == "0-255").OccurrenceCount);
            Assert.Equal(1, Assert.Single(initialOccurrences, occurrence =>
                occurrence.AssetKey is RuntimeDiagnosticAssetKey.GlyphKey key
                && key.Identity.Range == "256-511").OccurrenceCount);

            // Repeated observation cannot recreate A1, even though both A
            // labels remain visible on every frame.
            for (var index = 0; index < 3; index++) _ = planner.PrepareFrame([item], viewport);
            Assert.Equal(2, FailureStates(collector).Length);
            Assert.Equal(2, Assert.Single(GlyphOccurrences(runtime), occurrence =>
                occurrence.AssetKey is RuntimeDiagnosticAssetKey.GlyphKey key
                && key.Identity.Range == "0-255").OccurrenceCount);

            // Retire only B, then create B2.  The manager transition callback
            // appends one new B epoch without evicting live A1.
            InvalidateGlyph(runtime, ["A"], 0x100);
            _ = planner.PrepareFrame([item], viewport);
            await WaitUntilAsync(() => resolver.CallCount("256-511") == 2);
            await WaitUntilAsync(() => runtime.TryGetGlyphFailure(
                prepared.GetRequest(1),
                out var secondB)
                && secondB.FailureEpoch == 3UL);
            Assert.True(runtime.TryGetGlyphFailure(prepared.GetRequest(1), out var finalB));
            Assert.Equal(3UL, finalB.FailureEpoch);
            for (var index = 0; index < 3; index++) _ = planner.PrepareFrame([item], viewport);

            await WaitUntilAsync(() => FailureStates(collector).Any(@event =>
                @event.AssetRequest?.EndsWith("/256-511", StringComparison.Ordinal) == true
                && @event.Detail == "3"));
            var finalStates = FailureStates(collector);
            Assert.Equal(3, finalStates.Length);
            Assert.Equal(
                1,
                finalStates.Count(@event =>
                    @event.AssetRequest?.EndsWith("/0-255", StringComparison.Ordinal) == true
                    && @event.Detail == firstA.FailureEpoch.ToString(CultureInfo.InvariantCulture)));
            Assert.Equal(
                1,
                finalStates.Count(@event =>
                    @event.AssetRequest?.EndsWith("/256-511", StringComparison.Ordinal) == true
                    && @event.Detail == firstB.FailureEpoch.ToString(CultureInfo.InvariantCulture)));
            Assert.Equal(
                1,
                finalStates.Count(@event =>
                    @event.AssetRequest?.EndsWith("/256-511", StringComparison.Ordinal) == true
                    && @event.Detail == "3"));

            var finalOccurrences = GlyphOccurrences(runtime);
            Assert.Equal(2, finalOccurrences.Length);
            Assert.Equal(2, Assert.Single(finalOccurrences, occurrence =>
                occurrence.AssetKey is RuntimeDiagnosticAssetKey.GlyphKey key
                && key.Identity.Range == "0-255").OccurrenceCount);
            Assert.Equal(2, Assert.Single(finalOccurrences, occurrence =>
                occurrence.AssetKey is RuntimeDiagnosticAssetKey.GlyphKey key
                && key.Identity.Range == "256-511").OccurrenceCount);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }

        static RuntimeDiagnosticOccurrenceSnapshot[] GlyphOccurrences(SymbolPreparationRuntime runtime) =>
            runtime.Collector.GetOccurrenceSnapshot()
                .Where(static occurrence => occurrence.AssetKey is RuntimeDiagnosticAssetKey.GlyphKey)
                .ToArray();

        static LabelPathDiagnosticEvent[] FailureStates(LabelPathDiagnosticCollector collector) =>
            collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState
                    && @event.Reason is LabelDiagnosticReason.Failure or LabelDiagnosticReason.NotFound
                    && @event.AssetRequest is not null
                    && (@event.AssetRequest.EndsWith("/0-255", StringComparison.Ordinal)
                        || @event.AssetRequest.EndsWith("/256-511", StringComparison.Ordinal)))
                .ToArray();
    }

    [Fact]
    public async Task A5_KnownFailureSharedIdentitySkipsAllOwnersAndBackfillsHealthyBundle()
    {
        var ensures = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                ensures.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyphFailure = (_, codePoint) => codePoint == 65
                ? new GlyphFailureSnapshot(
                    AssetRequestIdentity.Create(["A"], "0-255"),
                    new FailureInfo("shared failed identity"),
                    StyleAssetRetryDisposition.Terminal,
                    3,
                    false)
                : null,
            TryGetGlyph = (_, codePoint) => codePoint == 65
                ? null
                : new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8),
        };
        await using var runtime = CreateRuntimeWithHooks(
            LayeredStyle(("first", "A"), ("second", "A"), ("healthy", "Ā")),
            hooks,
            GlyphAssetManagerOptions.Create(maxReadyEntries: 1));
        using var prepared = Prepare(runtime, "ignored");
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(new[] { "256-511" }, ensures.Distinct(StringComparer.Ordinal));
        Assert.Equal(new[] { "healthy" }, result.Candidates.Select(candidate => candidate.Layout.LabelIdentity.StyleLayerId));
    }

    [Fact]
    public async Task A5_KnownFailureNonOptionalTextAndIconFailsComponentCompleteness()
    {
        var styleJson = StyleJson("{name}", "marker")
            .Replace(
                "{\"version\":8,",
                "{\"version\":8,\"sprite\":\"opaque-sprite\",",
                StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(styleJson), new StyleBaseLocation("base"));
        SpriteAtlasIdentity? atlasIdentity = null;
        var slice = new SpriteImageSlice(
            "marker", SpritePixelRatio.OneX, 1, 1, 1, new byte[] { 255, 255, 255, 255 }, isSdf: false);
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyphFailure = (_, codePoint) => codePoint == 65
                ? new GlyphFailureSnapshot(
                    AssetRequestIdentity.Create(["A"], "0-255"),
                    new FailureInfo("required text failed"),
                    StyleAssetRetryDisposition.Terminal,
                    1,
                    false)
                : null,
            TryGetGlyph = (_, _) => new GlyphRecord(65, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
            EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(atlasIdentity!),
            TryGetSprite = (_, name) => name == "marker" ? slice : null,
        };
        await using var runtime = new SymbolPreparationRuntime(
            context, new NoopResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        atlasIdentity = new SpriteAtlasIdentity(new object(), context.Base, context.Style.Sprite!, SpritePixelRatio.OneX);
        using var prepared = Prepare(
            runtime,
            "ignored",
            properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") });
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));
        Assert.Empty(result.Candidates);
        Assert.Empty(result.IconCandidates);
    }

    [Fact]
    public async Task A1_CapacityExcludedOptionalTextKeepsReadyIconAndIconOnlyConsumesNoGlyphBudget()
    {
        var text = string.Concat(
            char.ConvertFromUtf32(65),
            char.ConvertFromUtf32(256),
            char.ConvertFromUtf32(512));
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(
                StyleJson(text, "marker", extraLayout: "\"text-optional\":true")
                    .Replace("{\"version\":8,", "{\"version\":8,\"sprite\":\"opaque-sprite\",", StringComparison.Ordinal)),
            new StyleBaseLocation("base"));
        var slice = new SpriteImageSlice(
            "marker",
            SpritePixelRatio.OneX,
            1,
            1,
            1,
            new byte[] { 255, 255, 255, 255 },
            isSdf: false);
        var atlasIdentity = new SpriteAtlasIdentity(
            new object(),
            context.Base,
            context.Style.Sprite!,
            SpritePixelRatio.OneX);
        var ensures = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                ensures.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
            EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(atlasIdentity),
            TryGetSprite = (_, name) => name == "marker" ? slice : null,
        };
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            options: GlyphAssetManagerOptions.Create(maxReadyEntries: 2),
            testHooks: hooks);
        using var prepared = Prepare(runtime, text);
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));

        Assert.Empty(ensures);
        Assert.Empty(result.Candidates);
        Assert.Single(result.IconCandidates);

        var iconOnlyContext = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(
                StyleJson("", "marker")
                    .Replace("{\"version\":8,", "{\"version\":8,\"sprite\":\"opaque-sprite\",", StringComparison.Ordinal)),
            new StyleBaseLocation("base"));
        var iconOnlyIdentity = new SpriteAtlasIdentity(
            new object(),
            iconOnlyContext.Base,
            iconOnlyContext.Style.Sprite!,
            SpritePixelRatio.OneX);
        var iconOnlyHooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => throw new InvalidOperationException("icon-only text must not ensure glyphs"),
            EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(iconOnlyIdentity),
            TryGetSprite = (_, name) => name == "marker" ? slice : null,
        };
        await using var iconOnlyRuntime = new SymbolPreparationRuntime(
            iconOnlyContext,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            options: GlyphAssetManagerOptions.Create(maxReadyEntries: 1),
            testHooks: iconOnlyHooks);
        using var iconOnlyPrepared = Prepare(iconOnlyRuntime, "");
        var iconOnly = new PointLabelCandidatePlanner(iconOnlyRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(iconOnlyPrepared, new TilePlacement(iconOnlyPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));
        Assert.Empty(iconOnly.Candidates);
        Assert.Single(iconOnly.IconCandidates);
    }

    [Fact]
    public async Task A1_CapacityExcludedRequiredTextDropsReadyIconWithTheWholeGroup()
    {
        var text = string.Concat(
            char.ConvertFromUtf32(65),
            char.ConvertFromUtf32(256),
            char.ConvertFromUtf32(512));
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(
                StyleJson(text, "marker")
                    .Replace("{\"version\":8,", "{\"version\":8,\"sprite\":\"opaque-sprite\",", StringComparison.Ordinal)),
            new StyleBaseLocation("base"));
        var slice = new SpriteImageSlice(
            "marker",
            SpritePixelRatio.OneX,
            1,
            1,
            1,
            new byte[] { 255, 255, 255, 255 },
            isSdf: false);
        var atlasIdentity = new SpriteAtlasIdentity(
            new object(),
            context.Base,
            context.Style.Sprite!,
            SpritePixelRatio.OneX);
        var ensured = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                ensured.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
            EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(atlasIdentity),
            TryGetSprite = (_, name) => name == "marker" ? slice : null,
        };
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = new SymbolPreparationRuntime(
                context,
                new NoopResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink,
                options: GlyphAssetManagerOptions.Create(maxReadyEntries: 2),
                testHooks: hooks);
            using var prepared = Prepare(runtime, text);
            var frame = HostingFrameId.Create(31, 1, 1, Viewport(0, new WorldXY(0, 0)));
            using var presentation = collector.BeginPresentation(frame);
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, new WorldXY(0, 0)),
                frame);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            Assert.Empty(ensured);
            Assert.Empty(result.Candidates);
            Assert.Empty(result.IconCandidates);
            var events = collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events).ToArray();
            Assert.Contains(events, static @event =>
                @event.Stage == LabelDiagnosticStage.D5bFrameAsset
                && @event.Reason == LabelDiagnosticReason.TextWorkingSetCapacityExcluded
                && @event.Label?.Role == LabelRole.Text);
            Assert.DoesNotContain(events, static @event =>
                @event.Stage == LabelDiagnosticStage.D6Candidate
                && @event.Label?.Role == LabelRole.Icon);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A7_ManagerSuppressionIsNotWorkingSetCapacityExclusion()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            var hooks = new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.SuppressedRetryRequired,
                TryGetGlyph = (_, _) => null,
            };
            await using var runtime = CreateRuntimeWithHooks(StyleJson("A", ""), hooks, sink: sink);
            using var prepared = Prepare(runtime, "A");
            var viewport = Viewport(0, new WorldXY(0, 0));
            var frame = HostingFrameId.Create(7, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            _ = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                viewport,
                frame);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var events = collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events).ToArray();
            Assert.Contains(events, static @event =>
                @event.Stage == LabelDiagnosticStage.D5aAssetState
                && @event.Reason == LabelDiagnosticReason.Pending);
            Assert.DoesNotContain(events, static @event =>
                @event.Reason == LabelDiagnosticReason.TextWorkingSetCapacityExcluded);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_ProductionPendingSuppressionIsD5aAndNotWorkingSetExclusion()
    {
        using var flightBarrier = new ManualResetEventSlim(false);
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            var context = StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("AĀ", "")),
                new StyleBaseLocation("base"));
            var resolver = new RecordingResolver();
            await using var runtime = new SymbolPreparationRuntime(
                context,
                resolver,
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink,
                options: GlyphAssetManagerOptions.Create(
                    maxPendingFlights: 1,
                    maxReadyEntries: 2,
                    maxFailureStates: 2,
                    maxSuppressedKeys: 2,
                    beforeFlightStart: () => flightBarrier.Wait(TimeSpan.FromSeconds(5))));
            using var prepared = Prepare(runtime, "AĀ");
            var viewport = Viewport(0, new WorldXY(0, 0));
            var frame = HostingFrameId.Create(32, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                viewport,
                frame);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            Assert.Empty(result.Candidates);
            var pending = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState
                    && @event.Reason == LabelDiagnosticReason.Pending)
                .ToArray();
            Assert.Contains(pending, @event => @event.AssetRequest?.EndsWith("/256-511", StringComparison.Ordinal) == true);
            Assert.DoesNotContain(
                collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events),
                static @event => @event.Reason == LabelDiagnosticReason.TextWorkingSetCapacityExcluded);

            flightBarrier.Set();
            await WaitUntilAsync(() => runtime.TryGetGlyph(prepared, ["A"], 65, out _));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task PrepareFrame_SharedIdentityWithHiddenOwnerRemainsVisibleDemand()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            MultiLayerStyle("A", "A", hiddenFirst: true),
            ensure: (_, codePoint) =>
            {
                calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        using var prepared = Prepare(runtime, "ignored");
        Assert.Equal(1, prepared.RequestCount);
        Assert.True(prepared.TrySetRetryRequired(0));

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(14, new WorldXY(0, 0)));

        Assert.Equal(1, result.RetryAttempts);
        Assert.Equal(new[] { "0-255" }, calls);
    }

    [Fact]
    public async Task PrepareFrame_DeduplicatesRequestIdentityAcrossLabelsTilesAndWraps()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("AĀAĀ", ""),
            ensure: (_, codePoint) =>
            {
                lock (calls) calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            });
        using var first = Prepare(runtime, "AĀAĀ", tile: new TileId(0, 0, 0));
        using var second = Prepare(runtime, "AĀAĀ", tile: new TileId(1, 0, 0));
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, -1)),
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 1)),
            new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
        };

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(2, calls.Count);
        Assert.Equal(2, calls.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(4, result.Candidates.Count);
    }

    [Fact]
    public async Task PrepareFrame_RetryBudgetIsDistinctIdentityWideAndAdvancesCursor()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("{name}", ""),
            ensure: (_, codePoint) =>
            {
                lock (calls) calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        var prepared = new List<PreparedSymbolTileData>();
        var visible = new List<VisiblePreparedSymbolTile>();
        try
        {
            for (var index = 0; index < 40; index++)
            {
                var text = char.ConvertFromUtf32(65 + (index * 256));
                var tile = Prepare(
                    runtime,
                    "{name}",
                    properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString(text) },
                    tile: new TileId(6, index, 0));
                prepared.Add(tile);
                Assert.True(tile.TrySetRetryRequired(0));
                visible.Add(new VisiblePreparedSymbolTile(tile, new TilePlacement(tile.Tile, 0)));
            }

            var planner = new PointLabelCandidatePlanner(runtime);
            var first = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
            Assert.Equal(32, first.RetryAttempts);
            Assert.Equal(32, calls.Count);
            var firstBatch = calls.ToArray();
            calls.Clear();
            var second = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
            Assert.Equal(32, second.RetryAttempts);
            Assert.Equal(32, calls.Count);
            Assert.Equal(40, firstBatch.Concat(calls).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            foreach (var tile in prepared) tile.Dispose();
        }
    }

    [Fact]
    public async Task PrepareFrame_RetryBudgetCapsDistinctIdentitiesWithMultipleOwners()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("{name}", ""),
            ensure: (_, codePoint) =>
            {
                lock (calls) calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        var prepared = new List<PreparedSymbolTileData>();
        var visible = new List<VisiblePreparedSymbolTile>();
        try
        {
            for (var index = 0; index < 40; index++)
            {
                var codePoint = char.ConvertFromUtf32(65 + (index * 256));
                foreach (var owner in Enumerable.Range(0, 2))
                {
                    var tile = Prepare(
                        runtime,
                        "{name}",
                        properties: new Dictionary<string, MvtValue>
                        {
                            ["name"] = MvtValue.FromString(codePoint),
                        },
                        tile: new TileId(7, (index * 2) + owner, 0));
                    prepared.Add(tile);
                    Assert.True(tile.TrySetRetryRequired(0));
                    visible.Add(new VisiblePreparedSymbolTile(tile, new TilePlacement(tile.Tile, 0)));
                }
            }

            var planner = new PointLabelCandidatePlanner(runtime);
            var first = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
            Assert.Equal(32, first.RetryAttempts);
            Assert.Equal(32, calls.Count);
            Assert.Equal(32, calls.Distinct(StringComparer.Ordinal).Count());
            var firstBatch = calls.ToArray();

            calls.Clear();
            var second = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
            Assert.Equal(32, second.RetryAttempts);
            Assert.Equal(32, calls.Count);
            Assert.Equal(32, calls.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(40, firstBatch.Concat(calls).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            foreach (var tile in prepared) tile.Dispose();
        }
    }

    [Fact]
    public async Task PrepareFrame_RetryAndNewPartitionsAreExclusive()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("{name}", ""),
            ensure: (_, codePoint) =>
            {
                lock (calls) calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        var prepared = new List<PreparedSymbolTileData>();
        var visible = new List<VisiblePreparedSymbolTile>();
        try
        {
            for (var index = 0; index < 34; index++)
            {
                var tile = Prepare(
                    runtime,
                    "{name}",
                    properties: new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString(char.ConvertFromUtf32(65 + (index * 256))),
                    },
                    tile: new TileId(6, index, 1));
                prepared.Add(tile);
                if (index < 33) Assert.True(tile.TrySetRetryRequired(0));
                visible.Add(new VisiblePreparedSymbolTile(tile, new TilePlacement(tile.Tile, 0)));
            }

            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                visible,
                Viewport(0, new WorldXY(0, 0)));

            Assert.Equal(32, result.RetryAttempts);
            Assert.Equal(33, calls.Count);
            Assert.Equal(33, calls.Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            foreach (var tile in prepared) tile.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareFrame_RetryInFlightRemainsRetryAndSkipsConcurrentNewPass()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                var call = Interlocked.Increment(ref ensureCalls);
                if (call != 1) return GlyphEnsureResult.SuppressedRetryRequired;
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, "A");
        Assert.True(prepared.TrySetRetryRequired(0));
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
        };

        var firstTask = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            visible, Viewport(0, new WorldXY(0, 0))));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(prepared.TryCaptureRequestState(
            prepared.GetRequest(0), out _, out var inFlightState));
        Assert.Equal(PreparedRequestRetryState.RetryInFlight, inFlightState);

        var concurrent = await Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            visible, Viewport(0, new WorldXY(0, 0)))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, concurrent.RetryAttempts);
        Assert.Equal(1, ensureCalls);
        Assert.True(prepared.IsRetryRequired(0));

        release.Set();
        var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, first.RetryAttempts);
        Assert.Equal(1, ensureCalls);

        var next = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(1, next.RetryAttempts);
        Assert.Equal(2, ensureCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareFrame_IdentityClaimSerializesRetryAcrossOwnersAndReleasesAfterCompletion()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                var call = Interlocked.Increment(ref ensureCalls);
                if (call == 1)
                {
                    entered.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                }

                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        Assert.True(first.TrySetRetryRequired(0));
        Assert.True(second.TrySetRetryRequired(0));

        var firstVisible = new[]
        {
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
        };
        var secondVisible = new[]
        {
            new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
        };
        var firstTask = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            firstVisible, Viewport(0, new WorldXY(0, 0))));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        var concurrent = await Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            secondVisible, Viewport(0, new WorldXY(0, 0)))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, concurrent.RetryAttempts);
        Assert.Equal(1, ensureCalls);
        Assert.True(first.IsRetryRequired(0));
        Assert.True(second.IsRetryRequired(0));

        release.Set();
        var firstResult = await firstTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, firstResult.RetryAttempts);
        Assert.Equal(1, ensureCalls);

        var next = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [
                new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
                new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
            ],
            Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(1, next.RetryAttempts);
        Assert.Equal(2, ensureCalls);
        Assert.True(first.IsRetryRequired(0));
        Assert.True(second.IsRetryRequired(0));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetrySuppressedRanges_AndPrepareFrameShareIdentityClaim()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            AfterRetryPermitAcquired = _ =>
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            },
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        Assert.True(first.TrySetRetryRequired(0));
        Assert.True(second.TrySetRetryRequired(0));

        var oldRetryTask = Task.Run(() => runtime.RetrySuppressedRanges([first]));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        var concurrent = await Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, concurrent.RetryAttempts);
        Assert.Equal(0, ensureCalls);

        release.Set();
        Assert.Equal(1, await oldRetryTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, ensureCalls);
        Assert.True(first.IsRetryRequired(0));
        Assert.True(second.IsRetryRequired(0));
    }

    [Fact]
    public async Task PrepareFrame_SuppressedQueuedDemandIsAcknowledgedWithoutRetry()
    {
        var calls = 0;
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("A", ""),
            ensure: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return GlyphEnsureResult.SuppressedQueuedInternally;
            });
        using var prepared = Prepare(runtime, "A");

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(0, result.RetryAttempts);
        Assert.Equal(1, calls);
        Assert.False(prepared.IsRetryRequired(0));
    }

    [Fact]
    public async Task PrepareFrame_DoesNotRetryAnAllHiddenPreparedRequest()
    {
        var calls = 0;
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("A", "").Replace(
                "\"source-layer\":\"roads\",\"layout\"",
                "\"source-layer\":\"roads\",\"minzoom\":14.2,\"layout\"",
                StringComparison.Ordinal),
            ensure: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        using var prepared = Prepare(runtime, "ignored");
        Assert.True(prepared.TrySetRetryRequired(0));

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        Assert.Empty(result.Candidates);
        Assert.Equal(0, calls);
        Assert.True(prepared.IsRetryRequired(0));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareFrame_DisposeRaceDropsCapturedRetryStateWithoutBlocking()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            TryGetGlyph = (_, _) => new GlyphRecord(65, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(StyleJson("A", "")),
            new StyleBaseLocation("base"));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, "A");
        var frameTask = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        prepared.Dispose();
        release.Set();
        var result = await frameTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, calls);
        Assert.Empty(result.Candidates);
        Assert.False(prepared.IsRetryRequired(0));
        Assert.False(prepared.TrySetRetryRequired(0));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareFrame_CaptureBeforeDisposeDoesNotEnsureDisposedDemand()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(StyleJson("A", "")),
            new StyleBaseLocation("base"));
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            context, new NoopResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = Prepare(runtime, "A");
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            BeforeRetry = () =>
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            },
        });
        var frameTask = Task.Run(() => planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        prepared.Dispose();
        release.Set();
        var result = await frameTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(result.Candidates);
        Assert.Equal(0, ensureCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareFrame_DisposingOneOwnerKeepsOtherOwnerAndSingleDemand()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        var frameTask = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [
                new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
                new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
            ],
            Viewport(0, new WorldXY(0, 0))));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        first.Dispose();
        release.Set();
        var result = await frameTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, ensureCalls);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(second.Tile, candidate.Candidate.StableGroupOrderKey.TilePlacement.Tile);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareFrame_EnsureCallbackReentryDoesNotDeadlockOrDuplicateCandidate()
    {
        SymbolPreparationRuntime? runtime = null;
        PreparedSymbolTileData? prepared = null;
        var callbackCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Assert.Equal(1, Interlocked.Increment(ref callbackCalls));
                Assert.NotNull(runtime);
                Assert.NotNull(prepared);
                Assert.True(runtime!.TryGetGlyph(prepared!, new[] { "A" }, 65, out _));
                _ = runtime.Collector.GetSnapshot();
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        prepared = Prepare(runtime, "A");
        try
        {
            var result = await Task.Run(() => new PointLabelCandidatePlanner(runtime!).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared!, new TilePlacement(prepared!.Tile, 0))],
                Viewport(0, new WorldXY(0, 0)))).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Single(result.Candidates);
            Assert.Equal(1, callbackCalls);
        }
        finally
        {
            prepared!.Dispose();
            await runtime!.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task PrepareFrame_LayerOrderPermutationKeepsDemandAndCandidateSets()
    {
        static async Task<(string[] Demands, string[] Candidates)> RunAsync(string style)
        {
            var demands = new List<string>();
            await using var runtime = CreateRuntimeFromStyle(
                style,
                ensure: (_, codePoint) =>
                {
                    lock (demands) demands.Add(GlyphAssetManager.GenerateRange(codePoint));
                    return GlyphEnsureResult.Accepted;
                });
            using var prepared = Prepare(runtime, "ignored");
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
                Viewport(14, new WorldXY(0, 0)));
            return (demands.ToArray(),
                result.Candidates.Select(static candidate => candidate.Layout.LabelIdentity.StyleLayerId + ":" + candidate.Layout.Text)
                    .OrderBy(static value => value, StringComparer.Ordinal).ToArray());
        }

        var first = await RunAsync(MultiLayerStyle("Ā", "A", hiddenFirst: true, hiddenMinZoom: "0"));
        var second = await RunAsync(MultiLayerStyle("Ā", "A", hiddenFirst: false, hiddenMinZoom: "0"));
        Assert.Equal(first.Demands, second.Demands);
        Assert.Equal(first.Candidates, second.Candidates);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareFrame_RealBoundedManagerDefersHiddenDemandAndPreservesOrder()
    {
        static async Task<(string[] Demands, string[] Candidates, string[] Diagnostics)> RunAsync(
            bool hiddenFirst)
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new Sink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
            try
            {
                using var flightBarrier = new ManualResetEventSlim(false);
                var resolver = new RecordingResolver();
                var context = StyleDocumentContext.Load(
                    Encoding.UTF8.GetBytes(MultiLayerStyle("Ā", "A", hiddenFirst)),
                    new StyleBaseLocation("base"));
                await using var runtime = new SymbolPreparationRuntime(
                    context,
                    resolver,
                    GlyphBitmapLayout.Create(0, 0),
                    static () => { },
                    sink: sink,
                    options: GlyphAssetManagerOptions.Create(
                        maxPendingFlights: 1,
                        maxReadyEntries: 1,
                        maxFailureStates: 1,
                        maxSuppressedKeys: 1,
                        beforeFlightStart: flightBarrier.Wait));
                using var prepared = Prepare(runtime, "ignored", tile: new TileId(1, 0, 0));

                var before = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState)
                    .ToArray();
                Assert.Empty(before);

                var planner = new PointLabelCandidatePlanner(runtime);
                var firstFrame = planner.PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    Viewport(14, new WorldXY(0, 0)));
                // The visible range is admitted, but no candidate may be built
                // until the real manager has completed its resolver flight.
                Assert.Empty(firstFrame.Candidates);

                var during = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState)
                    .ToArray();
                Assert.Contains(during, @event => @event.AssetRequest?.EndsWith("/0-255", StringComparison.Ordinal) == true);
                Assert.DoesNotContain(during, @event => @event.AssetRequest?.EndsWith("/256-511", StringComparison.Ordinal) == true);
                Assert.DoesNotContain(
                    during,
                    static @event => @event.Reason == LabelDiagnosticReason.TextWorkingSetCapacityExcluded);

                flightBarrier.Set();
                await WaitUntilAsync(() => resolver.GlyphRanges.Count > 0);
                await WaitUntilAsync(() => runtime.TryGetGlyph(prepared, new[] { "A" }, 65, out _));
                var demands = resolver.GlyphRanges.ToArray();
                Assert.Equal(new[] { "0-255" }, demands);
                var readyFrame = planner.PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    Viewport(14, new WorldXY(0, 0)));
                var candidates = readyFrame.Candidates
                    .Select(static candidate => string.Join(
                        ":",
                        candidate.Layout.LabelIdentity.StyleLayerId,
                        candidate.Layout.Text,
                        candidate.Candidate.Role,
                        string.Join(",", candidate.Layout.Glyphs.Select(glyph => glyph.CodePoint))))
                    .OrderBy(static value => value, StringComparer.Ordinal)
                    .ToArray();
                var diagnostics = during
                    .Select(static @event => @event.AssetRequest ?? string.Empty)
                    .OrderBy(static value => value, StringComparer.Ordinal)
                    .ToArray();
                return (demands, candidates, diagnostics);
            }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(token));
                collector.Retire();
            }
        }

        var first = await RunAsync(hiddenFirst: true);
        var second = await RunAsync(hiddenFirst: false);
        Assert.Equal(first.Demands, second.Demands);
        Assert.Equal(first.Candidates, second.Candidates);
        Assert.Equal(first.Diagnostics, second.Diagnostics);
    }

    [Fact]
    public async Task PrepareFrame_WrapsOnePreparedTileWithoutDroppingWrapIdentity()
    {
        await using var runtime = CreateRuntime("AB");
        using var prepared = Prepare(runtime, "AB");
        var planner = new PointLabelCandidatePlanner(runtime);
        var canonical = new TileId(0, 0, 0);
        var result = planner.PrepareFrame(
            new[]
            {
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(canonical, -1)),
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(canonical, 0)),
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(canonical, 1)),
            },
            Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(3, result.Candidates.Count);
        Assert.Equal(3, result.Candidates.Select(candidate => candidate.Candidate.GroupId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(3, result.Candidates.Select(candidate => candidate.Candidate.StableGroupOrderKey.TilePlacement.Wrap).Distinct().Count());
        Assert.Equal(3, result.Candidates.Select(candidate => candidate.Candidate.AnchorWorld).Distinct().Count());
        Assert.Equal(3, result.Candidates.Select(candidate => candidate.Candidate.ScreenAnchor).Distinct().Count());
        Assert.All(result.Candidates, candidate => Assert.Equal(candidate.Candidate.GroupId, candidate.Layout.GroupId));
    }

    [Fact]
    public async Task DiagnosticPresentationLabelsRetainEachWrapAndOrigin()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime("A", sink: sink);
            using var prepared = Prepare(runtime, "A");
            var frame = HostingFrameId.Create(1, 2, 3, Viewport(0, new WorldXY(0, 0)));
            using var presentation = collector.BeginPresentation(frame);
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, -1), MapPresentationOrigin.StableFallback),
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0), MapPresentationOrigin.Target),
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 1), MapPresentationOrigin.Target),
                ],
                Viewport(0, new WorldXY(0, 0)),
                frame);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var labels = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D6Candidate)
                .Select(static @event => @event.Label)
                .Where(static label => label is not null)
                .Select(static label => label!.Value)
                .ToArray();
            Assert.Equal(3, labels.Select(static label => label.Placement.Wrap).Distinct().Count());
            Assert.Contains(labels, static label => label.Placement.Wrap == -1
                && label.PresentationOrigin == MapPresentationOrigin.StableFallback);
            Assert.Equal(3, result.Candidates.Count);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task PrepareFrame_UsesPreparedTextAndGlyphReferencesWithoutFeatureReevaluation()
    {
        var properties = new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("AB") };
        await using var runtime = CreateRuntime("{name}");
        using var prepared = Prepare(runtime, "{name}", properties);
        properties["name"] = MvtValue.FromString("ZZ");

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("AB", candidate.Layout.Text);
        Assert.Equal(2, candidate.Layout.Glyphs.Count);
        Assert.All(candidate.Layout.Glyphs, glyph => Assert.NotNull(glyph.Glyph));
    }

    [Fact]
    public async Task PrepareFrame_NeverReadsPreparedFeaturePropertiesAfterPrepare()
    {
        var properties = new ThrowingProperties(new Dictionary<string, MvtValue>
        {
            ["name"] = MvtValue.FromString("AB"),
        });
        await using var runtime = CreateRuntime("{name}");
        using var prepared = Prepare(runtime, "{name}", properties);
        properties.ResetAccessCount();
        properties.ThrowOnAccess = true;

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("AB", candidate.Layout.Text);
        Assert.Equal(0, properties.AccessCount);
    }

    [Fact]
    public async Task PrepareFrame_ReevaluatesZoomFieldsButNeverFeatureText()
    {
        var style = StyleJson(
            "{name}",
            "",
            textSizeJson: "{\"stops\":[[0,12],[10,24]]}");
        var properties = new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("AB") };
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "{name}", properties);
        properties["name"] = MvtValue.FromString("ZZ");
        var placement = new TilePlacement(prepared.Tile, 0);
        var planner = new PointLabelCandidatePlanner(runtime);

        var low = Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        var high = Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(10, new WorldXY(0, 0))).Candidates);

        Assert.Equal("AB", low.Layout.Text);
        Assert.Equal("AB", high.Layout.Text);
        Assert.Equal(12, low.Layout.TextSizeLogical);
        Assert.Equal(24, high.Layout.TextSizeLogical);
    }

    [Fact]
    public async Task PrepareFrame_HonorsLayerVisibilityMinInclusiveMaxExclusive()
    {
        var style = StyleJson("A", "").Replace(
            "\"source-layer\":\"roads\",",
            "\"source-layer\":\"roads\",\"minzoom\":1,\"maxzoom\":2,",
            StringComparison.Ordinal);
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var item = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Empty(planner.PrepareFrame(item, Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Single(planner.PrepareFrame(item, Viewport(1, new WorldXY(0, 0))).Candidates);
        Assert.Empty(planner.PrepareFrame(item, Viewport(2, new WorldXY(0, 0))).Candidates);
    }

    [Fact]
    public async Task PrepareFrame_UsesMetricsScaleBaselineAndLogicalOverhang()
    {
        await using var runtime = CreateRuntime("A", glyph => new GlyphRecord(
            65,
            ReadOnlyMemory<byte>.Empty,
            10,
            12,
            10,
            12,
            -2,
            9,
            14));
        using var prepared = Prepare(runtime, "A");

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var candidate = Assert.Single(result.Candidates);
        var glyph = Assert.Single(candidate.Layout.Glyphs);
        Assert.Equal(24, candidate.Layout.TextSizeLogical);
        Assert.Equal(-17, glyph.BaselineY, precision: 10);
        Assert.Equal(-7, glyph.BaselineX, precision: 10);
        Assert.Equal(-2, glyph.Glyph.Left);
        Assert.True(candidate.Candidate.CollisionBounds.Left < candidate.Candidate.ScreenAnchor.X);
    }

    [Fact]
    public async Task D5_A1_SingleLineCollisionHeightUsesLogicalLineAdvanceOnly()
    {
        var style = StyleJson("A", "", textSizeJson: "16", extraLayout: "\"text-padding\":2")
            .Replace("\"text-line-height\":1", "\"text-line-height\":2", StringComparison.Ordinal);

        await using var ordinaryRuntime = CreateRuntimeFromStyle(style, _ => new GlyphRecord(
            65,
            ReadOnlyMemory<byte>.Empty,
            12,
            12,
            12,
            12,
            0,
            10,
            12));
        using var ordinaryPrepared = Prepare(ordinaryRuntime, "A");
        var ordinary = Assert.Single(new PointLabelCandidatePlanner(ordinaryRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(ordinaryPrepared, new TilePlacement(ordinaryPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);

        await using var extremeRuntime = CreateRuntimeFromStyle(style, _ => new GlyphRecord(
            65,
            ReadOnlyMemory<byte>.Empty,
            200,
            180,
            200,
            180,
            -80,
            140,
            12));
        using var extremePrepared = Prepare(extremeRuntime, "A");
        var extreme = Assert.Single(new PointLabelCandidatePlanner(extremeRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(extremePrepared, new TilePlacement(extremePrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);

        Assert.Equal(36, ordinary.Candidate.CollisionBounds.Bottom - ordinary.Candidate.CollisionBounds.Top, 10);
        Assert.Equal(ordinary.Candidate.CollisionBounds, extreme.Candidate.CollisionBounds);
        Assert.Equal(ordinary.Layout.Glyphs.Count, extreme.Layout.Glyphs.Count);
        Assert.Equal(ordinary.Layout.Glyphs[0].CodePoint, extreme.Layout.Glyphs[0].CodePoint);
        Assert.True(double.IsFinite(ordinary.Layout.Glyphs[0].BaselineX));
        Assert.True(double.IsFinite(ordinary.Layout.Glyphs[0].BaselineY));
    }

    [Fact]
    public async Task D5_A2_LogicalWidthUsesAdvanceAndLetterSpacingNotBitmapInk()
    {
        var style = StyleJson(
            "AB",
            "",
            textSizeJson: "24",
            extraLayout: "\"text-letter-spacing\":0.25,\"text-padding\":0");

        await using var ordinaryRuntime = CreateRuntimeFromStyle(style, codePoint => new GlyphRecord(
            (uint)codePoint,
            ReadOnlyMemory<byte>.Empty,
            160,
            120,
            160,
            120,
            -80,
            90,
            codePoint == 'A' ? 10u : 20u));
        using var ordinaryPrepared = Prepare(ordinaryRuntime, "AB");
        var ordinary = Assert.Single(new PointLabelCandidatePlanner(ordinaryRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(ordinaryPrepared, new TilePlacement(ordinaryPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);

        await using var changedAdvanceRuntime = CreateRuntimeFromStyle(style, codePoint => new GlyphRecord(
            (uint)codePoint,
            ReadOnlyMemory<byte>.Empty,
            160,
            120,
            160,
            120,
            -80,
            90,
            codePoint == 'A' ? 30u : 20u));
        using var changedAdvancePrepared = Prepare(changedAdvanceRuntime, "AB");
        var changedAdvance = Assert.Single(new PointLabelCandidatePlanner(changedAdvanceRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(changedAdvancePrepared, new TilePlacement(changedAdvancePrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);

        Assert.Equal(36, ordinary.Candidate.CollisionBounds.Right - ordinary.Candidate.CollisionBounds.Left, 10);
        Assert.Equal(56, changedAdvance.Candidate.CollisionBounds.Right - changedAdvance.Candidate.CollisionBounds.Left, 10);
        Assert.Equal(36, ordinary.Layout.LineWidths[0], 10);
        Assert.Equal(56, changedAdvance.Layout.LineWidths[0], 10);
    }

    [Theory]
    [InlineData("center")]
    [InlineData("top")]
    [InlineData("bottom")]
    [InlineData("left")]
    [InlineData("right")]
    [InlineData("top-left")]
    [InlineData("top-right")]
    [InlineData("bottom-left")]
    [InlineData("bottom-right")]
    public async Task D5_A3_LogicalBoundsMatchAnchorOffsetRotationAndPaddingAabb(string anchor)
    {
        foreach (var (rotation, padding) in new[] { (90.0, 0.0), (37.0, 3.0) })
        {
            var style = StyleJson(
                    "A",
                    "",
                    textSizeJson: "24",
                    extraLayout: $"\"text-anchor\":\"{anchor}\",\"text-justify\":\"center\",\"text-offset\":[1,2],\"text-rotate\":{rotation.ToString(CultureInfo.InvariantCulture)},\"text-padding\":{padding.ToString(CultureInfo.InvariantCulture)},\"text-rotation-alignment\":\"viewport\"")
                .Replace("\"text-line-height\":1", "\"text-line-height\":1.5", StringComparison.Ordinal);
            await using var runtime = CreateRuntimeFromStyle(style, _ => new GlyphRecord(
                65,
                ReadOnlyMemory<byte>.Empty,
                220,
                180,
                220,
                180,
                -100,
                140,
                10));
            using var prepared = Prepare(runtime, "A");
            var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, new WorldXY(0, 0))).Candidates);

            var expected = ExpectedLogicalBounds(
                anchor,
                width: 10,
                height: 36,
                textSize: 24,
                offsetXEm: 1,
                offsetYEm: 2,
                rotation,
                padding,
                candidate.Candidate.ScreenAnchor);
            AssertBoundsEqual(expected, candidate.Candidate.CollisionBounds);
        }
    }

    [Fact]
    public async Task D5_A4_MultilineWrapAndEmptyLinesUseLogicalLineCountAndMaxWidth()
    {
        var style = StyleJson(
            "AA A\n \nA",
            "",
            textMaxWidthJson: "0.9",
            extraLayout: "\"text-padding\":0");
        await using var runtime = CreateRuntimeFromStyle(style, _ => new GlyphRecord(
            65,
            ReadOnlyMemory<byte>.Empty,
            180,
            160,
            180,
            160,
            -70,
            120,
            8));
        using var prepared = Prepare(runtime, "AA A\n \nA");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);

        Assert.Equal(new[] { 16.0, 8.0, 0.0, 8.0 }, candidate.Layout.LineWidths);
        Assert.Equal(24, candidate.Layout.LineAdvance, 10);
        Assert.Equal(16, candidate.Candidate.CollisionBounds.Right - candidate.Candidate.CollisionBounds.Left, 10);
        Assert.Equal(96, candidate.Candidate.CollisionBounds.Bottom - candidate.Candidate.CollisionBounds.Top, 10);

        await runtime.DisposeAsync();
        await using var emptyRuntime = CreateRuntimeFromStyle(
            StyleJson("\n", "", extraLayout: "\"text-padding\":0"),
            _ => new GlyphRecord(65, ReadOnlyMemory<byte>.Empty, 180, 160, 180, 160, -70, 120, 8));
        using var emptyPrepared = Prepare(emptyRuntime, "\n");
        var empty = Assert.Single(new PointLabelCandidatePlanner(emptyRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(emptyPrepared, new TilePlacement(emptyPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Empty(empty.Layout.Glyphs);
        Assert.Single(empty.Layout.LineWidths);
        Assert.Equal(24, empty.Candidate.CollisionBounds.Bottom - empty.Candidate.CollisionBounds.Top, 10);
    }

    [Theory]
    [InlineData("left", 0.0)]
    [InlineData("center", 4.0)]
    [InlineData("right", 8.0)]
    public async Task D5_A4_ExplicitJustifyMovesShortLineBaselineAndKeepsEnvelope(
        string justify,
        double expectedShortLineBaselineX)
    {
        var style = StyleJson(
            "AB\nA",
            "",
            textMaxWidthJson: "0",
            extraLayout: $"\"text-anchor\":\"left\",\"text-justify\":\"{justify}\",\"text-padding\":0");
        await using var runtime = CreateRuntimeFromStyle(style, codePoint => new GlyphRecord(
            (uint)codePoint,
            ReadOnlyMemory<byte>.Empty,
            8,
            12,
            8,
            12,
            0,
            10,
            8));
        using var prepared = Prepare(runtime, "AB\nA");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);

        Assert.Equal(new[] { 16.0, 8.0 }, candidate.Layout.LineWidths);
        Assert.Equal(24, candidate.Layout.LineAdvance, 10);
        Assert.Equal(16, candidate.Candidate.CollisionBounds.Right - candidate.Candidate.CollisionBounds.Left, 10);
        Assert.Equal(48, candidate.Candidate.CollisionBounds.Bottom - candidate.Candidate.CollisionBounds.Top, 10);
        var shortLineGlyph = Assert.Single(candidate.Layout.Glyphs, glyph => glyph.LineIndex == 1);
        Assert.Equal(expectedShortLineBaselineX, shortLineGlyph.BaselineX, 10);
    }

    [Fact]
    public async Task D5_A5_StationAnchorGapKeepsLogicalLabelsAndRejectsBitmapOverhang()
    {
        await using var runtime = CreateRuntimeFromStyle(D5StationStyle(), _ => new GlyphRecord(
            0,
            ReadOnlyMemory<byte>.Empty,
            200,
            180,
            200,
            180,
            -80,
            140,
            16));
        var firstAnchor = new TileLocalPoint(2048, 2048);
        var secondAnchor = new TileLocalPoint(2884, 1826);
        var prepared = runtime.PrepareTile(
            "src",
            new TileId(14, 8192, 8192),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("place_other", 2, 4096, new[]
                {
                    new DecodedFeature(null, new MvtPointGeometry(new[] { secondAnchor }), new Dictionary<string, MvtValue>()),
                }),
                new DecodedLayer("poi_transit", 2, 4096, new[]
                {
                    new DecodedFeature(null, new MvtPointGeometry(new[] { firstAnchor }), new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));
        using (prepared)
        {
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(14, new WorldXY(0, 0))).Candidates;
            Assert.Equal(2, result.Count);
            var transit = Assert.Single(result, candidate => candidate.Layout.Text == "摂津富田");
            var place = Assert.Single(result, candidate => candidate.Layout.Text == "桜ケ丘北町");
            Assert.Equal(104.5, place.Candidate.ScreenAnchor.X - transit.Candidate.ScreenAnchor.X, 10);
            Assert.Equal(-27.75, place.Candidate.ScreenAnchor.Y - transit.Candidate.ScreenAnchor.Y, 10);

            var oldTransit = ExpectedOldBitmapBounds(
                transit,
                "left",
                textSize: 16,
                offsetXEm: 1,
                offsetYEm: 0,
                rotation: 0,
                padding: 2);
            var oldPlace = ExpectedOldBitmapBounds(
                place,
                "center",
                textSize: 16,
                offsetXEm: 0,
                offsetYEm: 0,
                rotation: 0,
                padding: 2);
            Assert.True(oldTransit.Intersects(oldPlace));
            Assert.False(transit.Candidate.CollisionBounds.Intersects(place.Candidate.CollisionBounds));
            Assert.True(place.Candidate.CollisionBounds.Left > transit.Candidate.CollisionBounds.Right);
            Assert.Equal(11.9666666666667, place.Candidate.CollisionBounds.Left - transit.Candidate.CollisionBounds.Right, 10);

            var resolved = LabelCandidateResolver.Resolve(
                new[] { place.Candidate, transit.Candidate },
                new LabelCollisionIndex());
            Assert.Equal(2, resolved.Count);
            Assert.Contains(resolved, placement =>
                placement.Candidate.GroupId == place.Candidate.GroupId
                && placement.Candidate.Role == LabelRole.Text);
            Assert.Contains(resolved, placement =>
                placement.Candidate.GroupId == transit.Candidate.GroupId
                && placement.Candidate.Role == LabelRole.Text);

            var oldResolved = LabelCandidateResolver.Resolve(
                new[]
                {
                    place.Candidate with { CollisionBounds = oldPlace },
                    transit.Candidate with { CollisionBounds = oldTransit },
                },
                new LabelCollisionIndex());
            Assert.Single(oldResolved);
        }
    }

    [Fact]
    public void D5_A6_TrueOverlapRejectsAndExactEdgeTouchRemainsPlaceable()
    {
        var index = new LabelCollisionIndex();
        var occupied = new CollisionBounds(0, 0, 10, 10);
        index.Insert(occupied);
        Assert.False(index.IsPlaceable(new CollisionBounds(9, 1, 11, 9)));
        Assert.True(index.IsPlaceable(new CollisionBounds(10, 0, 20, 10)));
    }

    [Fact]
    public async Task D5_A7_DrawBaselineAndInkBoundsRemainIndependentFromCollisionBounds()
    {
        await using var runtime = CreateRuntime("A", _ => new GlyphRecord(
            65,
            ReadOnlyMemory<byte>.Empty,
            10,
            12,
            10,
            12,
            -2,
            9,
            14));
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);
        var glyph = Assert.Single(candidate.Layout.Glyphs);
        Assert.Equal(-7, glyph.BaselineX, 10);
        Assert.Equal(-17, glyph.BaselineY, 10);
        Assert.Equal(new CollisionBounds(-9, -26, 7, 12), candidate.Layout.UnrotatedBounds);
        Assert.Equal(18, candidate.Candidate.CollisionBounds.Right - candidate.Candidate.CollisionBounds.Left, 10);
        Assert.Equal(28, candidate.Candidate.CollisionBounds.Bottom - candidate.Candidate.CollisionBounds.Top, 10);
    }

    [Fact]
    public async Task PrepareFrame_UsesHardLfAndCrWithoutRequestingTheirGlyphs()
    {
        var lookedUp = new List<int>();
        var ensured = new List<int>();
        await using var runtime = CreateRuntimeFromStyle(StyleJson("A\nA", ""), codePoint =>
        {
            lookedUp.Add(codePoint);
            return new GlyphRecord((uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8);
        }, (_, codePoint) =>
        {
            ensured.Add(codePoint);
            return GlyphEnsureResult.Accepted;
        });
        using var prepared = Prepare(runtime, "A\nA");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(2, candidate.Layout.Glyphs.Count);
        Assert.Equal(new[] { 0, 1 }, candidate.Layout.Glyphs.Select(glyph => glyph.LineIndex));
        Assert.DoesNotContain(0x000A, lookedUp);
        Assert.DoesNotContain(0x000A, ensured);

        lookedUp.Clear();
        await runtime.DisposeAsync();
        await using var crRuntime = CreateRuntime("A\rA", codePoint =>
        {
            lookedUp.Add(codePoint);
            return new GlyphRecord((uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8);
        });
        using var crPrepared = Prepare(crRuntime, "A\rA");
        var crCandidate = Assert.Single(new PointLabelCandidatePlanner(crRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(crPrepared, new TilePlacement(crPrepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal([0, 1], crCandidate.Layout.Glyphs.Select(g => g.LineIndex));
        Assert.DoesNotContain(0x000D, lookedUp);
    }

    [Fact]
    public async Task PrepareFrame_WrapsAtSpacesAndRetainsEmptyLineHeight()
    {
        var style = StyleJson("A A", "", textMaxWidthJson: "0.9");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A A");
        var wrapped = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(2, wrapped.Layout.LineWidths.Count);
        Assert.Equal(2, wrapped.Layout.Glyphs.Count);
        Assert.Equal(new[] { 0, 1 }, wrapped.Layout.Glyphs.Select(glyph => glyph.LineIndex));

        await runtime.DisposeAsync();
        await using var emptyRuntime = CreateRuntime("\n");
        using var emptyPrepared = Prepare(emptyRuntime, "\n");
        var empty = Assert.Single(new PointLabelCandidatePlanner(emptyRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(emptyPrepared, new TilePlacement(emptyPrepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Empty(empty.Layout.Glyphs);
        Assert.Single(empty.Layout.LineWidths);
        Assert.Equal(24, empty.Layout.LineAdvance);
    }

    [Fact]
    public async Task PrepareFrame_BalancesWordsAndPreservesSpaceOnlyLfLines()
    {
        var style = StyleJson("A BC D\n \nA", "", textMaxWidthJson: "0.7");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A BC D\n \nA");

        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);

        Assert.Equal(5, candidate.Layout.LineWidths.Count);
        Assert.Equal(new[] { 0, 1, 1, 2, 4 }, candidate.Layout.Glyphs.Select(glyph => glyph.LineIndex));
        Assert.Equal(new[] { "A", "BC", "D", "A" }, candidate.Layout.Glyphs
            .GroupBy(glyph => glyph.LineIndex)
            .OrderBy(group => group.Key)
            .Select(group => new string(group.Select(glyph => (char)glyph.CodePoint).ToArray())));
        Assert.Equal(0, candidate.Layout.LineWidths[3]);
    }

    [Theory]
    [InlineData("center")]
    [InlineData("top")]
    [InlineData("bottom")]
    [InlineData("left")]
    [InlineData("right")]
    [InlineData("top-left")]
    [InlineData("top-right")]
    [InlineData("bottom-left")]
    [InlineData("bottom-right")]
    public async Task PrepareFrame_AcceptsAllAnchorShapesAndAppliesRotationOffsetPadding(string anchor)
    {
        var style = StyleJson(
            "A",
            "",
            extraLayout: $"\"text-anchor\":\"{anchor}\",\"text-offset\":[1,2],\"text-rotate\":90,\"text-padding\":3,\"text-rotation-alignment\":\"map\"");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0), bearing: 20)).Candidates);
        Assert.Equal(70, candidate.Layout.RotationDegreesScreen, precision: 10);
        Assert.True(double.IsFinite(candidate.Candidate.CollisionBounds.Left));
        Assert.True(candidate.Candidate.CollisionBounds.Right > candidate.Candidate.CollisionBounds.Left);
        var glyph = Assert.Single(candidate.Layout.Glyphs);
        if (anchor == "top-left") Assert.Equal(24, glyph.BaselineX, precision: 10);
        if (anchor == "center") Assert.Equal(20, glyph.BaselineX, precision: 10);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareFrame_SkipsWhenAnyGlyphIsNotReadyWithoutWaiting()
    {
        var calls = 0;
        await using var runtime = CreateRuntime("AB", codePoint =>
        {
            Interlocked.Increment(ref calls);
            return codePoint == 'B'
                ? null
                : new GlyphRecord((uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8);
        });
        using var prepared = Prepare(runtime, "AB");
        var task = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))));
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(result.Candidates);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task PrepareFrame_RetriesOneSuppressedRequestPerPreparedReference()
    {
        var calls = 0;
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("A", ""),
            glyphFactory: null,
            ensure: (_, _) => Interlocked.Increment(ref calls) == 1
                ? GlyphEnsureResult.SuppressedRetryRequired
                : GlyphEnsureResult.Accepted);
        using var prepared = Prepare(runtime, "A");
        var retryCalls = 0;
        var result = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            BeforeRetry = () => Interlocked.Increment(ref retryCalls),
        }).PrepareFrame(
            new[]
            {
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, -1)),
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 1)),
            },
            Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(0, result.RetryAttempts);
        // New demand is attempted once in the New pass.  A suppression moves
        // the identity to Retry for the next frame rather than being retried
        // synchronously in the same frame.
        Assert.Equal(1, calls);
        Assert.Equal(1, retryCalls);
    }

    [Fact]
    public async Task PrepareFrame_RecordsLineAndIconCapabilitiesOnceAndKeepsTextOnly()
    {
        var lineObserved = 0;
        var style = StyleJson("A", "marker", extraLayout: "\"symbol-placement\":\"line\"");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", geometry: new MvtLineGeometry(new[]
        {
            new[] { new TileLocalPoint(0, 0), new TileLocalPoint(10, 10) },
        }));

        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            DeferredPlacementEvaluated = _ => Interlocked.Increment(ref lineObserved),
        });
        var first = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
        var second = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));

        Assert.Empty(first.Candidates);
        Assert.Empty(second.Candidates);
        Assert.Equal(0, lineObserved);
        // S8b owns the straight-text line subset.  The icon-bearing line is
        // deferred without emitting the former S8 placement Unsupported
        // diagnostic; the later icon stage consumes it.
        Assert.DoesNotContain(
            runtime.Collector.GetSnapshot(),
            entry => entry.Diagnostic.Message == "LineString symbol placement is deferred to S8");
    }

    [Fact]
    public async Task PrepareFrame_VisitsBothDeferredLinePlacementBranchesWithStableDiagnostics()
    {
        const string style = "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":["
            + "{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"],\"icon-image\":\"line-icon\",\"symbol-placement\":\"line\"}},"
            + "{\"id\":\"point\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"],\"icon-image\":\"point-icon\",\"symbol-placement\":\"point\"}}]}";
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", geometry: new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(0, 0), new TileLocalPoint(10, 10) },
        }));
        var branches = new List<bool>();
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            DeferredBranchEvaluated = (_, isPoint) => branches.Add(isPoint),
        });
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        Assert.Empty(planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Empty(branches);
        var entries = runtime.Collector.GetSnapshot();
        Assert.Equal(2, entries.Count);
        var iconEntry = Assert.Single(
            entries,
            entry => entry.Diagnostic.JsonPath == "layers[0].layout.icon-image");
        Assert.Equal(StyleErrorCode.InvalidValue, iconEntry.Diagnostic.Code);
        Assert.Equal(DiagnosticDisposition.SkipLabel, iconEntry.Diagnostic.Disposition);
        Assert.DoesNotContain("line icon", iconEntry.Diagnostic.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, iconEntry.OccurrenceCount);
        var mismatchEntry = Assert.Single(
            entries,
            entry => entry.Diagnostic.JsonPath == "layers[1].layout.symbol-placement");
        Assert.Equal(StyleErrorCode.Unsupported, mismatchEntry.Diagnostic.Code);
        Assert.Equal(RecoveryScope.Feature, mismatchEntry.Diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLabel, mismatchEntry.Diagnostic.Disposition);
        Assert.Contains("requires symbol-placement=line", mismatchEntry.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(1, mismatchEntry.OccurrenceCount);
    }

    [Fact]
    public async Task PrepareFrame_ViewportYUsesNegativeCollisionSortAndPositiveDrawOrder()
    {
        var style = StyleJson("A", "", extraLayout: "\"symbol-z-order\":\"viewport-y\",\"text-allow-overlap\":true");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", anchor: new TileLocalPoint(2048, 2048));
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(PointLabelOrderMode.ViewportY, candidate.Layout.OrderMode);
        Assert.Equal(-candidate.Candidate.ScreenAnchor.Y, candidate.Candidate.SortKey);
        Assert.Equal(candidate.Candidate.ScreenAnchor.Y, candidate.Layout.ViewportYDrawOrder);
    }

    [Fact]
    public async Task PrepareFrame_ResolverLetsTheLowerScreenCandidateWinCollision()
    {
        await using var runtime = CreateRuntimeFromStyle(StyleJson("A", "", extraLayout: "\"symbol-z-order\":\"viewport-y\""));
        using var prepared = PreparePoints(runtime,
            new TileLocalPoint(2048, 2048),
            new TileLocalPoint(2048, 2050));
        var planner = new PointLabelCandidatePlanner(runtime);
        var candidates = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates;

        Assert.Equal(2, candidates.Count);
        Assert.True(candidates[0].Candidate.CollisionBounds.Intersects(candidates[1].Candidate.CollisionBounds));
        var resolved = LabelCandidateResolver.Resolve(
            candidates.Select(candidate => candidate.Candidate).ToArray(),
            new LabelCollisionIndex());

        var winner = Assert.Single(resolved).Candidate;
        var expected = candidates.MaxBy(candidate => candidate.Candidate.ScreenAnchor.Y)!.Candidate;
        Assert.Equal(expected.GroupId, winner.GroupId);
    }

    [Fact]
    public async Task PrepareFrame_AllowOverlapKeepsBothAndExposesPositiveDrawOrder()
    {
        var style = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-z-order\":\"viewport-y\",\"text-allow-overlap\":true");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = PreparePoints(runtime,
            new TileLocalPoint(2048, 2048),
            new TileLocalPoint(2048, 2050));
        var planner = new PointLabelCandidatePlanner(runtime);
        var candidates = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates;

        var resolved = LabelCandidateResolver.Resolve(
            candidates.Select(candidate => candidate.Candidate).ToArray(),
            new LabelCollisionIndex());
        Assert.Equal(2, resolved.Count);
        Assert.All(candidates, candidate =>
        {
            Assert.Equal(PointLabelOrderMode.ViewportY, candidate.Layout.OrderMode);
            Assert.Equal(candidate.Candidate.ScreenAnchor.Y, candidate.Layout.ViewportYDrawOrder);
        });

        var drawOrder = candidates
            .OrderBy(candidate => candidate.Layout.ViewportYDrawOrder)
            .Select(candidate => candidate.Layout.ViewportYDrawOrder!.Value)
            .ToArray();
        Assert.True(drawOrder[0] < drawOrder[1]);
    }

    [Theory]
    [InlineData("source", false, false, "Source")]
    [InlineData("source", true, false, "Source")]
    [InlineData("auto", false, true, "ViewportY")]
    [InlineData("auto", false, false, "Source")]
    [InlineData("auto", true, false, "Source")]
    [InlineData("viewport-y", true, true, "ViewportY")]
    [InlineData("viewport-y", true, false, "Source")]
    public async Task PrepareFrame_ResolvesEverySymbolZOrderDecisionRow(
        string zOrder,
        bool explicitSortKey,
        bool viewportCondition,
        string expectedMode)
    {
        var properties = viewportCondition
            ? "\"text-allow-overlap\":true"
            : "\"text-ignore-placement\":false,\"icon-ignore-placement\":false";
        var sort = explicitSortKey ? ",\"symbol-sort-key\":4" : string.Empty;
        var style = StyleJson("A", "", extraLayout: $"\"symbol-z-order\":\"{zOrder}\"{sort},{properties}");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(Enum.Parse<PointLabelOrderMode>(expectedMode), candidate.Layout.OrderMode);
        Assert.Equal(LabelRole.Text, candidate.Candidate.Role);
        Assert.Equal(0, candidate.Candidate.VariantId);
        Assert.Equal(0, candidate.Candidate.LayerIndex);
        Assert.Equal(new StableSourceLayerIdentity("src", "label"), candidate.Candidate.StableGroupOrderKey.SourceLayerIdentity);
        // Placement depends on z-order alone; drawing depends on canOverlap.
        Assert.Equal(zOrder == "viewport-y" ? -candidate.Candidate.ScreenAnchor.Y : (double?)null, candidate.Candidate.SortKey);
        if (expectedMode == nameof(PointLabelOrderMode.ViewportY))
        {
            Assert.Equal(candidate.Candidate.ScreenAnchor.Y, candidate.Layout.ViewportYDrawOrder);
        }
        else
        {
            Assert.Null(candidate.Layout.ViewportYDrawOrder);
        }
    }

    [Fact]
    public async Task PrepareFrame_PreservesCandidateIdentityFlagsSortAndPaintMetadata()
    {
        var style = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-sort-key\":7,\"symbol-z-order\":\"source\",\"text-optional\":true,\"text-allow-overlap\":true,\"text-ignore-placement\":true",
            paintJson: "{\"text-color\":\"#12345678\",\"text-opacity\":0.25,\"text-halo-color\":\"#90abcdef\",\"text-halo-width\":2,\"text-halo-blur\":3,\"icon-opacity\":0.5}");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);

        Assert.Equal("src", candidate.Layout.LabelIdentity.SourceId);
        Assert.Equal("label", candidate.Layout.LabelIdentity.StyleLayerId);
        Assert.Equal(prepared.Tile, candidate.Layout.LabelIdentity.Tile);
        Assert.Equal(new TilePlacement(prepared.Tile, 0), candidate.Layout.Placement);
        Assert.Equal(candidate.Candidate.GroupId, candidate.Layout.GroupId);
        Assert.Equal(0, candidate.Candidate.LayerIndex);
        Assert.Null(candidate.Candidate.SortKey);
        Assert.True(candidate.Candidate.Optional);
        Assert.True(candidate.Candidate.AllowOverlap);
        Assert.True(candidate.Candidate.IgnorePlacement);
        Assert.Equal(PointLabelOrderMode.Source, candidate.Layout.OrderMode);
        Assert.Null(candidate.Layout.ViewportYDrawOrder);
        Assert.Equal((byte)0x12, candidate.Layout.Color.R);
        Assert.Equal((byte)0x34, candidate.Layout.Color.G);
        Assert.Equal((byte)0x56, candidate.Layout.Color.B);
        Assert.Equal((byte)0x78, candidate.Layout.Color.A);
        Assert.Equal(0.25, candidate.Layout.Opacity);
        Assert.Equal((byte)0x90, candidate.Layout.HaloColor.R);
        Assert.Equal((byte)0xab, candidate.Layout.HaloColor.G);
        Assert.Equal((byte)0xcd, candidate.Layout.HaloColor.B);
        Assert.Equal((byte)0xef, candidate.Layout.HaloColor.A);
        Assert.Equal(2, candidate.Layout.HaloWidth);
        Assert.Equal(3, candidate.Layout.HaloBlur);
    }

    [Fact]
    public async Task PrepareFrame_IconOnlyWithoutSpriteRootIsUnavailableAndTextIconKeepsTextOnly()
    {
        await using var runtime = CreateRuntimeFromStyle(StyleJson("", "marker"));
        using var prepared = Prepare(runtime, "");
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Empty(planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Empty(planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0))).Candidates);
        var icon = Assert.Single(runtime.Collector.GetSnapshot(), entry =>
            entry.Diagnostic.JsonPath.EndsWith("layout.icon-image", StringComparison.Ordinal));
        Assert.Equal(StyleErrorCode.InvalidValue, icon.Diagnostic.Code);
        Assert.Equal(DiagnosticDisposition.SkipLabel, icon.Diagnostic.Disposition);
        Assert.Equal(RecoveryScope.Feature, icon.Diagnostic.Scope);
        Assert.Equal("The style does not define a sprite descriptor.", icon.Diagnostic.Message);
        Assert.Equal(1, icon.OccurrenceCount);

        await runtime.DisposeAsync();
        await using var mixedRuntime = CreateRuntimeFromStyle(StyleJson("A", "marker"));
        using var mixed = Prepare(mixedRuntime, "A");
        var mixedCandidates = new PointLabelCandidatePlanner(mixedRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(mixed, new TilePlacement(mixed.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates;
        Assert.Empty(mixedCandidates);
    }

    [Fact]
    public async Task PrepareFrame_CameraIconIsEvaluatedAtFrameZoomAndCapabilityIsSticky()
    {
        var style = StyleJson("A", "").Replace(
            "\"icon-image\":\"\"",
            "\"icon-image\":{\"stops\":[[0,\"marker\"],[10,\"marker-zoom\"]]}",
            StringComparison.Ordinal);
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var item = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Empty(planner.PrepareFrame(item, Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Empty(planner.PrepareFrame(item, Viewport(10, new WorldXY(0, 0))).Candidates);
        Assert.Contains(runtime.Collector.GetSnapshot(), entry =>
            entry.Diagnostic.JsonPath.EndsWith("layout.icon-image", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrepareFrame_SpriteReadyEmitsTextAndIconRolesWithSharedGroupIdentity()
    {
        var styleJson = StyleJson("A", "marker")
            .Replace("{\"version\":8,", "{\"version\":8,\"sprite\":\"opaque-sprite\",", StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(styleJson),
            new StyleBaseLocation("base"));
        var slice = new SpriteImageSlice(
            "marker",
            SpritePixelRatio.OneX,
            1,
            2,
            2,
            new byte[]
            {
                255, 0, 0, 255, 0, 255, 0, 255,
                0, 0, 255, 255, 255, 255, 255, 255,
            },
            isSdf: false);
        var atlasIdentity = new SpriteAtlasIdentity(
            new object(),
            context.Base,
            context.Style.Sprite!,
            SpritePixelRatio.OneX);
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
            EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(atlasIdentity),
            TryGetSprite = (_, name) => string.Equals(name, "marker", StringComparison.Ordinal) ? slice : null,
        };
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, "A");
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var text = Assert.Single(result.Candidates);
        var icon = Assert.Single(result.IconCandidates);
        Assert.Equal(text.Candidate.GroupId, icon.Candidate.GroupId);
        Assert.Equal(text.Candidate.VariantId, icon.Candidate.VariantId);
        Assert.Equal(text.Candidate.ScreenAnchor, icon.Candidate.ScreenAnchor);
        Assert.Equal((2.0, 2.0), (icon.Layout.WidthLogical, icon.Layout.HeightLogical));
        Assert.Equal("marker", icon.Layout.Name);
        Assert.Equal(SpritePixelRatio.OneX, icon.Layout.PixelRatio);
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("pending", false)]
    [InlineData("pending", true)]
    [InlineData("found", false)]
    [InlineData("disposed", false)]
    [InlineData("foreign", false)]
    public async Task PointIconLookupPreservesTextOnlyForMissingReadyName(string state, bool optional)
    {
        var json = StyleJson("A", "marker", extraLayout: $"\"icon-optional\":{optional.ToString().ToLowerInvariant()}")
            .Replace("{\"version\":8,", "{\"version\":8,\"sprite\":\"opaque-sprite\",", StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new PointIconAssets(state == "found");
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, cp) => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
            EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(
                new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, SpritePixelRatio.OneX)),
        };
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0),
            static () => { }, testHooks: hooks);
        if (state != "pending")
            Assert.Equal(SpriteLoadResultKind.Ready,
                (await runtime.SpriteManager!.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        using var prepared = Prepare(runtime, "A");
        if (state == "disposed") prepared.Dispose();
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var view = Viewport(0, new WorldXY(0, 0));
        if (state == "foreign")
        {
            await using var other = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { });
            Assert.Equal(SpriteLookupResult.Unavailable,
                other.LookupSprite(prepared, SpritePixelRatio.OneX, "marker", out _));
            Assert.Throws<ArgumentException>(() => new PointLabelCandidatePlanner(other).PrepareFrame(visible, view));
            return;
        }
        for (var repeat = 0; repeat < 3; repeat++)
        {
            var result = planner.PrepareFrame(visible, view);
            if (state is "missing" or "found" || state == "pending" && optional)
                Assert.Single(result.Candidates);
            else Assert.Empty(result.Candidates);
            if (state == "found") Assert.Single(result.IconCandidates);
            else Assert.Empty(result.IconCandidates);
        }
        var diagnostics = runtime.Collector.GetSnapshot();
        if (state == "missing")
        {
            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Diagnostic.Disposition);
            Assert.Contains("marker", diagnostic.Diagnostic.Message);
            Assert.Equal(1, diagnostic.OccurrenceCount);
        }
        else Assert.Empty(diagnostics);
        if (state == "disposed") Assert.Equal(SpriteLookupResult.Unavailable,
            runtime.LookupSprite(prepared, SpritePixelRatio.OneX, "marker", out _));
    }

    private sealed class PointIconAssets(bool found) : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Glyphs are supplied by the existing glyph hook.");
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(request.ArtifactKind == SpriteArtifactKind.Json
                ? Encoding.UTF8.GetBytes(found ? "{\"marker\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}" : "{}")
                : Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==")));
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesUsesTileLocalInverseAndNonDefaultExtent()
    {
        const uint extent = 1024;
        var style = StyleJson("A", "", extraLayout: "\"symbol-avoid-edges\":true");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var interior = Prepare(runtime, "A", anchor: new TileLocalPoint(extent / 2.0, extent / 2.0), extent: extent);
        var interiorPlacement = new TilePlacement(interior.Tile, 0);
        var interiorCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(extent / 2.0, extent / 2.0),
            new TileGeometryContext(interiorPlacement, extent));
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(interior, interiorPlacement) },
            Viewport(0, interiorCenter)).Candidates);

        using var edge = Prepare(runtime, "A", anchor: new TileLocalPoint(0, 0), extent: extent,
            tile: new TileId(1, 0, 0));
        var edgePlacement = new TilePlacement(edge.Tile, 0);
        var edgeCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(0, 0), new TileGeometryContext(edgePlacement, extent));
        Assert.Empty(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(edge, edgePlacement) },
            Viewport(0, edgeCenter)).Candidates);
    }

    [Theory]
    [InlineData(false, "viewport", 0.0, 4096u)]
    [InlineData(true, "viewport", 17.0, 1024u)]
    [InlineData(true, "map", 23.0, 1024u)]
    public async Task PrepareFrame_AvoidEdgesCombinesBearingRotationOffsetAndExtent(
        bool avoidEdges,
        string rotationAlignment,
        double bearing,
        uint extent)
    {
        var style = StyleJson(
            "A",
            "",
            extraLayout: $"\"symbol-avoid-edges\":{avoidEdges.ToString().ToLowerInvariant()},\"text-rotation-alignment\":\"{rotationAlignment}\",\"text-rotate\":31,\"text-offset\":[-0.25,-0.25],\"text-padding\":2");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var interior = Prepare(runtime, "A",
            anchor: new TileLocalPoint(extent / 2.0, extent / 2.0), extent: extent);
        var interiorPlacement = new TilePlacement(interior.Tile, 0);
        var interiorCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(extent / 2.0, extent / 2.0),
            new TileGeometryContext(interiorPlacement, extent));
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(interior, interiorPlacement) },
            Viewport(0, interiorCenter, bearing)).Candidates);

        using var edge = Prepare(runtime, "A", anchor: new TileLocalPoint(0, 0), extent: extent,
            tile: new TileId(1, 0, 0));
        var edgePlacement = new TilePlacement(edge.Tile, 0);
        var edgeCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(0, 0), new TileGeometryContext(edgePlacement, extent));
        var edgeCandidates = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(edge, edgePlacement) },
            Viewport(0, edgeCenter, bearing)).Candidates;
        if (avoidEdges)
        {
            Assert.Empty(edgeCandidates);
        }
        else
        {
            Assert.Single(edgeCandidates);
        }
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesRotationThresholdUsesAllRotatedCorners()
    {
        const uint extent = 1024;
        const double edgeX = 16;
        const double edgeY = 512;
        var anchor = new TileLocalPoint(edgeX, edgeY);
        var style = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-rotation-alignment\":\"viewport\",\"text-rotate\":0");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", anchor: anchor, extent: extent);
        var placement = new TilePlacement(prepared.Tile, 0);
        var center = TileGrid.TileLocalToWorld(anchor, new TileGeometryContext(placement, extent));
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, center, bearing: 0)).Candidates);

        var rotatedStyle = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-rotation-alignment\":\"viewport\",\"text-rotate\":30");
        await using var rotatedRuntime = CreateRuntimeFromStyle(rotatedStyle);
        using var rotated = Prepare(rotatedRuntime, "A", anchor: anchor, extent: extent);
        var rotatedPlacement = new TilePlacement(rotated.Tile, 0);
        var rotatedCenter = TileGrid.TileLocalToWorld(anchor, new TileGeometryContext(rotatedPlacement, extent));
        Assert.Empty(new PointLabelCandidatePlanner(rotatedRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(rotated, rotatedPlacement) },
            Viewport(0, rotatedCenter, bearing: 0)).Candidates);
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesMapBearingThresholdUsesBearingInRotation()
    {
        const uint extent = 1024;
        var anchor = new TileLocalPoint(16, 512);
        var style = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-rotation-alignment\":\"map\",\"text-rotate\":0");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", anchor: anchor, extent: extent);
        var placement = new TilePlacement(prepared.Tile, 0);
        var center = TileGrid.TileLocalToWorld(anchor, new TileGeometryContext(placement, extent));
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, center, bearing: 0)).Candidates);
        Assert.Empty(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, center, bearing: 30)).Candidates);

        var observableStyle = StyleJson(
            "A",
            "",
            extraLayout: "\"text-rotation-alignment\":\"map\",\"text-rotate\":0");
        await using var observableRuntime = CreateRuntimeFromStyle(observableStyle);
        using var observable = Prepare(observableRuntime, "A", anchor: new TileLocalPoint(512, 512), extent: extent);
        var observablePlacement = new TilePlacement(observable.Tile, 0);
        var observableCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(512, 512), new TileGeometryContext(observablePlacement, extent));
        var observableCandidate = Assert.Single(new PointLabelCandidatePlanner(observableRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(observable, observablePlacement) },
            Viewport(0, observableCenter, bearing: 30)).Candidates);
        Assert.Equal(-30, observableCandidate.Layout.RotationDegreesScreen, precision: 10);
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesOffsetThresholdUsesOffsetWithoutChangingGeometry()
    {
        const uint extent = 1024;
        var anchor = new TileLocalPoint(16, 512);
        var noOffsetStyle = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-offset\":[0,0]");
        await using var noOffsetRuntime = CreateRuntimeFromStyle(noOffsetStyle);
        using var noOffset = Prepare(noOffsetRuntime, "A", anchor: anchor, extent: extent);
        var noOffsetPlacement = new TilePlacement(noOffset.Tile, 0);
        var noOffsetCenter = TileGrid.TileLocalToWorld(anchor,
            new TileGeometryContext(noOffsetPlacement, extent));
        Assert.Single(new PointLabelCandidatePlanner(noOffsetRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(noOffset, noOffsetPlacement) },
            Viewport(0, noOffsetCenter)).Candidates);

        var offsetStyle = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-offset\":[-0.5,0]");
        await using var offsetRuntime = CreateRuntimeFromStyle(offsetStyle);
        using var offset = Prepare(offsetRuntime, "A", anchor: anchor, extent: extent);
        var offsetPlacement = new TilePlacement(offset.Tile, 0);
        var offsetCenter = TileGrid.TileLocalToWorld(anchor,
            new TileGeometryContext(offsetPlacement, extent));
        Assert.Empty(new PointLabelCandidatePlanner(offsetRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(offset, offsetPlacement) },
            Viewport(0, offsetCenter)).Candidates);
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesThresholdUsesThePreparedExtent()
    {
        const uint extent = 1024;
        var anchor = new TileLocalPoint(16, 512);
        var style = StyleJson("A", "", extraLayout: "\"symbol-avoid-edges\":true");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", anchor: anchor, extent: extent);
        var placement = new TilePlacement(prepared.Tile, 0);
        var center = TileGrid.TileLocalToWorld(anchor, new TileGeometryContext(placement, extent));

        Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, center)).Candidates);
    }

    [Fact]
    public async Task PrepareFrame_IsPermutationInvariantAndSnapshotsLayoutCollections()
    {
        var sharedGlyph = new GlyphRecord(65, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8);
        await using var runtime = CreateRuntime("A", _ => sharedGlyph);
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        var firstItem = new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0));
        var secondItem = new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0));
        var planner = new PointLabelCandidatePlanner(runtime);
        var ordered = planner.PrepareFrame(new[] { secondItem, firstItem }, Viewport(0, new WorldXY(0, 0)));
        var reversed = planner.PrepareFrame(new[] { firstItem, secondItem }, Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(
            ordered.Candidates.Select(candidate => candidate.Candidate.GroupId),
            reversed.Candidates.Select(candidate => candidate.Candidate.GroupId));
        Assert.All(ordered.Candidates, candidate =>
        {
            Assert.Same(sharedGlyph, Assert.Single(candidate.Layout.Glyphs).Glyph);
            var glyphs = Assert.IsAssignableFrom<IList<PositionedGlyph>>(candidate.Layout.Glyphs);
            Assert.Throws<NotSupportedException>(() => glyphs.Add(Assert.Single(candidate.Layout.Glyphs)));
        });
    }

    [Fact]
    public async Task PrepareFrame_CapabilityLedgerIsBoundedAndClearedOnDispose()
    {
        var style = StyleJson("A", "marker", extraLayout: "\"symbol-placement\":\"line\"");
        await using var runtime = CreateRuntimeFromStyle(style);
        var line = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(0, 0), new TileLocalPoint(10, 10) },
        });
        var secondLine = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(20, 20), new TileLocalPoint(30, 30) },
        });
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, line, new Dictionary<string, MvtValue>()),
                    new DecodedFeature(null, secondLine, new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));
        var placement = new TilePlacement(prepared.Tile, 0);
        var planner = new PointLabelCandidatePlanner(runtime);
        planner.PrepareFrame(new[] { new VisiblePreparedSymbolTile(prepared, placement) }, Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(2, prepared.CapabilityLedgerCount);
        Assert.Equal(2, runtime.Collector.GetSnapshot().Count);
        Assert.True(prepared.CapabilityLedgerCount <= (prepared.Labels.Count + prepared.DeferredSymbols.Count) * 2);
        prepared.Dispose();
        Assert.Equal(0, prepared.CapabilityLedgerCount);
    }

    [OptInEnvironmentFact("MOSAICA_STYLE_FIXTURE")]
    public async Task PrepareFrame_FixtureGateCoversAllSymbolZOrderAndRuntimeCandidates()
    {
        var path = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        Assert.True(File.Exists(path));

        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var symbolLayers = document.RootElement.GetProperty("layers")
            .EnumerateArray()
            .Where(layer => layer.TryGetProperty("type", out var type)
                && type.GetString() == "symbol")
            .ToArray();
        Assert.Equal(45, symbolLayers.Length);
        Assert.Equal(45, symbolLayers.Count(layer =>
            !layer.GetProperty("layout").TryGetProperty("symbol-z-order", out _)));
        Assert.Equal(0, symbolLayers.Count(layer =>
            layer.GetProperty("layout").TryGetProperty("symbol-sort-key", out _)));
        Assert.Equal(2, symbolLayers.Count(layer =>
            layer.GetProperty("layout").TryGetProperty("text-allow-overlap", out var text)
                && text.ValueKind == JsonValueKind.True
            || layer.GetProperty("layout").TryGetProperty("icon-allow-overlap", out var icon)
                && icon.ValueKind == JsonValueKind.True));
        Assert.Equal(43, symbolLayers.Count(layer =>
            !(layer.GetProperty("layout").TryGetProperty("text-allow-overlap", out var text)
                && text.ValueKind == JsonValueKind.True)
            && !(layer.GetProperty("layout").TryGetProperty("icon-allow-overlap", out var icon)
                && icon.ValueKind == JsonValueKind.True)));

        await using var runtime = CreateRuntimeFromContext(
            StyleDocumentContext.Load(File.ReadAllBytes(path), new StyleBaseLocation("fixture")));
        var evaluateSymbol = typeof(CompiledLayer).GetMethod(
            "EvaluateSymbol",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("CompiledLayer.EvaluateSymbol seam is missing.");
        var typedFlags = runtime.Style.Layers
            .Where(layer => layer.Type == StyleLayerType.Symbol)
            .Select(layer =>
            {
                var evaluated = evaluateSymbol.Invoke(
                    layer,
                    new object[] { new StyleEvaluationContext(10, null) })
                    ?? throw new InvalidOperationException("EvaluateSymbol returned null.");
                var evaluatedType = evaluated.GetType();
                return new
                {
                    layer.Id,
                    TextAllowOverlap = (bool)evaluatedType.GetProperty(
                        "TextAllowOverlap", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(evaluated)!,
                    TextIgnorePlacement = (bool)evaluatedType.GetProperty(
                        "TextIgnorePlacement", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(evaluated)!,
                    IconAllowOverlap = (bool)evaluatedType.GetProperty(
                        "IconAllowOverlap", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(evaluated)!,
                    IconIgnorePlacement = (bool)evaluatedType.GetProperty(
                        "IconIgnorePlacement", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(evaluated)!,
                };
            })
            .ToArray();
        Assert.Equal(45, typedFlags.Length);
        // Fixture facts: 43 layers disallow overlap and do not ignore placement;
        // two allow overlap. These flags select drawing order, not auto placement.
        Assert.Equal(43, typedFlags.Count(flags =>
            !flags.TextAllowOverlap
            && !flags.IconAllowOverlap
            && !flags.TextIgnorePlacement));
        Assert.Equal(43, typedFlags.Count(flags =>
            !flags.TextAllowOverlap
            && !flags.IconAllowOverlap
            && !flags.IconIgnorePlacement));
        Assert.Equal(2, typedFlags.Count(flags =>
            flags.TextAllowOverlap || flags.IconAllowOverlap
                || flags.TextIgnorePlacement || flags.IconIgnorePlacement));

        var pointFeature = new DecodedFeature(
            null,
            new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) }),
            new Dictionary<string, MvtValue>
            {
                ["name"] = MvtValue.FromString("Fixture name"),
            });
        using var pointPrepared = runtime.PrepareTile(
            "openmaptiles",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("water_name", 2, 4096, new[] { pointFeature }),
            }),
            new TileContentRevision(1));
        var planner = new PointLabelCandidatePlanner(runtime);
        var pointCandidates = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(pointPrepared, new TilePlacement(pointPrepared.Tile, 0)) },
            Viewport(10, new WorldXY(0, 0))).Candidates;
        Assert.NotEmpty(pointCandidates);
        Assert.Contains(pointCandidates, candidate => candidate.Layout.Text == "Fixture name");
        // auto places in source order; without canOverlap it also draws in source order.
        Assert.All(pointCandidates, candidate =>
        {
            Assert.Equal(PointLabelOrderMode.Source, candidate.Layout.OrderMode);
            Assert.Null(candidate.Candidate.SortKey);
            Assert.False(candidate.Candidate.ViewportYPlacement);
            Assert.Null(candidate.Layout.ViewportYDrawOrder);
        });

        var lineGeometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(100, 100), new TileLocalPoint(200, 200) },
        });
        var lineFeatures = new[]
        {
            new DecodedFeature(null, lineGeometry, new Dictionary<string, MvtValue>
            {
                ["ref"] = MvtValue.FromString("12"),
                ["ref_length"] = MvtValue.FromDouble(2),
                ["network"] = MvtValue.FromString("local"),
            }),
            new DecodedFeature(null, lineGeometry, new Dictionary<string, MvtValue>
            {
                ["ref"] = MvtValue.FromString("34"),
                ["ref_length"] = MvtValue.FromDouble(2),
                ["network"] = MvtValue.FromString("local"),
            }),
        };
        using var linePrepared = runtime.PrepareTile(
            "openmaptiles",
            new TileId(1, 0, 1),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("transportation_name", 2, 4096, lineFeatures),
            }),
            new TileContentRevision(1));
        // ref_length=2, LineString, network=local matches highway-shield.
        // At display z10 the fixture evaluates symbol-placement to point.
        // Current Mosaica does not support LineString + point: it emits a
        // placement-mismatch diagnostic and no candidate (MapLibre anchors
        // each line at its first point). This section pins that existing
        // limitation and one-time diagnostics, not MapLibre-equivalent behavior.
        Assert.Equal(2, linePrepared.Labels.Count);
        Assert.All(linePrepared.Labels, label =>
        {
            Assert.Equal("highway-shield", label.Layer.Id);
            Assert.Equal("road_2", label.Icon!.Image);
        });
        Assert.Equal(new[] { "12", "34" }, linePrepared.Labels.Select(label => label.Text!.ResolvedText));
        Assert.Empty(linePrepared.DeferredSymbols);
        var linePlacement = new TilePlacement(linePrepared.Tile, 0);
        var first = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(linePrepared, linePlacement) },
            Viewport(10, new WorldXY(0, 0)));
        var before = runtime.Collector.GetSnapshot()
            .Where(entry => entry.Diagnostic.Message == "LineString geometry requires symbol-placement=line")
            .ToArray();
        var second = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(linePrepared, linePlacement) },
            Viewport(10, new WorldXY(0, 0)));
        var after = runtime.Collector.GetSnapshot()
            .Where(entry => entry.Diagnostic.Message == "LineString geometry requires symbol-placement=line")
            .ToArray();

        Assert.Empty(first.Candidates);
        Assert.Empty(second.Candidates);
        Assert.Equal(2, before.Length);
        Assert.Equal(2, after.Length);
        Assert.Equal(before.Select(entry => (entry.Diagnostic, entry.OccurrenceCount)),
            after.Select(entry => (entry.Diagnostic, entry.OccurrenceCount)));
        Assert.Equal(2, linePrepared.CapabilityLedgerCount);
    }

    [Fact]
    public async Task PrepareFrame_DisposedPreparedIsFrameSafeAndForeignOrDuplicateIsRejected()
    {
        await using var runtime = CreateRuntime("A");
        using var prepared = Prepare(runtime, "A");
        prepared.Dispose();
        var placement = new TilePlacement(prepared.Tile, 0);
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, new WorldXY(0, 0)));
        Assert.Empty(result.Candidates);

        using var live = Prepare(runtime, "A");
        var visible = new[] { new VisiblePreparedSymbolTile(live, placement) };
        Assert.Throws<ArgumentException>(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            visible.Append(visible[0]).ToArray(), Viewport(0, new WorldXY(0, 0))));

        Assert.Throws<ArgumentException>(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(live, new TilePlacement(new TileId(1, 0, 0), 0)) },
            Viewport(0, new WorldXY(0, 0))));

        await using var otherRuntime = CreateRuntime("A");
        using var foreign = Prepare(otherRuntime, "A");
        Assert.Throws<ArgumentException>(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(foreign, new TilePlacement(foreign.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))));
    }

    [Fact]
    public async Task PrepareFrame_DisposalBarrierDropsOnlyTheDisposedPreparedOwner()
    {
        await using var runtime = CreateRuntime("A");
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        var firstItem = new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0));
        var secondItem = new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0));
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            BeforePreparedCandidateCommit = prepared =>
            {
                if (ReferenceEquals(prepared, first)) first.Dispose();
            },
        });
        var result = planner.PrepareFrame(new[] { firstItem, secondItem }, Viewport(0, new WorldXY(0, 0)));
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(second.Tile, candidate.Candidate.StableGroupOrderKey.TilePlacement.Tile);
    }

    [Fact]
    public async Task PrepareFrame_GroupIdUsesUtf8LengthPrefixesForOpaqueIdentity()
    {
        var style = StyleJson("A", "").Replace("\"id\":\"label\"", "\"id\":\"a:b日本\"", StringComparison.Ordinal);
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        var byteLength = Encoding.UTF8.GetByteCount("a:b日本").ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.StartsWith("15;", candidate.Candidate.GroupId, StringComparison.Ordinal);
        Assert.Contains($"{byteLength}:a:b日本", candidate.Candidate.GroupId, StringComparison.Ordinal);
        Assert.Equal(LabelRole.Text, candidate.Candidate.Role);
        Assert.Equal(0, candidate.Candidate.VariantId);
        Assert.Equal(0, candidate.Candidate.LayerIndex);
    }

    private static SymbolPreparationRuntime CreateRuntime(
        string text,
        Func<int, GlyphRecord?>? glyphFactory = null,
        IRuntimeDiagnosticSink? sink = null)
    {
        var style = StyleJson(text, "");
        return CreateRuntimeFromStyle(style, glyphFactory, sink: sink);
    }

    private static SymbolPreparationRuntime CreateRuntimeFromStyle(
        string styleJson,
        Func<int, GlyphRecord?>? glyphFactory = null,
        Func<IReadOnlyList<string>, int, GlyphEnsureResult>? ensure = null,
        IRuntimeDiagnosticSink? sink = null)
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(styleJson), new StyleBaseLocation("base"));
        return CreateRuntimeFromContext(context, glyphFactory, ensure, sink);
    }

    private static SymbolPreparationRuntime CreateRuntimeWithHooks(
        string styleJson,
        SymbolPreparationRuntimeTestHooks hooks,
        GlyphAssetManagerOptions? options = null,
        IRuntimeDiagnosticSink? sink = null)
    {
        ArgumentNullException.ThrowIfNull(hooks);
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(styleJson),
            new StyleBaseLocation("base"));
        return new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            sink: sink,
            options: options,
            testHooks: hooks);
    }

    private static SymbolPreparationRuntime CreateRuntimeFromContext(
        StyleDocumentContext context,
        Func<int, GlyphRecord?>? glyphFactory = null,
        Func<IReadOnlyList<string>, int, GlyphEnsureResult>? ensure = null,
        IRuntimeDiagnosticSink? sink = null)
    {
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = ensure ?? ((_, _) => GlyphEnsureResult.Accepted),
            TryGetGlyph = (_, codePoint) => glyphFactory is null
                ? new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8)
                : glyphFactory(codePoint),
        };
        var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            sink: sink,
            testHooks: hooks);
        return runtime;
    }

    private static PreparedSymbolTileData PreparePoints(
        SymbolPreparationRuntime runtime,
        params TileLocalPoint[] anchors)
    {
        var features = anchors
            .Select(anchor => new DecodedFeature(
                null,
                new MvtPointGeometry(new[] { anchor }),
                new Dictionary<string, MvtValue>()))
            .ToArray();
        return runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, features),
            }),
            new TileContentRevision(1));
    }

    private static PreparedSymbolTileData Prepare(
        SymbolPreparationRuntime runtime,
        string text,
        IReadOnlyDictionary<string, MvtValue>? properties = null,
        MvtGeometry? geometry = null,
        TileLocalPoint? anchor = null,
        TileId? tile = null,
        TileContentRevision? contentRevision = null,
        uint extent = 4096,
        string sourceId = "src")
    {
        var feature = new DecodedFeature(
            null,
            geometry ?? new MvtPointGeometry(new[] { anchor ?? new TileLocalPoint(2048, 2048) }),
            properties ?? new Dictionary<string, MvtValue>());
        return runtime.PrepareTile(
            sourceId,
            tile ?? new TileId(0, 0, 0),
            new DecodedVectorTile(new[] { new DecodedLayer("roads", 2, extent, new[] { feature }) }),
            contentRevision ?? new TileContentRevision(1));
    }

    private static PreparedSymbolTileData ManualWorkingSetTile(
        object ownerToken,
        CompiledLayer layer,
        TileId tile,
        string text,
        int codePoint,
        string styleLayerId,
        string sourceId = "src",
        string sourceLayer = "roads",
        int featureStableOrdinal = 0,
        int labelInstanceOrdinal = 0,
        long styleRevision = 1,
        TileContentRevision? contentRevision = null)
    {
        ArgumentNullException.ThrowIfNull(ownerToken);
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLayer);
        var effectiveContentRevision = contentRevision ?? new TileContentRevision(1);
        var request = new PreparedGlyphRequest(
            ["A"],
            GlyphAssetManager.GenerateRange(codePoint),
            codePoint);
        var feature = new DecodedFeature(
            null,
            new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) }),
            new Dictionary<string, MvtValue>());
        var identity = new PreparedLabelIdentity(
            sourceId,
            tile,
            effectiveContentRevision,
            styleRevision,
            styleLayerId,
            0,
            sourceLayer,
            featureStableOrdinal,
            labelInstanceOrdinal);
        var label = new PreparedLabelData(
            identity,
            layer,
            feature,
            new TileLocalPoint(2048, 2048),
            4096,
            new PreparedTextData(
                text,
                new[] { codePoint },
                ["A"],
                [request]),
            PreparedIconValue.None);
        return new PreparedSymbolTileData(
            sourceId,
            tile,
            effectiveContentRevision,
            styleRevision,
            [label],
            [request],
            ownerToken: ownerToken);
    }

    private static PreparedSymbolTileData PrepareTransitionTile(SymbolPreparationRuntime runtime)
    {
        var specs = new[]
        {
            ("A", 0x41, "low", new TileLocalPoint(512, 512)),
            ("Ā", 0x100, "low", new TileLocalPoint(1024, 1024)),
            ("Ȁ", 0x200, "low", new TileLocalPoint(1536, 1536)),
            (char.ConvertFromUtf32(0x300), 0x300, "high", new TileLocalPoint(512, 512)),
            (char.ConvertFromUtf32(0x400), 0x400, "high", new TileLocalPoint(1024, 1024)),
            (char.ConvertFromUtf32(0x500), 0x500, "high", new TileLocalPoint(1536, 1536)),
        };
        var features = specs
            .Select(spec => new DecodedFeature(
                null,
                new MvtPointGeometry(new[] { spec.Item4 }),
                new Dictionary<string, MvtValue>
                {
                    ["kind"] = MvtValue.FromString(spec.Item3),
                    ["name"] = MvtValue.FromString(spec.Item1),
                }))
            .ToArray();
        return runtime.PrepareTile(
            "src",
            new TileId(1, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, features),
            }),
            new TileContentRevision(1));
    }

    private static PreparedSymbolTileData PrepareMany(
        SymbolPreparationRuntime runtime,
        int count,
        TileContentRevision contentRevision)
    {
        var features = Enumerable.Range(0, count)
            .Select(index =>
            {
                var codePoint = 65 + (index * 256);
                if (codePoint is >= 0xD800 and <= 0xDFFF) codePoint += 0x800;
                return new DecodedFeature(
                    null,
                    new MvtPointGeometry(new[] { new TileLocalPoint(2048 + (index % 16), 2048 + (index / 16)) }),
                    new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString(char.ConvertFromUtf32(codePoint)),
                    });
            })
            .ToArray();
        return runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, features),
            }),
            contentRevision);
    }

    private static PointLabelFrameResult RunHostedFrame(
        PointLabelCandidatePlanner planner,
        PreparedSymbolTileData prepared,
        LabelPathDiagnosticCollector collector,
        ViewportSnapshot viewport,
        long generation)
    {
        var frame = HostingFrameId.Create(generation, 1, 1, viewport);
        using var presentation = collector.BeginPresentation(frame);
        var result = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            viewport,
            frame);
        presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
        return result;
    }

    private static ViewportSnapshot Viewport(double zoom, WorldXY center, double bearing = 0) => new(
        new CameraState(center, zoom, bearing, Insets.Zero),
        new ViewportMetrics(new SizeD(512, 512), 1));

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Condition was not reached.");
            await Task.Delay(10);
        }
    }

    private static CollisionBounds ExpectedLogicalBounds(
        string anchor,
        double width,
        double height,
        double textSize,
        double offsetXEm,
        double offsetYEm,
        double rotation,
        double padding,
        ScreenPoint screenAnchor)
    {
        var (anchorX, anchorY) = AnchorOffsetFor(anchor, width, height);
        var offsetX = offsetXEm * textSize;
        var offsetY = offsetYEm * textSize;
        var radians = rotation * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        foreach (var (x, y) in new[] { (0.0, 0.0), (width, 0.0), (width, height), (0.0, height) })
        {
            var localX = x + anchorX + offsetX;
            var localY = y + anchorY + offsetY;
            var rotatedX = cos * localX - sin * localY;
            var rotatedY = sin * localX + cos * localY;
            minX = Math.Min(minX, rotatedX);
            minY = Math.Min(minY, rotatedY);
            maxX = Math.Max(maxX, rotatedX);
            maxY = Math.Max(maxY, rotatedY);
        }

        return new CollisionBounds(
            screenAnchor.X + minX - padding,
            screenAnchor.Y + minY - padding,
            screenAnchor.X + maxX + padding,
            screenAnchor.Y + maxY + padding);
    }

    private static CollisionBounds ExpectedOldBitmapBounds(
        PointTextCandidate candidate,
        string anchor,
        double textSize,
        double offsetXEm,
        double offsetYEm,
        double rotation,
        double padding)
    {
        var raw = candidate.Layout.UnrotatedBounds
            ?? throw new InvalidOperationException("Draw bounds were not recorded.");
        var width = raw.Right - raw.Left;
        var height = raw.Bottom - raw.Top;
        var (anchorX, anchorY) = AnchorOffsetFor(anchor, width, height);
        var offsetX = offsetXEm * textSize;
        var offsetY = offsetYEm * textSize;
        var radians = rotation * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        foreach (var (x, y) in new[] { (0.0, 0.0), (width, 0.0), (width, height), (0.0, height) })
        {
            var localX = x + anchorX + offsetX;
            var localY = y + anchorY + offsetY;
            var rotatedX = cos * localX - sin * localY;
            var rotatedY = sin * localX + cos * localY;
            minX = Math.Min(minX, rotatedX);
            minY = Math.Min(minY, rotatedY);
            maxX = Math.Max(maxX, rotatedX);
            maxY = Math.Max(maxY, rotatedY);
        }

        return new CollisionBounds(
            candidate.Candidate.ScreenAnchor.X + minX - padding,
            candidate.Candidate.ScreenAnchor.Y + minY - padding,
            candidate.Candidate.ScreenAnchor.X + maxX + padding,
            candidate.Candidate.ScreenAnchor.Y + maxY + padding);
    }

    private static (double X, double Y) AnchorOffsetFor(string anchor, double width, double height) =>
        anchor switch
        {
            "center" => (-width / 2.0, -height / 2.0),
            "top" => (-width / 2.0, 0.0),
            "bottom" => (-width / 2.0, -height),
            "left" => (0.0, -height / 2.0),
            "right" => (-width, -height / 2.0),
            "top-left" => (0.0, 0.0),
            "top-right" => (-width, 0.0),
            "bottom-left" => (0.0, -height),
            "bottom-right" => (-width, -height),
            _ => throw new ArgumentOutOfRangeException(nameof(anchor), anchor, "Unknown anchor."),
        };

    private static void AssertBoundsEqual(CollisionBounds expected, CollisionBounds actual)
    {
        Assert.Equal(expected.Left, actual.Left, 10);
        Assert.Equal(expected.Top, actual.Top, 10);
        Assert.Equal(expected.Right, actual.Right, 10);
        Assert.Equal(expected.Bottom, actual.Bottom, 10);
    }

    private static string D5StationStyle()
    {
        static string Layer(
            string id,
            string sourceLayer,
            string text,
            string properties) => string.Concat(
            "{\"id\":", JsonSerializer.Serialize(id),
            ",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":", JsonSerializer.Serialize(sourceLayer),
            ",\"layout\":{\"text-field\":", JsonSerializer.Serialize(text),
            ",\"text-font\":[\"A\"],\"text-size\":16,\"icon-image\":\"\",", properties, "}}");

        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            Layer("poi_transit", "poi_transit", "摂津富田", "\"text-line-height\":2,\"text-anchor\":\"left\",\"text-offset\":[1,0],\"text-padding\":2"),
            ",",
            Layer("place_other", "place_other", "桜ケ丘北町", "\"text-letter-spacing\":0.1"),
            "]}");
    }

    private static string StyleJson(
        string text,
            string icon,
            string extraLayout = "",
        string? textSizeJson = null,
        string? textMaxWidthJson = null,
        string? paintJson = null)
    {
        var textJson = JsonSerializer.Serialize(text);
        var iconJson = JsonSerializer.Serialize(icon);
        textSizeJson ??= "24";
        textMaxWidthJson ??= "0";
        var paint = string.IsNullOrWhiteSpace(paintJson) ? string.Empty : ",\"paint\":" + paintJson;
        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            "{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"text-field\":", textJson,
            ",\"text-font\":[\"A\"],\"text-size\":", textSizeJson, ",\"text-line-height\":1,\"text-max-width\":", textMaxWidthJson, ",\"icon-image\":",
            iconJson,
            string.IsNullOrEmpty(extraLayout) ? "" : "," + extraLayout,
            "}", paint, "}]}" );
    }

    private static string WorkingSetComparatorStyle()
    {
        static string Layer(string id, string? sortKey) => string.Concat(
            "{\"id\":", JsonSerializer.Serialize(id),
            ",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"],\"text-size\":16,",
            "\"text-line-height\":1,\"text-max-width\":0,\"icon-image\":\"\",",
            "\"text-allow-overlap\":true,\"text-ignore-placement\":true,",
            "\"symbol-z-order\":\"source\"",
            sortKey is null ? string.Empty : ",\"symbol-sort-key\":" + sortKey,
            "}}");

        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            Layer("same-low", "1"), ",",
            Layer("same-high", "2"), ",",
            Layer("same-null", null), "]}");
    }

    private static string TransitionStyle()
    {
        static string Layer(string id, int minZoom, int maxZoom, string kind) => string.Concat(
            "{\"id\":", JsonSerializer.Serialize(id),
            ",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"minzoom\":", minZoom,
            ",\"maxzoom\":", maxZoom,
            ",\"filter\":[\"==\",\"kind\",", JsonSerializer.Serialize(kind), "],",
            "\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"],",
            "\"text-size\":16,\"text-line-height\":1,\"text-max-width\":0,",
            "\"icon-image\":\"\",\"text-allow-overlap\":true,",
            "\"text-ignore-placement\":true,\"symbol-z-order\":\"source\"}}");

        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            Layer("low", 0, 5, "low"), ",",
            Layer("high", 5, 20, "high"), "]}");
    }

    private static string ProductionFailureStyle()
    {
        static string Layer(string id, string text, int? minZoom = null) => string.Concat(
            "{\"id\":", JsonSerializer.Serialize(id),
            ",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            minZoom is null ? string.Empty : "\"minzoom\":" + minZoom.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",",
            "\"layout\":{\"text-field\":", JsonSerializer.Serialize(text),
            ",\"text-font\":[\"A\"],\"text-size\":16,\"text-line-height\":1,\"text-max-width\":0,",
            "\"icon-image\":\"\",\"text-allow-overlap\":true,\"text-ignore-placement\":true}}");

        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            Layer("failed", "A"), ",",
            Layer("failed-copy", "A"), ",",
            Layer("healthy", "Ā", minZoom: 5), "]}");
    }

    private static string SharedIdentityFailureStyle()
    {
        static string Layer(string id, string text) => string.Concat(
            "{\"id\":", JsonSerializer.Serialize(id),
            ",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"text-field\":", JsonSerializer.Serialize(text),
            ",\"text-font\":[\"A\"],\"text-size\":16,\"text-line-height\":1,\"text-max-width\":0,",
            "\"icon-image\":\"\",\"text-allow-overlap\":true,\"text-ignore-placement\":true}}");

        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            Layer("failed-a", "A"), ",",
            Layer("failed-a-copy", "A"), ",",
            Layer("failed-b", "Ā"), "]}");
    }

    private static string CapacityTwoStyle()
    {
        static string Layer(string id, int minZoom, int maxZoom, string text) => string.Concat(
            "{\"id\":", JsonSerializer.Serialize(id),
            ",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"minzoom\":", minZoom.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ",\"maxzoom\":", maxZoom.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ",\"layout\":{\"text-field\":", JsonSerializer.Serialize(text),
            ",\"text-font\":[\"A\"],\"text-size\":16,\"text-line-height\":1,\"text-max-width\":0,",
            "\"icon-image\":\"\",\"text-allow-overlap\":true,\"text-ignore-placement\":true}}");

        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            Layer("seed", 0, 1, char.ConvertFromUtf32(0x200)), ",",
            Layer("view-a", 1, 2, "AĀ"), ",",
            Layer("view-b", 2, 3, string.Concat(char.ConvertFromUtf32(0x300), char.ConvertFromUtf32(0x400))), ",",
            Layer("view-c", 3, 4, string.Concat(char.ConvertFromUtf32(0x500), char.ConvertFromUtf32(0x600))), "]}");
    }

    private static void InvalidateGlyph(
        SymbolPreparationRuntime runtime,
        IReadOnlyList<string> fontStack,
        int codePoint)
    {
        var manager = typeof(SymbolPreparationRuntime)
            .GetField("_glyphManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(runtime)!;
        manager.GetType()
            .GetMethod("Invalidate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, new object[] { fontStack, codePoint });
    }

    private static string LayeredStyle(params (string Id, string Text)[] layers)
    {
        var layerJson = layers.Select(layer => string.Concat(
            "{\"id\":",
            JsonSerializer.Serialize(layer.Id),
            ",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"text-field\":",
            JsonSerializer.Serialize(layer.Text),
            ",\"text-font\":[\"A\"],\"icon-image\":\"\"}}"));
        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            string.Join(',', layerJson),
            "]}");
    }

    private static string MultiLayerStyle(
        string hiddenText,
        string visibleText,
        bool hiddenFirst,
        string hiddenMinZoom = "14.2")
    {
        static string Layer(string id, string text, string zoom) => string.Concat(
            "{\"id\":\"", id, "\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            zoom.Length == 0 ? string.Empty : "\"minzoom\":" + zoom + ",",
            "\"layout\":{\"text-field\":", JsonSerializer.Serialize(text),
            ",\"text-font\":[\"A\"],\"icon-image\":\"\"}}");

        var hidden = Layer("hidden", hiddenText, hiddenMinZoom);
        var visible = Layer("visible", visibleText, string.Empty);
        var layers = hiddenFirst ? hidden + "," + visible : visible + "," + hidden;
        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            layers,
            "]}");
    }

    private sealed class ThrowingProperties : IReadOnlyDictionary<string, MvtValue>
    {
        private readonly IReadOnlyDictionary<string, MvtValue> _values;

        internal ThrowingProperties(IReadOnlyDictionary<string, MvtValue> values) => _values = values;

        internal bool ThrowOnAccess { get; set; }
        internal int AccessCount { get; private set; }

        internal void ResetAccessCount() => AccessCount = 0;

        public MvtValue this[string key]
        {
            get
            {
                Guard();
                return _values[key];
            }
        }

        public IEnumerable<string> Keys => _values.Keys;
        public IEnumerable<MvtValue> Values => _values.Values;
        public int Count => _values.Count;

        public bool ContainsKey(string key)
        {
            Guard();
            return _values.ContainsKey(key);
        }

        public bool TryGetValue(string key, out MvtValue value)
        {
            Guard();
            AccessCount++;
            return _values.TryGetValue(key, out value);
        }

        public IEnumerator<KeyValuePair<string, MvtValue>> GetEnumerator() => _values.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private void Guard()
        {
            if (ThrowOnAccess) throw new InvalidOperationException("Prepared feature properties were accessed during frame preparation.");
        }
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class RecordingResolver : IStyleAssetResolver
    {
        private readonly object _gate = new();
        private readonly List<string> _glyphRanges = [];

        internal IReadOnlyList<string> GlyphRanges
        {
            get
            {
                lock (_gate) return _glyphRanges.ToArray();
            }
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            lock (_gate) _glyphRanges.Add(request.Range);
            return ValueTask.FromResult<StyleAssetResult>(
                StyleAssetResult.FromFound(Pbf("A", 65, [1, 2, 3, 4])));
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class GatedGlyphResolver : IStyleAssetResolver
    {
        private readonly object _gate = new();
        private readonly List<string> _requestedRanges = [];
        private readonly Dictionary<string, Queue<TaskCompletionSource<StyleAssetResult>>> _pending = [];

        internal IReadOnlyList<string> RequestedRanges
        {
            get
            {
                lock (_gate) return _requestedRanges.ToArray();
            }
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource<StyleAssetResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _requestedRanges.Add(request.Range);
                if (!_pending.TryGetValue(request.Range, out var queue))
                {
                    queue = new Queue<TaskCompletionSource<StyleAssetResult>>();
                    _pending.Add(request.Range, queue);
                }

                queue.Enqueue(completion);
            }

            return new ValueTask<StyleAssetResult>(completion.Task);
        }

        internal void Complete(string range)
        {
            TaskCompletionSource<StyleAssetResult> completion;
            lock (_gate)
            {
                if (!_pending.TryGetValue(range, out var queue) || queue.Count == 0)
                {
                    throw new InvalidOperationException($"No pending resolver flight for {range}.");
                }

                completion = queue.Dequeue();
                if (queue.Count == 0) _pending.Remove(range);
            }

            var separator = range.IndexOf('-', StringComparison.Ordinal);
            var start = uint.Parse(
                range[..separator],
                System.Globalization.CultureInfo.InvariantCulture);
            var representative = start == 0 ? 65u : start;
            completion.TrySetResult(StyleAssetResult.FromFound(
                Pbf("A", representative, [1, 2, 3, 4])));
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class ProductionFailureResolver : IStyleAssetResolver, IDisposable
    {
        private int _failureCalls;

        internal ManualResetEventSlim FirstFailureGate { get; } = new(false);
        internal ManualResetEventSlim SecondFailureGate { get; } = new(false);
        internal TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource HealthyEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            if (request.Range == "0-255")
            {
                var call = Interlocked.Increment(ref _failureCalls);
                if (call == 1)
                {
                    FirstEntered.TrySetResult();
                    if (!FirstFailureGate.Wait(TimeSpan.FromSeconds(5)))
                        throw new TimeoutException("First failure gate was not released.");
                }
                else if (call == 2)
                {
                    SecondEntered.TrySetResult();
                    if (!SecondFailureGate.Wait(TimeSpan.FromSeconds(5)))
                        throw new TimeoutException("Second failure gate was not released.");
                }

                return ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFailure(
                    new FailureInfo($"production failure {call}"),
                    StyleAssetRetryDisposition.Terminal));
            }

            HealthyEntered.TrySetResult();
            var separator = request.Range.IndexOf('-', StringComparison.Ordinal);
            var start = uint.Parse(
                request.Range[..separator],
                System.Globalization.CultureInfo.InvariantCulture);
            return ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(
                Pbf("A", start, [1, 2, 3, 4])));
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public void Dispose()
        {
            FirstFailureGate.Dispose();
            SecondFailureGate.Dispose();
        }
    }

    private sealed class SharedIdentityFailureResolver : IStyleAssetResolver, IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);

        internal int CallCount(string range)
        {
            lock (_gate) return _calls.TryGetValue(range, out var count) ? count : 0;
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            int call;
            lock (_gate)
            {
                _calls.TryGetValue(request.Range, out call);
                _calls[request.Range] = ++call;
            }

            if (request.Range is "0-255" or "256-511")
            {
                return ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFailure(
                    new FailureInfo($"shared failure {request.Range} call {call}"),
                    StyleAssetRetryDisposition.Terminal));
            }

            return ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public void Dispose()
        {
        }
    }

    private static byte[] Pbf(string fontstack, uint id, byte[] bitmap)
    {
        static byte[] Var(ulong value)
        {
            var bytes = new List<byte>();
            while (value >= 0x80)
            {
                bytes.Add((byte)(value | 0x80));
                value >>= 7;
            }

            bytes.Add((byte)value);
            return bytes.ToArray();
        }

        static void Field(List<byte> target, uint field, byte[] value)
        {
            target.AddRange(Var((field << 3) | 2));
            target.AddRange(Var((ulong)value.Length));
            target.AddRange(value);
        }

        var glyph = new List<byte>();
        glyph.AddRange(Var(8));
        glyph.AddRange(Var(id));
        Field(glyph, 2, bitmap);
        glyph.AddRange(Var(24));
        glyph.AddRange(Var(2));
        glyph.AddRange(Var(32));
        glyph.AddRange(Var(2));
        glyph.AddRange(Var(56));
        glyph.AddRange(Var(1));
        var stack = new List<byte>();
        Field(stack, 1, Encoding.UTF8.GetBytes(fontstack));
        Field(stack, 3, glyph.ToArray());
        var root = new List<byte>();
        Field(root, 1, stack.ToArray());
        return root.ToArray();
    }

    private readonly record struct LabelSemanticProjection(
        string GroupId,
        LabelRole Role,
        int VariantId,
        StableGroupOrderKey StableGroupOrderKey,
        ScreenPoint ScreenAnchor,
        CollisionBounds CollisionBounds,
        string Footprint,
        LineRepeatDisplayIdentity? LineRepeatDisplayIdentity);

    private readonly record struct WinnerSemanticProjection(
        LabelSemanticProjection Candidate,
        ScreenPoint ScreenPosition);

    private static LabelSemanticProjection ProjectCandidate(FrameLabelCandidate candidate) =>
        new(
            candidate.GroupId,
            candidate.Role,
            candidate.VariantId,
            candidate.StableGroupOrderKey,
            candidate.ScreenAnchor,
            candidate.CollisionBounds,
            ProjectFootprint(candidate),
            candidate.LineRepeatDisplayIdentity);

    private static WinnerSemanticProjection ProjectWinner(ResolvedLabelPlacement winner) =>
        new(ProjectCandidate(winner.Candidate), winner.ScreenPosition);

    private static string ProjectFootprint(FrameLabelCandidate candidate)
    {
        var components = candidate.CollisionFootprint?.Components ?? new[] { candidate.CollisionBounds };
        return string.Join(
            "|",
            components.Select(static bounds =>
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{bounds.Left:G17},{bounds.Top:G17},{bounds.Right:G17},{bounds.Bottom:G17}")));
    }

    private sealed class Sink : IRuntimeDiagnosticSink

    {
        public void Report(RuntimeDiagnosticEvent @event)
        {
        }
    }
}

[CollectionDefinition("P0cD3Serial", DisableParallelization = true)]
public sealed class P0cD3SerialCollectionDefinition
{
}
