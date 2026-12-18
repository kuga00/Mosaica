using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

/// <summary>
/// Independent S7b gates.  These tests intentionally exercise the icon role
/// through the backend-neutral planner rather than relying on a rendering
/// snapshot that could continue to pass while the icon payload is dropped.
/// </summary>
public sealed class S7bAcceptanceTests
{
    [Fact]
    public async Task IconPaddingReusesPreparedTileAcrossIntegerZoomBuckets()
    {
        var context = Context(StyleJson("", "marker", extraLayout:
            """ "icon-padding":["step",["zoom"],2,15.5,20] """));
        var resolver = new NoopResolver();
        var slice = Slice("marker", SpritePixelRatio.OneX, 2, 4);
        var hooks = Hooks(resolver, context,
            ensure: ratio => SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio)),
            sprite: (_, _) => slice);
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0),
            static () => { }, testHooks: hooks);
        using var prepared = Prepare(runtime, new Dictionary<string, MvtValue>());
        var planner = new PointLabelCandidatePlanner(runtime);
        foreach (var (zoom, expected) in new[] { (15.0, 2), (15.5, 2), (16.0, 20), (15.75, 2) })
        {
            var icon = Assert.Single(planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(zoom, 1)).IconCandidates);
            var bounds = icon.Candidate.CollisionBounds;
            Assert.Equal(icon.Layout.WidthLogical + 2 * expected, bounds.Right - bounds.Left, 8);
        }
    }

    [Fact]
    public async Task A1_SelectsOneRatioPerFrameAndDoesNotEnsureWithoutVisibleIcon()
    {
        var style = StyleJson(string.Empty, "marker");
        var context = Context(style);
        var resolver = new NoopResolver();
        var ensureCalls = new List<SpritePixelRatio>();
        var oneSlice = Slice("marker", SpritePixelRatio.OneX, 2, 2);
        var twoSlice = Slice("marker", SpritePixelRatio.TwoX, 4, 4);
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio =>
            {
                ensureCalls.Add(ratio);
                return SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio));
            },
            sprite: (ratio, name) => string.Equals(name, "marker", StringComparison.Ordinal)
                ? ratio == SpritePixelRatio.OneX ? oneSlice : twoSlice
                : null);

        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, new Dictionary<string, MvtValue>());
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, -1)),
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 1)),
        };
        var planner = new PointLabelCandidatePlanner(runtime);

        var oneX = planner.PrepareFrame(visible, Viewport(0, 1));
        Assert.Equal(new[] { SpritePixelRatio.OneX }, ensureCalls);
        Assert.Equal(3, oneX.IconCandidates.Count);
        Assert.All(oneX.IconCandidates, candidate => Assert.Equal(SpritePixelRatio.OneX, candidate.Layout.PixelRatio));

        var twoX = planner.PrepareFrame(visible, Viewport(0, 1.0001));
        Assert.Equal(new[] { SpritePixelRatio.OneX, SpritePixelRatio.TwoX }, ensureCalls);
        Assert.Equal(3, twoX.IconCandidates.Count);
        Assert.All(twoX.IconCandidates, candidate => Assert.Equal(SpritePixelRatio.TwoX, candidate.Layout.PixelRatio));

        await runtime.DisposeAsync();
        var textOnlyContext = Context(StyleJson("A", string.Empty));
        var textCalls = 0;
        var textHooks = Hooks(
            new NoopResolver(),
            textOnlyContext,
            ensure: _ =>
            {
                textCalls++;
                return SpriteEnsureResult.Accepted(AtlasIdentity(textOnlyContext, new NoopResolver(), SpritePixelRatio.OneX));
            });
        await using var textRuntime = new SymbolPreparationRuntime(
            textOnlyContext,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: textHooks);
        using var textPrepared = Prepare(textRuntime, new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") });
        var textResult = new PointLabelCandidatePlanner(textRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(textPrepared, new TilePlacement(textPrepared.Tile, 0)) },
            Viewport(0, 1));
        Assert.Empty(textResult.IconCandidates);
        Assert.Equal(0, textCalls);
    }

    [Fact]
    public async Task A2_ResolvedFeatureTokenIconIsOrdinalSnapshotWithoutTrimOrFallback()
    {
        var context = Context(StyleJson(string.Empty, "{name}"));
        var resolver = new NoopResolver();
        var requested = new List<string>();
        var slice = Slice("marker", SpritePixelRatio.OneX, 1, 1);
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio => SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio)),
            sprite: (_, name) =>
            {
                requested.Add(name);
                return string.Equals(name, "marker", StringComparison.Ordinal) ? slice : null;
            });
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        var properties = new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("marker") };
        using var prepared = Prepare(runtime, properties);
        properties["name"] = MvtValue.FromString("changed");

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, 1));
        var icon = Assert.Single(result.IconCandidates);
        Assert.Equal("marker", icon.Layout.Name);
        Assert.Equal(new[] { "marker" }, requested);

        await runtime.DisposeAsync();
        var opaqueContext = Context(StyleJson(string.Empty, "{name}"));
        var opaqueResolver = new NoopResolver();
        var opaqueRequested = new List<string>();
        var opaqueHooks = Hooks(
            opaqueResolver,
            opaqueContext,
            ensure: ratio => SpriteEnsureResult.Accepted(AtlasIdentity(opaqueContext, opaqueResolver, ratio)),
            sprite: (_, name) =>
            {
                opaqueRequested.Add(name);
                return null;
            });
        await using var opaqueRuntime = new SymbolPreparationRuntime(
            opaqueContext,
            opaqueResolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: opaqueHooks);
        using var opaquePrepared = Prepare(
            opaqueRuntime,
            new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString(" marker ") });
        var opaque = new PointLabelCandidatePlanner(opaqueRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(opaquePrepared, new TilePlacement(opaquePrepared.Tile, 0)) },
            Viewport(0, 1));
        Assert.Empty(opaque.IconCandidates);
        Assert.Equal(new[] { " marker " }, opaqueRequested);
    }

    [Fact]
    public async Task A3_IconGeometryUsesRatioIntrinsicSizeRotationPaddingAndOpacity()
    {
        var style = StyleJson(
            string.Empty,
            "marker",
            extraLayout: "\"icon-size\":2,\"icon-rotate\":30,\"icon-padding\":2,\"icon-rotation-alignment\":\"map\"",
            paint: "{\"icon-opacity\":0.5}");
        var context = Context(style);
        var resolver = new NoopResolver();
        var one = Slice("marker", SpritePixelRatio.OneX, 2, 4);
        var two = Slice("marker", SpritePixelRatio.TwoX, 4, 8);
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio => SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio)),
            sprite: (ratio, _) => ratio == SpritePixelRatio.OneX ? one : two);
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, new Dictionary<string, MvtValue>());
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(10, 2, bearing: 10));
        var icon = Assert.Single(result.IconCandidates);
        Assert.Equal(SpritePixelRatio.TwoX, icon.Layout.PixelRatio);
        Assert.Equal(4, icon.Layout.WidthLogical, precision: 10);
        Assert.Equal(8, icon.Layout.HeightLogical, precision: 10);
        Assert.Equal(20, icon.Layout.RotationDegreesScreen, precision: 10);
        Assert.Equal(0.5, icon.Layout.Opacity, precision: 10);
        Assert.True(double.IsFinite(icon.Candidate.CollisionBounds.Left));
        Assert.True(icon.Candidate.CollisionBounds.Right > icon.Candidate.CollisionBounds.Left);

        Assert.Throws<ArgumentOutOfRangeException>(() => new PointIconLayout(
            icon.Layout.LabelIdentity,
            icon.Layout.Placement,
            "bad",
            "marker",
            SpritePixelRatio.OneX,
            one,
            double.NaN,
            1,
            0,
            1,
            PointLabelOrderMode.Source,
            null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PointIconLayout(
            icon.Layout.LabelIdentity,
            icon.Layout.Placement,
            "bad",
            "marker",
            SpritePixelRatio.OneX,
            one,
            1,
            1,
            0,
            double.PositiveInfinity,
            PointLabelOrderMode.Source,
            null));
    }

    [Fact]
    public async Task A2_DeferredCameraIconUsesFrameZoomStopsAndLastValue()
    {
        var style = StyleJson(string.Empty, "marker").Replace(
            "\"icon-image\":\"marker\"",
            "\"icon-image\":{\"stops\":[[0,\"low\"],[10,\"high\"]]}",
            StringComparison.Ordinal);
        var context = Context(style);
        var resolver = new NoopResolver();
        var requested = new List<string>();
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio => SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio)),
            sprite: (_, name) =>
            {
                requested.Add(name);
                return Slice(name, SpritePixelRatio.OneX, 1, 1);
            });
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, new Dictionary<string, MvtValue>());
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Equal("low", Assert.Single(planner.PrepareFrame(visible, Viewport(0, 1)).IconCandidates).Layout.Name);
        Assert.Equal("high", Assert.Single(planner.PrepareFrame(visible, Viewport(10, 1)).IconCandidates).Layout.Name);
        Assert.Equal("high", Assert.Single(planner.PrepareFrame(visible, Viewport(20, 1)).IconCandidates).Layout.Name);
        Assert.Equal(new[] { "low", "high", "high" }, requested);
    }

    [Fact]
    public async Task A1_EmptyDeferredIconIsNotRequestedAndTextSurvivesRequiredIconPolicy()
    {
        var style = StyleJson("A", "marker").Replace(
            "\"icon-image\":\"marker\"",
            "\"icon-image\":{\"stops\":[[0,\"\"],[10,\"marker\"]]}",
            StringComparison.Ordinal);
        var context = Context(style);
        var resolver = new NoopResolver();
        var ensureCalls = 0;
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio =>
            {
                ensureCalls++;
                return SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio));
            },
            sprite: (_, _) => Slice("marker", SpritePixelRatio.OneX, 1, 1));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, new Dictionary<string, MvtValue>());

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, 1));

        Assert.Single(result.Candidates);
        Assert.Empty(result.IconCandidates);
        Assert.Equal(0, ensureCalls);
        Assert.Empty(runtime.Collector.GetOccurrenceSnapshot());
    }

    [Fact]
    public async Task A1_LinePlacementIconDoesNotEnterPointAtlasAdmission()
    {
        var context = Context(StyleJson("A", "marker", extraLayout: "\"symbol-placement\":\"line\""));
        var resolver = new NoopResolver();
        var ensureCalls = 0;
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio =>
            {
                ensureCalls++;
                return SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio));
            });
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(
            runtime,
            new Dictionary<string, MvtValue>(),
            geometry: new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) }));

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, 1));

        Assert.Empty(result.Candidates);
        Assert.Empty(result.IconCandidates);
        Assert.Equal(0, ensureCalls);
        Assert.Equal(
            0,
            runtime.Collector.GetOccurrenceSnapshot()
                .Count(static occurrence => occurrence.AssetKey is RuntimeDiagnosticAssetKey.SpriteKey));
    }

    [Fact]
    public async Task A1_CameraLinePlacementIsExcludedUntilPointFrameZoom()
    {
        var context = Context(StyleJson(
            "A",
            "marker",
            extraLayout: "\"symbol-placement\":{\"stops\":[[0,\"line\"],[10,\"point\"]]}"));
        var resolver = new NoopResolver();
        var ensureCalls = 0;
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio =>
            {
                ensureCalls++;
                return SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio));
            },
            sprite: (_, _) => Slice("marker", SpritePixelRatio.OneX, 1, 1));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, new Dictionary<string, MvtValue>());
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
        };

        var lineFrame = planner.PrepareFrame(visible, Viewport(0, 1));
        Assert.Empty(lineFrame.Candidates);
        Assert.Empty(lineFrame.IconCandidates);
        Assert.Equal(0, ensureCalls);
        Assert.DoesNotContain(runtime.Collector.GetOccurrenceSnapshot(), static occurrence =>
            occurrence.AssetKey is RuntimeDiagnosticAssetKey.SpriteKey);

        var pointFrame = planner.PrepareFrame(visible, Viewport(10, 1));
        Assert.Single(pointFrame.IconCandidates);
        Assert.Equal(1, ensureCalls);
    }

    [Fact]
    public async Task A1_FrameIconIntentExcludesHiddenLabelsAcrossPreparedTiles()
    {
        var style = StyleJsonWithHiddenIcon();
        var context = Context(style);
        var resolver = new NoopResolver();
        var ensureCalls = 0;
        var atlas = AtlasIdentity(context, resolver, SpritePixelRatio.OneX);
        var asset = new SpriteAssetIdentity(atlas, SpriteArtifactKind.Png);
        var failure = new FailureInfo("visible icon failure");
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio =>
            {
                ensureCalls++;
                return SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio));
            },
            sprite: (_, _) => null,
            failure: _ => new SpriteFailureSnapshot(
                asset,
                failure,
                StyleAssetRetryDisposition.Terminal,
                false,
                1));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var first = Prepare(runtime, new Dictionary<string, MvtValue>(), tile: new TileId(0, 0, 0));
        using var second = Prepare(runtime, new Dictionary<string, MvtValue>(), tile: new TileId(1, 1, 0));
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, -1)),
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
            new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
        };

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, Viewport(0, 1));

        Assert.Empty(result.IconCandidates);
        Assert.Equal(1, ensureCalls);
        var occurrences = runtime.Collector.GetOccurrenceSnapshot();
        Assert.Equal(2, occurrences.Count);
        Assert.All(occurrences, occurrence =>
        {
            Assert.IsType<RuntimeDiagnosticAssetKey.SpriteKey>(occurrence.AssetKey);
            Assert.Equal(0, occurrence.FeatureIdentity!.Value.DocumentLayerIndex);
            Assert.Same(failure, occurrence.Failure);
        });
    }

    [Theory]
    [InlineData(true, true, false, false, 2)]
    [InlineData(true, false, false, false, 0)]
    [InlineData(true, false, false, true, 1)]
    [InlineData(false, true, false, false, 0)]
    [InlineData(false, true, true, false, 1)]
    [InlineData(false, false, true, true, 0)]
    public async Task A4_TextIconAvailabilityUsesRequiredAndOptionalTransaction(
        bool textReady,
        bool iconReady,
        bool textOptional,
        bool iconOptional,
        int expectedTotalRoles)
    {
        var style = StyleJson(
            "{name}",
            "marker",
            extraLayout: $"\"text-optional\":{textOptional.ToString().ToLowerInvariant()},\"icon-optional\":{iconOptional.ToString().ToLowerInvariant()}");
        var context = Context(style);
        var resolver = new NoopResolver();
        var slice = Slice("marker", SpritePixelRatio.OneX, 1, 1);
        var hooks = Hooks(
            resolver,
            context,
            glyph: textReady ? null : (_, _) => null,
            ensure: ratio => SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio)),
            sprite: iconReady ? (_, _) => slice : (_, _) => null);
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") });
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, 1));
        Assert.Equal(expectedTotalRoles, result.Candidates.Count + result.IconCandidates.Count);
        Assert.Equal(expectedTotalRoles >= 1 && textReady && (iconReady || iconOptional), result.Candidates.Count > 0);
        Assert.Equal(expectedTotalRoles >= 1 && iconReady && (textReady || textOptional), result.IconCandidates.Count > 0);
        if (expectedTotalRoles == 2)
        {
            Assert.Equal(result.Candidates[0].Candidate.GroupId, result.IconCandidates[0].Candidate.GroupId);
            Assert.Equal(result.Candidates[0].Candidate.VariantId, result.IconCandidates[0].Candidate.VariantId);
            Assert.Equal(result.Candidates[0].Candidate.ScreenAnchor, result.IconCandidates[0].Candidate.ScreenAnchor);
        }
    }

    [Fact]
    public void A5_TextAndIconRolesInOneGroupDoNotSelfCollideAndRequiredExternalCollisionRejectsGroup()
    {
        var tile = new TileId(0, 0, 0);
        var placement = new TilePlacement(tile, 0);
        var bounds = new CollisionBounds(0, 0, 10, 10);
        var pairedStable = new StableGroupOrderKey("src", "paired", placement, 2, 0);
        var text = new FrameLabelCandidate(
            "paired", 0, LabelRole.Text, new WorldXY(0, 0), new ScreenPoint(5, 5), bounds,
            null, 0, pairedStable, Optional: false, AllowOverlap: false);
        var icon = text with { Role = LabelRole.Icon };
        var resolved = LabelCandidateResolver.Resolve(
            new[] { text, icon },
            new LabelCollisionIndex());
        Assert.Equal(new[] { LabelRole.Text, LabelRole.Icon }, resolved.Select(item => item.Candidate.Role));

        var foreign = new FrameLabelCandidate(
            "foreign", 0, LabelRole.Text, new WorldXY(0, 0), new ScreenPoint(5, 5), bounds,
            null, 0, new StableGroupOrderKey("src", "foreign", placement, 1, 0), Optional: false, AllowOverlap: false);
        var collision = LabelCandidateResolver.Resolve(
            new[] { foreign, text, icon },
            new LabelCollisionIndex());
        Assert.Single(collision);
        Assert.Equal("foreign", collision[0].Candidate.GroupId);
    }

    [OptInEnvironmentFact("MOSAICA_STYLE_FIXTURE", "MOSAICA_SPRITE_1X_JSON", "MOSAICA_SPRITE_1X_PNG", "MOSAICA_SPRITE_2X_JSON", "MOSAICA_SPRITE_2X_PNG")]
    public async Task A13_FixedArtifactsAndFixtureRepresentativeLookupsReachPointFramePlan()
    {
        var fixturePath = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        var paths = new[]
        {
            Environment.GetEnvironmentVariable("MOSAICA_SPRITE_1X_JSON"),
            Environment.GetEnvironmentVariable("MOSAICA_SPRITE_1X_PNG"),
            Environment.GetEnvironmentVariable("MOSAICA_SPRITE_2X_JSON"),
            Environment.GetEnvironmentVariable("MOSAICA_SPRITE_2X_PNG"),
        };
        Assert.True(File.Exists(fixturePath));
        Assert.All(paths, path => Assert.True(File.Exists(path!)));

        var expectedHashes = new[]
        {
            "43ac957888dd61c237584e8c218bbaacd836b5acc31e49f3d1a8ccc38cbca545",
            "abfc4038c6987790294ec73db88bf240980738da3f6df5e21b577ebd0f63e349",
            "129f9e2bba872cc078907e49182cf7d6e595828490e1287f5f3979d315477160",
            "b3aa0deb688c3cba0ca74679727168248c40a6f30051ee8005ea1036097cb925",
        };
        for (var index = 0; index < paths.Length; index++)
        {
            Assert.Equal(
                expectedHashes[index],
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths[index]!))).ToLowerInvariant());
        }

        using var fixture = JsonDocument.Parse(File.ReadAllBytes(fixturePath));
        var symbolLayers = fixture.RootElement.GetProperty("layers")
            .EnumerateArray()
            .Where(layer => layer.GetProperty("type").GetString() == "symbol")
            .ToArray();
        Assert.Equal(45, symbolLayers.Length);
        Assert.Equal(21, symbolLayers.Count(layer => layer.GetProperty("layout").TryGetProperty("icon-image", out _)));

        var context = StyleDocumentContext.Load(File.ReadAllBytes(fixturePath), new StyleBaseLocation("fixture"));
        var resolver = new FixedSpriteResolver(paths!);
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, codePoint) => Glyph(codePoint),
            });
        var oneResult = await runtime.SpriteManager!.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        var twoResult = await runtime.SpriteManager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Ready, oneResult.Kind);
        Assert.Equal(SpriteLoadResultKind.Ready, twoResult.Kind);
        Assert.Equal(101, oneResult.Atlas!.Entries.Count);
        Assert.Equal(101, twoResult.Atlas!.Entries.Count);
        Assert.Equal((334, 157), (oneResult.Atlas.PixelWidth, oneResult.Atlas.PixelHeight));
        Assert.Equal((669, 314), (twoResult.Atlas.PixelWidth, twoResult.Atlas.PixelHeight));

        foreach (var name in new[] { "railway_11", "oneway", "road_2" })
        {
            Assert.True(runtime.SpriteManager.TryGetSprite(SpritePixelRatio.OneX, name, out var one));
            Assert.True(runtime.SpriteManager.TryGetSprite(SpritePixelRatio.TwoX, name, out var two));
            Assert.Equal(name, one.Name);
            Assert.Equal(name, two.Name);
            Assert.NotEqual(
                Convert.ToHexString(SHA256.HashData(one.PremultipliedRgba.Span)),
                Convert.ToHexString(SHA256.HashData(two.PremultipliedRgba.Span)));
        }

        // poi_transit is a point layer in the pinned fixture and resolves a
        // concrete railway_11 icon, so the artifact lookup is also observed
        // through the actual S7b candidate planner.
        using var prepared = runtime.PrepareTile(
            "openmaptiles",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer(
                    "poi",
                    2,
                    4096,
                    new[]
                    {
                        new DecodedFeature(
                            null,
                            new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) }),
                            new Dictionary<string, MvtValue>
                            {
                                ["class"] = MvtValue.FromString("railway"),
                                ["subclass"] = MvtValue.FromString("station"),
                                ["name"] = MvtValue.FromString("Station"),
                            }),
                    }),
            }),
            new TileContentRevision(1));
        var planner = new PointLabelCandidatePlanner(runtime);
        var oneFrame = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(12, 1));
        var oneIcon = Assert.Single(oneFrame.IconCandidates);
        Assert.Equal("railway_11", oneIcon.Layout.Name);
        Assert.Equal(SpritePixelRatio.OneX, oneIcon.Layout.PixelRatio);
        var twoFrame = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(12, 2));
        var twoIcon = Assert.Single(twoFrame.IconCandidates);
        Assert.Equal("railway_11", twoIcon.Layout.Name);
        Assert.Equal(SpritePixelRatio.TwoX, twoIcon.Layout.PixelRatio);
    }

    [Fact]
    public async Task A6_SpriteFailureDiagnosticsKeepFeatureAndEpochIdentityBounded()
    {
        var style = StyleJson(string.Empty, "marker");
        var context = Context(style);
        var resolver = new NoopResolver();
        ulong epoch = 1;
        var atlas = AtlasIdentity(context, resolver, SpritePixelRatio.OneX);
        var asset = new SpriteAssetIdentity(atlas, SpriteArtifactKind.Png);
        var failureInfo = new FailureInfo("sprite failure");
        var failureSnapshot = new SpriteFailureSnapshot(
            asset,
            failureInfo,
            StyleAssetRetryDisposition.Terminal,
            false,
            epoch);
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio => SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio)),
            sprite: (_, _) => null,
            failure: _ => failureSnapshot with { FailureEpoch = epoch });
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var first = Prepare(runtime, new Dictionary<string, MvtValue>(), tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, new Dictionary<string, MvtValue>(), tile: new TileId(1, 1, 0));
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
            new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
        };
        var planner = new PointLabelCandidatePlanner(runtime);
        planner.PrepareFrame(visible, Viewport(0, 1));
        var firstSnapshot = runtime.Collector.GetSnapshot();
        Assert.Equal(2, firstSnapshot.Count);
        Assert.All(firstSnapshot, entry =>
        {
            Assert.Equal("layers[0].layout.icon-image", entry.Diagnostic.JsonPath);
            Assert.Equal("sprite failure", entry.Diagnostic.Message);
            Assert.Equal(1, entry.OccurrenceCount);
            Assert.Null(entry.AssetRequest);
        });
        var occurrenceSnapshot = runtime.Collector.GetOccurrenceSnapshot();
        Assert.Equal(2, occurrenceSnapshot.Count);
        Assert.All(occurrenceSnapshot, occurrence =>
        {
            var spriteKey = Assert.IsType<RuntimeDiagnosticAssetKey.SpriteKey>(occurrence.AssetKey);
            Assert.Same(asset, spriteKey.Identity);
            Assert.Same(asset, occurrence.SpriteIdentity);
            Assert.Same(failureInfo, occurrence.Failure);
            Assert.Equal(StyleAssetRetryDisposition.Terminal, occurrence.RetryDisposition);
            Assert.Equal((ulong)1, occurrence.FailureEpoch);
            Assert.False(occurrence.IsNotFound);
            Assert.NotNull(occurrence.FeatureIdentity);
            Assert.Equal(1, occurrence.OccurrenceCount);
        });

        planner.PrepareFrame(visible, Viewport(0, 1));
        Assert.All(runtime.Collector.GetSnapshot(), entry => Assert.Equal(1, entry.OccurrenceCount));

        epoch = 2;
        planner.PrepareFrame(visible, Viewport(0, 1));
        Assert.All(runtime.Collector.GetSnapshot(), entry => Assert.Equal(2, entry.OccurrenceCount));
    }

    [Fact]
    public void A6_SpriteClosedKeySeparatesRatioArtifactPayloadAndFeatureIdentity()
    {
        var context = Context(StyleJson(string.Empty, "marker"));
        var resolver = new NoopResolver();
        var oneAtlas = AtlasIdentity(context, resolver, SpritePixelRatio.OneX);
        var twoAtlas = AtlasIdentity(context, resolver, SpritePixelRatio.TwoX);
        var oneJson = new SpriteAssetIdentity(oneAtlas, SpriteArtifactKind.Json);
        var onePng = new SpriteAssetIdentity(oneAtlas, SpriteArtifactKind.Png);
        var twoJson = new SpriteAssetIdentity(twoAtlas, SpriteArtifactKind.Json);
        var twoPng = new SpriteAssetIdentity(twoAtlas, SpriteArtifactKind.Png);
        var terminalFailure = new FailureInfo("same sprite message");
        var transientFailure = new FailureInfo("same sprite message");
        var featureOne = new PreparedLabelIdentity(
            "src", new TileId(1, 0, 0), new TileContentRevision(1),
            context.Style.Revision, "label", 0, "roads", 0, 0);
        var featureTwo = new PreparedLabelIdentity(
            "src", new TileId(1, 1, 0), new TileContentRevision(1),
            context.Style.Revision, "label", 0, "roads", 0, 0);
        var collector = new RuntimeDiagnosticCollector(context.Style);

        collector.RecordOccurrence(SpriteRuntimeDiagnosticFactory.Create(
            new SpriteFailureSnapshot(oneJson, terminalFailure, StyleAssetRetryDisposition.Terminal, false, 1),
            path: "layers[0].layout.icon-image",
            message: "same sprite message",
            featureIdentity: featureOne));
        collector.RecordOccurrence(SpriteRuntimeDiagnosticFactory.Create(
            new SpriteFailureSnapshot(oneJson, terminalFailure, StyleAssetRetryDisposition.Terminal, false, 1),
            path: "layers[0].layout.icon-image",
            message: "same sprite message",
            featureIdentity: featureOne));
        collector.RecordOccurrence(SpriteRuntimeDiagnosticFactory.Create(
            new SpriteFailureSnapshot(onePng, terminalFailure, StyleAssetRetryDisposition.Terminal, false, 1),
            path: "layers[0].layout.icon-image",
            message: "same sprite message",
            featureIdentity: featureOne));
        collector.RecordOccurrence(SpriteRuntimeDiagnosticFactory.Create(
            new SpriteFailureSnapshot(twoJson, transientFailure, StyleAssetRetryDisposition.Transient, true, 2),
            path: "layers[0].layout.icon-image",
            message: "same sprite message",
            featureIdentity: featureOne));
        collector.RecordOccurrence(SpriteRuntimeDiagnosticFactory.Create(
            new SpriteFailureSnapshot(twoPng, transientFailure, StyleAssetRetryDisposition.Transient, true, 2),
            path: "layers[0].layout.icon-image",
            message: "same sprite message",
            featureIdentity: featureTwo));

        var snapshot = collector.GetOccurrenceSnapshot();
        Assert.Equal(4, snapshot.Count);
        var publicSnapshot = collector.GetSnapshot();
        Assert.Equal(4, publicSnapshot.Count);
        Assert.All(publicSnapshot, entry =>
        {
            Assert.Equal("layers[0].layout.icon-image", entry.Diagnostic.JsonPath);
            Assert.Equal("same sprite message", entry.Diagnostic.Message);
        });

        var oneJsonEntry = Assert.Single(snapshot, entry =>
            entry.SpriteIdentity == oneJson && entry.FeatureIdentity == featureOne);
        Assert.Same(oneJson, oneJsonEntry.SpriteIdentity);
        Assert.Same(oneJson, Assert.IsType<RuntimeDiagnosticAssetKey.SpriteKey>(oneJsonEntry.AssetKey).Identity);
        Assert.Same(terminalFailure, oneJsonEntry.Failure);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, oneJsonEntry.RetryDisposition);
        Assert.Equal((ulong)1, oneJsonEntry.FailureEpoch);
        Assert.False(oneJsonEntry.IsNotFound);
        Assert.Equal(featureOne, oneJsonEntry.FeatureIdentity);
        Assert.Equal(2, oneJsonEntry.OccurrenceCount);

        var onePngEntry = Assert.Single(snapshot, entry =>
            entry.SpriteIdentity == onePng && entry.FeatureIdentity == featureOne);
        Assert.Same(onePng, onePngEntry.SpriteIdentity);
        Assert.Same(onePng, Assert.IsType<RuntimeDiagnosticAssetKey.SpriteKey>(onePngEntry.AssetKey).Identity);
        Assert.Same(terminalFailure, onePngEntry.Failure);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, onePngEntry.RetryDisposition);
        Assert.Equal((ulong)1, onePngEntry.FailureEpoch);
        Assert.False(onePngEntry.IsNotFound);
        Assert.Equal(featureOne, onePngEntry.FeatureIdentity);
        Assert.Equal(1, onePngEntry.OccurrenceCount);

        var twoJsonEntry = Assert.Single(snapshot, entry =>
            entry.SpriteIdentity == twoJson && entry.FeatureIdentity == featureOne);
        Assert.Same(twoJson, twoJsonEntry.SpriteIdentity);
        Assert.Same(twoJson, Assert.IsType<RuntimeDiagnosticAssetKey.SpriteKey>(twoJsonEntry.AssetKey).Identity);
        Assert.Same(transientFailure, twoJsonEntry.Failure);
        Assert.Equal(StyleAssetRetryDisposition.Transient, twoJsonEntry.RetryDisposition);
        Assert.Equal((ulong)2, twoJsonEntry.FailureEpoch);
        Assert.True(twoJsonEntry.IsNotFound);
        Assert.Equal(featureOne, twoJsonEntry.FeatureIdentity);
        Assert.Equal(1, twoJsonEntry.OccurrenceCount);

        var twoPngEntry = Assert.Single(snapshot, entry =>
            entry.SpriteIdentity == twoPng && entry.FeatureIdentity == featureTwo);
        Assert.Same(twoPng, twoPngEntry.SpriteIdentity);
        Assert.Same(twoPng, Assert.IsType<RuntimeDiagnosticAssetKey.SpriteKey>(twoPngEntry.AssetKey).Identity);
        Assert.Same(transientFailure, twoPngEntry.Failure);
        Assert.Equal(StyleAssetRetryDisposition.Transient, twoPngEntry.RetryDisposition);
        Assert.Equal((ulong)2, twoPngEntry.FailureEpoch);
        Assert.True(twoPngEntry.IsNotFound);
        Assert.Equal(featureTwo, twoPngEntry.FeatureIdentity);
        Assert.Equal(1, twoPngEntry.OccurrenceCount);
    }

    [Fact]
    public async Task A7_GroupJoinKeepsIconPayloadAndRejectsForeignScreenPosition()
    {
        var context = Context(StyleJson("A", string.Empty));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, codePoint) => Glyph(codePoint),
            });
        using var prepared = Prepare(runtime, new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") });
        var tile = prepared.Tile;
        var lease = CreateLease(tile);
        var identity = new PreparedLabelIdentity("src", tile, new TileContentRevision(1), context.Style.Revision, "label", 0, "roads", 0, 0);
        var placement = new TilePlacement(tile, 0);
        var slice = Slice("marker", SpritePixelRatio.OneX, 1, 1);
        var textLayout = new PointTextLayout(
            identity,
            placement,
            "paired",
            "A",
            new[] { "A" },
            new[] { new PositionedGlyph(65, Glyph(65), 0, 1, 0) },
            24,
            0,
            default,
            default,
            1,
            0,
            0,
            PointLabelOrderMode.Source,
            null);
        var iconLayout = new PointIconLayout(
            identity,
            placement,
            "paired",
            "marker",
            SpritePixelRatio.OneX,
            slice,
            1,
            1,
            0,
            1,
            PointLabelOrderMode.Source,
            null);
        var stable = new StableGroupOrderKey("src", "label", placement, 0, 0);
        var textFrame = new FrameLabelCandidate(
            "paired", 0, LabelRole.Text, new WorldXY(0, 0), new ScreenPoint(10, 10), new CollisionBounds(0, 0, 2, 2), null, 0, stable, Optional: false, AllowOverlap: true);
        var iconFrame = textFrame with { Role = LabelRole.Icon };
        var textCandidate = new PointTextCandidate(textFrame, textLayout);
        var iconCandidate = new PointIconCandidate(iconFrame, iconLayout);
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { textCandidate }, 0, new[] { iconCandidate }),
            Resolver = (input, _) => input.Select(candidate => new ResolvedLabelPlacement(candidate, candidate.ScreenAnchor)).ToArray(),
        };
        var planner = new PointTextLabelFramePlanner<TestPreparedTile>(
            new PointLabelCandidatePlanner(runtime),
            _ => prepared,
            hooks);
        using var plan = planner.PrepareFrame(
            new[] { new LabelFrameItem<TestPreparedTile>(new TilePlacement(tile, 0), lease) },
            Viewport(0, 1),
            CancellationToken.None);
        var joined = Assert.Single(plan.Placements);
        Assert.NotNull(joined.Icon);
        Assert.Single(joined.Glyphs);
        Assert.Equal("marker", joined.Icon!.Name);

        var foreignIcon = new PointIconCandidate(
            iconFrame with { ScreenAnchor = new ScreenPoint(11, 10) },
            iconLayout);
        var mismatchHooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { textCandidate }, 0, new[] { foreignIcon }),
            Resolver = (input, _) => input.Select(candidate => new ResolvedLabelPlacement(candidate, candidate.ScreenAnchor)).ToArray(),
        };
        var mismatchPlanner = new PointTextLabelFramePlanner<TestPreparedTile>(
            new PointLabelCandidatePlanner(runtime),
            _ => prepared,
            mismatchHooks);
        Assert.Throws<InvalidOperationException>(() => mismatchPlanner.PrepareFrame(
            new[] { new LabelFrameItem<TestPreparedTile>(new TilePlacement(tile, 0), CreateLease(tile)) },
            Viewport(0, 1),
            CancellationToken.None));

        var singletonHooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { textCandidate }, 0),
            Resolver = (input, _) => input.Select(candidate =>
                new ResolvedLabelPlacement(candidate, new ScreenPoint(99, 99))).ToArray(),
        };
        var singletonPlanner = new PointTextLabelFramePlanner<TestPreparedTile>(
            new PointLabelCandidatePlanner(runtime),
            _ => prepared,
            singletonHooks);
        Assert.Throws<InvalidOperationException>(() => singletonPlanner.PrepareFrame(
            new[] { new LabelFrameItem<TestPreparedTile>(new TilePlacement(tile, 0), CreateLease(tile)) },
            Viewport(0, 1),
            CancellationToken.None));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_RuntimeDisposeEndsPendingSpriteFlightAndBothCompletionsOnce()
    {
        var context = Context(StyleJson(string.Empty, "marker"));
        var resolver = new BlockingSpriteResolver();
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { });

        var request = runtime.EnsureSpriteAtlasRequested(SpritePixelRatio.OneX);
        Assert.Equal(SpriteEnsureResultKind.Accepted, request!.Kind);
        await resolver.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var dispose = runtime.DisposeAsync().AsTask();
        resolver.Release.TrySetResult(true);
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
        Assert.True(runtime.ExternalRetirementCompletion.IsCompletedSuccessfully);
        Assert.Equal(SpriteAssetManagerControlState.Disposed, runtime.SpriteManager!.GetControlState());

        var second = runtime.DisposeAsync().AsTask();
        Assert.True(second.IsCompleted);
        await second;
    }

    [Fact]
    public async Task A9_SdfSliceIsUnsupportedAndDoesNotBecomeAnIconCandidate()
    {
        var context = Context(StyleJson(string.Empty, "marker"));
        var resolver = new NoopResolver();
        var slice = new SpriteImageSlice(
            "marker",
            SpritePixelRatio.OneX,
            1,
            1,
            1,
            new byte[] { 255, 255, 255, 255 },
            isSdf: true);
        var hooks = Hooks(
            resolver,
            context,
            ensure: ratio => SpriteEnsureResult.Accepted(AtlasIdentity(context, resolver, ratio)),
            sprite: (_, _) => slice);
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, new Dictionary<string, MvtValue>());
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Empty(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, 1)).IconCandidates);
        Assert.Empty(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, 1)).IconCandidates);
        var diagnostic = Assert.Single(runtime.Collector.GetSnapshot(), entry =>
            entry.Diagnostic.JsonPath.EndsWith("layout.icon-image", StringComparison.Ordinal));
        Assert.Equal(StyleErrorCode.Unsupported, diagnostic.Diagnostic.Code);
        Assert.Equal(DiagnosticDisposition.SkipLabel, diagnostic.Diagnostic.Disposition);
        Assert.Equal(1, diagnostic.OccurrenceCount);
    }

    private static SymbolPreparationRuntimeTestHooks Hooks(
        IStyleAssetResolver resolver,
        StyleDocumentContext context,
        Func<IReadOnlyList<string>, int, GlyphRecord?>? glyph = null,
        Func<SpritePixelRatio, SpriteEnsureResult>? ensure = null,
        Func<SpritePixelRatio, string, SpriteImageSlice?>? sprite = null,
        Func<SpritePixelRatio, SpriteFailureSnapshot?>? failure = null) =>
        new()
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = glyph ?? ((_, codePoint) => Glyph(codePoint)),
            EnsureAtlasRequested = ensure,
            TryGetSprite = sprite,
            TryGetSpriteFailure = failure,
        };

    private static StyleDocumentContext Context(string json) =>
        StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));

    private static PreparedSymbolTileData Prepare(
        SymbolPreparationRuntime runtime,
        IReadOnlyDictionary<string, MvtValue> properties,
        TileId? tile = null,
        MvtGeometry? geometry = null)
    {
        var canonical = tile ?? new TileId(0, 0, 0);
        return runtime.PrepareTile(
            "src",
            canonical,
            new DecodedVectorTile(new[]
            {
                new DecodedLayer(
                    "roads",
                    2,
                    4096,
                    new[]
                    {
                        new DecodedFeature(
                            null,
                            geometry ?? new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) }),
                            properties),
                    }),
            }),
            new TileContentRevision(1));
    }

    private static ViewportSnapshot Viewport(double zoom, double scale, double bearing = 0) => new(
        new CameraState(new WorldXY(0, 0), zoom, bearing, Insets.Zero),
        new ViewportMetrics(new SizeD(512, 512), scale));

    private static string StyleJson(string text, string icon, string extraLayout = "", string paint = "")
    {
        var textJson = JsonSerializer.Serialize(text);
        var iconJson = JsonSerializer.Serialize(icon);
        var paintJson = string.IsNullOrWhiteSpace(paint) ? string.Empty : $",\"paint\":{paint}";
        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"opaque-sprite\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            "{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"text-field\":", textJson,
            ",\"text-font\":[\"A\"],\"text-size\":24,\"text-line-height\":1,\"text-max-width\":0,\"icon-image\":", iconJson,
            string.IsNullOrEmpty(extraLayout) ? "" : "," + extraLayout,
            "}", paintJson, "}]}");
    }

    private static string StyleJsonWithHiddenIcon() =>
        "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"opaque-sprite\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":["
        + "{\"id\":\"visible\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"\",\"text-font\":[\"A\"],\"icon-image\":\"marker\"}},"
        + "{\"id\":\"hidden\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"minzoom\":10,\"layout\":{\"text-field\":\"\",\"text-font\":[\"A\"],\"icon-image\":\"marker\"}}]}";

    private static GlyphRecord Glyph(int codePoint) => new(
        (uint)codePoint,
        ReadOnlyMemory<byte>.Empty,
        8,
        12,
        8,
        12,
        0,
        10,
        8);

    private static SpriteImageSlice Slice(string name, SpritePixelRatio ratio, int width, int height) =>
        new(
            name,
            ratio,
            ratio == SpritePixelRatio.OneX ? 1 : 2,
            width,
            height,
            Enumerable.Repeat((byte)255, checked(width * height * 4)).ToArray(),
            false);

    private static SpriteAtlasIdentity AtlasIdentity(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        SpritePixelRatio ratio) =>
        new(resolver, context.Base, context.Style.Sprite!, ratio);

    private static PreparedTileLease<TestPreparedTile> CreateLease(TileId tile)
    {
        var key = new PreparedTileKey("src", tile, new TileContentRevision(1), 1, RenderBackendKind.Skia);
        var raw = new TestPreparedTile(key);
        var lease = new PreparedTileLease<TestPreparedTile>(
            key,
            _ => new LeaseDrawPin<TestPreparedTile>(raw, static () => { }),
            static _ => { });
        return lease;
    }

    private sealed class TestPreparedTile(PreparedTileKey key) : IPreparedTile
    {
        public PreparedTileKey Key { get; } = key;
        public IReadOnlyList<IPreparedDrawable> Drawables { get; } = Array.Empty<IPreparedDrawable>();
        public void Dispose() { }
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class FixedSpriteResolver(IReadOnlyList<string> paths) : IStyleAssetResolver
    {
        private readonly string[] _paths = paths.ToArray();

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            var index = (request.PixelRatio, request.ArtifactKind) switch
            {
                (SpritePixelRatio.OneX, SpriteArtifactKind.Json) => 0,
                (SpritePixelRatio.OneX, SpriteArtifactKind.Png) => 1,
                (SpritePixelRatio.TwoX, SpriteArtifactKind.Json) => 2,
                (SpritePixelRatio.TwoX, SpriteArtifactKind.Png) => 3,
                _ => throw new InvalidOperationException("Unexpected sprite request."),
            };
            return ValueTask.FromResult<StyleAssetResult>(
                StyleAssetResult.FromFound(File.ReadAllBytes(_paths[index])));
        }
    }

    private sealed class BlockingSpriteResolver : IStyleAssetResolver
    {
        internal readonly TaskCompletionSource<bool> Entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public async ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return StyleAssetResult.FromNotFound();
        }
    }
}
