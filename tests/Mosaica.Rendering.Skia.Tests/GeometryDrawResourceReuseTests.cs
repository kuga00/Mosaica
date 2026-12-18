using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;
using SkiaSharp;
using System.Reflection;

namespace Mosaica.Rendering.Skia.Tests;

[Collection("SharedHookSerial")]
public sealed class GeometryDrawResourceReuseTests
{
    [Fact]
    public void SameLinePaintAcrossFeaturesReusesPaintEffectAndDashBuffer()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":3,"line-dasharray":[2,1]}}]}
            """);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            DecodedLineTile(2),
            style,
            default);
        var canvas = Draw(renderer, prepared);

        Assert.Equal(2, diagnostics.PaintRequestCount);
        Assert.Equal(1, diagnostics.PaintCreateCount);
        Assert.Equal(1, diagnostics.PaintReuseHitCount);
        Assert.Equal(1, diagnostics.PathEffectCreateCount);
        Assert.Equal(1, diagnostics.PathEffectDisposeCount);
        Assert.Equal(1, diagnostics.DashBufferCreateCount);
        Assert.Equal(1, diagnostics.DashBufferReuseHitCount);
        Assert.Equal(2, diagnostics.DrawSubmitCount);
        Assert.Equal(2, canvas.DrawnPaints.Count);
        Assert.Equal(canvas.DrawnColors[0], canvas.DrawnColors[1]);
    }

    [Fact]
    public void InvalidDashFailsBeforeNativeCreationOrCanvasMutation()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":1e-50,"line-dasharray":[1,1]}}]}
            """);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            DecodedLineTile(1),
            style,
            default);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100)));
        var operationsBeforeDraw = canvas.Operations.Count;

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0)));
        Assert.Equal(0, diagnostics.PaintCreateCount);
        Assert.Equal(0, diagnostics.PathEffectCreateCount);
        Assert.Equal(0, diagnostics.DrawSubmitCount);
        Assert.Equal(operationsBeforeDraw, canvas.Operations.Count);
    }

    [Theory]
    [InlineData(1e-50)]
    [InlineData(double.MaxValue)]
    [InlineData(double.NaN)]
    public void AllBatchPreflightRejectsLaterInvalidDashBeforeNativeCreation(double invalidInterval)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":1,"line-dasharray":[1,1]}}]}
            """);
        var valid = SkiaGeometryDrawResourceTestFactory.Descriptor(
            new StyleColor(),
            1,
            1,
            0,
            0,
            [1, 2]);
        var invalid = SkiaGeometryDrawResourceTestFactory.Descriptor(
            new StyleColor(),
            1,
            1,
            0,
            0,
            [invalidInterval, 1]);
        var first = CreateFeature(MvtGeometryKind.LineString, valid, null, Path(0, 0, 10, 10));
        var second = CreateFeature(MvtGeometryKind.LineString, invalid, null, Path(20, 0, 30, 10));
        using var prepared = CreateTile(
            style,
            style.Layers[0],
            [first],
            [
                new SkiaExtentBatch(512, [first]),
                new SkiaExtentBatch(512, [second]),
            ]);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100)));
        var operationsBeforeDraw = canvas.Operations.ToArray();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0)));

        Assert.Equal(1, diagnostics.DashBufferCreateCount);
        Assert.Equal(0, diagnostics.PaintCreateCount);
        Assert.Equal(0, diagnostics.PathEffectCreateCount);
        Assert.Equal(0, diagnostics.ScratchPathCreateCount);
        Assert.Equal(0, diagnostics.DrawSubmitCount);
        Assert.Equal(operationsBeforeDraw, canvas.Operations);
    }

    [Fact]
    public void DiagnosticsDoNotChangeDrawOrderOrPixels()
    {
        var style = SkiaTestFixtures.LineStyle();
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            DecodedLineTile(2),
            style,
            default);
        var baseline = Draw(renderer, prepared);
        var observedDiagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var observed = Draw(new SkiaTileRenderer(observedDiagnostics), prepared);

        Assert.Equal(baseline.Operations, observed.Operations);
        Assert.Equal(baseline.DrawnStyles, observed.DrawnStyles);
        Assert.Equal(baseline.DrawnColors, observed.DrawnColors);
        Assert.Equal(baseline.DrawnStrokeWidths, observed.DrawnStrokeWidths);
        Assert.Equal(baseline.DrawnPathBounds, observed.DrawnPathBounds);
        Assert.Equal(baseline.DrawnStyles.Count, diagnostics.DrawSubmitCount);
        Assert.Equal(0, observedDiagnostics.ScratchPathCreateCount);
        Assert.Equal(RenderPixels(new SkiaTileRenderer(), prepared), RenderPixels(new SkiaTileRenderer(observedDiagnostics), prepared));
    }

    [Fact]
    public void FillAndOutlinePaintsAreSharedAcrossMultiplePathsWithoutChangingOrder()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#336699","fill-opacity":0.8,"fill-outline-color":"#112233"}}]}
            """);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            DecodedPolygonTile(2),
            style,
            default);
        var canvas = Draw(renderer, prepared);

        Assert.Equal(4, diagnostics.PaintRequestCount);
        Assert.Equal(2, diagnostics.PaintCreateCount);
        Assert.Equal(2, diagnostics.PaintReuseHitCount);
        Assert.Equal(0, diagnostics.PathEffectCreateCount);
        Assert.Equal(0, diagnostics.DashBufferCreateCount);
        Assert.Equal(0, diagnostics.DashBufferReuseHitCount);
        Assert.Equal(8, diagnostics.DrawSubmitCount);
        Assert.Equal(8, canvas.DrawnPaints.Count);
        Assert.Equal(SKPaintStyle.Fill, canvas.DrawnStyles[0]);
        Assert.Equal(SKPaintStyle.Stroke, canvas.DrawnStyles[1]);
        Assert.Equal(SKPaintStyle.Fill, canvas.DrawnStyles[2]);
        Assert.Equal(SKPaintStyle.Stroke, canvas.DrawnStyles[3]);
        Assert.Equal(new SKColor(0x33, 0x66, 0x99, 0xcc), canvas.DrawnColors[0]);
        Assert.Equal(new SKColor(0x11, 0x22, 0x33, 0xcc), canvas.DrawnColors[1]);
        Assert.Equal(canvas.DrawnColors[0], canvas.DrawnColors[2]);
        Assert.Equal(canvas.DrawnColors[1], canvas.DrawnColors[3]);
    }

    [Fact]
    public void FillOutlineDashAndOpacityPreserveOrderAndShareOutlineEffect()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#336699","fill-opacity":0.5,"fill-outline-color":"#112233"}}]}
            """);
        var fill = new SkiaPaintDescriptor(
            SkiaGeometryDrawResourceTestFactory.Color(0x33, 0x66, 0x99),
            0.5);
        var outline = SkiaGeometryDrawResourceTestFactory.Descriptor(
            SkiaGeometryDrawResourceTestFactory.Color(0x11, 0x22, 0x33),
            0.5,
            1,
            0,
            0,
            [2, 1]);
        var firstFeature = CreateFeature(
            MvtGeometryKind.Polygon,
            fill,
            outline,
            PolygonPath(5, 5, 25, 25),
            PolygonPath(15, 15, 35, 35));
        var secondFeature = CreateFeature(
            MvtGeometryKind.Polygon,
            fill,
            outline,
            PolygonPath(10, 10, 30, 30),
            PolygonPath(20, 20, 40, 40));
        using var prepared = CreateTile(style, style.Layers[0], [firstFeature, secondFeature]);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var canvas = Draw(new SkiaTileRenderer(diagnostics), prepared);

        Assert.Equal(4, diagnostics.PaintRequestCount);
        Assert.Equal(2, diagnostics.PaintCreateCount);
        Assert.Equal(2, diagnostics.PaintReuseHitCount);
        Assert.Equal(1, diagnostics.PathEffectCreateCount);
        Assert.Equal(1, diagnostics.PathEffectDisposeCount);
        Assert.Equal(8, diagnostics.DrawSubmitCount);
        Assert.Equal(
            [
                SKPaintStyle.Fill, SKPaintStyle.Stroke, SKPaintStyle.Fill, SKPaintStyle.Stroke,
                SKPaintStyle.Fill, SKPaintStyle.Stroke, SKPaintStyle.Fill, SKPaintStyle.Stroke,
            ],
            canvas.DrawnStyles);
        Assert.Equal(new SKColor(0x33, 0x66, 0x99, 0x80), canvas.DrawnColors[0]);
        Assert.Equal(new SKColor(0x11, 0x22, 0x33, 0x80), canvas.DrawnColors[1]);
        Assert.All(
            canvas.DrawnColors.Chunk(2),
            pair =>
            {
                Assert.Equal(new SKColor(0x33, 0x66, 0x99, 0x80), pair[0]);
                Assert.Equal(new SKColor(0x11, 0x22, 0x33, 0x80), pair[1]);
            });

        var freshPixels = RenderPixels(new SkiaTileRenderer(), prepared);
        var observedPixels = RenderPixels(new SkiaTileRenderer(new SkiaGeometryDrawResourceDiagnostics()), prepared);
        Assert.Equal(freshPixels, observedPixels);

        // A fresh raster of every overlapping fill path must show the expected
        // alpha compositing, independent of the resource scope's reuse.
        var freshPaths = firstFeature.Paths.Concat(secondFeature.Paths).ToArray();
        var freshRaster = Rasterize(freshPaths, new SKColor(0x33, 0x66, 0x99, 0x80));
        var clonedPaths = freshPaths.Select(static path => new SKPath(path)).ToArray();
        try
        {
            Assert.Equal(freshRaster, Rasterize(clonedPaths, new SKColor(0x33, 0x66, 0x99, 0x80)));
        }
        finally
        {
            foreach (var path in clonedPaths)
            {
                path.Dispose();
            }
        }

        Assert.Contains(freshRaster, static pixel => pixel.Alpha > 0x80);
    }

    [Fact]
    public void StyleAndDashPresenceRemainIndependentKeyComponents()
    {
        var color = SkiaGeometryDrawResourceTestFactory.Color(0x20, 0x40, 0x60);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        using var scope = new SkiaGeometryDrawResourceScope(diagnostics);
        scope.BeginNativePhase();

        var fillDescriptor = new SkiaPaintDescriptor(color, 1, 0);
        var strokeDescriptor = new SkiaPaintDescriptor(color, 1, 0);
        var fill = scope.GetPaint(fillDescriptor, 1, SKPaintStyle.Fill, null);
        var stroke = scope.GetPaint(strokeDescriptor, 1, SKPaintStyle.Stroke, null);

        Assert.Equal(2, diagnostics.PaintCreateCount);
        Assert.Equal(0, diagnostics.PaintReuseHitCount);
        Assert.NotSame(fill.Paint, stroke.Paint);
        var expectedColor = new SKColor(0x20, 0x40, 0x60, 0xff);
        Assert.Equal(expectedColor, fill.Snapshot.Color);
        Assert.Equal(expectedColor, stroke.Snapshot.Color);
        Assert.Equal(SKPaintStyle.Fill, fill.Paint.Style);
        Assert.Equal(SKPaintStyle.Stroke, stroke.Paint.Style);
        Assert.Equal(0, stroke.Snapshot.StrokeWidth);

        var noDash = SkiaGeometryDrawResourceTestFactory.Descriptor(color, 1, 2, 0, 0, []);
        var withDash = SkiaGeometryDrawResourceTestFactory.Descriptor(color, 1, 2, 0, 0, [2, 1]);
        var dashIntervals = scope.PrepareDashIntervals(withDash, 1);
        var noDashLease = scope.GetPaint(noDash, 1, SKPaintStyle.Stroke, null);
        var withDashLease = scope.GetPaint(withDash, 1, SKPaintStyle.Stroke, dashIntervals);

        Assert.Equal(4, diagnostics.PaintCreateCount);
        Assert.Equal(1, diagnostics.PathEffectCreateCount);
        Assert.False(noDashLease.Snapshot.HasPathEffect);
        Assert.True(withDashLease.Snapshot.HasPathEffect);
        Assert.NotSame(noDashLease.Paint, withDashLease.Paint);

        using var stylePath = PolygonPath(4, 4, 60, 60);
        using var freshFill = CreateFreshPaint(fill.Snapshot, SKPaintStyle.Fill);
        using var freshStroke = CreateFreshPaint(stroke.Snapshot, SKPaintStyle.Stroke);
        var styleActual = RenderPaintPair(fill.Paint, stroke.Paint, stylePath);
        var styleExpected = RenderPaintPair(freshFill.Paint, freshStroke.Paint, stylePath);
        Assert.Equal(styleExpected, styleActual);
        Assert.Contains(styleExpected, static pixel => pixel.Alpha > 0);

        using var dashPath = Path(4, 32, 60, 32);
        var expectedDashSnapshot = new SkiaPaintSnapshot(
            withDashLease.Snapshot.Color,
            2,
            SKStrokeCap.Butt,
            SKStrokeJoin.Miter,
            withDashLease.Snapshot.StrokeMiter,
            [4, 2],
            0,
            true);
        using var freshNoDash = CreateFreshPaint(noDashLease.Snapshot, SKPaintStyle.Stroke);
        using var freshDash = CreateFreshPaint(expectedDashSnapshot, SKPaintStyle.Stroke);
        Assert.Equal(
            RenderPaint(freshNoDash.Paint, dashPath),
            RenderPaint(noDashLease.Paint, dashPath));
        var expectedDashPixels = RenderPaint(freshDash.Paint, dashPath);
        var actualDashPixels = RenderPaint(withDashLease.Paint, dashPath);
        Assert.Equal(expectedDashPixels, actualDashPixels);
        Assert.Contains(expectedDashPixels, static pixel => pixel.Alpha > 0);
    }

    [Fact]
    public void FreshPaintLeaseDisposesPaintThenEffect()
    {
        var snapshot = new SkiaPaintSnapshot(
            new SKColor(0x20, 0x40, 0x60, 0xff),
            2,
            SKStrokeCap.Butt,
            SKStrokeJoin.Miter,
            2,
            [4, 2],
            0,
            true);
        using var lease = CreateFreshPaint(snapshot, SKPaintStyle.Stroke);
        var effect = lease.Effect;
        Assert.NotNull(effect);

        lease.Dispose();

        Assert.True(IsDisposed(lease.Paint));
        Assert.True(IsDisposed(effect!));
    }

    [Fact]
    public void CompletePaintKeySeparatesColorWidthCapJoinDashAndScale()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
             {"id":"a","type":"line","source":"s","source-layer":"roads","paint":{"line-color":"#102030","line-width":2,"line-dasharray":[2,1]}},
             {"id":"b","type":"line","source":"s","source-layer":"roads","paint":{"line-color":"#112030","line-width":2,"line-dasharray":[2,1]}},
             {"id":"c","type":"line","source":"s","source-layer":"roads","paint":{"line-color":"#102030","line-width":3,"line-dasharray":[2,1]}},
             {"id":"d","type":"line","source":"s","source-layer":"roads","layout":{"line-cap":"round"},"paint":{"line-color":"#102030","line-width":2,"line-dasharray":[2,1]}},
             {"id":"e","type":"line","source":"s","source-layer":"roads","layout":{"line-join":"round"},"paint":{"line-color":"#102030","line-width":2,"line-dasharray":[2,1]}},
             {"id":"f","type":"line","source":"s","source-layer":"roads","paint":{"line-color":"#102030","line-width":2,"line-dasharray":[3,1]}},
             {"id":"g","type":"line","source":"s","source-layer":"roads","paint":{"line-color":"#102030","line-opacity":0.5,"line-width":2,"line-dasharray":[2,1]}},
             {"id":"h","type":"line","source":"s","source-layer":"roads","paint":{"line-color":"#102030","line-width":2,"line-dasharray":[2,1,1]}},
             {"id":"i","type":"line","source":"s","source-layer":"roads","paint":{"line-color":"#102030","line-width":2,"line-dasharray":[1,2]}}
            ]}
            """);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            DecodedLineTile(1),
            style,
            default);
        Assert.Equal(9, prepared.TypedDrawables.Count);
        var snapshots = new List<SkiaPaintSnapshot>();
        var previousSnapshotObserver = SkiaTileRenderer.PaintSnapshotForTesting;
        SkiaTileRenderer.PaintSnapshotForTesting = snapshots.Add;
        try
        {
            Draw(renderer, prepared);
        }
        finally
        {
            SkiaTileRenderer.PaintSnapshotForTesting = previousSnapshotObserver;
        }

        Assert.Equal(9, diagnostics.PaintRequestCount);
        Assert.Equal(9, diagnostics.PaintCreateCount);
        Assert.Equal(9, diagnostics.PathEffectCreateCount);
        Assert.Equal(5, diagnostics.DashBufferCreateCount);
        Assert.Equal(4, diagnostics.DashBufferReuseHitCount);
        Assert.Equal(9, snapshots.Count);
        Assert.Equal(
            [
                new SKColor(0x10, 0x20, 0x30, 0xff),
                new SKColor(0x11, 0x20, 0x30, 0xff),
                new SKColor(0x10, 0x20, 0x30, 0xff),
                new SKColor(0x10, 0x20, 0x30, 0xff),
                new SKColor(0x10, 0x20, 0x30, 0xff),
                new SKColor(0x10, 0x20, 0x30, 0xff),
                new SKColor(0x10, 0x20, 0x30, 0x80),
                new SKColor(0x10, 0x20, 0x30, 0xff),
                new SKColor(0x10, 0x20, 0x30, 0xff),
            ],
            snapshots.Select(static snapshot => snapshot.Color));
        Assert.Equal([2f, 2f, 3f, 2f, 2f, 2f, 2f, 2f, 2f],
            snapshots.Select(static snapshot => snapshot.StrokeWidth));
        Assert.Equal(SKStrokeCap.Round, snapshots[3].StrokeCap);
        Assert.Equal(SKStrokeJoin.Round, snapshots[4].StrokeJoin);
        Assert.Equal([4f, 2f], snapshots[0].DashIntervals);
        Assert.Equal([6f, 2f], snapshots[5].DashIntervals);
        Assert.Equal([4f, 2f, 2f, 4f, 2f, 2f], snapshots[7].DashIntervals);
        Assert.Equal([2f, 4f], snapshots[8].DashIntervals);
        Assert.All(snapshots, static snapshot => Assert.Equal(2f, snapshot.StrokeMiter));
        Assert.All(snapshots, static snapshot => Assert.Equal(0f, snapshot.DashPhase));

        // Two batches at different local scales must not share a paint even when
        // all descriptor values are identical.
        var descriptor = new SkiaPaintDescriptor(new StyleColor(), 1, 2);
        var scaledDiagnostics = new SkiaGeometryDrawResourceDiagnostics();
        using var scaledScope = new SkiaGeometryDrawResourceScope(scaledDiagnostics);
        scaledScope.BeginNativePhase();
        _ = scaledScope.GetPaint(descriptor, 1, SKPaintStyle.Fill, null);
        _ = scaledScope.GetPaint(descriptor, 2, SKPaintStyle.Fill, null);
        _ = scaledScope.GetPaint(descriptor, 1, SKPaintStyle.Stroke, null);
        _ = scaledScope.GetPaint(descriptor, 2, SKPaintStyle.Stroke, null);
        Assert.Equal(4, scaledDiagnostics.PaintCreateCount);
        Assert.Equal(0, scaledDiagnostics.PaintReuseHitCount);

        var widthDiagnostics = new SkiaGeometryDrawResourceDiagnostics();
        using var widthScope = new SkiaGeometryDrawResourceScope(widthDiagnostics);
        widthScope.BeginNativePhase();
        _ = widthScope.GetPaint(new SkiaPaintDescriptor(new StyleColor(), 1, 2), 1, SKPaintStyle.Stroke, null);
        _ = widthScope.GetPaint(new SkiaPaintDescriptor(new StyleColor(), 1, 3), 1, SKPaintStyle.Stroke, null);
        Assert.Equal(2, widthDiagnostics.PaintCreateCount);

        var sameFinalColorDiagnostics = new SkiaGeometryDrawResourceDiagnostics();
        using var sameFinalColorScope = new SkiaGeometryDrawResourceScope(sameFinalColorDiagnostics);
        sameFinalColorScope.BeginNativePhase();
        var transparentA = new SkiaPaintDescriptor(new StyleColor(), 0.1, 2);
        var transparentB = new SkiaPaintDescriptor(new StyleColor(), 0.9, 2);
        _ = sameFinalColorScope.GetPaint(transparentA, 1, SKPaintStyle.Stroke, null);
        _ = sameFinalColorScope.GetPaint(transparentB, 1, SKPaintStyle.Stroke, null);
        Assert.Equal(1, sameFinalColorDiagnostics.PaintCreateCount);
        Assert.Equal(1, sameFinalColorDiagnostics.PaintReuseHitCount);
    }

    [Fact]
    public void DeviceSpaceFallbackUsesOneResettableScratchForAllPaths()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":3e38}}]}
            """);
        var line = style.Layers[0].Line!;
        var descriptor = new SkiaPaintDescriptor(line.Color, line.Opacity, line.Width);
        var paths = new[]
        {
            Path(0, 0, 10, 10),
            Path(20, 0, 30, 10),
            Path(40, 0, 50, 10),
        };
        var originalBounds = paths.Select(path => path.Bounds).ToArray();
        using var prepared = CreateLineTile(
            style,
            [CreateFeature(MvtGeometryKind.LineString, descriptor, null, paths)],
            1024);
        var clones = new List<SKPath>();
        SkiaPathBuilder.TransientPathCreatedForTesting = clones.Add;
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        try
        {
            var canvas = Draw(new SkiaTileRenderer(diagnostics), prepared);
            Assert.Equal(3, canvas.DrawnPathBounds.Count);
            Assert.Equal(0, canvas.DrawnPathBounds[0].Left);
            Assert.Equal(10, canvas.DrawnPathBounds[1].Left);
            Assert.Equal(20, canvas.DrawnPathBounds[2].Left);
            Assert.All(canvas.DrawnPathBounds, bounds => Assert.Equal(5, bounds.Width));
        }
        finally
        {
            SkiaPathBuilder.TransientPathCreatedForTesting = null;
        }

        Assert.Equal(1, diagnostics.ScratchPathCreateCount);
        Assert.Equal(3, diagnostics.ScratchPathResetUseCount);
        Assert.Equal(1, diagnostics.ScratchPathDisposeCount);
        Assert.Single(clones);
        Assert.Equal(originalBounds, paths.Select(path => path.Bounds).ToArray());
    }

    [Fact]
    public void ScratchCopyPreservesBoundsFillTypeAndPixelsLikeFreshClones()
    {
        using var first = MultiContourPath(0, SKPathFillType.EvenOdd);
        using var second = MultiContourPath(24, SKPathFillType.Winding);
        var sources = new[] { first, second };
        var sourceBounds = sources.Select(static path => path.Bounds).ToArray();
        var sourceFillTypes = sources.Select(static path => path.FillType).ToArray();
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        using var scope = new SkiaGeometryDrawResourceScope(diagnostics);
        scope.BeginNativePhase();

        var actual = new List<SKPath>();
        var expected = new List<SKPath>();
        try
        {
            foreach (var (path, scale) in sources.Zip([1.25f, 0.75f]))
            {
                actual.Add(new SKPath(scope.GetDeviceSpacePath(path, scale)));
                expected.Add(CloneAndScale(path, scale));
            }

            Assert.Equal(sourceBounds, sources.Select(static path => path.Bounds).ToArray());
            Assert.Equal(sourceFillTypes, sources.Select(static path => path.FillType).ToArray());
            Assert.Equal(actual.Select(static path => path.Bounds), expected.Select(static path => path.Bounds));
            Assert.Equal(actual.Select(static path => path.FillType), expected.Select(static path => path.FillType));
            Assert.Equal(Rasterize(actual), Rasterize(expected));
            Assert.Equal(1, diagnostics.ScratchPathCreateCount);
            Assert.Equal(2, diagnostics.ScratchPathResetUseCount);
        }
        finally
        {
            foreach (var path in actual)
            {
                path.Dispose();
            }

            foreach (var path in expected)
            {
                path.Dispose();
            }
        }

        scope.Dispose();
        Assert.Equal(1, diagnostics.ScratchPathDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ResourceScopesDoNotShareAcrossConcurrentDrawCalls()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":3e38}}]}
            """);
        var line = style.Layers[0].Line!;
        using var prepared = CreateLineTile(
            style,
            [CreateFeature(
                MvtGeometryKind.LineString,
                new SkiaPaintDescriptor(line.Color, line.Opacity, line.Width),
                null,
                Path(0, 0, 10, 10))],
            1024);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        var barrier = new Barrier(2);
        var tasks = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            var canvas = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(
                canvas,
                new SizeD(100, 100),
                new PhysicalPoint(0, 0));
            using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100)));
            barrier.SignalAndWait();
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(2, diagnostics.ScratchPathCreateCount);
        Assert.Equal(2, diagnostics.PaintCreateCount);
        Assert.Equal(2, diagnostics.ScratchPathDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ConcurrentCallsKeepPixelsAndPaintSnapshotsSeparated()
    {
        var redStyle = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-color":"#ff0000","line-width":2}}]}
            """);
        var blueStyle = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-color":"#0000ff","line-width":2}}]}
            """);
        var renderer = new SkiaTileRenderer(new SkiaGeometryDrawResourceDiagnostics());
        using var redPrepared = renderer.PrepareTile(
            "s", new TileId(0, 0, 0), DecodedLineTile(1), redStyle, default);
        using var bluePrepared = renderer.PrepareTile(
            "s", new TileId(0, 0, 0), DecodedLineTile(1), blueStyle, default);
        var redExpected = RenderPixels(new SkiaTileRenderer(), redPrepared);
        var blueExpected = RenderPixels(new SkiaTileRenderer(), bluePrepared);
        var snapshots = new System.Collections.Concurrent.ConcurrentBag<(int Tag, SkiaPaintSnapshot Snapshot)>();
        var tag = new AsyncLocal<int>();
        var previousSnapshotObserver = SkiaTileRenderer.PaintSnapshotForTesting;
        SkiaTileRenderer.PaintSnapshotForTesting = snapshot => snapshots.Add((tag.Value, snapshot));
        var barrier = new Barrier(2);
        try
        {
            var tasks = new[]
            {
                DrawPixelsConcurrently(renderer, redPrepared, 1, barrier, tag),
                DrawPixelsConcurrently(renderer, bluePrepared, 2, barrier, tag),
            };
            var results = await Task.WhenAll(tasks);

            Assert.Equal(redExpected, results.Single(result => result.Tag == 1).Pixels);
            Assert.Equal(blueExpected, results.Single(result => result.Tag == 2).Pixels);
            Assert.Equal(2, snapshots.Count);
            Assert.Equal(new SKColor(0xff, 0, 0, 0xff), snapshots.Single(item => item.Tag == 1).Snapshot.Color);
            Assert.Equal(new SKColor(0, 0, 0xff, 0xff), snapshots.Single(item => item.Tag == 2).Snapshot.Color);
        }
        finally
        {
            SkiaTileRenderer.PaintSnapshotForTesting = previousSnapshotObserver;
        }
    }

    [Fact]
    public void DrawFailureWinsOverCleanupFailureAndLaterResourcesStillDispose()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
             {"id":"a","type":"line","source":"s","source-layer":"roads","paint":{"line-width":2,"line-dasharray":[2,1]}},
             {"id":"b","type":"line","source":"s","source-layer":"roads","paint":{"line-color":"#ff0000","line-width":2,"line-dasharray":[3,1]}}
            ]}
            """);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            DecodedLineTile(1),
            style,
            default);
        var paintsDisposed = 0;
        var effectsDisposed = 0;
        SkiaTileRenderer.PaintDisposedForTesting = _ =>
        {
            paintsDisposed++;
            throw new InvalidOperationException("paint cleanup failure");
        };
        SkiaTileRenderer.PathEffectDisposedForTesting = _ =>
        {
            effectsDisposed++;
            throw new InvalidOperationException("effect cleanup failure");
        };
        try
        {
            var drawCalls = 0;
            var canvas = new TestCanvasAdapter
            {
                BeforeDraw = () =>
                {
                    if (++drawCalls == 2)
                    {
                        throw new InvalidOperationException("injected draw failure");
                    }
                },
                RestoreFailure = _ => drawCalls == 2
                    ? new InvalidOperationException("injected restore failure")
                    : null,
            };
            using var surface = SkiaRenderSurface.ForTesting(
                canvas,
                new SizeD(100, 100),
                new PhysicalPoint(0, 0));
            using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100)));
            Exception? error = null;
            try
            {
                renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
            }
            catch (Exception exception)
            {
                error = exception;
            }

            Assert.NotNull(error);
            Assert.Equal("injected draw failure", error.Message);
        }
        finally
        {
            SkiaTileRenderer.PaintDisposedForTesting = null;
            SkiaTileRenderer.PathEffectDisposedForTesting = null;
        }

        Assert.Equal(2, paintsDisposed);
        Assert.Equal(2, effectsDisposed);
    }

    [Fact]
    public void RestoreFailureWinsOverCleanupFailure()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":2,"line-dasharray":[2,1]}}]}
            """);
        using var prepared = new SkiaTileRenderer().PrepareTile(
            "s", new TileId(0, 0, 0), DecodedLineTile(1), style, default);
        var paintDisposed = 0;
        var effectDisposed = 0;
        var previousPaint = SkiaTileRenderer.PaintDisposedForTesting;
        var previousEffect = SkiaTileRenderer.PathEffectDisposedForTesting;
        SkiaTileRenderer.PaintDisposedForTesting = _ =>
        {
            paintDisposed++;
            throw new InvalidOperationException("paint cleanup");
        };
        SkiaTileRenderer.PathEffectDisposedForTesting = _ =>
        {
            effectDisposed++;
            throw new InvalidOperationException("effect cleanup");
        };
        try
        {
            var canvas = new TestCanvasAdapter
            {
                RestoreFailure = _ => new InvalidOperationException("restore failure"),
            };
            using var surface = SkiaRenderSurface.ForTesting(
                canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
            using var frame = new SkiaTileRenderer().BeginFrame(
                surface, SkiaTestFixtures.Viewport(new SizeD(100, 100)));
            var error = Assert.Throws<InvalidOperationException>(() =>
                new SkiaTileRenderer().DrawTile(
                    frame,
                    prepared,
                    new TilePlacement(new TileId(0, 0, 0), 0)));
            Assert.Equal("restore failure", error.Message);
            Assert.True(frame.IsFaulted);
            Assert.True(surface.IsFaulted);
            Assert.Same(error, surface.FaultCause);
        }
        finally
        {
            SkiaTileRenderer.PaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.PathEffectDisposedForTesting = previousEffect;
        }

        Assert.Equal(1, paintDisposed);
        Assert.Equal(1, effectDisposed);
    }

    [Fact]
    public void CleanupOnlyKeepsFirstFailureAndCleansEveryResource()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
             {"id":"a","type":"line","source":"s","source-layer":"roads","paint":{"line-width":2,"line-dasharray":[2,1]}},
             {"id":"b","type":"line","source":"s","source-layer":"roads","paint":{"line-color":"#ff0000","line-width":2,"line-dasharray":[3,1]}}
            ]}
            """);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s", new TileId(0, 0, 0), DecodedLineTile(1), style, default);
        var paintDisposed = 0;
        var effectDisposed = 0;
        var events = new List<string>();
        var previousPaint = SkiaTileRenderer.PaintDisposedForTesting;
        var previousEffect = SkiaTileRenderer.PathEffectDisposedForTesting;
        SkiaTileRenderer.PaintDisposedForTesting = _ =>
        {
            events.Add("paint");
            paintDisposed++;
            throw new InvalidOperationException("first cleanup");
        };
        SkiaTileRenderer.PathEffectDisposedForTesting = _ =>
        {
            events.Add("effect");
            effectDisposed++;
            throw new InvalidOperationException("later cleanup");
        };
        try
        {
            var error = Assert.Throws<InvalidOperationException>(() => Draw(renderer, prepared));
            Assert.Equal("first cleanup", error.Message);
        }
        finally
        {
            SkiaTileRenderer.PaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.PathEffectDisposedForTesting = previousEffect;
        }

        Assert.Equal(2, paintDisposed);
        Assert.Equal(2, effectDisposed);
        Assert.Equal(["paint", "effect", "paint", "effect"], events);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ResourceCreationAndScratchFaultsCleanupAcquiredResources(int faultPointValue)
    {
        var faultPoint = (SkiaGeometryDrawResourceFaultPoint)faultPointValue;
        var usesScratch = faultPoint is SkiaGeometryDrawResourceFaultPoint.ScratchCopy
            or SkiaGeometryDrawResourceFaultPoint.ScratchTransform
            or SkiaGeometryDrawResourceFaultPoint.ScratchDispose;
        var style = StyleCompiler.Compile(usesScratch
            ? """
                {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
                 "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                             "paint":{"line-width":3e38}}]}
                """
            : """
                {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
                 "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                             "paint":{"line-width":2,"line-dasharray":[2,1]}}]}
                """);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        using var prepared = renderer.PrepareTile(
            "s", new TileId(0, 0, 0), DecodedLineTile(1, usesScratch ? 1024u : 512u), style, default);
        var paintDisposed = 0;
        var effectDisposed = 0;
        var previousFault = SkiaTileRenderer.GeometryResourceFaultForTesting;
        var previousPaint = SkiaTileRenderer.PaintDisposedForTesting;
        var previousEffect = SkiaTileRenderer.PathEffectDisposedForTesting;
        SkiaTileRenderer.GeometryResourceFaultForTesting = point =>
            point == faultPoint ? new InvalidOperationException("injected geometry fault") : null;
        SkiaTileRenderer.PaintDisposedForTesting = _ => paintDisposed++;
        SkiaTileRenderer.PathEffectDisposedForTesting = _ => effectDisposed++;
        try
        {
            var error = Assert.Throws<InvalidOperationException>(() => Draw(renderer, prepared));
            Assert.Equal("injected geometry fault", error.Message);
        }
        finally
        {
            SkiaTileRenderer.GeometryResourceFaultForTesting = previousFault;
            SkiaTileRenderer.PaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.PathEffectDisposedForTesting = previousEffect;
        }

        if (usesScratch)
        {
            Assert.Equal(1, paintDisposed);
            Assert.Equal(0, effectDisposed);
            Assert.Equal(1, diagnostics.ScratchPathCreateCount);
            Assert.Equal(1, diagnostics.ScratchPathDisposeCount);
        }
        else if (faultPoint == SkiaGeometryDrawResourceFaultPoint.PaintCreate)
        {
            Assert.Equal(1, paintDisposed);
            Assert.Equal(0, effectDisposed);
        }
        else
        {
            Assert.Equal(1, paintDisposed);
            Assert.Equal(1, effectDisposed);
        }
    }

    [Fact]
    public void CleanupCrossingKeepsFirstFailureAndCleansScratchAndAllPaints()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
             {"id":"roads","type":"line","source":"s","source-layer":"roads",
              "paint":{"line-width":1}},
             {"id":"land","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#336699","fill-opacity":0.5,"fill-outline-color":"#112233"}}
            ]}
            """);
        var linePath = Path(0, 0, 10, 10);
        var fillPathA = PolygonPath(5, 5, 25, 25);
        var fillPathB = PolygonPath(15, 15, 35, 35);
        var fillPathC = PolygonPath(10, 10, 30, 30);
        var fillPathD = PolygonPath(20, 20, 40, 40);
        var lineDescriptor = SkiaGeometryDrawResourceTestFactory.Descriptor(
            SkiaGeometryDrawResourceTestFactory.Color(0x88, 0x44, 0x22),
            1,
            3e38,
            0,
            0,
            [1e-38, 2e-38]);
        var fillDescriptor = new SkiaPaintDescriptor(
            SkiaGeometryDrawResourceTestFactory.Color(0x33, 0x66, 0x99),
            0.5);
        var outlineDescriptor = SkiaGeometryDrawResourceTestFactory.Descriptor(
            SkiaGeometryDrawResourceTestFactory.Color(0x11, 0x22, 0x33),
            0.5,
            1,
            0,
            0,
            [2, 1]);
        var lineFeature = CreateFeature(MvtGeometryKind.LineString, lineDescriptor, null, linePath);
        var fillFeatureA = CreateFeature(
            MvtGeometryKind.Polygon,
            fillDescriptor,
            outlineDescriptor,
            fillPathA,
            fillPathB);
        var fillFeatureB = CreateFeature(
            MvtGeometryKind.Polygon,
            fillDescriptor,
            outlineDescriptor,
            fillPathC,
            fillPathD);
        using var prepared = CreateTileWithDrawables(
            style,
            [
                new SkiaPreparedDrawable(
                    style.Layers[0],
                    [new SkiaExtentBatch(1024, [lineFeature])]),
                new SkiaPreparedDrawable(
                    style.Layers[1],
                    [new SkiaExtentBatch(512, [fillFeatureA, fillFeatureB])]),
            ]);
        var sourcePaths = new[] { linePath, fillPathA, fillPathB, fillPathC, fillPathD };
        var sourceBounds = sourcePaths.Select(static path => path.Bounds).ToArray();
        var sourceFillTypes = sourcePaths.Select(static path => path.FillType).ToArray();
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        var events = new List<string>();
        var previousPaint = SkiaTileRenderer.PaintDisposedForTesting;
        var previousEffect = SkiaTileRenderer.PathEffectDisposedForTesting;
        SkiaTileRenderer.PaintDisposedForTesting = _ =>
        {
            events.Add("paint");
            throw new InvalidOperationException("first paint cleanup");
        };
        SkiaTileRenderer.PathEffectDisposedForTesting = _ =>
        {
            events.Add("effect");
            throw new InvalidOperationException("later effect cleanup");
        };
        try
        {
            var error = Assert.Throws<InvalidOperationException>(() => Draw(renderer, prepared));
            Assert.Equal("first paint cleanup", error.Message);
        }
        finally
        {
            SkiaTileRenderer.PaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.PathEffectDisposedForTesting = previousEffect;
        }

        Assert.Equal(3, diagnostics.PaintCreateCount);
        Assert.Equal(2, diagnostics.PathEffectCreateCount);
        Assert.Equal(3, events.Count(static item => item == "paint"));
        Assert.Equal(2, events.Count(static item => item == "effect"));
        Assert.Equal(1, diagnostics.ScratchPathCreateCount);
        Assert.Equal(1, diagnostics.ScratchPathDisposeCount);
        Assert.All(sourcePaths, static path => Assert.False(IsDisposed(path)));
        Assert.Equal(sourceBounds, sourcePaths.Select(static path => path.Bounds).ToArray());
        Assert.Equal(sourceFillTypes, sourcePaths.Select(static path => path.FillType).ToArray());

        // Cleanup faults must not poison the prepared native paths. A second call
        // owns a fresh scope and must be able to redraw the same tile.
        _ = Draw(renderer, prepared);
        Assert.All(sourcePaths, static path => Assert.False(IsDisposed(path)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void BodyCreateAndScratchFaultsLeavePreparedPathsReusable(int faultPointValue)
    {
        var faultPoint = (SkiaGeometryDrawResourceFaultPoint)faultPointValue;
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":1}}]}
            """);
        var path = MultiContourPath(0, SKPathFillType.EvenOdd);
        var sourceBounds = path.Bounds;
        var sourceFillType = path.FillType;
        var descriptor = SkiaGeometryDrawResourceTestFactory.Descriptor(
            SkiaGeometryDrawResourceTestFactory.Color(0x22, 0x44, 0x66),
            1,
            3e38,
            0,
            0,
            []);
        var feature = CreateFeature(MvtGeometryKind.LineString, descriptor, null, path);
        using var prepared = CreateLineTile(style, [feature], 1024);
        var previousFault = SkiaTileRenderer.GeometryResourceFaultForTesting;
        SkiaTileRenderer.GeometryResourceFaultForTesting = point =>
            point == faultPoint ? new InvalidOperationException("injected reusable fault") : null;
        try
        {
            Assert.Throws<InvalidOperationException>(() => Draw(new SkiaTileRenderer(), prepared));
        }
        finally
        {
            SkiaTileRenderer.GeometryResourceFaultForTesting = previousFault;
        }

        Assert.False(IsDisposed(path));
        Assert.Equal(sourceBounds, path.Bounds);
        Assert.Equal(sourceFillType, path.FillType);
        _ = Draw(new SkiaTileRenderer(), prepared);
        Assert.False(IsDisposed(path));
        Assert.Equal(sourceBounds, path.Bounds);
        Assert.Equal(sourceFillType, path.FillType);
    }

    [Fact]
    public void SequentialCallsUseFreshCallLocalResources()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":1}}]}
            """);
        var descriptor = SkiaGeometryDrawResourceTestFactory.Descriptor(
            SkiaGeometryDrawResourceTestFactory.Color(0x44, 0x66, 0x88),
            1,
            3e38,
            0,
            0,
            [1e-38, 2e-38]);
        using var prepared = CreateLineTile(
            style,
            [CreateFeature(MvtGeometryKind.LineString, descriptor, null, Path(0, 0, 10, 10))],
            1024);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        var paintDisposed = 0;
        var effectDisposed = 0;
        var previousPaint = SkiaTileRenderer.PaintDisposedForTesting;
        var previousEffect = SkiaTileRenderer.PathEffectDisposedForTesting;
        SkiaTileRenderer.PaintDisposedForTesting = _ => paintDisposed++;
        SkiaTileRenderer.PathEffectDisposedForTesting = _ => effectDisposed++;
        try
        {
            _ = Draw(renderer, prepared);
            Assert.Equal(1, diagnostics.PaintCreateCount);
            Assert.Equal(1, diagnostics.PathEffectCreateCount);
            Assert.Equal(1, diagnostics.ScratchPathCreateCount);
            Assert.Equal(1, paintDisposed);
            Assert.Equal(1, effectDisposed);
            Assert.Equal(1, diagnostics.ScratchPathDisposeCount);

            _ = Draw(renderer, prepared);
            Assert.Equal(2, diagnostics.PaintCreateCount);
            Assert.Equal(2, diagnostics.PathEffectCreateCount);
            Assert.Equal(2, diagnostics.ScratchPathCreateCount);
            Assert.Equal(2, paintDisposed);
            Assert.Equal(2, effectDisposed);
            Assert.Equal(2, diagnostics.ScratchPathDisposeCount);
        }
        finally
        {
            SkiaTileRenderer.PaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.PathEffectDisposedForTesting = previousEffect;
        }
    }

    private static TestCanvasAdapter Draw(SkiaTileRenderer renderer, SkiaPreparedTile prepared)
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100)));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        return canvas;
    }

    private static async Task<(int Tag, SKColor[] Pixels)> DrawPixelsConcurrently(
        SkiaTileRenderer renderer,
        SkiaPreparedTile prepared,
        int tagValue,
        Barrier barrier,
        AsyncLocal<int> tag)
    {
        return await Task.Run(() =>
        {
            tag.Value = tagValue;
            using var surface = SkiaRenderSurface.CreateOwned(new SizeD(100, 100), 1);
            using var frame = renderer.BeginFrame(
                surface,
                SkiaTestFixtures.Viewport(new SizeD(100, 100)));
            barrier.SignalAndWait();
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
            return (tagValue, ReadSurfacePixels(surface));
        });
    }

    private static SKColor[] RenderPixels(SkiaTileRenderer renderer, SkiaPreparedTile prepared)
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(100, 100), 1);
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(100, 100)));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        return ReadSurfacePixels(surface);
    }

    private static SKColor[] ReadSurfacePixels(SkiaRenderSurface surface)
    {
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var result = new SKColor[pixels!.Width * pixels.Height];
        for (var y = 0; y < pixels.Height; y++)
        {
            for (var x = 0; x < pixels.Width; x++)
            {
                result[y * pixels.Width + x] = pixels.GetPixelColor(x, y);
            }
        }

        return result;
    }

    private static SKColor[] Rasterize(IReadOnlyList<SKPath> paths) =>
        Rasterize(paths, new SKColor(0x44, 0x88, 0xcc, 0xff));

    private static SKColor[] Rasterize(IReadOnlyList<SKPath> paths, SKColor color)
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = color,
        };
        foreach (var path in paths)
        {
            surface.Canvas.DrawPath(path, paint);
        }

        using var image = surface.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var result = new SKColor[pixels!.Width * pixels.Height];
        for (var y = 0; y < pixels.Height; y++)
        {
            for (var x = 0; x < pixels.Width; x++)
            {
                result[y * pixels.Width + x] = pixels.GetPixelColor(x, y);
            }
        }

        return result;
    }

    private sealed class FreshPaintLease : IDisposable
    {
        private int _disposed;

        internal FreshPaintLease(SKPaint paint, SKPathEffect? effect)
        {
            Paint = paint;
            Effect = effect;
        }

        internal SKPaint Paint { get; }
        internal SKPathEffect? Effect { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                Paint.Dispose();
            }
            finally
            {
                Effect?.Dispose();
            }
        }
    }

    private static FreshPaintLease CreateFreshPaint(SkiaPaintSnapshot snapshot, SKPaintStyle style)
    {
        var paint = new SKPaint
        {
            IsAntialias = true,
            Style = style,
            Color = snapshot.Color,
            StrokeWidth = snapshot.StrokeWidth,
            StrokeCap = snapshot.StrokeCap,
            StrokeJoin = snapshot.StrokeJoin,
            StrokeMiter = snapshot.StrokeMiter,
        };
        SKPathEffect? effect = null;
        if (snapshot.HasPathEffect)
        {
            effect = SKPathEffect.CreateDash(
                snapshot.DashIntervals.ToArray(),
                snapshot.DashPhase);
            try
            {
                paint.PathEffect = effect;
            }
            catch
            {
                paint.Dispose();
                effect.Dispose();
                throw;
            }
        }

        return new FreshPaintLease(paint, effect);
    }

    private static SKColor[] RenderPaintPair(SKPaint first, SKPaint second, SKPath path)
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawPath(path, first);
        surface.Canvas.DrawPath(path, second);
        return ReadSurfacePixels(surface);
    }

    private static SKColor[] RenderPaint(SKPaint paint, SKPath path)
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawPath(path, paint);
        return ReadSurfacePixels(surface);
    }

    private static SKColor[] ReadSurfacePixels(SKSurface surface)
    {
        using var image = surface.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var result = new SKColor[pixels!.Width * pixels.Height];
        for (var y = 0; y < pixels.Height; y++)
        {
            for (var x = 0; x < pixels.Width; x++)
            {
                result[y * pixels.Width + x] = pixels.GetPixelColor(x, y);
            }
        }

        return result;
    }

    private static SKPath CloneAndScale(SKPath source, float scale)
    {
        var clone = new SKPath(source);
        clone.Transform(new SKMatrix
        {
            ScaleX = scale,
            ScaleY = scale,
            Persp2 = 1,
        });
        return clone;
    }

    private static SkiaPreparedTile CreateLineTile(
        CompiledStyle style,
        IReadOnlyList<SkiaPreparedFeature> features,
        uint extent = 512,
        uint? secondExtent = null)
    {
        var batches = secondExtent is { } extent2
            ? new[]
            {
                new SkiaExtentBatch(extent, features),
                new SkiaExtentBatch(extent2, features),
            }
            : new[] { new SkiaExtentBatch(extent, features) };
        return CreateTile(style, style.Layers[0], features, batches);
    }

    private static SkiaPreparedTile CreateTile(
        CompiledStyle style,
        CompiledLayer layer,
        IReadOnlyList<SkiaPreparedFeature> features,
        IReadOnlyList<SkiaExtentBatch>? batches = null)
    {
        var drawable = new SkiaPreparedDrawable(
            layer,
            batches ?? [new SkiaExtentBatch(512, features)]);
        return new SkiaPreparedTile(
            new PreparedTileKey("s", new TileId(0, 0, 0), default, style.Revision, RenderBackendKind.Skia),
            [drawable]);
    }

    private static SkiaPreparedTile CreateTileWithDrawables(
        CompiledStyle style,
        IReadOnlyList<SkiaPreparedDrawable> drawables) =>
        new(
            new PreparedTileKey("s", new TileId(0, 0, 0), default, style.Revision, RenderBackendKind.Skia),
            drawables);

    private static DecodedVectorTile DecodedLineTile(int featureCount, uint extent = 512)
    {
        var features = Enumerable.Range(0, featureCount)
            .Select(index => new DecodedFeature(
                null,
                new MvtLineGeometry([[
                    new TileLocalPoint(index * 10, 0),
                    new TileLocalPoint(index * 10 + 8, 8),
                ]]),
                new Dictionary<string, MvtValue>()))
            .ToArray();
        return new DecodedVectorTile([
            new DecodedLayer("roads", 2, extent, features),
        ]);
    }

    private static DecodedVectorTile DecodedPolygonTile(int featureCount, uint extent = 512)
    {
        var features = Enumerable.Range(0, featureCount)
            .Select(index => new DecodedFeature(
                null,
                new MvtPolygonGeometry([
                    new MvtPolygon([
                        new TileLocalPoint(index * 40, 0),
                        new TileLocalPoint(index * 40 + 20, 0),
                        new TileLocalPoint(index * 40 + 20, 20),
                        new TileLocalPoint(index * 40, 20),
                    ],
                    MvtPolygon.NoHoles),
                    new MvtPolygon([
                        new TileLocalPoint(index * 40 + 22, 0),
                        new TileLocalPoint(index * 40 + 42, 0),
                        new TileLocalPoint(index * 40 + 42, 20),
                        new TileLocalPoint(index * 40 + 22, 20),
                    ],
                    MvtPolygon.NoHoles),
                ]),
                new Dictionary<string, MvtValue>()))
            .ToArray();
        return new DecodedVectorTile([
            new DecodedLayer("land", 3, extent, features),
        ]);
    }

    private static SkiaPreparedFeature CreateFeature(
        MvtGeometryKind kind,
        SkiaPaintDescriptor paint,
        SkiaPaintDescriptor? outline,
        params SKPath[] paths) =>
        new(kind, paths, paint, outline);

    private static SKPath Path(float x1, float y1, float x2, float y2)
    {
        var path = new SKPath();
        path.MoveTo(x1, y1);
        path.LineTo(x2, y2);
        return path;
    }

    private static SKPath MultiContourPath(float offset, SKPathFillType fillType)
    {
        var path = new SKPath { FillType = fillType };
        path.MoveTo(offset, 0);
        path.LineTo(offset + 16, 0);
        path.LineTo(offset + 16, 16);
        path.LineTo(offset, 16);
        path.Close();
        path.MoveTo(offset + 8, 8);
        path.LineTo(offset + 24, 8);
        path.LineTo(offset + 24, 24);
        path.LineTo(offset + 8, 24);
        path.Close();
        return path;
    }

    private static SKPath PolygonPath(float left, float top, float right, float bottom)
    {
        var path = new SKPath { FillType = SKPathFillType.EvenOdd };
        path.MoveTo(left, top);
        path.LineTo(right, top);
        path.LineTo(right, bottom);
        path.LineTo(left, bottom);
        path.Close();
        return path;
    }

    private static bool IsDisposed(SKNativeObject value)
    {
        var property = typeof(SKNativeObject).GetProperty(
            "IsDisposed",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(property);
        return (bool)property.GetValue(value)!;
    }
}
