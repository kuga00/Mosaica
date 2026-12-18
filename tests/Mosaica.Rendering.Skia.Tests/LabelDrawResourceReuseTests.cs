using System.Text;
using Mosaica.Core;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

[Collection("SharedHookSerial")]
public sealed class LabelDrawResourceReuseTests
{
    [Theory]
    [InlineData(true, "normal")]
    [InlineData(false, "normal")]
    [InlineData(true, "empty")]
    [InlineData(false, "empty")]
    [InlineData(true, "transparent")]
    [InlineData(false, "transparent")]
    [InlineData(true, "nullLookup")]
    [InlineData(false, "nullLookup")]
    [InlineData(true, "atlasNull")]
    [InlineData(false, "atlasNull")]
    [InlineData(true, "firstMissing")]
    [InlineData(false, "firstMissing")]
    [InlineData(true, "laterMissing")]
    [InlineData(false, "laterMissing")]
    [InlineData(true, "paintFailure")]
    [InlineData(false, "paintFailure")]
    [InlineData(true, "drawFailure")]
    [InlineData(false, "drawFailure")]
    public void PassPaintAcquisition_LazyEntryGateAndFailureOrder(bool perPass, string scenario)
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        var initialSaveCount = adapter.SaveCount;
        using var plan = Plan(Placement([Glyph([255]), Glyph([127])]));
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var validate = typeof(SkiaTileRenderer).GetMethod("ValidatePlacements", flags)!
            .CreateDelegate<Func<ResolvedLabelFramePlan<SkiaPreparedTile>, SkiaRenderFrame, SkiaSdfTextProfile,
                bool, List<SkiaValidatedPlacement>>>();
        var draw = typeof(SkiaTileRenderer).GetMethod("DrawPlacementCore", flags)!
            .CreateDelegate<Action<SkiaRenderFrame, SkiaValidatedPlacement, SkiaGlyphAtlasLease?,
                SkiaSpriteImageLease?, SkiaLabelDrawResourceScope, LabelPathDiagnosticCollector?,
                LabelPathPresentationLease?, bool>>();
        var placement = Assert.Single(validate(plan, frame, SkiaSdfTextProfile.Default, false));
        if (scenario == "empty") placement = new(placement.Placement, [], [], placement.Lookup, []);
        if (scenario == "transparent") placement = new(placement.Placement, placement.Glyphs, [],
            placement.Lookup with { FillCombinedAlpha = 0 }, []);
        if (scenario == "nullLookup") placement = new(placement.Placement, placement.Glyphs, [],
            placement.Lookup with { FillLookup = null! }, []);
        var selected = scenario == "firstMissing" ? placement.Glyphs.Skip(1).ToArray()
            : scenario == "laterMissing" ? placement.Glyphs.Take(1).ToArray() : placement.Glyphs;
        using var atlas = scenario == "atlasNull" ? null : SkiaGlyphAtlasLease.Build(selected);
        var counters = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        var scope = new SkiaLabelDrawResourceScope(counters);
        var oldFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var primary = new InvalidOperationException("pass fault");
        var drawCalls = 0;
        try
        {
            if (scenario == "paintFailure")
                SkiaTileRenderer.LabelResourceFaultForTesting = k => k == SkiaLabelResourceKind.PaintCreate ? primary : null;
            if (scenario == "drawFailure") adapter.BeforeImageDraw = () =>
            {
                if (++drawCalls == 2) throw primary;
            };
            var exception = Record.Exception(() => draw(frame, placement, atlas, null, scope, null, null, perPass));
            var fails = scenario is "atlasNull" or "firstMissing" or "laterMissing" or "paintFailure" or "drawFailure";
            if (fails) Assert.IsType<InvalidOperationException>(exception); else Assert.Null(exception);
            if (scenario is "paintFailure" or "drawFailure") Assert.Same(primary, exception);
            scope.Dispose();
            Assert.Equal(initialSaveCount, adapter.SaveCount);
            var d = counters.Snapshot();
            var submits = scenario == "normal" ? 2 : scenario is "laterMissing" or "drawFailure" ? 1 : 0;
            var requests = scenario == "normal" ? perPass ? 1 : 2
                : scenario == "drawFailure" ? perPass ? 1 : 2
                : scenario is "laterMissing" or "paintFailure" ? 1 : 0;
            Assert.Equal(submits, d.GlyphDrawSubmitCount);
            Assert.Equal(requests, d.GlyphPaintRequestCount); Assert.Equal(requests, d.GlyphFilterRequestCount);
            var created = requests > 0 && scenario != "paintFailure" ? 1 : 0;
            Assert.Equal(created, d.GlyphPaintCreateCount); Assert.Equal(created, d.GlyphPaintDisposeCount);
            Assert.Equal(requests > 0 ? 1 : 0, d.GlyphFilterCreateCount);
            Assert.Equal(requests > 0 ? 1 : 0, d.GlyphFilterDisposeCount);
            Assert.Equal(scenario == "paintFailure" ? 0 : Math.Max(0, requests - 1), d.GlyphPaintReuseHitCount);
        }
        finally
        {
            try { scope.Dispose(); }
            finally { SkiaTileRenderer.LabelResourceFaultForTesting = oldFault; }
        }
    }

    [Fact]
    public void PassPaintAcquisition_ProductRequestCountsArePassesNotGlyphs()
    {
        foreach (var scenario in new[] { "fill", "halo", "sixteen" })
        {
            var count = scenario == "fill" ? 100 : scenario == "halo" ? 2 : 32;
            var placements = Enumerable.Range(0, count).Select(i => new LabelPlacementResult(
                "label-" + i, new ScreenPoint(2, 2), 24, 0,
                scenario == "sixteen" ? Color((byte)(i % 16), 2, 3) : Color(255, 0, 0),
                Color(0, 0, 255), 1, scenario == "halo" ? 1 : 0, 0,
                Enumerable.Range(0, 5).Select(_ => Glyph([255])).ToArray())).ToArray();
            var snapshots = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
            var previous = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = snapshots.Add;
            try
            {
                using var surface = SkiaRenderSurface.ForTesting(new TestCanvasAdapter(), new SizeD(32, 32), new PhysicalPoint(0, 0));
                var renderer = new SkiaTileRenderer();
                using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
                using var plan = Plan(placements);
                renderer.DrawLabels(frame, plan);
                var d = Assert.Single(snapshots);
                var requests = scenario == "halo" ? 4 : count;
                var creates = scenario == "fill" ? 1 : scenario == "halo" ? 2 : 16;
                Assert.Equal(requests, d.GlyphPaintRequestCount); Assert.Equal(requests, d.GlyphFilterRequestCount);
                Assert.Equal(creates, d.GlyphPaintCreateCount); Assert.Equal(creates, d.GlyphFilterCreateCount);
                Assert.Equal(requests - creates, d.GlyphPaintReuseHitCount); Assert.Equal(requests - creates, d.GlyphFilterReuseHitCount);
                Assert.Equal(creates, d.GlyphPaintDisposeCount); Assert.Equal(creates, d.GlyphFilterDisposeCount);
                Assert.Equal(count * 5 * (scenario == "halo" ? 2 : 1), d.GlyphDrawSubmitCount);
                Assert.Equal(0, d.IconPaintRequestCount);
            }
            finally { SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previous; }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecentGlyphSlot_PreservesMutablePixelsColorsHaloAndOwnership(bool enabled)
    {
        var counters = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        var scope = new SkiaLabelDrawResourceScope(counters, enabled);
        var previousPaint = SkiaTileRenderer.LabelPaintDisposedForTesting;
        var previousFilter = SkiaTileRenderer.LabelFilterDisposedForTesting;
        var paintDisposals = 0; var filterDisposals = 0;
        SkiaTileRenderer.LabelPaintDisposedForTesting = _ => paintDisposals++;
        SkiaTileRenderer.LabelFilterDisposedForTesting = _ => filterDisposals++;
        try
        {
            var fill = Lookup(0);
            var first = scope.GetGlyphPaint(Color(1, 2, 3), fill);
            Assert.Same(first, scope.GetGlyphPaint(Color(1, 2, 3), fill.ToArray()));
            var before = Alpha8Pixel(first);
            fill[200] = 17;
            var halo = scope.GetGlyphPaint(Color(1, 2, 3), fill);
            Assert.NotSame(first, halo);
            Assert.Equal((byte)200, before.Alpha);
            Assert.Equal((byte)17, Alpha8Pixel(halo).Alpha);
            Assert.Equal(before, Alpha8Pixel(first));
            fill[200] = 200;
            Assert.Same(first, scope.GetGlyphPaint(Color(1, 2, 3), fill));
            var rgb = scope.GetGlyphPaint(Color(5, 6, 7), fill);
            Assert.NotSame(first, rgb);
            var alphaColor = (StyleColor)typeof(StyleColor).GetConstructor(
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                null, [typeof(byte), typeof(byte), typeof(byte), typeof(byte)], null)!
                .Invoke(new object[] { (byte)5, (byte)6, (byte)7, (byte)11 });
            Assert.Same(rgb, scope.GetGlyphPaint(alphaColor, fill));
            Assert.Same(first, scope.GetGlyphPaint(Color(1, 2, 3), fill));
            using (var independent = new SkiaLabelDrawResourceScope(new(), enabled))
                Assert.NotSame(first, independent.GetGlyphPaint(Color(1, 2, 3), fill));
            var icon = scope.GetIconPaint(.5);
            Assert.Same(icon, scope.GetIconPaint(.5001));
            Assert.NotSame(icon, scope.GetIconPaint(0));
            scope.Dispose(); scope.Dispose();
            Assert.Null(RecentLease(scope));
            Assert.Throws<ObjectDisposedException>(() => scope.GetGlyphPaint(Color(1, 2, 3), fill));
            Assert.Throws<ArgumentNullException>(() => scope.GetGlyphPaint(Color(1, 2, 3), null!));
            Assert.Throws<ArgumentOutOfRangeException>(() => scope.GetGlyphPaint(Color(1, 2, 3), new byte[255]));
            Assert.Equal(6, paintDisposals); // Three glyphs + independent + two icons.
            Assert.Equal(4, filterDisposals);
            var d = counters.Snapshot();
            Assert.Equal(7, d.GlyphPaintRequestCount); Assert.Equal(7, d.GlyphFilterRequestCount);
            Assert.Equal(3, d.GlyphPaintCreateCount); Assert.Equal(3, d.GlyphFilterCreateCount);
            Assert.Equal(4, d.GlyphPaintReuseHitCount); Assert.Equal(4, d.GlyphFilterReuseHitCount);
            Assert.Equal(3, d.GlyphPaintDisposeCount); Assert.Equal(3, d.GlyphFilterDisposeCount);
            Assert.Equal(3, d.IconPaintRequestCount); Assert.Equal(2, d.IconPaintCreateCount);
            Assert.Equal(1, d.IconPaintReuseHitCount); Assert.Equal(2, d.IconPaintDisposeCount);
        }
        finally
        {
            try { scope.Dispose(); }
            finally
            {
                SkiaTileRenderer.LabelPaintDisposedForTesting = previousPaint;
                SkiaTileRenderer.LabelFilterDisposedForTesting = previousFilter;
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecentGlyphSlot_SixteenKeysFallbackAndSingleSlotStructure(bool enabled)
    {
        var counters = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        var scope = new SkiaLabelDrawResourceScope(counters, enabled);
        try
        {
            var paints = new SKPaint[16];
            for (var pass = 0; pass < 3; pass++)
            for (byte i = 0; i < 16; i++)
            {
                var paint = scope.GetGlyphPaint(Color(i, 2, 3), Lookup(i));
                if (pass == 0) paints[i] = paint; else Assert.Same(paints[i], paint);
            }
            // There is one lease slot, not an entry-history collection or linear cache.
            var fields = typeof(SkiaLabelDrawResourceScope).GetFields(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.Single(fields, f => f.FieldType == typeof(LabelPaintLease));
            var recent = RecentLease(scope);
            if (enabled) Assert.Same(paints[15], recent!.Paint); else Assert.Null(recent);
            scope.Dispose();
            Assert.Null(RecentLease(scope));
            var key = fields.Single(f => f.Name == "_recentGlyphKey").GetValue(scope)!;
            Assert.Null(key.GetType().GetField("_lookup",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(key));
            var d = counters.Snapshot();
            Assert.Equal(48, d.GlyphPaintRequestCount); Assert.Equal(48, d.GlyphFilterRequestCount);
            Assert.Equal(16, d.GlyphPaintCreateCount); Assert.Equal(16, d.GlyphFilterCreateCount);
            Assert.Equal(32, d.GlyphPaintReuseHitCount); Assert.Equal(32, d.GlyphFilterReuseHitCount);
            Assert.Equal(16, d.GlyphPaintDisposeCount); Assert.Equal(16, d.GlyphFilterDisposeCount);
        }
        finally { scope.Dispose(); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void RecentGlyphSlot_FailedGenerationOrPublicationPreservesPreviousSuccess(bool enabled, bool publication)
    {
        var counters = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        var scope = new SkiaLabelDrawResourceScope(counters, enabled);
        var priorFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var orderField = typeof(SkiaLabelDrawResourceScope).GetField("_creationOrder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var order = orderField.GetValue(scope);
        try
        {
            var first = scope.GetGlyphPaint(Color(1, 2, 3), Lookup(0));
            var previousLease = RecentLease(scope);
            if (publication)
            {
                // Force the existing Add-to-creation-order publication rollback without a new product seam.
                orderField.SetValue(scope, null);
                try { Assert.Throws<NullReferenceException>(() => scope.GetGlyphPaint(Color(1, 2, 3), Lookup(1))); }
                finally { orderField.SetValue(scope, order); }
            }
            else
            {
                var fault = new InvalidOperationException("new paint");
                SkiaTileRenderer.LabelResourceFaultForTesting = k => k == SkiaLabelResourceKind.PaintCreate ? fault : null;
                Assert.Same(fault, Assert.Throws<InvalidOperationException>(
                    () => scope.GetGlyphPaint(Color(1, 2, 3), Lookup(1))));
            }
            Assert.Same(previousLease, RecentLease(scope));
            Assert.Same(first, scope.GetGlyphPaint(Color(1, 2, 3), Lookup(0)));
            SkiaTileRenderer.LabelResourceFaultForTesting = priorFault;
            var second = scope.GetGlyphPaint(Color(1, 2, 3), Lookup(1));
            Assert.NotSame(first, second);
            Assert.Same(second, scope.GetGlyphPaint(Color(1, 2, 3), Lookup(1)));
            scope.Dispose();
            Assert.Null(RecentLease(scope));
            var d = counters.Snapshot();
            Assert.Equal(5, d.GlyphPaintRequestCount); Assert.Equal(2, d.GlyphPaintReuseHitCount);
            Assert.Equal(publication ? 3 : 2, d.GlyphPaintCreateCount);
            Assert.Equal(publication ? 3 : 2, d.GlyphPaintDisposeCount);
            Assert.Equal(3, d.GlyphFilterCreateCount); Assert.Equal(3, d.GlyphFilterDisposeCount);
        }
        finally
        {
            orderField.SetValue(scope, order);
            try { scope.Dispose(); }
            finally { SkiaTileRenderer.LabelResourceFaultForTesting = priorFault; }
        }
    }

    private static LabelPaintLease? RecentLease(SkiaLabelDrawResourceScope scope) =>
        (LabelPaintLease?)typeof(SkiaLabelDrawResourceScope).GetField("_recentGlyphLease",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(scope);

    private static SKColor Alpha8Pixel(SKPaint paint)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(1, 1, SKColorType.Alpha8, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.WriteByte(bitmap.GetPixels(), 200);
        using var image = SKImage.FromBitmap(bitmap);
        using var surface = SKSurface.Create(new SKImageInfo(1, 1));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawImage(image, 0, 0, paint);
        using var rendered = surface.Snapshot();
        using var result = SKBitmap.FromImage(rendered);
        return result.GetPixel(0, 0);
    }

    [Fact]
    public void A1_GlyphPaintAndFilterReuseForIdenticalFinalMeaning()
    {
        var counters = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var previous = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = counters.Add;
        var diagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        var lookup = Lookup(37);
        var color = Color(12, 34, 56);
        try
        {
            using (var scope = new SkiaLabelDrawResourceScope(diagnostics))
            {
                var first = scope.GetGlyphPaint(color, lookup);
                var second = scope.GetGlyphPaint(color, lookup.ToArray());
                Assert.Same(first, second);
                scope.GlyphDrawSubmit();
                scope.GlyphDrawSubmit();
            }

            var snapshot = diagnostics.Snapshot();
            Assert.Equal(2, snapshot.GlyphPaintRequestCount);
            Assert.Equal(1, snapshot.GlyphPaintCreateCount);
            Assert.Equal(1, snapshot.GlyphPaintReuseHitCount);
            Assert.Equal(1, snapshot.GlyphPaintDisposeCount);
            Assert.Equal(2, snapshot.GlyphFilterRequestCount);
            Assert.Equal(1, snapshot.GlyphFilterCreateCount);
            Assert.Equal(1, snapshot.GlyphFilterReuseHitCount);
            Assert.Equal(1, snapshot.GlyphFilterDisposeCount);
            Assert.Equal(2, snapshot.GlyphDrawSubmitCount);
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previous;
        }

        Assert.Empty(counters);
    }

    [Fact]
    public void A1_DrawLabelsPublishesOneCallLocalSnapshotForRepeatedGlyphs()
    {
        var snapshots = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var previous = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = snapshots.Add;
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        using var plan = Plan(
            Placement([Glyph([255])], new ScreenPoint(2, 2)),
            Placement([Glyph([255])], new ScreenPoint(8, 2)));
        try
        {
            renderer.DrawLabels(frame, plan);
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previous;
        }

        var snapshot = Assert.Single(snapshots);
        Assert.Equal(2, snapshot.GlyphPaintRequestCount);
        Assert.Equal(1, snapshot.GlyphPaintCreateCount);
        Assert.Equal(1, snapshot.GlyphPaintReuseHitCount);
        Assert.Equal(2, snapshot.GlyphDrawSubmitCount);
        Assert.Equal(1, snapshot.GlyphPaintDisposeCount);
        Assert.Equal(1, snapshot.GlyphFilterDisposeCount);
    }

    [Fact]
    public void A2_GlyphKeySnapshotsAllLookupBytesAndRejectsWrongLengthBeforeNativeCreate()
    {
        var diagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        using var scope = new SkiaLabelDrawResourceScope(diagnostics);
        var baseline = Lookup(0);
        var same = baseline.ToArray();
        var prefix = baseline.ToArray();
        prefix[0]++;
        var middle = baseline.ToArray();
        middle[127]++;
        var suffix = baseline.ToArray();
        suffix[^1]++;
        var order = baseline.ToArray();
        (order[10], order[11]) = (order[11], order[10]);

        var first = scope.GetGlyphPaint(Color(1, 2, 3), baseline);
        var samePaint = scope.GetGlyphPaint(Color(1, 2, 3), same);
        Assert.Same(first, samePaint);
        Assert.NotSame(first, scope.GetGlyphPaint(Color(2, 2, 3), baseline));
        Assert.NotSame(first, scope.GetGlyphPaint(Color(1, 2, 3), prefix));
        Assert.NotSame(first, scope.GetGlyphPaint(Color(1, 2, 3), middle));
        Assert.NotSame(first, scope.GetGlyphPaint(Color(1, 2, 3), suffix));
        Assert.NotSame(first, scope.GetGlyphPaint(Color(1, 2, 3), order));

        baseline[0] = 255;
        Assert.Same(first, scope.GetGlyphPaint(Color(1, 2, 3), same));

        Assert.Throws<ArgumentOutOfRangeException>(() => scope.GetGlyphPaint(Color(1, 2, 3), new byte[255]));
        Assert.Throws<ArgumentOutOfRangeException>(() => scope.GetGlyphPaint(Color(1, 2, 3), new byte[257]));
        var snapshot = diagnostics.Snapshot();
        Assert.Equal(0, snapshot.GlyphFilterCreateCount - snapshot.GlyphPaintCreateCount);
        Assert.Equal(6, snapshot.GlyphPaintCreateCount);
    }

    [Fact]
    public void A3_IconKeyUsesQuantizedFinalAlphaOnly()
    {
        var diagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        using (var scope = new SkiaLabelDrawResourceScope(diagnostics))
        {
            var first = scope.GetIconPaint(0.5);
            var sameFinalAlpha = scope.GetIconPaint(0.5001);
            var differentAlpha = scope.GetIconPaint(0.0);
            Assert.Same(first, sameFinalAlpha);
            Assert.NotSame(first, differentAlpha);
            Assert.True(first.IsAntialias);
            Assert.Equal(SKColors.White.WithAlpha(SkiaTileRenderer.ToAlpha(0.5)), first.Color);

            scope.IconDrawSubmit();
            scope.IconDrawSubmit();
        }
        var snapshot = diagnostics.Snapshot();
        Assert.Equal(3, snapshot.IconPaintRequestCount);
        Assert.Equal(2, snapshot.IconPaintCreateCount);
        Assert.Equal(1, snapshot.IconPaintReuseHitCount);
        Assert.Equal(2, snapshot.IconPaintDisposeCount);
        Assert.Equal(2, snapshot.IconDrawSubmitCount);
    }

    [Fact]
    public void A4_GlyphAndIconEntriesRemainCallLocalAndDisposeInCreationOrder()
    {
        var diagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        var disposalOrder = new List<string>();
        var previousPaint = SkiaTileRenderer.LabelPaintDisposedForTesting;
        var previousFilter = SkiaTileRenderer.LabelFilterDisposedForTesting;
        SkiaTileRenderer.LabelPaintDisposedForTesting = paint =>
            disposalOrder.Add(IsWhite(paint) ? "icon-paint" : "glyph-paint");
        SkiaTileRenderer.LabelFilterDisposedForTesting = _ => disposalOrder.Add("glyph-filter");
        try
        {
            using (var scope = new SkiaLabelDrawResourceScope(diagnostics))
            {
                _ = scope.GetIconPaint(1.0);
                _ = scope.GetGlyphPaint(Color(255, 0, 0), Lookup(1));
            }

            Assert.Equal(["icon-paint", "glyph-paint", "glyph-filter"], disposalOrder);
            var snapshot = diagnostics.Snapshot();
            Assert.Equal(1, snapshot.IconPaintCreateCount);
            Assert.Equal(1, snapshot.GlyphPaintCreateCount);
        }
        finally
        {
            SkiaTileRenderer.LabelPaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.LabelFilterDisposedForTesting = previousFilter;
        }
    }

    [Fact]
    public void A4_CombinedIconHaloFillAndRotationPreserveMeaningWithOrWithoutResourceObserver()
    {
        var withoutObserver = RunCombinedMeaningScenario(resourceObserverEnabled: false);
        var withObserver = RunCombinedMeaningScenario(resourceObserverEnabled: true);

        Assert.Null(withoutObserver.Exception);
        Assert.Null(withObserver.Exception);
        Assert.Equal(withoutObserver.Operations, withObserver.Operations);
        Assert.Equal(withoutObserver.ImageColors, withObserver.ImageColors);
        Assert.Equal(withoutObserver.ImageDestinations, withObserver.ImageDestinations);
        Assert.Equal(withoutObserver.Pixels, withObserver.Pixels);
        Assert.Equal(withoutObserver.Diagnostics, withObserver.Diagnostics);
        Assert.Equal(withoutObserver.CleanupFailures, withObserver.CleanupFailures);

        Assert.Equal(
            [
                "save", "translate:8:8", "save", "rotate:15", "draw-image", "restore:3",
                "rotate:45", "draw-image", "draw-image", "restore:2",
            ],
            withObserver.Operations.Take(10));
        Assert.Equal(
            [
                "save", "translate:20:20", "save", "rotate:-10", "draw-image", "restore:3",
                "rotate:-30", "draw-image", "draw-image", "restore:2",
            ],
            withObserver.Operations.Skip(10).Take(10));
        Assert.Equal(6, withObserver.ImageColors.Length);
        Assert.Equal(SKColors.White.WithAlpha(SkiaTileRenderer.ToAlpha(0.75)), withObserver.ImageColors[0]);
        Assert.Equal(new SKColor(0, 0, 255), withObserver.ImageColors[1]);
        Assert.Equal(new SKColor(255, 0, 0), withObserver.ImageColors[2]);
        Assert.Equal(withObserver.ImageColors[0], withObserver.ImageColors[3]);
        Assert.Equal(withObserver.ImageColors[1], withObserver.ImageColors[4]);
        Assert.Equal(withObserver.ImageColors[2], withObserver.ImageColors[5]);

        var snapshot = Assert.Single(withObserver.ResourceSnapshots);
        Assert.Equal(2, snapshot.IconPaintRequestCount);
        Assert.Equal(1, snapshot.IconPaintCreateCount);
        Assert.Equal(1, snapshot.IconPaintReuseHitCount);
        Assert.Equal(2, snapshot.IconDrawSubmitCount);
        Assert.Equal(4, snapshot.GlyphPaintRequestCount);
        Assert.Equal(2, snapshot.GlyphPaintCreateCount);
        Assert.Equal(2, snapshot.GlyphPaintReuseHitCount);
        Assert.Equal(4, snapshot.GlyphDrawSubmitCount);

        Assert.Equal(6, withObserver.Diagnostics.Length);
        Assert.Contains(withObserver.Diagnostics, static item => item.Contains("Role = Icon", StringComparison.Ordinal));
        Assert.Contains(withObserver.Diagnostics, static item => item.Contains("Role = Text", StringComparison.Ordinal));
    }

    [Fact]
    public void A5_InvalidLookupIsManagedOnlyAndCannotCreateNativeResources()
    {
        var diagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        using var scope = new SkiaLabelDrawResourceScope(diagnostics);
        Assert.Throws<ArgumentOutOfRangeException>(() => scope.GetGlyphPaint(Color(1, 2, 3), new byte[255]));
        Assert.Throws<ArgumentOutOfRangeException>(() => scope.GetGlyphPaint(Color(1, 2, 3), new byte[257]));
        var snapshot = diagnostics.Snapshot();
        Assert.Equal(0, snapshot.GlyphPaintRequestCount);
        Assert.Equal(0, snapshot.GlyphFilterRequestCount);
        Assert.Equal(0, snapshot.GlyphPaintCreateCount);
        Assert.Equal(0, snapshot.GlyphFilterCreateCount);
    }

    [Fact]
    public void A5_DrawLabelsValidationFailurePublishesZeroSnapshotAndCreatesNoLabelResource()
    {
        var snapshots = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var previous = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = snapshots.Add;
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
        using var plan = Plan(
            Placement([Glyph([255])]),
            Placement([Glyph([1, 2, 3], bitmapWidth: 2, bitmapHeight: 2)]));
        try
        {
            Assert.Throws<InvalidOperationException>(() => renderer.DrawLabels(frame, plan));
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previous;
        }

        var snapshot = Assert.Single(snapshots);
        Assert.Equal(default, snapshot);
        Assert.Empty(adapter.DrawnImagePaints);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_SharedRendererConcurrentFramesKeepNativePaintsAndCountersCallLocal()
    {
        var overlap = new Barrier(2);
        var renderer = new SkiaTileRenderer();
        var results = await Task.WhenAll(
            Task.Run(() => RenderConcurrentFrame(renderer, overlap, Color(7, 8, 9))),
            Task.Run(() => RenderConcurrentFrame(renderer, overlap, Color(7, 8, 9))));

        Assert.Equal(1, overlap.CurrentPhaseNumber);
        Assert.All(results, result =>
        {
            var snapshot = Assert.Single(result.Snapshots);
            Assert.Equal(1, snapshot.GlyphPaintRequestCount);
            Assert.Equal(1, snapshot.GlyphPaintCreateCount);
            Assert.Equal(1, snapshot.GlyphPaintDisposeCount);
            Assert.Equal(1, snapshot.GlyphFilterRequestCount);
            Assert.Equal(1, snapshot.GlyphFilterCreateCount);
            Assert.Equal(1, snapshot.GlyphFilterDisposeCount);
            Assert.Equal(1, snapshot.GlyphDrawSubmitCount);
            Assert.True(result.NonTransparentPixels > 0);
            Assert.NotNull(result.DisposedPaint);
        });
        Assert.NotSame(results[0].DisposedPaint, results[1].DisposedPaint);
    }

    [Fact]
    public void A6_EmptyAdmittedDrawPublishesExactlyOneZeroSnapshot()
    {
        var snapshots = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var previous = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = snapshots.Add;
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(16, 16), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(16, 16)));
        using var plan = Plan();
        try
        {
            renderer.DrawLabels(frame, plan);
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previous;
        }

        Assert.Equal([default(SkiaLabelDrawResourceDiagnosticsSnapshot)], snapshots);
    }

    [Fact]
    public void A6_AdmittedNoOpEmptyAndValidationFailurePublishOneZeroSnapshotEach()
    {
        var snapshots = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var previous = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = snapshots.Add;
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        try
        {
            using (var noOpFrame = renderer.BeginFrame(
                       surface,
                       SkiaTestFixtures.Viewport(new SizeD(0, 32))))
            using (var noOpPlan = Plan(Placement([MetricsGlyph()])))
            {
                renderer.DrawLabels(noOpFrame, noOpPlan);
            }

            using (var emptyFrame = renderer.BeginFrame(
                       surface,
                       SkiaTestFixtures.Viewport(new SizeD(32, 32))))
            using (var emptyPlan = Plan(Placement(Array.Empty<LabelGlyphDrawCommand>())))
            {
                renderer.DrawLabels(emptyFrame, emptyPlan);
            }

            using (var validationFrame = renderer.BeginFrame(
                       surface,
                       SkiaTestFixtures.Viewport(new SizeD(32, 32))))
            using (var invalidPlan = Plan(
                       Placement([Glyph([255])]),
                       Placement([Glyph([1, 2, 3], bitmapWidth: 2, bitmapHeight: 2)])))
            {
                Assert.Throws<InvalidOperationException>(() => renderer.DrawLabels(validationFrame, invalidPlan));
            }
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previous;
        }

        Assert.Equal(3, snapshots.Count);
        Assert.All(snapshots, static snapshot => Assert.Equal(default, snapshot));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void A6_WrongThreadDisposedAndFaultedPreconditionsPublishNoSnapshot()
    {
        var snapshots = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var previous = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = snapshots.Add;
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var plan = Plan(Placement([Glyph([255])]));
        try
        {
            using (var wrongThreadFrame = renderer.BeginFrame(
                       surface,
                       SkiaTestFixtures.Viewport(new SizeD(32, 32))))
            {
                Exception? wrongThread = null;
                var thread = new Thread(() => wrongThread = Record.Exception(
                    () => renderer.DrawLabels(wrongThreadFrame, plan)));
                thread.Start();
                thread.Join();
                Assert.IsType<InvalidOperationException>(wrongThread);
            }

            using (var disposedFrame = renderer.BeginFrame(
                       surface,
                       SkiaTestFixtures.Viewport(new SizeD(32, 32))))
            {
                disposedFrame.Dispose();
                Assert.Throws<ObjectDisposedException>(() => renderer.DrawLabels(disposedFrame, plan));
            }

            using (var faultedFrame = renderer.BeginFrame(
                       surface,
                       SkiaTestFixtures.Viewport(new SizeD(32, 32))))
            {
                faultedFrame.MarkFaulted();
                Assert.Throws<InvalidOperationException>(() => renderer.DrawLabels(faultedFrame, plan));
            }
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previous;
        }

        Assert.Empty(snapshots);
    }

    [Fact]
    public void P2_SpritePaintCreateFaultIsOnlyOnCacheMissAndFailedEntryIsNotPublished()
    {
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        try
        {
            var diagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
            var createCount = 0;
            SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            {
                if (kind != SkiaLabelResourceKind.SpritePaintCreate) return null;
                return Interlocked.Increment(ref createCount) == 1
                    ? new InvalidOperationException("sprite-create")
                    : null;
            };
            using var scope = new SkiaLabelDrawResourceScope(diagnostics);
            Assert.Throws<InvalidOperationException>(() => scope.GetIconPaint(0.5));
            var paint = scope.GetIconPaint(0.5);
            Assert.Same(paint, scope.GetIconPaint(0.5001));
            Assert.Equal(2, createCount);
            Assert.Equal(3, diagnostics.Snapshot().IconPaintRequestCount);
            Assert.Equal(1, diagnostics.Snapshot().IconPaintCreateCount);
            Assert.Equal(1, diagnostics.Snapshot().IconPaintReuseHitCount);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
        }

        var secondCallCount = 0;
        previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        try
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            {
                if (kind != SkiaLabelResourceKind.SpritePaintCreate) return null;
                return Interlocked.Increment(ref secondCallCount) == 2
                    ? new InvalidOperationException("second-call-only")
                    : null;
            };
            using var scope = new SkiaLabelDrawResourceScope(new SkiaLabelDrawResourceDiagnosticsAccumulator());
            var first = scope.GetIconPaint(0.5);
            var second = scope.GetIconPaint(0.5001);
            Assert.Same(first, second);
            Assert.Equal(1, secondCallCount);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
        }
    }

    [Fact]
    public void A7_DisposalIsBestEffortAndReportsEachOwnedWrapperOnce()
    {
        var diagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        var paintDisposed = 0;
        var filterDisposed = 0;
        var previousPaint = SkiaTileRenderer.LabelPaintDisposedForTesting;
        var previousFilter = SkiaTileRenderer.LabelFilterDisposedForTesting;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        SkiaTileRenderer.LabelPaintDisposedForTesting = _ => paintDisposed++;
        SkiaTileRenderer.LabelFilterDisposedForTesting = _ => filterDisposed++;
        var fault = new InvalidOperationException("scope-cleanup");
        var faulted = 0;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind == SkiaLabelResourceKind.Paint && Interlocked.Exchange(ref faulted, 1) == 0 ? fault : null;
        try
        {
            var scope = new SkiaLabelDrawResourceScope(diagnostics);
            _ = scope.GetGlyphPaint(Color(11, 12, 13), Lookup(3));
            _ = scope.GetIconPaint(1.0);
            var thrown = Assert.Throws<InvalidOperationException>(() => scope.Dispose());
            Assert.Same(fault, thrown);
            Assert.Null(RecentLease(scope));
            scope.Dispose();
            Assert.Equal(2, paintDisposed);
            Assert.Equal(1, filterDisposed);
            Assert.Equal(2, diagnostics.Snapshot().GlyphPaintDisposeCount
                + diagnostics.Snapshot().IconPaintDisposeCount);
        }
        finally
        {
            SkiaTileRenderer.LabelPaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.LabelFilterDisposedForTesting = previousFilter;
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
        }
    }

    [Fact]
    public void A7_PaintCreateFailureCleansPartialFilterAndDoesNotPublishEntry()
    {
        var diagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        var filterDisposed = 0;
        var previousFilter = SkiaTileRenderer.LabelFilterDisposedForTesting;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        SkiaTileRenderer.LabelFilterDisposedForTesting = _ => filterDisposed++;
        var fault = new InvalidOperationException("paint-create");
        var faultCount = 0;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind == SkiaLabelResourceKind.PaintCreate
            && Interlocked.Exchange(ref faultCount, 1) == 0 ? fault : null;
        try
        {
            using var scope = new SkiaLabelDrawResourceScope(diagnostics);
            Assert.Same(fault, Assert.Throws<InvalidOperationException>(
                () => scope.GetGlyphPaint(Color(1, 2, 3), Lookup(5))));
            Assert.Equal(1, filterDisposed);
            var snapshot = diagnostics.Snapshot();
            Assert.Equal(1, snapshot.GlyphFilterCreateCount);
            Assert.Equal(0, snapshot.GlyphPaintCreateCount);
            Assert.Equal(1, snapshot.GlyphFilterDisposeCount);
            _ = scope.GetGlyphPaint(Color(1, 2, 3), Lookup(5));
        }
        finally
        {
            SkiaTileRenderer.LabelFilterDisposedForTesting = previousFilter;
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
        }
    }

    [Fact]
    public void A7_PrimaryAndMultipleCleanupFailuresReportOnlyFirstAndSurviveThrowingObserver()
    {
        var primary = new InvalidOperationException("draw-primary");
        var firstCleanup = new InvalidOperationException("first-paint-cleanup");
        var secondCleanup = new InvalidOperationException("second-paint-cleanup");
        var reported = new List<Exception>();
        var snapshots = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        var previousReport = SkiaTileRenderer.LabelCleanupFailureForTesting;
        var previousDiagnostics = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        var faultCount = 0;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
        {
            if (kind != SkiaLabelResourceKind.Paint)
            {
                return null;
            }

            return Interlocked.Increment(ref faultCount) switch
            {
                1 => firstCleanup,
                2 => secondCleanup,
                _ => null,
            };
        };
        SkiaTileRenderer.LabelCleanupFailureForTesting = exception =>
        {
            reported.Add(exception);
            throw new InvalidOperationException("cleanup observer failure");
        };
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = snapshots.Add;
        var imageDrawCount = 0;
        var adapter = new TestCanvasAdapter
        {
            BeforeImageDraw = () =>
            {
                if (Interlocked.Increment(ref imageDrawCount) == 2)
                {
                    throw primary;
                }
            },
        };
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(16, 16), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(16, 16)));
        using var plan = Plan(PlacementWithIcon(includeGlyph: true));
        try
        {
            Assert.Same(primary, Assert.Throws<InvalidOperationException>(() =>
                renderer.DrawLabels(frame, plan)));
            var report = Assert.Single(reported);
            Assert.Same(firstCleanup, report);
            Assert.DoesNotContain(secondCleanup, reported);
            var snapshot = Assert.Single(snapshots);
            Assert.Equal(1, snapshot.IconPaintRequestCount);
            Assert.Equal(1, snapshot.GlyphPaintRequestCount);
            Assert.Equal(1, snapshot.IconPaintDisposeCount);
            Assert.Equal(1, snapshot.GlyphPaintDisposeCount);
            Assert.Equal(1, snapshot.GlyphFilterDisposeCount);
        }
        finally
        {
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
            SkiaTileRenderer.LabelCleanupFailureForTesting = previousReport;
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previousDiagnostics;
        }
    }

    [Fact]
    public void A8_DiagnosticsSnapshotContainsOnlyImmutableScalarValues()
    {
        var diagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        using (var scope = new SkiaLabelDrawResourceScope(diagnostics))
        {
            _ = scope.GetGlyphPaint(Color(1, 2, 3), Lookup(0));
        }

        var snapshot = diagnostics.Snapshot();
        Assert.Equal(1, snapshot.GlyphPaintRequestCount);
        Assert.Equal(1, snapshot.GlyphFilterRequestCount);
        Assert.Equal(1, snapshot.GlyphPaintDisposeCount);
        Assert.Equal(1, snapshot.GlyphFilterDisposeCount);
        Assert.True(typeof(SkiaLabelDrawResourceDiagnosticsSnapshot).IsValueType);
        Assert.All(
            typeof(SkiaLabelDrawResourceDiagnosticsSnapshot).GetProperties(),
            property => Assert.Equal(typeof(long), property.PropertyType));
    }

    private static byte[] Lookup(byte seed) =>
        Enumerable.Range(0, 256).Select(value => unchecked((byte)(value + seed))).ToArray();

    private static ResolvedLabelFramePlan<SkiaPreparedTile> Plan(params LabelPlacementResult[] placements) =>
        new(placements, Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());

    private static LabelPlacementResult Placement(
        IReadOnlyList<LabelGlyphDrawCommand> glyphs,
        ScreenPoint? screenPosition = null,
        int bitmapWidth = 1,
        int bitmapHeight = 1,
        StyleColor? glyphColor = null) =>
        new(
            "label",
            screenPosition ?? new ScreenPoint(0, 0),
            24,
            0,
            glyphColor ?? Color(255, 0, 0),
            Color(0, 0, 0),
            1,
            0,
            0,
            glyphs);

    private static LabelPlacementResult PlacementWithIcon(bool includeGlyph = false)
    {
        var tile = new TileId(0, 0, 0);
        var placement = new TilePlacement(tile, 0);
        var identity = new PreparedLabelIdentity(
            "src", tile, new TileContentRevision(1), 1, "label", 0, "roads", 0, 0);
        var slice = new SpriteImageSlice(
            "marker",
            SpritePixelRatio.OneX,
            1,
            1,
            1,
            new byte[] { 255, 255, 255, 255 },
            false);
        var layout = new PointIconLayout(
            identity,
            placement,
            "label",
            "marker",
            SpritePixelRatio.OneX,
            slice,
            1,
            1,
            0,
            1,
            PointLabelOrderMode.Source,
            null);
        return new LabelPlacementResult(
            "label",
            new ScreenPoint(8, 8),
            24,
            0,
            Color(255, 0, 0),
            Color(0, 0, 0),
            1,
            0,
            0,
            includeGlyph ? [Glyph([255])] : Array.Empty<LabelGlyphDrawCommand>(),
            new LabelIconDrawCommand(layout));
    }

    private static LabelPlacementResult CombinedPlacement(
        string groupId,
        ScreenPoint screenPosition,
        double rotation,
        double iconRotation,
        int featureOrdinal)
    {
        var tile = new TileId(0, 0, 0);
        var placement = new TilePlacement(tile, 0);
        var identity = new PreparedLabelIdentity(
            "src", tile, new TileContentRevision(1), 1, groupId, 0, "roads", featureOrdinal, 0);
        var slice = new SpriteImageSlice(
            "marker-" + groupId,
            SpritePixelRatio.OneX,
            1,
            1,
            1,
            new byte[] { 255, 255, 255, 255 },
            false);
        var layout = new PointIconLayout(
            identity,
            placement,
            groupId,
            slice.Name,
            SpritePixelRatio.OneX,
            slice,
            1,
            1,
            iconRotation,
            0.75,
            PointLabelOrderMode.Source,
            null);
        var textLabel = new LabelTraceId(identity, placement, MapPresentationOrigin.Target, LabelRole.Text);
        var iconLabel = new LabelTraceId(identity, placement, MapPresentationOrigin.Target, LabelRole.Icon);
        return new LabelPlacementResult(
            groupId,
            screenPosition,
            24,
            rotation,
            Color(255, 0, 0),
            Color(0, 0, 255),
            0.8,
            1,
            0.5,
            [Glyph([255])],
            new LabelIconDrawCommand(layout),
            diagnosticLabels: [textLabel, iconLabel]);
    }

    private static CombinedMeaningScenario RunCombinedMeaningScenario(bool resourceObserverEnabled)
    {
        var resourceSnapshots = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var cleanupFailures = new List<Exception>();
        var previousDiagnostics = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        var previousCleanup = SkiaTileRenderer.LabelCleanupFailureForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = resourceObserverEnabled
            ? resourceSnapshots.Add
            : null;
        SkiaTileRenderer.LabelCleanupFailureForTesting = cleanupFailures.Add;
        try
        {
            var viewport = SkiaTestFixtures.Viewport(new SizeD(48, 48));
            var collector = new LabelPathDiagnosticCollector();
            var frameIdentity = HostingFrameId.Create(7, 11, 13, viewport);
            using var diagnosticScope = collector.BeginPresentation(frameIdentity);
            var presentationLease = Assert.IsType<LabelPathPresentationLease>(diagnosticScope.Lease);
            var adapter = new TestCanvasAdapter();
            using (var surface = SkiaRenderSurface.ForTesting(
                       adapter,
                       new SizeD(48, 48),
                       new PhysicalPoint(0, 0)))
            using (var frame = new SkiaTileRenderer().BeginFrame(surface, viewport))
            using (var plan = CombinedPlan())
            {
                adapter.Operations.Clear();
                new SkiaTileRenderer().DrawLabels(frame, plan, collector, presentationLease);
            }

            diagnosticScope.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            var diagnostics = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D9Skia)
                .Select(DiagnosticKey)
                .ToArray();
            var pixels = RenderCombinedPixels(resourceObserverEnabled, viewport);
            return new CombinedMeaningScenario(
                null,
                adapter.Operations.ToArray(),
                adapter.DrawnImageColors.ToArray(),
                adapter.DrawnImageDestinations.ToArray(),
                pixels,
                diagnostics,
                resourceSnapshots.ToArray(),
                cleanupFailures.ToArray());
        }
        catch (Exception exception)
        {
            return new CombinedMeaningScenario(
                exception,
                [],
                [],
                [],
                default,
                [],
                resourceSnapshots.ToArray(),
                cleanupFailures.ToArray());
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previousDiagnostics;
            SkiaTileRenderer.LabelCleanupFailureForTesting = previousCleanup;
        }
    }

    private static PixelSignature RenderCombinedPixels(bool resourceObserverEnabled, ViewportSnapshot viewport)
    {
        var previousDiagnostics = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = resourceObserverEnabled
            ? static _ => { }
            : null;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(new SizeD(48, 48), 1);
            surface.Canvas.Clear(SKColors.Transparent);
            var renderer = new SkiaTileRenderer();
            using var frame = renderer.BeginFrame(surface, viewport);
            using var plan = CombinedPlan();
            renderer.DrawLabels(frame, plan);
            using var image = surface.OwnedSurface!.Snapshot();
            using var pixels = image.PeekPixels();
            Assert.NotNull(pixels);
            const ulong offset = 14_695_981_039_346_656_037UL;
            const ulong prime = 1_099_511_628_211UL;
            var digest = offset;
            var nonTransparent = 0;
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    var color = pixels!.GetPixelColor(x, y);
                    digest ^= unchecked((uint)color);
                    digest *= prime;
                    if (color.Alpha != 0) nonTransparent++;
                }
            }

            return new PixelSignature(digest, nonTransparent);
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previousDiagnostics;
        }
    }

    private static ResolvedLabelFramePlan<SkiaPreparedTile> CombinedPlan() =>
        Plan(
            CombinedPlacement("combined-a", new ScreenPoint(8, 8), 45, 15, 10),
            CombinedPlacement("combined-b", new ScreenPoint(20, 20), -30, -10, 20));

    private static string DiagnosticKey(LabelPathDiagnosticEvent @event) => string.Join(
        "|",
        @event.Sequence,
        @event.Stage,
        @event.Outcome,
        @event.Reason,
        @event.Label,
        @event.BlockingLabel,
        @event.AssetRequest,
        @event.ResolvedText,
        @event.GroupId,
        @event.MissingCodePoint,
        @event.DrawMetrics,
        @event.Count,
        @event.Detail);

    private static ConcurrentRenderResult RenderConcurrentFrame(
        SkiaTileRenderer renderer,
        Barrier overlap,
        StyleColor color)
    {
        var snapshots = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var previousDiagnostics = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        var previousPaint = SkiaTileRenderer.LabelPaintDisposedForTesting;
        SKPaint? disposedPaint = null;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = snapshots.Add;
        SkiaTileRenderer.LabelPaintDisposedForTesting = paint =>
        {
            disposedPaint = paint;
            overlap.SignalAndWait(TimeSpan.FromSeconds(10));
        };
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(new SizeD(32, 32), 1);
            surface.Canvas.Clear(SKColors.Transparent);
            using var frame = renderer.BeginFrame(
                surface,
                SkiaTestFixtures.Viewport(new SizeD(32, 32)));
            using var plan = Plan(
                Placement([Glyph([255])], new ScreenPoint(8, 8), glyphColor: color));
            renderer.DrawLabels(frame, plan);
            using var image = surface.OwnedSurface!.Snapshot();
            return new ConcurrentRenderResult(
                snapshots,
                CountNonTransparentPixels(image),
                disposedPaint);
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previousDiagnostics;
            SkiaTileRenderer.LabelPaintDisposedForTesting = previousPaint;
        }
    }

    private static int CountNonTransparentPixels(SKImage image)
    {
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var count = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                if (pixels!.GetPixelAlpha(x, y) != 0)
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static bool IsWhite(SKPaint paint) =>
        paint.Color.Red == 255
        && paint.Color.Green == 255
        && paint.Color.Blue == 255
        && paint.Color.Alpha == 255;

    private sealed record CombinedMeaningScenario(
        Exception? Exception,
        string[] Operations,
        SKColor[] ImageColors,
        SKRect[] ImageDestinations,
        PixelSignature Pixels,
        string[] Diagnostics,
        SkiaLabelDrawResourceDiagnosticsSnapshot[] ResourceSnapshots,
        Exception[] CleanupFailures);

    private readonly record struct PixelSignature(ulong Digest, int NonTransparent);

    private sealed record ConcurrentRenderResult(
        IReadOnlyList<SkiaLabelDrawResourceDiagnosticsSnapshot> Snapshots,
        int NonTransparentPixels,
        SKPaint? DisposedPaint);

    private static LabelGlyphDrawCommand Glyph(
        byte[] bitmap,
        int bitmapWidth = 1,
        int bitmapHeight = 1) =>
        new(
            65,
            bitmap,
            bitmapWidth,
            bitmapHeight,
            (uint)bitmapWidth,
            (uint)bitmapHeight,
            0,
            0,
            (uint)bitmapWidth,
            0,
            1,
            0);

    private static LabelGlyphDrawCommand MetricsGlyph() =>
        Glyph(Array.Empty<byte>(), bitmapWidth: 0, bitmapHeight: 0);

    private static StyleColor Color(byte red, byte green, byte blue) =>
        StyleCompiler.Compile(
            Encoding.UTF8.GetBytes(
                $"{{\"version\":8,\"sources\":{{\"s\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}},\"layers\":[{{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"roads\",\"paint\":{{\"line-color\":\"#{red:x2}{green:x2}{blue:x2}\"}}}}]}}"))
            .Layers[0]
            .Line!
            .Color;
}
