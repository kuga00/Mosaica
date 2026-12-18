using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

[Collection("SharedHookSerial")]
public sealed class SkiaLabelRenderingTests
{
    [Fact]
    public async Task VerticalPointGlyphPixelsUseTheReferenceQuadPivotAndKeepTheBitmapUpright()
    {
        var rendered = await RenderPointWritingMode("日", "vertical");
        var anchor = rendered.Placement.ScreenPosition;
        var glyph = Assert.Single(rendered.Placement.Glyphs);
        Assert.Equal(0, Assert.Single(rendered.Placement.GlyphRotations));
        Assert.Equal(-16, glyph.BaselineX, 8);
        Assert.Equal(-7, glyph.BaselineY, 8);
        var ink = rendered.Pixels.Select((pixel, index) => (pixel, x: index % 128, y: index / 128))
            .Where(value => value.pixel.Alpha > 0).ToArray();
        Assert.NotEmpty(ink);
        // Width 8, height 12, left 3 and top -2 relative to the translated baseline.
        Assert.Equal(anchor.X - 13, ink.Min(value => value.x), 8);
        Assert.Equal(anchor.X - 6, ink.Max(value => value.x), 8);
        Assert.Equal(anchor.Y - 5, ink.Min(value => value.y), 8);
        Assert.Equal(anchor.Y + 6, ink.Max(value => value.y), 8);
    }

    [Fact]
    public async Task HorizontalPointPixelsAreUnchangedAndIneligibleVerticalTextUsesTheSamePath()
    {
        var original = await RenderPointWritingMode("A19", null);
        foreach (var mode in new[] { "horizontal", "vertical" })
        {
            var rendered = await RenderPointWritingMode("A19", mode);
            Assert.Equal(original.Pixels, rendered.Pixels);
            Assert.Empty(rendered.Placement.GlyphRotations);
        }
        var cjk = await RenderPointWritingMode("日本語", null);
        Assert.Equal(cjk.Pixels, (await RenderPointWritingMode("日本語", "horizontal")).Pixels);
    }

    [Fact]
    public async Task VerticalLineGlyphCommandsHaveReferenceBitmapCorners()
    {
        var rendered = await RenderPointWritingMode("山a", null, line: true);
        var glyphs = rendered.Placement.Glyphs;
        Assert.Equal(2, glyphs.Count);
        Assert.Equal([0d, 90d], rendered.Placement.GlyphRotations);
        AssertCorners(0, -9, -25, 5, -1);
        AssertCorners(1, -8, 3, 16, 17);
        Assert.Contains(rendered.Pixels, pixel => pixel.Alpha > 0);

        void AssertCorners(int i, double left, double top, double right, double bottom)
        {
            var glyph = glyphs[i];
            var rect = SkiaTileRenderer.ComputeGlyphDestination(glyph, 1, paddingX: 3, paddingY: 3);
            var theta = rendered.Placement.GlyphRotations[i] * Math.PI / 180;
            var points = new[] { (rect.Left, rect.Top), (rect.Right, rect.Top), (rect.Right, rect.Bottom), (rect.Left, rect.Bottom) }
                .Select(p =>
                {
                    var x = p.Item1 - glyph.BaselineX;
                    var y = p.Item2 - glyph.BaselineY;
                    return (X: glyph.BaselineX + x * Math.Cos(theta) - y * Math.Sin(theta),
                        Y: glyph.BaselineY + x * Math.Sin(theta) + y * Math.Cos(theta));
                }).ToArray();
            Assert.Equal(left, points.Min(p => p.X), 6);
            Assert.Equal(top, points.Min(p => p.Y), 6);
            Assert.Equal(right, points.Max(p => p.X), 6);
            Assert.Equal(bottom, points.Max(p => p.Y), 6);
        }
    }

    [Theory]
    [InlineData("123")]
    [InlineData("ABC")]
    public async Task HorizontalLinePixelsAreUnchangedForLabelsWithoutAVerticalAlternative(string text)
    {
        var actual = await RenderPointWritingMode(text, null, line: true);
        var expected = await RenderPointWritingMode(text, null, line: true, keepUpright: false);
        // The fixture's source path is downward; compare against the same shape
        // with the path reversed so the existing horizontal flip is preserved.
        Assert.Contains(actual.Pixels, pixel => pixel.Alpha > 0);
        Assert.Equal(expected.Pixels, actual.Pixels);
    }

    private static async Task<(LabelPlacementResult Placement, SKColor[] Pixels)> RenderPointWritingMode(
        string text, string? mode, bool line = false, bool keepUpright = true)
    {
        var writingMode = mode is null ? "" : $",\"text-writing-mode\":[\"{mode}\"]";
        var lineLayout = line ? $",\"symbol-placement\":\"line-center\",\"text-keep-upright\":{(keepUpright ? "true" : "false")}" : "";
        var anchor = line ? "center" : "top-left";
        var style = $$$"""
            {"version":8,"glyphs":"glyphs","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"labels","type":"symbol","source":"src","source-layer":"places",
             "layout":{"text-field":"{{{text}}}","text-font":["A"],"text-size":24,"text-padding":0,
             "text-line-height":1,"text-anchor":"{{{anchor}}}"{{{writingMode}}}{{{lineLayout}}}}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(style), new StyleBaseLocation("point-writing-mode"));
        var bitmapBytes = Enumerable.Repeat((byte)255, line ? 14 * 24 : 96).ToArray();
        await using var runtime = new SymbolPreparationRuntime(context, new FixtureGlyphResolver([]),
            GlyphBitmapLayout.Create(line ? 3 : 0, line ? 3 : 0), static () => { }, testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, codePoint) => line
                    ? new GlyphRecord((uint)codePoint, bitmapBytes, 14, 24, 8, 18, 1, -4, 14)
                    : new GlyphRecord((uint)codePoint, bitmapBytes, 8, 12, 8, 12, 3, -2, 8),
            });
        MvtGeometry geometry = line
            ? keepUpright
                ? new MvtLineGeometry([[new(256, 176), new(256, 336)]])
                : new MvtLineGeometry([[new(256, 336), new(256, 176)]])
            : new MvtPointGeometry([new TileLocalPoint(256, 256)]);
        var feature = new DecodedFeature(null, geometry,
            new Dictionary<string, MvtValue>());
        var renderer = new SkiaTileRenderer();
        using var tile = new SkiaSymbolTilePreparer(renderer, runtime).PrepareTile("src", new(0, 0, 0),
            new DecodedVectorTile([new DecodedLayer("places", 2, 512, [feature])]), context.Style, new(1));
        using var lease = new PreparedTileLease<SkiaPreparedTile>(tile.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(tile, static () => { }), static _ => { });
        var viewport = SkiaTestFixtures.Viewport(new SizeD(128, 128));
        var planner = new PointTextLabelFramePlanner<SkiaPreparedTile>(new PointLabelCandidatePlanner(runtime),
            prepared => prepared.PreparedSymbols);
        using var plan = planner.PrepareFrame(
            [new LabelFrameItem<SkiaPreparedTile>(new TilePlacement(tile.Key.Tile, 0), lease)], viewport, CancellationToken.None);
        var placement = Assert.Single(plan.Placements);
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(128, 128), 1);
        using var frame = renderer.BeginFrame(surface, viewport);
        renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        return (placement, bitmap.Pixels);
    }

    [Fact]
    public async Task SymbolExpressionSizeAndColorReachRenderedPixels()
    {
        const string styleJson = """
            {"version":8,"glyphs":"glyphs","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"labels","type":"symbol","source":"src","source-layer":"places",
             "layout":{"text-field":"A","text-font":["A"],"text-size":["get","size"]},
             "paint":{"text-color":["match",["get","size"],24,"#ff0000","#0000ff"]}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(styleJson), new StyleBaseLocation("symbol-expression"));
        var glyph = new GlyphRecord('A', Enumerable.Repeat((byte)255, 64).ToArray(), 8, 8, 8, 8, 0, 8, 8);
        await using var runtime = new SymbolPreparationRuntime(context, new FixtureGlyphResolver([]),
            GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, codePoint) => codePoint == 'A' ? glyph : null,
            });
        DecodedFeature Feature(double x, int size) => new(null,
            new MvtPointGeometry([new TileLocalPoint(x, 256)]),
            new Dictionary<string, MvtValue> { ["size"] = MvtValue.FromDouble(size) });
        var renderer = new SkiaTileRenderer();
        using var tile = new SkiaSymbolTilePreparer(renderer, runtime).PrepareTile("src", new(0, 0, 0),
            new DecodedVectorTile([new DecodedLayer("places", 2, 512, [Feature(226, 24), Feature(286, 48)])]),
            context.Style, new TileContentRevision(1));
        using var lease = new PreparedTileLease<SkiaPreparedTile>(tile.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(tile, static () => { }), static _ => { });
        var viewport = SkiaTestFixtures.Viewport(new SizeD(128, 128));
        var planner = new PointTextLabelFramePlanner<SkiaPreparedTile>(new PointLabelCandidatePlanner(runtime),
            prepared => prepared.PreparedSymbols);
        using var plan = planner.PrepareFrame(
            [new LabelFrameItem<SkiaPreparedTile>(new TilePlacement(tile.Key.Tile, 0), lease)], viewport, CancellationToken.None);
        Assert.Equal(2, plan.Placements.Count);
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(128, 128), 1);
        using var frame = renderer.BeginFrame(surface, viewport);
        renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        var red = bitmap.Pixels.Count(pixel => pixel.Red == 255 && pixel.Blue == 0 && pixel.Alpha == 255);
        var blue = bitmap.Pixels.Count(pixel => pixel.Blue == 255 && pixel.Red == 0 && pixel.Alpha == 255);
        Assert.True(red > 0, "The smaller feature must draw red pixels.");
        Assert.True(blue > red * 2, "The larger feature must draw substantially more blue pixels.");
    }

    [Fact]
    public void A1_SkiaRendererImplementsExactLabelInterface()
    {
        Assert.Contains(
            typeof(SkiaTileRenderer).GetInterfaces(),
            static type => type == typeof(ILabelRenderer<SkiaPreparedTile, SkiaRenderFrame>));
        Assert.Equal(
            typeof(void),
            typeof(SkiaTileRenderer).GetMethod(
                nameof(SkiaTileRenderer.DrawLabels),
                [typeof(SkiaRenderFrame), typeof(ResolvedLabelFramePlan<SkiaPreparedTile>)])!.ReturnType);
    }

    [Fact]
    public void D9_NativeDrawSiteRecordsPerLabelDrawAndClipOutcome()
    {
        var collector = new LabelPathDiagnosticCollector();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(32, 32));
        var frameIdentity = HostingFrameId.Create(1, 2, 3, viewport);
        using var diagnosticScope = collector.BeginPresentation(frameIdentity);
        var presentationLease = Assert.IsType<LabelPathPresentationLease>(diagnosticScope.Lease);
        var label = new LabelTraceId(
            new PreparedLabelIdentity(
                "source",
                new TileId(0, 0, 0),
                new TileContentRevision(1),
                1,
                "label",
                0,
                "roads",
                0,
                0),
            new TilePlacement(new TileId(0, 0, 0), 0),
            MapPresentationOrigin.Target,
            LabelRole.Text);
        var placement = new LabelPlacementResult(
            "label",
            new ScreenPoint(2, 2),
            24,
            0,
            LabelColor("#ff0000"),
            LabelColor("#000000"),
            1,
            0,
            0,
            [Glyph(bitmap: [255])],
            diagnosticLabels: [label]);

        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);
        using var plan = Plan(placement);
        new SkiaTileRenderer().DrawLabels(frame, plan, collector, presentationLease);
        diagnosticScope.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

        var events = collector.GetSnapshot()
            .SelectMany(static snapshot => snapshot.Events)
            .Where(static @event => @event.Stage == LabelDiagnosticStage.D9Skia)
            .ToArray();
        Assert.Contains(events, @event =>
            @event.Label == label
            && @event.Reason == LabelDiagnosticReason.Drawn
            && @event.DrawMetrics is { AlphaWork: > 0 }
            && @event.DrawMetrics.Value.Right > @event.DrawMetrics.Value.Left);
        Assert.Contains(adapter.Operations, static operation => operation == "draw-image");
    }

    [Fact]
    public void D9_RecordsClipOutsideEmptyAlphaAndValidationFailureAtTheNativeBoundary()
    {
        var collector = new LabelPathDiagnosticCollector();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(32, 32));
        var frameIdentity = HostingFrameId.Create(1, 2, 3, viewport);
        using var diagnosticScope = collector.BeginPresentation(frameIdentity);
        var presentationLease = Assert.IsType<LabelPathPresentationLease>(diagnosticScope.Lease);
        var label = new LabelTraceId(
            new PreparedLabelIdentity(
                "source",
                new TileId(0, 0, 0),
                new TileContentRevision(1),
                1,
                "label",
                0,
                "roads",
                0,
                0),
            new TilePlacement(new TileId(0, 0, 0), 0),
            MapPresentationOrigin.Target,
            LabelRole.Text);

        var adapter = new TestCanvasAdapter();
        using (var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0)))
        using (var frame = new SkiaTileRenderer().BeginFrame(surface, viewport))
        using (var plan = Plan(new LabelPlacementResult(
            "outside",
            new ScreenPoint(-100, -100),
            24,
            0,
            LabelColor("#ff0000"),
            LabelColor("#000000"),
            1,
            0,
            0,
            [Glyph(bitmap: [255])],
            diagnosticLabels: [label])))
        {
            new SkiaTileRenderer().DrawLabels(frame, plan, collector, presentationLease);
        }

        using (var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0)))
        using (var frame = new SkiaTileRenderer().BeginFrame(surface, viewport))
        using (var plan = Plan(new LabelPlacementResult(
            "empty",
            new ScreenPoint(2, 2),
            24,
            0,
            LabelColor("#ff0000"),
            LabelColor("#000000"),
            0,
            0,
            0,
            [Glyph(bitmap: [255])],
            diagnosticLabels: [label])))
        {
            new SkiaTileRenderer().DrawLabels(frame, plan, collector, presentationLease);
        }

        using (var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0)))
        using (var frame = new SkiaTileRenderer().BeginFrame(surface, viewport))
        using (var plan = Plan(new LabelPlacementResult(
            "invalid",
            new ScreenPoint(2, 2),
            24,
            0,
            LabelColor("#ff0000"),
            LabelColor("#000000"),
            1,
            0,
            0,
            [Glyph(bitmap: [1, 2, 3], bitmapWidth: 2, bitmapHeight: 2)],
            diagnosticLabels: [label])))
        {
            Assert.Throws<InvalidOperationException>(() =>
                new SkiaTileRenderer().DrawLabels(frame, plan, collector, presentationLease));
        }

        diagnosticScope.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

        var events = collector.GetSnapshot()
            .SelectMany(static snapshot => snapshot.Events)
            .Where(static @event => @event.Stage == LabelDiagnosticStage.D9Skia)
            .ToArray();
        Assert.Contains(events, @event => @event.Label == label && @event.Reason == LabelDiagnosticReason.ClipOutside
            && @event.DrawMetrics is { AlphaWork: > 0 });
        Assert.Contains(events, @event => @event.Label == label && @event.Reason == LabelDiagnosticReason.EmptyPayload);
        Assert.Contains(events, @event => @event.Label == label && @event.Reason == LabelDiagnosticReason.DrawException);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_D9UsesExactLeaseAcrossSameIdInterleaveAndNullLeaseRecordsNothing()
    {
        var collector = new LabelPathDiagnosticCollector();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(32, 32));
        var frameIdentity = HostingFrameId.Create(8, 5, 3, viewport);
        using var presentationA = collector.BeginPresentation(frameIdentity);
        using var presentationB = collector.BeginPresentation(frameIdentity);
        var leaseA = Assert.IsType<LabelPathPresentationLease>(presentationA.Lease);
        var leaseB = Assert.IsType<LabelPathPresentationLease>(presentationB.Lease);
        var labelA = Trace(featureOrdinal: 10);
        var labelB = Trace(featureOrdinal: 20);
        var drawEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseDraw = new ManualResetEventSlim(false);
        var drawA = Task.Run(() =>
        {
            var adapterA = new TestCanvasAdapter
            {
                BeforeImageDraw = () =>
                {
                    drawEntered.TrySetResult(true);
                    releaseDraw.Wait(TimeSpan.FromSeconds(5));
                },
            };
            using var surfaceA = SkiaRenderSurface.ForTesting(
                adapterA,
                new SizeD(32, 32),
                new PhysicalPoint(0, 0));
            using var frameA = new SkiaTileRenderer().BeginFrame(surfaceA, viewport);
            using var planA = D9Plan("A", labelA);
            new SkiaTileRenderer().DrawLabels(frameA, planA, collector, leaseA);
        });

        await drawEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var adapterB = new TestCanvasAdapter();
        using (var surfaceB = SkiaRenderSurface.ForTesting(
                   adapterB,
                   new SizeD(32, 32),
                   new PhysicalPoint(0, 0)))
        using (var frameB = new SkiaTileRenderer().BeginFrame(surfaceB, viewport))
        using (var planB = D9Plan("B", labelB))
        {
            new SkiaTileRenderer().DrawLabels(frameB, planB, collector, leaseB);
        }

        presentationB.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
        Assert.True(leaseA.IsActive);
        Assert.False(leaseB.IsActive);
        releaseDraw.Set();
        await drawA.WaitAsync(TimeSpan.FromSeconds(5));
        presentationA.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

        using var nullPresentation = collector.BeginPresentation(frameIdentity);
        var nullLabel = Trace(featureOrdinal: 30);
        var nullAdapter = new TestCanvasAdapter();
        using (var nullSurface = SkiaRenderSurface.ForTesting(
                   nullAdapter,
                   new SizeD(32, 32),
                   new PhysicalPoint(0, 0)))
        using (var nullFrame = new SkiaTileRenderer().BeginFrame(nullSurface, viewport))
        using (var nullPlan = D9Plan("null", nullLabel))
        {
            new SkiaTileRenderer().DrawLabels(
                nullFrame,
                nullPlan,
                collector,
                presentationLease: null);
        }
        Assert.Contains("draw-image", nullAdapter.Operations);
        nullPresentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

        var bundles = collector.GetExport().PresentationFrameBundles
            .Where(bundle => bundle.HostingFrame == frameIdentity)
            .ToArray();
        Assert.Equal(3, bundles.Length);
        AssertBundle(bundles, labelA, labelB, nullLabel);
        AssertBundle(bundles, labelB, labelA, nullLabel);
        var nullBundle = Assert.Single(
            bundles,
            bundle => bundle.PresentationSnapshot.Events.All(@event =>
                @event.Label != labelA && @event.Label != labelB));
        Assert.DoesNotContain(
            nullBundle.PresentationSnapshot.Events,
            @event => @event.Stage == LabelDiagnosticStage.D9Skia || @event.Label == nullLabel);

        static void AssertBundle(
            IReadOnlyList<PresentationFrameBundle> bundles,
            LabelTraceId expected,
            LabelTraceId other,
            LabelTraceId nullLabel)
        {
            var bundle = Assert.Single(
                bundles,
                candidate => candidate.PresentationSnapshot.Events.Any(@event => @event.Label == expected));
            Assert.Contains(
                bundle.PresentationSnapshot.Events,
                @event => @event.Label == expected && @event.Reason == LabelDiagnosticReason.Drawn);
            Assert.Contains(
                bundle.PresentationSnapshot.Events,
                @event => @event.Label == expected && @event.Reason == LabelDiagnosticReason.ClipOutside);
            Assert.DoesNotContain(
                bundle.PresentationSnapshot.Events,
                @event => @event.Label == other || @event.Label == nullLabel);
        }

        static ResolvedLabelFramePlan<SkiaPreparedTile> D9Plan(string group, LabelTraceId label) =>
            Plan(
                new LabelPlacementResult(
                    group + "-drawn",
                    new ScreenPoint(2, 2),
                    24,
                    0,
                    LabelColor("#ff0000"),
                    LabelColor("#000000"),
                    1,
                    0,
                    0,
                    [Glyph(bitmap: [255])],
                    diagnosticLabels: [label]),
                new LabelPlacementResult(
                    group + "-outside",
                    new ScreenPoint(-100, -100),
                    24,
                    0,
                    LabelColor("#ff0000"),
                    LabelColor("#000000"),
                    1,
                    0,
                    0,
                    [Glyph(bitmap: [255])],
                    diagnosticLabels: [label]));

        static LabelTraceId Trace(int featureOrdinal) => new(
            new PreparedLabelIdentity(
                "source",
                new TileId(0, 0, 0),
                new TileContentRevision(1),
                1,
                "label-" + featureOrdinal,
                0,
                "roads",
                featureOrdinal,
                0),
            new TilePlacement(new TileId(0, 0, 0), 0),
            MapPresentationOrigin.Target,
            LabelRole.Text);
    }

    [Fact]
    public void A2_NoOpEmptyAndMetricsOnlyTouchNoNativeImageOperations()
    {
        var renderer = new SkiaTileRenderer();
        var adapter = new TestCanvasAdapter();
        var snapshots = new List<SkiaGlyphAtlasSnapshot>();
        var previousSnapshot = SkiaTileRenderer.GlyphAtlasSnapshotForTesting;
        SkiaTileRenderer.GlyphAtlasSnapshotForTesting = snapshots.Add;
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        try
        {
            var noOpViewport = SkiaTestFixtures.Viewport(new SizeD(0, 32));
            using (var noOp = renderer.BeginFrame(surface, noOpViewport))
            using (var plan = Plan(Placement([MetricsGlyph()])))
            {
                renderer.DrawLabels(noOp, plan);
            }

            using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32))))
            using (var empty = EmptyPlan())
            {
                adapter.Operations.Clear();
                renderer.DrawLabels(frame, empty);
            }

            using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32))))
            using (var metrics = Plan(Placement([MetricsGlyph()])))
            {
                adapter.Operations.Clear();
                renderer.DrawLabels(frame, metrics);
            }

            Assert.Empty(adapter.DrawnImages);
            Assert.Empty(snapshots);
        }
        finally
        {
            SkiaTileRenderer.GlyphAtlasSnapshotForTesting = previousSnapshot;
        }
    }

    [Fact]
    public void A2_InvalidBitmapIsRejectedBeforeCanvasTouch()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        adapter.Operations.Clear();
        using var plan = Plan(Placement([Glyph(bitmap: [1, 2, 3], bitmapWidth: 2, bitmapHeight: 2)]));

        Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));
        Assert.Empty(adapter.Operations);
        Assert.False(frame.IsFaulted);
    }

    [Fact]
    public void A3_AtlasDeduplicatesBytesAndKeepsSourceGutters()
    {
        var adapter = new TestCanvasAdapter();
        var snapshots = new List<SkiaGlyphAtlasSnapshot>();
        var disposedBitmaps = new List<SKBitmap>();
        var disposedImages = new List<SKImage>();
        var previous = SkiaTileRenderer.GlyphAtlasSnapshotForTesting;
        var previousBitmapDispose = SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting;
        var previousImageDispose = SkiaTileRenderer.GlyphAtlasImageDisposedForTesting;
        SkiaTileRenderer.GlyphAtlasSnapshotForTesting = snapshots.Add;
        SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = disposedBitmaps.Add;
        SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = disposedImages.Add;
        try
        {
            using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(64, 64), new PhysicalPoint(0, 0));
            using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
            var first = Glyph(bitmap: [0, 128, 255, 128], bitmapWidth: 2, bitmapHeight: 2, width: 2, height: 2);
            var second = Glyph(bitmap: [0, 128, 255, 128], bitmapWidth: 2, bitmapHeight: 2, width: 2, height: 2, codePoint: 66);
            using var plan = Plan(
                Placement([first]),
                Placement([second], new ScreenPoint(10, 4)));
            new SkiaTileRenderer().DrawLabels(frame, plan);

            Assert.Single(snapshots);
            Assert.Equal(1, snapshots[0].PageCount);
            Assert.Equal(16, snapshots[0].AllocatedPixels);
            Assert.Equal(2, adapter.DrawnImageSources.Count);
            Assert.Same(adapter.DrawnImages[0], adapter.DrawnImages[1]);
            Assert.Equal(adapter.DrawnImageSources[0], adapter.DrawnImageSources[1]);
            Assert.Equal(1, adapter.DrawnImageSources[0].Left);
            Assert.Equal(1, adapter.DrawnImageSources[0].Top);
            Assert.Single(disposedBitmaps);
            Assert.Single(disposedImages);
        }
        finally
        {
            SkiaTileRenderer.GlyphAtlasSnapshotForTesting = previous;
            SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = previousBitmapDispose;
            SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = previousImageDispose;
        }
    }

    [Fact]
    public void A3_HashCollisionAndSameCodePointDifferentBytesRemainDistinct()
    {
        var adapter = new TestCanvasAdapter();
        var snapshots = new List<SkiaGlyphAtlasSnapshot>();
        var previousSnapshot = SkiaTileRenderer.GlyphAtlasSnapshotForTesting;
        var previousHash = SkiaTileRenderer.GlyphBitmapHashForTesting;
        SkiaTileRenderer.GlyphAtlasSnapshotForTesting = snapshots.Add;
        SkiaTileRenderer.GlyphBitmapHashForTesting = _ => 7;
        try
        {
            using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
            using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
            var first = Glyph(bitmap: [255], codePoint: 65);
            var second = Glyph(bitmap: [127], codePoint: 65);
            using var plan = Plan(Placement([first, second]));
            new SkiaTileRenderer().DrawLabels(frame, plan);

            Assert.Single(snapshots);
            Assert.True(snapshots[0].AllocatedPixels > 9);
            Assert.Equal(2, adapter.DrawnImageSources.Count);
            Assert.NotEqual(adapter.DrawnImageSources[0], adapter.DrawnImageSources[1]);
        }
        finally
        {
            SkiaTileRenderer.GlyphAtlasSnapshotForTesting = previousSnapshot;
            SkiaTileRenderer.GlyphBitmapHashForTesting = previousHash;
        }
    }

    [Fact]
    public void A3_AtlasZeroGutterAndCallerBufferSnapshotAreStable()
    {
        var firstBytes = new byte[] { 255, 0 };
        var secondBytes = new byte[] { 0, 255 };
        var works = new[]
        {
            AtlasWork(firstBytes, 2, 1),
            AtlasWork(secondBytes, 2, 1),
        };

        using var atlas = SkiaGlyphAtlasLease.Build(works);
        var page = Assert.Single(atlas.PagesForTesting);
        firstBytes[0] = 0;

        Assert.Equal((byte)255, page.Bitmap.GetPixel(1, 1).Alpha);
        Assert.Equal((byte)0, page.Bitmap.GetPixel(3, 1).Alpha);
        Assert.Equal((byte)0, page.Bitmap.GetPixel(6, 1).Alpha);
    }

    [Fact]
    public void A4_P9_7b2_GlyphPixelAndSingleEdgeBoundsAreValidatedBeforeAllocation()
    {
        var accepted = AtlasWork(new byte[2046], 2046, 1);
        using (var atlas = SkiaGlyphAtlasLease.Build([accepted]))
        {
            var page = Assert.Single(atlas.PagesForTesting);
            Assert.Equal(2048, page.Width);
            Assert.Equal(3, page.Height);
        }

        var tooWide = AtlasWork(new byte[2047], 2047, 1);
        Assert.Throws<InvalidOperationException>(() => SkiaGlyphAtlasLease.Build([tooWide]));

        var first = AtlasWork(new byte[2046 * 2046], 2046, 2046);
        var secondBytes = new byte[2046 * 2046];
        secondBytes[0] = 1;
        var second = AtlasWork(secondBytes, 2046, 2046, codePoint: 66);
        using var multiPage = SkiaGlyphAtlasLease.Build([first, second]);
        Assert.Equal(2, multiPage.PagesForTesting.Count);
        Assert.Equal(2L * 2048 * 2048, multiPage.AllocatedPixels);
    }

    [Fact]
    public void A4_P9_7b2_PackedPixelLimitRejectsBeforeNativePageAllocation()
    {
        var works = Enumerable.Range(0, 5)
            .Select(index =>
            {
                var bytes = new byte[2046 * 2046];
                bytes[0] = (byte)(index + 1);
                return AtlasWork(bytes, 2046, 2046, codePoint: 65 + index);
            })
            .ToArray();
        var snapshots = new List<SkiaGlyphAtlasSnapshot>();
        var previous = SkiaTileRenderer.GlyphAtlasSnapshotForTesting;
        SkiaTileRenderer.GlyphAtlasSnapshotForTesting = snapshots.Add;
        try
        {
            Assert.Throws<InvalidOperationException>(() => SkiaGlyphAtlasLease.Build(works));
            Assert.Empty(snapshots);
        }
        finally
        {
            SkiaTileRenderer.GlyphAtlasSnapshotForTesting = previous;
        }
    }

    [Fact]
    public void A4_P9_7b2_PageCountBoundaryAndFragmentedRowsUseBoundedPacking()
    {
        Assert.True(SkiaGlyphAtlasLease.IsPageCountAllowedForTesting(64));
        Assert.False(SkiaGlyphAtlasLease.IsPageCountAllowedForTesting(65));
        Assert.Equal(64, SkiaGlyphAtlasLease.MaxPageCount);
        Assert.Equal(16L * 1024 * 1024, SkiaGlyphAtlasLease.MaxPixels);

        var fragmented = new SkiaAtlasPagePlan();
        var wide = new SkiaBitmapIdentity(1023, 1023, new byte[1023 * 1023]);
        var narrow = new SkiaBitmapIdentity(1, 1023, new byte[1023]);
        Assert.True(fragmented.TryPlace(wide, out var first));
        Assert.True(fragmented.TryPlace(narrow, out var second));
        Assert.Equal(1026, first.X + wide.Width + 2);
        Assert.Equal(first.Y, second.Y);
        Assert.Equal(1027, fragmented.Width);
        Assert.Equal(1025, fragmented.Height);
    }

    [Fact]
    public void A4_P9_7b2_ActualSixtyFourPageBoundaryIsAcceptedAndSixtyFiveIsRejected()
    {
        var works = new List<SkiaLabelGlyphWork>();
        for (var index = 0; index < 32; index++)
        {
            var tallBytes = new byte[2046];
            tallBytes[0] = (byte)(index + 1);
            works.Add(AtlasWork(tallBytes, 1, 2046, codePoint: 200 + index * 2));

            var wideBytes = new byte[2046];
            wideBytes[0] = (byte)(index + 101);
            works.Add(AtlasWork(wideBytes, 2046, 1, codePoint: 201 + index * 2));
        }

        using (var atlas = SkiaGlyphAtlasLease.Build(works))
        {
            Assert.Equal(64, atlas.PagesForTesting.Count);
            Assert.Equal(64L * 2048 * 3, atlas.AllocatedPixels);
        }

        var extraBytes = new byte[2046];
        extraBytes[0] = 250;
        works.Add(AtlasWork(extraBytes, 1, 2046, codePoint: 999));
        Assert.Throws<InvalidOperationException>(() => SkiaGlyphAtlasLease.Build(works));
    }

    [Fact]
    public void A4_P9_7b2_FragmentedPackedAreaRejectsBeforeNativeAllocationEvenWhenBytesAreSmall()
    {
        var works = new List<SkiaLabelGlyphWork>();
        for (var index = 0; index < 5; index++)
        {
            var wideBytes = new byte[2046];
            wideBytes[0] = (byte)(index + 1);
            works.Add(AtlasWork(wideBytes, 2046, 1, codePoint: 100 + index * 2));

            var tallBytes = new byte[2044];
            tallBytes[0] = (byte)(index + 11);
            works.Add(AtlasWork(tallBytes, 1, 2044, codePoint: 101 + index * 2));
        }

        Assert.True(works.Sum(static work => work.Identity.Bytes.Length) < SkiaGlyphAtlasLease.MaxPixels);
        var snapshots = new List<SkiaGlyphAtlasSnapshot>();
        var previous = SkiaTileRenderer.GlyphAtlasSnapshotForTesting;
        SkiaTileRenderer.GlyphAtlasSnapshotForTesting = snapshots.Add;
        try
        {
            Assert.Throws<InvalidOperationException>(() => SkiaGlyphAtlasLease.Build(works));
            Assert.Empty(snapshots);
        }
        finally
        {
            SkiaTileRenderer.GlyphAtlasSnapshotForTesting = previous;
        }
    }

    [Fact]
    public void A5_P9_7b2_SpriteDistinctPixelLimitAcceptsExactAndRejectsPlusOne()
    {
        Assert.Equal(6_291_456L, SkiaSpriteImageLease.MaxPixels);
        var first = SpriteSlice("first", 1, 1);
        var second = SpriteSlice("second", 1, 1);

        using (var exact = SkiaSpriteImageLease.BuildForTesting(
                   [IconCommand(first), IconCommand(second)],
                   maxPixels: 2))
        {
            Assert.Equal(2, exact.EntryCount);
            Assert.True(exact.TryGetEntry(first, out _));
            Assert.True(exact.TryGetEntry(second, out _));
        }

        var rejected = Assert.Throws<InvalidOperationException>(() =>
            SkiaSpriteImageLease.BuildForTesting(
                [IconCommand(first), IconCommand(second)],
                maxPixels: 1));
        Assert.Contains("pixel limit", rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A5_P9_7b2_SpriteDuplicateSliceChargesOnceByReference()
    {
        var slice = SpriteSlice("duplicate", 1, 1);
        using var lease = SkiaSpriteImageLease.BuildForTesting(
            [IconCommand(slice), IconCommand(slice)],
            maxPixels: 1);

        Assert.Equal(1, lease.EntryCount);
        Assert.True(lease.TryGetEntry(slice, out var entry));
        Assert.Same(slice, entry.Slice);
    }

    [Fact]
    public void A5_P9_7b2_SpriteOverLimitFailsBeforeNativeBitmapAllocation()
    {
        var first = SpriteSlice("first", 1, 1);
        var second = SpriteSlice("second", 1, 1);
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        SkiaTileRenderer.LabelResourceFaultForTesting = static kind =>
            kind == SkiaLabelResourceKind.SpriteBitmap
                ? new InvalidOperationException("bitmap allocation reached")
                : null;
        try
        {
            var failure = Assert.Throws<InvalidOperationException>(() =>
                SkiaSpriteImageLease.BuildForTesting(
                    [IconCommand(first), IconCommand(second)],
                    maxPixels: 1));
            Assert.Contains("pixel limit", failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
        }
    }

    [Fact]
    public void A5_P9_7b2_SpriteBuildRollbackDisposesCreatedEntriesExactlyOnce()
    {
        var first = SpriteSlice("first", 1, 1);
        var second = SpriteSlice("second", 1, 1);
        var bitmapDisposed = 0;
        var imageDisposed = 0;
        var bitmapAttempts = 0;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var previousBitmapDisposed = SkiaTileRenderer.SpriteBitmapDisposedForTesting;
        var previousImageDisposed = SkiaTileRenderer.SpriteImageDisposedForTesting;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind == SkiaLabelResourceKind.SpriteBitmap
                && Interlocked.Increment(ref bitmapAttempts) == 2
                ? new InvalidOperationException("second bitmap allocation")
                : null;
        SkiaTileRenderer.SpriteBitmapDisposedForTesting = _ => Interlocked.Increment(ref bitmapDisposed);
        SkiaTileRenderer.SpriteImageDisposedForTesting = _ => Interlocked.Increment(ref imageDisposed);
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
                SkiaSpriteImageLease.BuildForTesting(
                    [IconCommand(first), IconCommand(second)],
                    maxPixels: 2));
            Assert.Equal(1, bitmapDisposed);
            Assert.Equal(1, imageDisposed);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
            SkiaTileRenderer.SpriteBitmapDisposedForTesting = previousBitmapDisposed;
            SkiaTileRenderer.SpriteImageDisposedForTesting = previousImageDisposed;
        }
    }

    [Fact]
    public void A5_P9_7b2_SpriteBuildRollbackDisposesEntriesInReverseCreationOrder()
    {
        var first = SpriteSlice("first", 1, 1);
        var second = SpriteSlice("second", 2, 1);
        var third = SpriteSlice("third", 3, 1);
        var copies = new List<SkiaSpriteCopySnapshot>();
        var imageOrder = new List<string>();
        var bitmapOrder = new List<string>();
        var bitmapAttempts = 0;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var previousCopy = SkiaTileRenderer.SpriteCopyForTesting;
        var previousBitmapDisposed = SkiaTileRenderer.SpriteBitmapDisposedForTesting;
        var previousImageDisposed = SkiaTileRenderer.SpriteImageDisposedForTesting;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind == SkiaLabelResourceKind.SpriteBitmap
                && Interlocked.Increment(ref bitmapAttempts) == 3
                ? new InvalidOperationException("third bitmap allocation")
                : null;
        SkiaTileRenderer.SpriteCopyForTesting = copies.Add;
        SkiaTileRenderer.SpriteBitmapDisposedForTesting = bitmap =>
            bitmapOrder.Add(bitmap.Width switch
            {
                1 => "first",
                2 => "second",
                _ => "unexpected",
            });
        SkiaTileRenderer.SpriteImageDisposedForTesting = image =>
            imageOrder.Add(image.Width switch
            {
                1 => "first",
                2 => "second",
                _ => "unexpected",
            });
        try
        {
            var failure = Assert.Throws<InvalidOperationException>(() =>
                SkiaSpriteImageLease.BuildForTesting(
                    [IconCommand(first), IconCommand(second), IconCommand(third)],
                    maxPixels: 6));

            Assert.Equal("third bitmap allocation", failure.Message);
            Assert.Equal(new[] { "first", "second" }, copies.Select(static copy => copy.Name));
            Assert.Equal(new[] { "second", "first" }, imageOrder);
            Assert.Equal(new[] { "second", "first" }, bitmapOrder);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
            SkiaTileRenderer.SpriteCopyForTesting = previousCopy;
            SkiaTileRenderer.SpriteBitmapDisposedForTesting = previousBitmapDisposed;
            SkiaTileRenderer.SpriteImageDisposedForTesting = previousImageDisposed;
        }
    }

    [Fact]
    public void A6_P9_7b2_TextIconAndCombinedDrawReleaseFrameLocalSpriteLease()
    {
        var disposedBitmaps = 0;
        var disposedImages = 0;
        var previousBitmapDisposed = SkiaTileRenderer.SpriteBitmapDisposedForTesting;
        var previousImageDisposed = SkiaTileRenderer.SpriteImageDisposedForTesting;
        SkiaTileRenderer.SpriteBitmapDisposedForTesting = _ => Interlocked.Increment(ref disposedBitmaps);
        SkiaTileRenderer.SpriteImageDisposedForTesting = _ => Interlocked.Increment(ref disposedImages);
        try
        {
            var adapter = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(
                adapter,
                new SizeD(48, 48),
                new PhysicalPoint(0, 0));
            var renderer = new SkiaTileRenderer();
            var slice = SpriteSlice("marker", 1, 1);
            using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(48, 48))))
            using (var plan = Plan(Placement([], icon: IconCommand(slice))))
            {
                renderer.DrawLabels(frame, plan);
            }

            using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(48, 48))))
            using (var plan = Plan(Placement([Glyph(bitmap: [255])], icon: IconCommand(slice))))
            {
                renderer.DrawLabels(frame, plan);
            }

            using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(48, 48))))
            using (var plan = Plan(Placement([Glyph(bitmap: [255])])))
            {
                renderer.DrawLabels(frame, plan);
            }

            Assert.Equal(2, disposedBitmaps);
            Assert.Equal(2, disposedImages);
            Assert.Equal(4, adapter.Operations.Count(static operation => operation == "draw-image"));
        }
        finally
        {
            SkiaTileRenderer.SpriteBitmapDisposedForTesting = previousBitmapDisposed;
            SkiaTileRenderer.SpriteImageDisposedForTesting = previousImageDisposed;
        }
    }

    [Fact]
    public void A6_P9_7b2_SpriteDrawFaultPreservesPrimaryAndReleasesLeaseExactlyOnce()
    {
        var disposedBitmaps = 0;
        var disposedImages = 0;
        var drawFailure = new InvalidOperationException("sprite draw primary");
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var previousBitmapDisposed = SkiaTileRenderer.SpriteBitmapDisposedForTesting;
        var previousImageDisposed = SkiaTileRenderer.SpriteImageDisposedForTesting;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind == SkiaLabelResourceKind.SpriteImageDraw ? drawFailure : null;
        SkiaTileRenderer.SpriteBitmapDisposedForTesting = _ => Interlocked.Increment(ref disposedBitmaps);
        SkiaTileRenderer.SpriteImageDisposedForTesting = _ => Interlocked.Increment(ref disposedImages);
        try
        {
            var adapter = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(
                adapter,
                new SizeD(48, 48),
                new PhysicalPoint(0, 0));
            var renderer = new SkiaTileRenderer();
            var slice = SpriteSlice("marker", 1, 1);
            using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(48, 48)));
            using var plan = Plan(Placement([], icon: IconCommand(slice)));

            var thrown = Assert.Throws<InvalidOperationException>(() => renderer.DrawLabels(frame, plan));
            Assert.Same(drawFailure, thrown);
            Assert.Equal(1, disposedBitmaps);
            Assert.Equal(1, disposedImages);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
            SkiaTileRenderer.SpriteBitmapDisposedForTesting = previousBitmapDisposed;
            SkiaTileRenderer.SpriteImageDisposedForTesting = previousImageDisposed;
        }
    }

    [Fact]
    public void A6_P9_7b2_SpriteDisposeObserverFaultStillDisposesImageAndBitmap()
    {
        var imageObserverCalls = 0;
        var bitmapObserverCalls = 0;
        var observerFailure = new InvalidOperationException("sprite image dispose observer");
        var previousBitmapDisposed = SkiaTileRenderer.SpriteBitmapDisposedForTesting;
        var previousImageDisposed = SkiaTileRenderer.SpriteImageDisposedForTesting;
        SkiaTileRenderer.SpriteImageDisposedForTesting = _ =>
        {
            Interlocked.Increment(ref imageObserverCalls);
            throw observerFailure;
        };
        SkiaTileRenderer.SpriteBitmapDisposedForTesting = _ => Interlocked.Increment(ref bitmapObserverCalls);
        try
        {
            var adapter = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(
                adapter,
                new SizeD(48, 48),
                new PhysicalPoint(0, 0));
            var renderer = new SkiaTileRenderer();
            var slice = SpriteSlice("marker", 1, 1);
            using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(48, 48)));
            using var plan = Plan(Placement([], icon: IconCommand(slice)));

            renderer.DrawLabels(frame, plan);
            Assert.Equal(1, imageObserverCalls);
            Assert.Equal(1, bitmapObserverCalls);
        }
        finally
        {
            SkiaTileRenderer.SpriteBitmapDisposedForTesting = previousBitmapDisposed;
            SkiaTileRenderer.SpriteImageDisposedForTesting = previousImageDisposed;
        }
    }

    [Fact]
    public async Task A5_P9_7b2_FrameRatioMismatchIsRejectedBeforeSkiaLease()
    {
        const string styleJson = """
            {"version":8,"glyphs":"glyphs","sprite":"opaque-sprite","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[{"id":"label","type":"symbol","source":"src","source-layer":"roads","layout":{"text-field":"","text-font":["A"],"icon-image":"marker","icon-size":1}}]}
            """;
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(styleJson),
            new StyleBaseLocation("ratio-test"));
        var resolver = new FixtureGlyphResolver(Array.Empty<byte>());
        var mismatchedSlice = SpriteSlice("marker", 2, 2, SpritePixelRatio.TwoX);
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, _) => null,
                EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(
                    new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio)),
                TryGetSprite = (_, name) => string.Equals(name, "marker", StringComparison.Ordinal)
                    ? mismatchedSlice
                    : null,
            });

        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile([
                new DecodedLayer(
                    "roads",
                    2,
                    4096,
                    [new DecodedFeature(
                        null,
                        new MvtPointGeometry([new TileLocalPoint(2048, 2048)]),
                        new Dictionary<string, MvtValue>())]),
            ]),
            new TileContentRevision(1));

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 10, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(128, 128), 1)));

        Assert.Empty(result.IconCandidates);
    }

    [Fact]
    public async Task A5_P9_7b2_LineFrameRatioMismatchIsRejectedBeforeSkiaLease()
    {
        const string styleJson = """
            {"version":8,"glyphs":"glyphs","sprite":"opaque-sprite","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[{"id":"label","type":"symbol","source":"src","source-layer":"roads","layout":{"symbol-placement":"line","symbol-spacing":100,"text-field":"","text-font":["A"],"icon-image":"marker","icon-size":1}}]}
            """;
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(styleJson),
            new StyleBaseLocation("ratio-line-test"));
        var resolver = new FixtureGlyphResolver(Array.Empty<byte>());
        var mismatchedSlice = SpriteSlice("marker", 2, 2, SpritePixelRatio.TwoX);
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, _) => null,
                EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(
                    new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio)),
                TryGetSprite = (_, name) => string.Equals(name, "marker", StringComparison.Ordinal)
                    ? mismatchedSlice
                    : null,
            });

        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile([
                new DecodedLayer(
                    "roads",
                    2,
                    4096,
                    [new DecodedFeature(
                        null,
                        new MvtLineGeometry([[
                            new TileLocalPoint(0, 2048),
                            new TileLocalPoint(4096, 2048),
                        ]]),
                        new Dictionary<string, MvtValue>())]),
            ]),
            new TileContentRevision(1));

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(128, 128), 1)));

        Assert.Empty(result.IconCandidates);
    }

    [Fact]
    public void A4_ProfileLookupUsesMapLibreGammaAndToEven()
    {
        var color = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"roads\"}]}"u8)
            .Layers[0].Line!.Color;
        var profile = SkiaSdfTextProfile.Default;
        var snapshot = SkiaTileRenderer.BuildLookup(24, 2, color, color, 0.5, 2, 3, profile);

        Assert.Equal(0.105 / 2.0, snapshot.FillGamma, 12);
        Assert.Equal(0.75 - 2.0 / 8.0, snapshot.HaloCenter!.Value, 12);
        Assert.Equal(0.105 / 2.0 + 3.0 * 1.19 / 8.0, snapshot.HaloGamma!.Value, 12);
        Assert.Equal((byte)126, SkiaTileRenderer.FinalAlpha(0.5, 126.5 / 127.5));
        Assert.Equal((byte)0, SkiaTileRenderer.FinalAlpha(0, 1));
        Assert.Equal((byte)255, SkiaTileRenderer.FinalAlpha(1, 1));
        Assert.Equal((byte)0, snapshot.FillLookup[0]);
        Assert.True(snapshot.FillLookup[^1] > snapshot.FillLookup[0]);
    }

    [Theory]
    [InlineData(12, 1)]
    [InlineData(24, 1)]
    [InlineData(48, 1)]
    [InlineData(12, 2)]
    [InlineData(24, 2)]
    [InlineData(48, 2)]
    public void A4_AllProfileSizesAndDeviceScalesProduceMonotonic256Tables(double textSize, double deviceScale)
    {
        var color = LabelColor("#804020");
        var snapshot = SkiaTileRenderer.BuildLookup(
            textSize,
            deviceScale,
            color,
            color,
            0.5,
            1,
            2,
            SkiaSdfTextProfile.Default);

        Assert.Equal(256, snapshot.FillLookup.Count);
        Assert.NotNull(snapshot.HaloLookup);
        Assert.Equal(0.105 / ((textSize / 24.0) * deviceScale), snapshot.FillGamma, 12);
        Assert.True(snapshot.FillLookup.Zip(snapshot.FillLookup.Skip(1)).All(static pair => pair.First <= pair.Second));
        Assert.True(snapshot.HaloLookup!.Zip(snapshot.HaloLookup.Skip(1)).All(static pair => pair.First <= pair.Second));
    }

    [Fact]
    public void A4_TransparentHaloAndFillOpacitySkipTheirPasses()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        using var transparentHalo = Plan(Placement(
            [Glyph(bitmap: [255])],
            haloWidth: 2,
            fillColor: LabelColor("#ff0000"),
            haloColor: LabelColor("#00000000")));
        new SkiaTileRenderer().DrawLabels(frame, transparentHalo);
        Assert.Single(adapter.DrawnImageColors);

        adapter.DrawnImageColors.Clear();
        using var transparentFill = Plan(Placement(
            [Glyph(bitmap: [255])],
            fillColor: LabelColor("#00000000"),
            haloColor: LabelColor("#0000ff"),
            haloWidth: 2));
        new SkiaTileRenderer().DrawLabels(frame, transparentFill);
        Assert.Single(adapter.DrawnImageColors);
        Assert.Equal(new SKColor(0, 0, 255), adapter.DrawnImageColors[0]);
    }

    [Theory]
    [InlineData(0.0, 0.0, 0.0)]
    [InlineData(1.0, 0.0, 0.0)]
    [InlineData(0.25, 2.0, 3.0)]
    public void A4_RgbaAlphaAndBoundaryValuesReachBothLookupTables(
        double opacity,
        double haloWidth,
        double haloBlur)
    {
        var fill = LabelColor("#12345680");
        var halo = LabelColor("#abcdef40");
        var snapshot = SkiaTileRenderer.BuildLookup(
            24,
            1,
            fill,
            halo,
            opacity,
            haloWidth,
            haloBlur,
            SkiaSdfTextProfile.Default);

        Assert.Equal(fill.A / 255.0 * opacity, snapshot.FillCombinedAlpha, 12);
        Assert.Equal(halo.A / 255.0 * opacity, snapshot.HaloCombinedAlpha, 12);
        Assert.Equal(256, snapshot.FillLookup.Count);
        Assert.Equal(haloWidth > 0 || haloBlur > 0, snapshot.HaloLookup is not null);
    }

    [Theory]
    [InlineData(double.NaN, 0.0, 0.0)]
    [InlineData(double.PositiveInfinity, 0.0, 0.0)]
    [InlineData(double.NegativeInfinity, 0.0, 0.0)]
    [InlineData(1.1, 0.0, 0.0)]
    [InlineData(-0.1, 0.0, 0.0)]
    [InlineData(1.0, -1.0, 0.0)]
    [InlineData(1.0, 0.0, -1.0)]
    public void A4_NonFiniteAndOutOfRangeLookupInputsAreRejected(
        double opacity,
        double haloWidth,
        double haloBlur)
    {
        Assert.Throws<InvalidOperationException>(() => SkiaTileRenderer.BuildLookup(
            24,
            1,
            LabelColor("#010203"),
            LabelColor("#040506"),
            opacity,
            haloWidth,
            haloBlur,
            SkiaSdfTextProfile.Default));
    }

    [Fact]
    public void A5_AnchorRelativeDestinationAndSingleTranslateAreRecorded()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(64, 64), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
        using var plan = Plan(Placement(
            [Glyph(bitmap: [255], bitmapWidth: 1, bitmapHeight: 1, left: -1, top: 2, baselineX: 3, baselineY: 4)],
            new ScreenPoint(11, 13)));

        new SkiaTileRenderer().DrawLabels(frame, plan);

        Assert.Contains("translate:11:13", adapter.Operations);
        Assert.Single(adapter.DrawnImageDestinations);
        Assert.Equal(2, adapter.DrawnImageDestinations[0].Left);
        Assert.Equal(2, adapter.DrawnImageDestinations[0].Top);
        Assert.Equal(3, adapter.DrawnImageDestinations[0].Right);
        Assert.Equal(3, adapter.DrawnImageDestinations[0].Bottom);
    }

    [Fact]
    public void A5_RotationDeviceScaleAndNoLabelClipAreRecordedSeparately()
    {
        var adapter = new TestCanvasAdapter { DeviceClipBounds = new SKRectI(0, 0, 128, 128) };
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(128, 128), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(64, 64), deviceScale: 2));
        adapter.Operations.Clear();
        using var plan = Plan(Placement(
            [Glyph(bitmap: [255], bitmapWidth: 1, bitmapHeight: 1)],
            new ScreenPoint(7, 9),
            rotation: 90));

        new SkiaTileRenderer().DrawLabels(frame, plan);

        Assert.Contains("translate:7:9", adapter.Operations);
        Assert.Contains("rotate:90", adapter.Operations);
        Assert.DoesNotContain(adapter.Operations, static operation => operation.StartsWith("clip:", StringComparison.Ordinal));
        Assert.Single(adapter.DrawnImageDestinations);
        Assert.Equal(1, adapter.DrawnImageDestinations[0].Width);
        Assert.Equal(1, adapter.DrawnImageDestinations[0].Height);
    }

    [Fact]
    public void A5_NonSymmetricPaddingNegativeMetricsAndSizeScalingAreExact()
    {
        var glyph = Glyph(
            new byte[8 * 5],
            bitmapWidth: 8,
            bitmapHeight: 5,
            width: 2,
            height: 3,
            left: -2,
            top: -4,
            baselineX: 10,
            baselineY: 20);

        var destination = SkiaTileRenderer.ComputeGlyphDestination(glyph, 2, paddingX: 3, paddingY: 1);

        Assert.Equal(0, destination.Left);
        Assert.Equal(26, destination.Top);
        Assert.Equal(16, destination.Right);
        Assert.Equal(36, destination.Bottom);
        var half = SkiaTileRenderer.ComputeGlyphDestination(glyph, 1, paddingX: 3, paddingY: 1);
        Assert.Equal(destination.Width / 2, half.Width);
        Assert.Equal(destination.Height / 2, half.Height);
    }

    [Theory]
    [InlineData(-315)]
    [InlineData(-45)]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    [InlineData(405)]
    public void A5_MultilineGlyphsPreservePaddingAndEveryRotation(double rotation)
    {
        var adapter = new TestCanvasAdapter { DeviceClipBounds = new SKRectI(0, 0, 128, 128) };
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(128, 128), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(128, 128)));
        adapter.Operations.Clear();
        using var plan = Plan(Placement(
            [
                Glyph([255, 128, 64], bitmapWidth: 3, bitmapHeight: 1, width: 1, height: 1, left: -1, top: -2, baselineX: 2, baselineY: 4),
                Glyph([64, 32, 16], bitmapWidth: 3, bitmapHeight: 1, width: 1, height: 1, left: 3, top: 5, baselineX: 6, baselineY: 9),
            ],
            new ScreenPoint(11, 13),
            rotation: rotation));

        new SkiaTileRenderer().DrawLabels(frame, plan);

        Assert.Contains($"translate:11:13", adapter.Operations);
        Assert.Contains($"rotate:{rotation:0.#########}", adapter.Operations);
        Assert.Equal(2, adapter.DrawnImageDestinations.Count);
        Assert.All(adapter.DrawnImageDestinations, static destination =>
        {
            Assert.True(destination.Width > 0);
            Assert.True(destination.Height > 0);
        });
    }

    [Fact]
    public void A6_PlacementOrderAndHaloBeforeFillAreStable()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(64, 64), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
        adapter.Operations.Clear();
        using var plan = Plan(
            Placement([Glyph(bitmap: [255])], new ScreenPoint(5, 5), haloWidth: 1, fillColor: LabelColor("#ff0000"), haloColor: LabelColor("#0000ff")),
            Placement([Glyph(bitmap: [128])], new ScreenPoint(20, 5), haloWidth: 1, fillColor: LabelColor("#ff0000"), haloColor: LabelColor("#0000ff")));

        new SkiaTileRenderer().DrawLabels(frame, plan);

        Assert.Equal(4, adapter.Operations.Count(static operation => operation == "draw-image"));
        Assert.Equal(["save", "translate:5:5", "rotate:0", "draw-image", "draw-image", "restore:2"], adapter.Operations.Take(6));
        Assert.Equal("translate:20:5", adapter.Operations[7]);
        Assert.Equal(
            [new SKColor(0, 0, 255), new SKColor(255, 0, 0), new SKColor(0, 0, 255), new SKColor(255, 0, 0)],
            adapter.DrawnImageColors);
    }

    [Fact]
    public void A7_DrawFailureRestoresPlacementAndFaultsOnlyOnRestoreFailure()
    {
        var adapter = new TestCanvasAdapter { ThrowOnImageDraw = true };
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        using var plan = Plan(Placement([Glyph(bitmap: [255])]));

        Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));
        Assert.Contains(adapter.Operations, static operation => operation.StartsWith("restore:", StringComparison.Ordinal));
        Assert.False(frame.IsFaulted);
    }

    [Fact]
    public void A7_RestoreFailureFaultsFrameAndSurface()
    {
        var adapter = new TestCanvasAdapter
        {
        };
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        adapter.RestoreFailure = _ => new InvalidOperationException("restore");
        using var plan = Plan(Placement([Glyph(bitmap: [255])]));

        Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));
        Assert.True(frame.IsFaulted);
        Assert.True(surface.IsFaulted);
    }

    [Fact]
    public void A7_DrawPrimaryWinsRestoreFailureByIdentity()
    {
        var adapter = new TestCanvasAdapter { ThrowOnImageDraw = true };
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        var drawFailure = new InvalidOperationException("draw-primary");
        var restoreFailure = new InvalidOperationException("restore-secondary");
        adapter.BeforeImageDraw = () => throw drawFailure;
        adapter.RestoreFailure = _ => restoreFailure;
        using var plan = Plan(Placement([Glyph(bitmap: [255])]));

        var thrown = Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));

        Assert.Same(drawFailure, thrown);
        Assert.True(frame.IsFaulted);
        Assert.True(surface.IsFaulted);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void A7_WrongThreadDisposedAndFaultedFramesAreRejectedBeforeCanvas()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        using var plan = Plan(Placement([Glyph(bitmap: [255])]));
        adapter.Operations.Clear();

        Exception? wrongThread = null;
        var thread = new Thread(() => wrongThread = Record.Exception(() => renderer.DrawLabels(frame, plan)));
        thread.Start();
        thread.Join();
        Assert.IsType<InvalidOperationException>(wrongThread);
        Assert.Empty(adapter.Operations);

        frame.MarkFaulted();
        Assert.Throws<InvalidOperationException>(() => renderer.DrawLabels(frame, plan));
        Assert.Empty(adapter.Operations);
    }

    [Fact]
    public void A7_DisposedFrameIsRejectedBeforeCanvas()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        using var plan = Plan(Placement([Glyph(bitmap: [255])]));
        frame.Dispose();
        adapter.Operations.Clear();

        Assert.Throws<ObjectDisposedException>(() => renderer.DrawLabels(frame, plan));
        Assert.Empty(adapter.Operations);
    }

    [Fact]
    public void A7_TranslateAndRotateFailuresAlwaysRestore()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32))))
        using (var plan = Plan(Placement([Glyph(bitmap: [255])])))
        {
            adapter.ThrowOnTranslate = true;
            adapter.Operations.Clear();
            Assert.Throws<InvalidOperationException>(() => renderer.DrawLabels(frame, plan));
            Assert.Contains(adapter.Operations, static operation => operation.StartsWith("restore:", StringComparison.Ordinal));
        }

        adapter.ThrowOnTranslate = false;
        adapter.ThrowOnRotate = true;
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32))))
        using (var plan = Plan(Placement([Glyph(bitmap: [255])], rotation: 17)))
        {
            adapter.Operations.Clear();
            Assert.Throws<InvalidOperationException>(() => renderer.DrawLabels(frame, plan));
            Assert.Contains(adapter.Operations, static operation => operation.StartsWith("restore:", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A7_DrawPrimaryWinsPaintAndFilterCleanupFailuresAndReleasesEveryHandle()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        var drawFailure = new InvalidOperationException("draw-primary");
        var paintCleanup = new InvalidOperationException("paint-cleanup");
        var filterCleanup = new InvalidOperationException("filter-cleanup");
        var paintFaults = 0;
        var filterFaults = 0;
        var paintDisposed = 0;
        var filterDisposed = 0;
        var bitmapDisposed = 0;
        var imageDisposed = 0;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var previousPaint = SkiaTileRenderer.LabelPaintDisposedForTesting;
        var previousFilter = SkiaTileRenderer.LabelFilterDisposedForTesting;
        var previousBitmap = SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting;
        var previousImage = SkiaTileRenderer.GlyphAtlasImageDisposedForTesting;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind => kind switch
        {
            SkiaLabelResourceKind.Paint when Interlocked.Exchange(ref paintFaults, 1) == 0 => paintCleanup,
            SkiaLabelResourceKind.ColorFilter when Interlocked.Exchange(ref filterFaults, 1) == 0 => filterCleanup,
            _ => null,
        };
        SkiaTileRenderer.LabelPaintDisposedForTesting = _ => Interlocked.Increment(ref paintDisposed);
        SkiaTileRenderer.LabelFilterDisposedForTesting = _ => Interlocked.Increment(ref filterDisposed);
        SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = _ => Interlocked.Increment(ref bitmapDisposed);
        SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = _ => Interlocked.Increment(ref imageDisposed);
        adapter.BeforeImageDraw = () => throw drawFailure;
        try
        {
            using var plan = Plan(Placement([Glyph(bitmap: [255])]));
            var thrown = Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));

            Assert.Same(drawFailure, thrown);
            Assert.Equal(1, paintDisposed);
            Assert.Equal(1, filterDisposed);
            Assert.Equal(1, bitmapDisposed);
            Assert.Equal(1, imageDisposed);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
            SkiaTileRenderer.LabelPaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.LabelFilterDisposedForTesting = previousFilter;
            SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = previousBitmap;
            SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = previousImage;
        }
    }

    [Fact]
    public void A7_PrimaryNoneReturnsFirstPaintCleanupAndStillDisposesFilterAndAtlas()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        var paintCleanup = new InvalidOperationException("paint-cleanup");
        var filterCleanup = new InvalidOperationException("filter-cleanup");
        var paintFaults = 0;
        var filterFaults = 0;
        var paintDisposed = 0;
        var filterDisposed = 0;
        var bitmapDisposed = 0;
        var imageDisposed = 0;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var previousPaint = SkiaTileRenderer.LabelPaintDisposedForTesting;
        var previousFilter = SkiaTileRenderer.LabelFilterDisposedForTesting;
        var previousBitmap = SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting;
        var previousImage = SkiaTileRenderer.GlyphAtlasImageDisposedForTesting;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind => kind switch
        {
            SkiaLabelResourceKind.Paint when Interlocked.Exchange(ref paintFaults, 1) == 0 => paintCleanup,
            SkiaLabelResourceKind.ColorFilter when Interlocked.Exchange(ref filterFaults, 1) == 0 => filterCleanup,
            _ => null,
        };
        SkiaTileRenderer.LabelPaintDisposedForTesting = _ => Interlocked.Increment(ref paintDisposed);
        SkiaTileRenderer.LabelFilterDisposedForTesting = _ => Interlocked.Increment(ref filterDisposed);
        SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = _ => Interlocked.Increment(ref bitmapDisposed);
        SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = _ => Interlocked.Increment(ref imageDisposed);
        try
        {
            using var plan = Plan(Placement([Glyph(bitmap: [255])]));
            var thrown = Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));

            Assert.Same(paintCleanup, thrown);
            Assert.Equal(1, paintDisposed);
            Assert.Equal(1, filterDisposed);
            Assert.Equal(1, bitmapDisposed);
            Assert.Equal(1, imageDisposed);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
            SkiaTileRenderer.LabelPaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.LabelFilterDisposedForTesting = previousFilter;
            SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = previousBitmap;
            SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = previousImage;
        }
    }

    [Fact]
    public void A7_RestorePrimaryWinsNonFatalAtlasCleanupFailure()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        var restoreFailure = new InvalidOperationException("restore-primary");
        var atlasCleanup = new InvalidOperationException("atlas-cleanup");
        var atlasFaults = 0;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind == SkiaLabelResourceKind.AtlasBitmap
            && Interlocked.Exchange(ref atlasFaults, 1) == 0
                ? atlasCleanup
                : null;
        adapter.RestoreFailure = _ => restoreFailure;
        try
        {
            using var plan = Plan(Placement([Glyph(bitmap: [255])]));
            var thrown = Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));
            Assert.Same(restoreFailure, thrown);
            Assert.True(frame.IsFaulted);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
        }
    }

    [Fact]
    public void A7_FatalAtlasCleanupIsNotSuppressedByDrawPrimary()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        var drawFailure = new InvalidOperationException("draw-primary");
        var fatalCleanup = new OutOfMemoryException("fatal-cleanup");
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind == SkiaLabelResourceKind.AtlasBitmap ? fatalCleanup : null;
        adapter.BeforeImageDraw = () => throw drawFailure;
        try
        {
            using var plan = Plan(Placement([Glyph(bitmap: [255])]));
            var thrown = Assert.Throws<OutOfMemoryException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));
            Assert.Same(fatalCleanup, thrown);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
        }
    }

    [Fact]
    public void A7_AllocationRollbackPreservesCreatePrimaryAndReleasesBitmap()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        var createFailure = new InvalidOperationException("atlas-create-primary");
        var rollbackFailure = new InvalidOperationException("rollback-cleanup");
        var rollbackFaults = 0;
        var bitmapDisposed = 0;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var previousBitmap = SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind => kind switch
        {
            SkiaLabelResourceKind.AtlasImageCreate => createFailure,
            SkiaLabelResourceKind.AtlasBitmapRollback when Interlocked.Exchange(ref rollbackFaults, 1) == 0 => rollbackFailure,
            _ => null,
        };
        SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = _ => Interlocked.Increment(ref bitmapDisposed);
        try
        {
            adapter.Operations.Clear();
            using var plan = Plan(Placement([Glyph(bitmap: [255])]));
            var thrown = Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));
            Assert.Same(createFailure, thrown);
            Assert.Equal(1, bitmapDisposed);
            Assert.Empty(adapter.Operations);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
            SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = previousBitmap;
        }
    }

    [Fact]
    public void A7_ImagePublishFailureRollsBackImageAndBitmapWithoutReplacingPrimary()
    {
        var imageDisposed = 0;
        var bitmapDisposed = 0;
        var primary = new InvalidOperationException("image-publish-primary");
        var rollbackFailure = new InvalidOperationException("image-rollback-cleanup");
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var previousImage = SkiaTileRenderer.GlyphAtlasImageDisposedForTesting;
        var previousBitmap = SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting;
        var publishFaults = 0;
        var rollbackFaults = 0;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind switch
            {
                SkiaLabelResourceKind.AtlasImagePublish
                    when Interlocked.Exchange(ref publishFaults, 1) == 0 => primary,
                SkiaLabelResourceKind.AtlasImageRollback
                    when Interlocked.Exchange(ref rollbackFaults, 1) == 0 => rollbackFailure,
                _ => null,
            };
        SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = _ => Interlocked.Increment(ref imageDisposed);
        SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = _ => Interlocked.Increment(ref bitmapDisposed);
        try
        {
            var thrown = Assert.Throws<InvalidOperationException>(() =>
                SkiaGlyphAtlasLease.Build([AtlasWork([255], 1, 1)]));
            Assert.Same(primary, thrown);
            Assert.Equal(1, imageDisposed);
            Assert.Equal(1, bitmapDisposed);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
            SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = previousImage;
            SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = previousBitmap;
        }
    }

    [Fact]
    public void A7_OperationCanceledAndAggregateCleanupFailuresStillReleaseEveryNativeHandle()
    {
        foreach (var cleanupFailure in new Exception[]
                 {
                     new OperationCanceledException("cancelled cleanup"),
                     new AggregateException("aggregate cleanup", new InvalidOperationException("inner")),
                 })
        {
            var paintDisposed = 0;
            var filterDisposed = 0;
            var bitmapDisposed = 0;
            var imageDisposed = 0;
            var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
            var previousPaint = SkiaTileRenderer.LabelPaintDisposedForTesting;
            var previousFilter = SkiaTileRenderer.LabelFilterDisposedForTesting;
            var previousBitmap = SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting;
            var previousImage = SkiaTileRenderer.GlyphAtlasImageDisposedForTesting;
            var faulted = 0;
            SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
                kind == SkiaLabelResourceKind.Paint
                && Interlocked.Exchange(ref faulted, 1) == 0
                    ? cleanupFailure
                    : null;
            SkiaTileRenderer.LabelPaintDisposedForTesting = _ => Interlocked.Increment(ref paintDisposed);
            SkiaTileRenderer.LabelFilterDisposedForTesting = _ => Interlocked.Increment(ref filterDisposed);
            SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = _ => Interlocked.Increment(ref bitmapDisposed);
            SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = _ => Interlocked.Increment(ref imageDisposed);
            try
            {
                var adapter = new TestCanvasAdapter();
                using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
                using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
                using var plan = Plan(Placement([Glyph(bitmap: [255])]));
                var thrown = Assert.ThrowsAny<Exception>(() => new SkiaTileRenderer().DrawLabels(frame, plan));
                Assert.Same(cleanupFailure, thrown);
                Assert.Equal(1, paintDisposed);
                Assert.Equal(1, filterDisposed);
                Assert.Equal(1, bitmapDisposed);
                Assert.Equal(1, imageDisposed);
            }
            finally
            {
                SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
                SkiaTileRenderer.LabelPaintDisposedForTesting = previousPaint;
                SkiaTileRenderer.LabelFilterDisposedForTesting = previousFilter;
                SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting = previousBitmap;
                SkiaTileRenderer.GlyphAtlasImageDisposedForTesting = previousImage;
            }
        }
    }

    [Fact]
    public void A8_OffscreenPngReadbackContainsRenderedPixels()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(32, 32), 1);
        var viewport = SkiaTestFixtures.Viewport(new SizeD(32, 32));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, viewport);
        using var plan = Plan(Placement([Glyph(bitmap: [255, 255, 255, 255], bitmapWidth: 2, bitmapHeight: 2, width: 2, height: 2)]));
        renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        Assert.NotNull(data);
        using var decoded = SKBitmap.Decode(data);
        Assert.NotNull(decoded);
        Assert.Contains(
            Enumerable.Range(0, decoded!.Width * decoded.Height),
            index => decoded.GetPixel(index % decoded.Width, index / decoded.Width).Alpha > 0);
        Assert.True(decoded.GetPixel(0, 1).Alpha > 0);
        Assert.Equal(0, decoded.GetPixel(decoded.Width - 1, decoded.Height - 1).Alpha);
    }

    [Fact]
    public void A8_ColoredOpacityReadbackAndPlacementOrderAreObservable()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(32, 32), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        using var plan = Plan(
            Placement(
                [Glyph(bitmap: [255])],
                new ScreenPoint(3, 3),
                fillColor: LabelColor("#0000ff")),
            Placement(
                [Glyph(bitmap: [255])],
                new ScreenPoint(3, 3),
                fillColor: LabelColor("#ff0000"),
                opacity: 0.5),
            Placement(
                [Glyph(bitmap: [255])],
                new ScreenPoint(10, 3),
                fillColor: LabelColor("#ff0000"),
                opacity: 0.5));

        renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var decoded = SKBitmap.Decode(data);
        Assert.NotNull(decoded);
        var overlap = decoded!.GetPixel(3, 4);
        var lone = decoded.GetPixel(10, 4);
        Assert.True(overlap.Red > overlap.Blue);
        Assert.Equal(255, overlap.Alpha);
        Assert.True(lone.Red > lone.Blue);
        Assert.InRange(lone.Alpha, 100, 180);
    }

    [Fact]
    public void A8_HaloAndFillRgbAndOpacityAreVisibleInPngReadback()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
        using var plan = Plan(Placement(
            [Glyph(
                [0, 128, 0, 128, 255, 128, 0, 128, 0],
                bitmapWidth: 3,
                bitmapHeight: 3,
                width: 3,
                height: 3)],
            new ScreenPoint(20, 20),
            haloWidth: 2,
            fillColor: LabelColor("#ff0000"),
            haloColor: LabelColor("#0000ff"),
            opacity: 0.5));
        renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var decoded = SKBitmap.Decode(data);
        Assert.NotNull(decoded);

        var pixels = new List<SKColor>();
        for (var y = 0; y < decoded!.Height; y++)
        {
            for (var x = 0; x < decoded.Width; x++)
            {
                var pixel = decoded.GetPixel(x, y);
                if (pixel.Alpha > 0) pixels.Add(pixel);
            }
        }

        var center = decoded.GetPixel(21, 22);
        var ring = decoded.GetPixel(21, 21);
        var outside = decoded.GetPixel(18, 18);
        Assert.True(center.Red > center.Blue, $"center should be fill-dominant: {center}");
        Assert.True(ring.Blue > ring.Red, $"ring should be halo-dominant: {ring}");
        Assert.Equal(0, outside.Alpha);
        Assert.Contains(pixels, static pixel => pixel.Red > pixel.Blue);
        Assert.Contains(pixels, static pixel => pixel.Blue > pixel.Red);
        Assert.Contains(pixels, static pixel => pixel.Alpha < 255);
    }

    [Fact]
    public void A8_AdjacentAtlasEntriesKeepZeroGutterDuringLinearPngSampling()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(32, 16), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 16)));
        using var plan = Plan(
            Placement(
                [Glyph([255, 255, 255, 255], bitmapWidth: 2, bitmapHeight: 2, width: 2, height: 2, codePoint: 65)],
                new ScreenPoint(4, 4),
                fillColor: LabelColor("#ff0000"),
                textSize: 48),
            Placement(
                [Glyph([254, 254, 254, 254], bitmapWidth: 2, bitmapHeight: 2, width: 2, height: 2, codePoint: 66)],
                new ScreenPoint(8, 4),
                fillColor: LabelColor("#00ff00"),
                textSize: 48));

        renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var decoded = SKBitmap.Decode(data);
        Assert.NotNull(decoded);

        var firstInterior = decoded!.GetPixel(7, 6);
        var secondInterior = decoded.GetPixel(10, 6);
        var leftBoundary = decoded.GetPixel(7, 6);
        var rightBoundary = decoded.GetPixel(8, 6);
        Assert.Equal(124, leftBoundary.Alpha);
        Assert.Equal(124, rightBoundary.Alpha);
        Assert.True(firstInterior.Red > firstInterior.Green, $"first entry bled: {firstInterior}");
        Assert.True(secondInterior.Green > secondInterior.Red, $"second entry missing: {secondInterior}");
        Assert.True(rightBoundary.Green > rightBoundary.Red, $"second entry boundary missing: {rightBoundary}");
        Assert.Equal(0, decoded.GetPixel(3, 6).Alpha);
    }

    [Fact]
    public void A8_NinetyDegreeRotationChangesThePngBoundsWithoutLosingTheGlyph()
    {
        var unrotated = RenderPngBounds(0);
        var rotated = RenderPngBounds(90);

        Assert.True(unrotated.PixelCount > 0);
        Assert.True(rotated.PixelCount > 0);
        Assert.True(unrotated.Width > unrotated.Height);
        Assert.True(rotated.Height > rotated.Width);
    }

    private static (int Width, int Height, int PixelCount) RenderPngBounds(double rotation)
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
        using var plan = Plan(Placement(
            [Glyph(
                Enumerable.Repeat((byte)255, 12).ToArray(),
                bitmapWidth: 6,
                bitmapHeight: 2,
                width: 6,
                height: 2)],
            new ScreenPoint(28, 28),
            rotation: rotation));
        renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var decoded = SKBitmap.Decode(data);
        Assert.NotNull(decoded);

        var minX = decoded!.Width;
        var minY = decoded.Height;
        var maxX = -1;
        var maxY = -1;
        var count = 0;
        for (var y = 0; y < decoded.Height; y++)
        {
            for (var x = 0; x < decoded.Width; x++)
            {
                if (decoded.GetPixel(x, y).Alpha == 0) continue;
                count++;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }

        return (maxX - minX + 1, maxY - minY + 1, count);
    }

    [Fact]
    public void A9_DisposedPlanRemainsReadableAndRendererDoesNotDisposeIt()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        using var plan = Plan(Placement([Glyph(bitmap: [255])]));
        plan.Dispose();

        new SkiaTileRenderer().DrawLabels(frame, plan);

        Assert.True(plan.IsDisposed);
        Assert.Single(adapter.DrawnImages);
    }

    [Fact]
    public void A9_FreshPlanIsNotDisposedOrRetainedByDrawLabels()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        using var plan = Plan(Placement([Glyph(bitmap: [255])]));

        new SkiaTileRenderer().DrawLabels(frame, plan);

        Assert.False(plan.IsDisposed);
    }

    [Fact]
    public void A10_SkiaAssemblyDoesNotReferenceUiAndDeferredRendererIsGone()
    {
        var assembly = typeof(SkiaTileRenderer).Assembly;
        Assert.DoesNotContain(
            assembly.GetReferencedAssemblies(),
            static reference => reference.Name == "Mosaica.UI.Avalonia");
        Assert.DoesNotContain(
            assembly.GetTypes(),
            static type => string.Equals(type.Name, "DeferredSkiaLabelRenderer", StringComparison.Ordinal));
    }

    [Trait("Category", "E2E")]
    [OptInEnvironmentFact("MOSAICA_STYLE_FIXTURE")]
    public async Task A10_FixtureResolverManagerCandidatePlannerAndSkiaPngVerticalSlice()
    {
        var fixturePath = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        Assert.True(File.Exists(fixturePath), $"Fixture does not exist: {fixturePath}");
        var context = StyleDocumentContext.Load(
            File.ReadAllBytes(fixturePath),
            new StyleBaseLocation("fixture"));
        var layer = Assert.Single(context.Style.Layers, layer => layer.Id == "water_name_point");
        Assert.Equal(StyleLayerType.Symbol, layer.Type);
        Assert.Equal("openmaptiles", layer.SourceId);
        Assert.Equal("water_name", layer.SourceLayer);

        const string resolvedText = "Fixture label";
        var fontStack = new[] { "Roboto Regular", "Noto Sans Regular" };
        var resolver = new FixtureGlyphResolver(CreateFixtureGlyphPbf());
        using var flightBarrier = new ManualResetEventSlim(false);
        await using var runtime = new SymbolPreparationRuntime(
            context,
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            options: GlyphAssetManagerOptions.Create(beforeFlightStart: flightBarrier.Wait));

        var decoded = new DecodedVectorTile(
        [
            new DecodedLayer(
                "water_name",
                2,
                4096,
                [
                    new DecodedFeature(
                        null,
                        new MvtPointGeometry([new TileLocalPoint(2048, 2048)]),
                        new Dictionary<string, MvtValue>
                        {
                            ["name"] = MvtValue.FromString(resolvedText),
                            ["class"] = MvtValue.FromString("lake"),
                        }),
                ]),
        ]);

        var renderer = new SkiaTileRenderer();
        var preparer = new SkiaSymbolTilePreparer(renderer, runtime);
        using var prepared = preparer.PrepareTile(
            "openmaptiles",
            new TileId(0, 0, 0),
            decoded,
            context.Style,
            new TileContentRevision(1));
        Assert.NotNull(prepared.PreparedSymbols);
        var symbols = prepared.PreparedSymbols!;

        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 10, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(128, 128), 1));
        var firstFrame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(symbols, new TilePlacement(prepared.Key.Tile, 0))],
            viewport);
        Assert.Empty(firstFrame.Candidates);
        flightBarrier.Set();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!runtime.TryGetGlyph(symbols, fontStack, resolvedText[0], out _))
        {
            Assert.True(DateTime.UtcNow < deadline, "Fixture glyph resolver did not complete the manager flight.");
            await Task.Delay(10);
        }

        var requests = resolver.GlyphRequests;
        Assert.Single(requests);
        Assert.Contains(
            requests,
            request => request.Range == "0-255"
                && request.FontStack.SequenceEqual(fontStack));
        Assert.True(runtime.TryGetGlyph(symbols, fontStack, resolvedText[^1], out var lastGlyph));
        Assert.Equal(64, lastGlyph.Bitmap.Length);

        var lease = new PreparedTileLease<SkiaPreparedTile>(
            prepared.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(prepared, static () => { }),
            static _ => { });
        using (lease)
        {
            var planner = new PointTextLabelFramePlanner<SkiaPreparedTile>(
                new PointLabelCandidatePlanner(runtime),
                tile => tile.IsDisposed ? null : tile.PreparedSymbols);
            using var plan = planner.PrepareFrame(
                [new LabelFrameItem<SkiaPreparedTile>(
                    new TilePlacement(prepared.Key.Tile, 0),
                    lease)],
                viewport,
                CancellationToken.None);

            var placement = Assert.Single(plan.Placements);
            Assert.Equal(resolvedText.Length, placement.Glyphs.Count);
            Assert.Equal(
                resolvedText.EnumerateRunes().Select(static rune => rune.Value),
                placement.Glyphs.Select(static glyph => glyph.CodePoint));

            using var surface = SkiaRenderSurface.CreateOwned(new SizeD(128, 128), 1);
            using var frame = renderer.BeginFrame(surface, viewport);
            renderer.DrawLabels(frame, plan);
            using var image = surface.OwnedSurface!.Snapshot();
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            using var decodedPng = SKBitmap.Decode(png);
            Assert.NotNull(decodedPng);
            Assert.Contains(
                Enumerable.Range(0, decodedPng!.Width * decodedPng.Height),
                index => decodedPng.GetPixel(index % decodedPng.Width, index / decodedPng.Width).Alpha > 0);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P0cD2_RealManagerReadyPathKeepsVisibleOrderAndCommandIdentity()
    {
        static async Task<(string[] Demands, string CandidateIdentity, string CommandIdentity, string[] D5a, string[] D8)> RunAsync(
            bool poiFirst)
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new LabelDiagnosticSink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
            try
            {
                using var flightBarrier = new ManualResetEventSlim(false);
                var resolver = new FixtureGlyphResolver(CreateFixtureGlyphPbf());
                var context = StyleDocumentContext.Load(
                    Encoding.UTF8.GetBytes(OrderProbeStyle(poiFirst)),
                    new StyleBaseLocation("test"));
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

                var decoded = new DecodedVectorTile([
                    new DecodedLayer(
                        "roads",
                        2,
                        4096,
                        [new DecodedFeature(
                            null,
                            new MvtPointGeometry([new TileLocalPoint(2048, 2048)]),
                            new Dictionary<string, MvtValue>())]),
                ]);
                var renderer = new SkiaTileRenderer();
                var preparer = new SkiaSymbolTilePreparer(renderer, runtime);
                using var prepared = preparer.PrepareTile(
                    "src",
                    new TileId(0, 0, 0),
                    decoded,
                    context.Style,
                    new TileContentRevision(1));
                Assert.NotNull(prepared.PreparedSymbols);
                var symbols = prepared.PreparedSymbols!;
                var visible = new[]
                {
                    new VisiblePreparedSymbolTile(symbols, new TilePlacement(prepared.Key.Tile, 0)),
                };
                var viewport = new ViewportSnapshot(
                    new CameraState(new WorldXY(0, 0), 14, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(128, 128), 1));
                var candidatePlanner = new PointLabelCandidatePlanner(runtime);

                // The first frame must return while the real manager flight is
                // still barred.  It may admit only the visible name range.
                var first = candidatePlanner.PrepareFrame(visible, viewport);
                Assert.Empty(first.Candidates);
                Assert.DoesNotContain(resolver.GlyphRequests, static request => request.Range == "256-511");
                flightBarrier.Set();
                await WaitUntilAsync(() => runtime.TryGetGlyph(symbols, ["fixture-font"], 65, out _));

                var frame = HostingFrameId.Create(1, 1, 1, viewport);
                using var presentation = collector.BeginPresentation(frame);
                var lease = new PreparedTileLease<SkiaPreparedTile>(
                    prepared.Key,
                    _ => new LeaseDrawPin<SkiaPreparedTile>(prepared, static () => { }),
                    static _ => { });
                using (lease)
                {
                    var planner = new PointTextLabelFramePlanner<SkiaPreparedTile>(
                        candidatePlanner,
                        tile => tile.PreparedSymbols);
                    Assert.True(runtime.TryAcquireFrameBuildPermit(out var permit));
                    using (permit)
                    using (var plan = planner.PrepareFrame(
                               [new LabelFrameItem<SkiaPreparedTile>(
                                   new TilePlacement(prepared.Key.Tile, 0),
                                   lease)],
                               viewport,
                               frame,
                               permit!,
                               CancellationToken.None))
                    {
                        var placement = Assert.Single(plan.Placements);
                        Assert.Single(placement.Glyphs);
                        Assert.Equal(65, placement.Glyphs[0].CodePoint);
                        var trace = Assert.Single(placement.DiagnosticLabels);
                        Assert.Equal("name", trace.Prepared.StyleLayerId);
                        Assert.Equal(LabelRole.Text, trace.Role);
                        var candidateIdentity = string.Join(
                            ":",
                            trace.Prepared.SourceId,
                            trace.Prepared.Tile,
                            trace.Prepared.ContentRevision,
                            trace.Prepared.StyleLayerId,
                            trace.Prepared.SourceLayer,
                            trace.Prepared.FeatureStableOrdinal,
                            trace.Prepared.LabelInstanceOrdinal,
                            trace.Placement);
                        var commandIdentity = string.Join(
                            ":",
                            trace.Prepared.StyleLayerId,
                            placement.ScreenPosition,
                            placement.TextSizeLogical,
                            placement.RotationDegreesScreen,
                            placement.Glyphs[0].CodePoint,
                            placement.Glyphs[0].BitmapWidth,
                            placement.Glyphs[0].BitmapHeight,
                            placement.Glyphs[0].Advance);
                        presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
                        var events = collector.GetSnapshot()
                            .SelectMany(static snapshot => snapshot.Events)
                            .ToArray();
                        var d5a = events
                            .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState)
                            .Select(static @event => string.Join(
                                ":",
                                @event.AssetRequest,
                                @event.Outcome,
                                @event.Reason))
                            .OrderBy(static value => value, StringComparer.Ordinal)
                            .ToArray();
                        var d8 = events
                            .Where(static @event => @event.Stage == LabelDiagnosticStage.D8Command)
                            .Select(static @event => string.Join(
                                ":",
                                @event.Label?.Prepared.StyleLayerId,
                                @event.Label?.Role,
                                @event.Outcome,
                                @event.Reason))
                            .ToArray();
                        Assert.DoesNotContain(d5a, static value => value.Contains("256-511", StringComparison.Ordinal));
                        Assert.Single(d8, static value => value.StartsWith("name:Text", StringComparison.Ordinal));
                        return (
                            resolver.GlyphRequests.Select(static request => request.Range).ToArray(),
                            candidateIdentity,
                            commandIdentity,
                            d5a,
                            d8);
                    }
                }
            }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(token));
                collector.Retire();
            }
        }

        var poiFirst = await RunAsync(poiFirst: true);
        var nameFirst = await RunAsync(poiFirst: false);
        Assert.Equal(new[] { "0-255" }, poiFirst.Demands);
        Assert.Equal(poiFirst.Demands, nameFirst.Demands);
        Assert.Equal(poiFirst.CandidateIdentity, nameFirst.CandidateIdentity);
        Assert.Equal(poiFirst.CommandIdentity, nameFirst.CommandIdentity);
        Assert.Equal(poiFirst.D5a, nameFirst.D5a);
        Assert.Equal(poiFirst.D8, nameFirst.D8);
    }

    private static ResolvedLabelFramePlan<SkiaPreparedTile> EmptyPlan() =>
        new(Array.Empty<LabelPlacementResult>(), Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());

    private static ResolvedLabelFramePlan<SkiaPreparedTile> Plan(params LabelPlacementResult[] placements) =>
        new(placements, Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());

    private static LabelPlacementResult Placement(
        IReadOnlyList<LabelGlyphDrawCommand> glyphs,
        ScreenPoint? screenPosition = null,
        double textSize = 24,
        double haloWidth = 0,
        double haloBlur = 0,
        double rotation = 0,
        StyleColor? fillColor = null,
        StyleColor? haloColor = null,
        double opacity = 1,
        LabelIconDrawCommand? icon = null) =>
        new(
            "label",
            screenPosition ?? new ScreenPoint(0, 0),
            textSize,
            rotation,
            fillColor ?? LabelColor(),
            haloColor ?? LabelColor(),
            opacity,
            haloWidth,
            haloBlur,
            glyphs,
            icon);

    private static LabelGlyphDrawCommand Glyph(
        byte[] bitmap,
        int bitmapWidth = 1,
        int bitmapHeight = 1,
        int codePoint = 65,
        uint width = 1,
        uint height = 1,
        int left = 0,
        int top = 0,
        double baselineX = 0,
        double baselineY = 1) =>
        new(
            codePoint,
            bitmap,
            bitmapWidth,
            bitmapHeight,
            width,
            height,
            left,
            top,
            1,
            baselineX,
            baselineY,
            0);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void LocalGlyphSearchOrderAndMetrics(int foundAt)
    {
        var names = new List<string?>();
        var resolver = new SkiaLocalGlyphResolver((name, style, language, cp) =>
        {
            Assert.Equal(700, style.Weight);
            Assert.Equal(SKFontStyleSlant.Italic, style.Slant);
            Assert.Equal("ja", language);
            names.Add(name);
            return names.Count == foundAt ? SKTypeface.Default : null;
        });
        var glyph = resolver.Resolve(["Example Bold Italic"], 'A');
        Assert.Equal(new string?[] { "Example Bold Italic", "Example", null }.Take(foundAt == 0 ? 3 : foundAt), names);
        if (foundAt == 0) { Assert.Null(glyph); return; }
        Assert.NotNull(glyph);
        Assert.True(glyph.Bitmap.IsEmpty);
        Assert.True(glyph.Advance > 0);
        Assert.IsType<SkiaLocalFace>(glyph.LocalFace);
    }

    [Theory]
    [InlineData(false, 0, 0, 0)]
    [InlineData(true, 1, 0, 0)]
    [InlineData(false, 0, 1, 90)]
    [InlineData(true, 1, 1, -90)]
    public void LocalGlyphDirectPixelsAndMixedAtlas(bool mixed, double halo, double blur, double rotation)
    {
        var resolver = new SkiaLocalGlyphResolver((_, _, _, _) => SKTypeface.Default);
        var record = resolver.Resolve(["Example"], 'A')!;
        var command = new LabelGlyphDrawCommand('A', default, 0, 0, record.Width, record.Height,
            record.Left, record.Top, record.Advance, 0, -17, 0) { LocalFace = record.LocalFace };
        var placement = new LabelPlacementResult("local", new ScreenPoint(64, 64), 24, 0,
            LabelColor("#ff0000"), LabelColor("#0000ff"), 0.5, halo, blur,
            mixed ? [command, Glyph(Enumerable.Repeat((byte)255, 64).ToArray(), 8, 8,
                width: 8, height: 8, baselineX: -30, baselineY: -4)] : [command],
            glyphRotations: mixed ? [rotation, 0] : [rotation]);
        var previous = SkiaTileRenderer.GlyphAtlasSnapshotForTesting;
        int builds = 0;
        try
        {
            SkiaTileRenderer.GlyphAtlasSnapshotForTesting = _ => builds++;
            using var plan = Plan(placement);
            var renderer = new SkiaTileRenderer();
            var size = new SizeD(128, 128);
            using var surface = SkiaRenderSurface.CreateOwned(size, 1);
            surface.Canvas.Clear(SKColors.Transparent);
            using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(size));
            renderer.DrawLabels(frame, plan);
            Assert.Equal(mixed ? 1 : 0, builds);
            using var image = surface.OwnedSurface!.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            Assert.Contains(pixels.Pixels, p => p.Red > 0 && p.Alpha > 90);
            if (mixed)
            {
                var ink = (from y in Enumerable.Range(0, 128)
                           from x in Enumerable.Range(0, 128)
                           let p = pixels.GetPixel(x, y)
                           where p.Red > 80 && p.Alpha > 64
                           select (x, y)).ToArray();
                var supplied = ink.Where(p => p.x < 52).ToArray();
                var local = ink.Where(p => p.x >= 52).ToArray();
                Assert.NotEmpty(supplied);
                Assert.NotEmpty(local);
                Assert.InRange(supplied.Average(p => p.x), 36, 40);
                Assert.InRange(supplied.Average(p => p.y), 62, 66);
                // Rotate the expected ink bounds around the baseline, not the
                // ink center. A missing correction or a missed turn moves both axes.
                var dx = record.Left + record.Width / 2d;
                var dy = -record.Top + record.Height / 2d;
                var cx = 64 + (rotation == 0 ? dx : dy);
                var cy = 47 + (rotation == 0 ? dy : -dx);
                Assert.InRange((local.Min(p => p.x) + local.Max(p => p.x)) / 2d, cx - 3, cx + 3);
                Assert.InRange((local.Min(p => p.y) + local.Max(p => p.y)) / 2d, cy - 3, cy + 3);
            }
            if (halo == 0 && blur == 0)
                Assert.InRange((int)pixels.Pixels.Max(p => p.Alpha), 120, 129);
            else Assert.Contains(pixels.Pixels, p => p.Blue > 0);
        }
        finally { SkiaTileRenderer.GlyphAtlasSnapshotForTesting = previous; }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LocalGlyphRetiredFrameStillDrawsAfterInvalidationAndShutdown()
    {
        var context = StyleDocumentContext.Load("""
            {"version":8,"glyphs":"glyphs","sources":{"src":{"type":"vector","tiles":["x"]}},
            "layers":[{"id":"label","type":"symbol","source":"src","source-layer":"roads",
            "layout":{"text-field":"東","text-font":["A"]}}]}
            """u8.ToArray(), new StyleBaseLocation("base"));
        var size = new SizeD(128, 128);
        var viewport = SkiaTestFixtures.Viewport(size);
        LabelGlyphDrawCommand command;
        await using (var runtime = new SymbolPreparationRuntime(context, new FixtureGlyphResolver([10, 3, 10, 1, 65]),
            GlyphBitmapLayout.Create(0, 0), () => { }, localGlyphResolver: new SkiaLocalGlyphResolver()))
        {
            using var tile = runtime.PrepareTile("src", new(0, 0, 0), new DecodedVectorTile(
                [new DecodedLayer("roads", 2, 4096, [new DecodedFeature(null,
                    new MvtPointGeometry([new TileLocalPoint(2048, 2048)]), new Dictionary<string, MvtValue>())])]), new(1));
            runtime.EnsureFrameAssetDemands([tile], 1);
            await WaitUntilAsync(() => !runtime.HasAssetWorkInFlight);
            using (runtime.EnterLocalFrame(tile.Labels)) { }
            await WaitUntilAsync(() => !runtime.HasAssetWorkInFlight);
            using var scope = runtime.EnterLocalFrame(tile.Labels);
            if (!runtime.TryGetGlyph(tile, ["A"], '東', out var glyph))
            {
                Assert.False(OperatingSystem.IsWindows(), "Windows must provide a glyph for 東.");
                Assert.Null(new SkiaLocalGlyphResolver().Resolve(["A"], '東'));
                return;
            }
            command = new('東', default, 0, 0, glyph.Width, glyph.Height, glyph.Left, glyph.Top,
                glyph.Advance, 0, -17, 0) { LocalFace = glyph.LocalFace };
            runtime.InvalidateGlyphDemandForTesting(["A"], '東');
            Assert.False(runtime.TryGetGlyph(tile, ["A"], '東', out _));
        }

        using var plan = Plan(new LabelPlacementResult("old", new ScreenPoint(64, 64), 24, 0,
            LabelColor("#ff0000"), LabelColor("#000000"), 1, 0, 0, [command]));
        var renderer = new SkiaTileRenderer();
        using var surface = SkiaRenderSurface.CreateOwned(size, 1);
        surface.Canvas.Clear(SKColors.Transparent);
        using var frame = renderer.BeginFrame(surface, viewport);
        renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = SKBitmap.FromImage(image);
        Assert.Contains(pixels.Pixels, p => p.Alpha > 0);
    }

    private static LabelGlyphDrawCommand MetricsGlyph() =>
        Glyph(Array.Empty<byte>(), bitmapWidth: 0, bitmapHeight: 0);

    private static LabelIconDrawCommand IconCommand(SpriteImageSlice slice, string groupId = "label")
    {
        var tile = new TileId(0, 0, 0);
        var placement = new TilePlacement(tile, 0);
        var identity = new PreparedLabelIdentity(
            "src",
            tile,
            new TileContentRevision(1),
            1,
            groupId,
            0,
            "roads",
            0,
            0);
        var layout = new PointIconLayout(
            identity,
            placement,
            groupId,
            slice.Name,
            slice.RequestedRatio,
            slice,
            slice.PixelWidth,
            slice.PixelHeight,
            0,
            1,
            PointLabelOrderMode.Source,
            null);
        return new LabelIconDrawCommand(layout);
    }

    private static SpriteImageSlice SpriteSlice(
        string name,
        int width,
        int height,
        SpritePixelRatio ratio = SpritePixelRatio.OneX) =>
        new(
            name,
            ratio,
            ratio == SpritePixelRatio.OneX ? 1 : 2,
            width,
            height,
            Enumerable.Repeat((byte)255, checked(width * height * 4)).ToArray(),
            false);

    private static SkiaLabelGlyphWork AtlasWork(
        byte[] bytes,
        int width,
        int height,
        int codePoint = 65) =>
        new(
            Glyph(bytes, bitmapWidth: width, bitmapHeight: height, codePoint: codePoint, width: (uint)width, height: (uint)height),
            new SkiaBitmapIdentity(width, height, bytes),
            new SKRect(0, 0, width, height));

    private static StyleColor LabelColor() =>
        LabelColor("#000000");

    private static StyleColor LabelColor(string color) =>
        StyleCompiler.Compile(
            Encoding.UTF8.GetBytes(
                $"{{\"version\":8,\"sources\":{{\"s\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}},\"layers\":[{{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"roads\",\"paint\":{{\"line-color\":\"{color}\"}}}}]}}"))
            .Layers[0].Line!.Color;

    private static string OrderProbeStyle(bool poiFirst)
    {
        static string Layer(string id, string text, string minZoom) => string.Concat(
            "{\"id\":\"", id, "\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            minZoom.Length == 0 ? string.Empty : "\"minzoom\":" + minZoom + ",",
            "\"layout\":{\"text-field\":\"", text, "\",\"text-font\":[\"fixture-font\"],\"icon-image\":\"\"}}");

        var poi = Layer("poi", "Ā", "14.2");
        var name = Layer("name", "A", string.Empty);
        var layers = poiFirst ? poi + "," + name : name + "," + poi;
        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            layers,
            "]}");
    }

    private static byte[] CreateFixtureGlyphPbf()
    {
        var stack = new List<byte>();
        WriteStringField(stack, 1, "fixture-font");
        WriteStringField(stack, 2, "0-255");
        for (var codePoint = 0; codePoint <= byte.MaxValue; codePoint++)
        {
            var glyph = new List<byte>();
            WriteVarintField(glyph, 1, (ulong)codePoint);
            WriteBytesField(glyph, 2, Enumerable.Repeat((byte)255, 64).ToArray());
            WriteVarintField(glyph, 3, 8);
            WriteVarintField(glyph, 4, 8);
            WriteVarintField(glyph, 5, ZigZag(0));
            WriteVarintField(glyph, 6, ZigZag(8));
            WriteVarintField(glyph, 7, 8);
            WriteBytesField(stack, 3, glyph.ToArray());
        }

        var root = new List<byte>();
        WriteBytesField(root, 1, stack.ToArray());
        return root.ToArray();
    }

    private static void WriteStringField(List<byte> output, int field, string value) =>
        WriteBytesField(output, field, Encoding.UTF8.GetBytes(value));

    private static void WriteBytesField(List<byte> output, int field, byte[] value)
    {
        WriteVarint(output, (ulong)((field << 3) | 2));
        WriteVarint(output, (ulong)value.Length);
        output.AddRange(value);
    }

    private static void WriteVarintField(List<byte> output, int field, ulong value)
    {
        WriteVarint(output, (ulong)(field << 3));
        WriteVarint(output, value);
    }

    private static void WriteVarint(List<byte> output, ulong value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }

        output.Add((byte)value);
    }

    private static ulong ZigZag(int value) => (ulong)((value << 1) ^ (value >> 31));

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Condition was not reached.");
            await Task.Delay(10);
        }
    }

    private sealed class FixtureGlyphResolver(byte[] payload) : IStyleAssetResolver
    {
        private readonly byte[] _payload = payload.ToArray();
        private readonly object _gate = new();
        private readonly List<GlyphAssetBindingRequest> _glyphRequests = [];

        internal IReadOnlyList<GlyphAssetBindingRequest> GlyphRequests
        {
            get
            {
                lock (_gate) return _glyphRequests.ToArray();
            }
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            lock (_gate) _glyphRequests.Add(request);
            return ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(_payload));
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class LabelDiagnosticSink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event)
        {
        }
    }
}
