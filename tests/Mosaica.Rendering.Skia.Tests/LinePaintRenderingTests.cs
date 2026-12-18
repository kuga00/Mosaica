using System.Reflection;
using Mosaica.Core;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

[Collection("SharedHookSerial")]
public sealed class LinePaintRenderingTests
{
    [Fact]
    public void ConstantLinePaintConfiguresCapJoinMiterAndDash()
    {
        var style = CompileLineStyle(
            "{\"line-cap\":\"round\",\"line-join\":\"bevel\"}",
            "{\"line-width\":3,\"line-dasharray\":[2,1]}");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 512),
            style,
            default);

        var snapshots = new List<SkiaPaintSnapshot>();
        var disposed = new List<string>();
        SkiaTileRenderer.PaintSnapshotForTesting = snapshots.Add;
        SkiaTileRenderer.PaintDisposedForTesting = paint =>
        {
            disposed.Add("paint");
            Assert.True(IsDisposed(paint));
        };
        SkiaTileRenderer.PathEffectDisposedForTesting = effect =>
        {
            disposed.Add("effect");
            Assert.True(IsDisposed(effect));
        };
        try
        {
            Draw(renderer, prepared, zoom: 0);
        }
        finally
        {
            SkiaTileRenderer.PaintSnapshotForTesting = null;
            SkiaTileRenderer.PaintDisposedForTesting = null;
            SkiaTileRenderer.PathEffectDisposedForTesting = null;
        }

        var snapshot = Assert.Single(snapshots);
        Assert.Equal(SKStrokeCap.Round, snapshot.StrokeCap);
        Assert.Equal(SKStrokeJoin.Bevel, snapshot.StrokeJoin);
        Assert.Equal(2, snapshot.StrokeMiter);
        Assert.Equal([6f, 3f], snapshot.DashIntervals);
        Assert.True(snapshot.HasPathEffect);
        Assert.Equal(["paint", "effect"], disposed);
    }

    [Fact]
    public void UnsupportedPaintCapJoinKeepDrawingWithDefaultStrokeValues()
    {
        var style = CompileLineStyle(
            "{}",
            "{\"line-width\":3,\"line-cap\":\"round\",\"line-join\":\"bevel\"}");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 512),
            style,
            default);

        var snapshot = Capture(renderer, prepared, zoom: 0).Snapshot;

        Assert.Equal(SKStrokeCap.Butt, snapshot.StrokeCap);
        Assert.Equal(SKStrokeJoin.Miter, snapshot.StrokeJoin);
        Assert.False(snapshot.HasPathEffect);
    }

    [Fact]
    public void DashlessLinePaintHasNoNativePathEffect()
    {
        var style = CompileLineStyle("{}", "{\"line-width\":3}");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 512),
            style,
            default);

        var snapshot = Capture(renderer, prepared, zoom: 0).Snapshot;

        Assert.Empty(snapshot.DashIntervals);
        Assert.False(snapshot.HasPathEffect);
    }

    [Fact]
    public void CameraWidthRecomputesIntervalsButPreservesLineAttributes()
    {
        var style = CompileLineStyle(
            "{\"line-cap\":\"square\",\"line-join\":\"round\"}",
            "{\"line-width\":3,\"line-dasharray\":[2,1]}");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 512),
            style,
            default);

        var atZoom0 = Capture(renderer, prepared, zoom: 0);
        var atZoom1 = Capture(renderer, prepared, zoom: 1);

        Assert.Equal(SKStrokeCap.Butt, atZoom0.Snapshot.StrokeCap);
        Assert.Equal(SKStrokeJoin.Round, atZoom0.Snapshot.StrokeJoin);
        Assert.Equal(atZoom0.Snapshot.StrokeCap, atZoom1.Snapshot.StrokeCap);
        Assert.Equal(atZoom0.Snapshot.StrokeJoin, atZoom1.Snapshot.StrokeJoin);
        Assert.Equal([6f, 3f], atZoom0.Snapshot.DashIntervals);
        Assert.Equal([3f, 1.5f], atZoom1.Snapshot.DashIntervals);
        Assert.NotEqual(atZoom0.Snapshot.DashIntervals[0], atZoom1.Snapshot.DashIntervals[0]);
        Assert.Equal(
            atZoom0.Snapshot.DashIntervals[0] * atZoom0.Matrix.ScaleX,
            atZoom1.Snapshot.DashIntervals[0] * atZoom1.Matrix.ScaleX,
            precision: 5);
        Assert.True(atZoom0.Snapshot.HasPathEffect);
        Assert.True(atZoom1.Snapshot.HasPathEffect);
    }

    [Fact]
    public void CameraWidthKeepsCapJoinAndDashOnTheEvaluatedLinePaint()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},"
            + "\"layers\":[{\"id\":\"roads\",\"type\":\"line\",\"source\":\"s\","
            + "\"source-layer\":\"roads\",\"layout\":{\"line-cap\":\"square\",\"line-join\":\"round\"},"
            + "\"paint\":{\"line-width\":{\"stops\":[[0,3],[1,6]]},\"line-dasharray\":[2,1]}}]}");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 512),
            style,
            default);

        var atZoom0 = Capture(renderer, prepared, zoom: 0);
        var atZoom1 = Capture(renderer, prepared, zoom: 1);

        Assert.Equal(SKStrokeCap.Butt, atZoom0.Snapshot.StrokeCap);
        Assert.Equal(SKStrokeJoin.Round, atZoom0.Snapshot.StrokeJoin);
        Assert.Equal(atZoom0.Snapshot.StrokeCap, atZoom1.Snapshot.StrokeCap);
        Assert.Equal(atZoom0.Snapshot.StrokeJoin, atZoom1.Snapshot.StrokeJoin);
        Assert.Equal(6f, atZoom0.Snapshot.DashIntervals[0]);
        Assert.Equal(6f, atZoom1.Snapshot.DashIntervals[0]);
        Assert.Equal(12f, atZoom1.Snapshot.DashIntervals[0] * atZoom1.Matrix.ScaleX);
    }

    [Fact]
    public void SquareDashKeepsBothGapsOpenAndRepeatsAtTheOriginalPeriod()
    {
        var style = CompileLineStyle(
            """{"line-cap":"square"}""",
            """{"line-width":2,"line-color":"#ff0000","line-dasharray":[4,1,1,5]}""");
        Assert.Empty(style.Diagnostics);

        const int start = 32;
        const int row = 256;
        const int period = 22;
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s", new TileId(0, 0, 0), SkiaTestFixtures.LineTile(start, row, 400, row), style, default);
        var size = new SizeD(512, 512);
        using var surface = SkiaRenderSurface.CreateOwned(size, 1);
        surface.OwnedSurface!.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(size)))
        {
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        }
        using var image = surface.OwnedSurface!.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);

        // At this phase each interior period is 8 on, 2 off, 2 on, 10 off.
        for (var cycle = 2; cycle <= 4; cycle++)
        {
            for (var offset = 0; offset < period; offset++)
            {
                var pixel = bitmap.GetPixel(start + cycle * period + offset, row);
                if (offset < 8 || offset is >= 10 and < 12)
                    Assert.Equal(SKColors.Red, pixel);
                else
                    Assert.Equal(0, pixel.Alpha);
            }
        }
    }

    [Theory]
    [InlineData("square", true, SKStrokeCap.Butt)]
    [InlineData("square", false, SKStrokeCap.Square)]
    [InlineData("round", true, SKStrokeCap.Round)]
    [InlineData("butt", true, SKStrokeCap.Butt)]
    public void CreatePaintChangesOnlyTheCapOfSquareDashes(string styleCap, bool dashed, SKStrokeCap expected)
    {
        var style = CompileLineStyle(
            $$"""{"line-cap":"{{styleCap}}","line-join":"bevel"}""",
            dashed ? """{"line-width":2,"line-dasharray":[4,1,1,5]}""" : """{"line-width":2}""");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s", new TileId(0, 0, 0), SkiaTestFixtures.LineTile(), style, default);
        var batch = Assert.Single(Assert.Single(prepared.TypedDrawables).Batches);
        var descriptor = Assert.IsType<SkiaPaintDescriptor>(Assert.Single(batch.Features).Paint);
        float[]? intervals = dashed ? [8, 2, 2, 10] : null;
        using var lease = SkiaTileRenderer.CreatePaint(descriptor, 1, SKPaintStyle.Stroke, intervals);

        Assert.Equal(expected, lease.Paint.StrokeCap);
        Assert.Equal(SKStrokeJoin.Bevel, lease.Paint.StrokeJoin);
        Assert.Equal(dashed, lease.Snapshot.HasPathEffect);
        Assert.Equal(intervals ?? [], lease.Snapshot.DashIntervals);
        Assert.Equal(0, lease.Snapshot.DashPhase);
        Assert.Equal(styleCap, descriptor.Cap.ToString().ToLowerInvariant());
    }

    [Fact]
    public void DashPreflightFallsBackToDeviceSpaceWhenOnlyLocalUnderflows()
    {
        var style = CompileLineStyle("{}", "{\"line-width\":1e-44,\"line-dasharray\":[2,1]}");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 512),
            style,
            default);

        var snapshot = Capture(renderer, prepared, zoom: 10);

        Assert.True(snapshot.Snapshot.HasPathEffect);
        Assert.Equal([(float)2e-44, (float)1e-44], snapshot.Snapshot.DashIntervals);
        Assert.Equal(1, snapshot.Matrix.ScaleX, precision: 5);
    }

    [Fact]
    public void DashPreflightFallsBackWhenOnlyDashIntervalsUnderflowLocally()
    {
        var style = CompileLineStyle("{}", "{\"line-width\":3,\"line-dasharray\":[1e-44,1]}");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 512),
            style,
            default);

        var snapshot = Capture(renderer, prepared, zoom: 10);

        Assert.Equal(1, snapshot.Matrix.ScaleX, precision: 5);
        Assert.Equal([(float)3e-44, 3f], snapshot.Snapshot.DashIntervals);
    }

    [Fact]
    public void DashPreflightRejectsIntervalsThatUnderflowInBothSpacesBeforeCanvasMutation()
    {
        var style = CompileLineStyle("{}", "{\"line-width\":1e-50,\"line-dasharray\":[1,1]}");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 512),
            style,
            default);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100), 10));
        var operationsBeforeDraw = canvas.Operations.Count;

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0)));
        Assert.Equal(operationsBeforeDraw, canvas.Operations.Count);
    }

    private static CompiledStyle CompileLineStyle(string layout, string paint) =>
        StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},"
            + "\"layers\":[{\"id\":\"roads\",\"type\":\"line\",\"source\":\"s\","
            + "\"source-layer\":\"roads\",\"layout\":" + layout + ",\"paint\":" + paint + "}]}");

    private static bool IsDisposed(object value)
    {
        var property = value.GetType().GetProperty(
            "IsDisposed",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return property is not null && (bool)property.GetValue(value)!;
    }

    private static void Draw(SkiaTileRenderer renderer, SkiaPreparedTile prepared, double zoom)
    {
        using var surface = SkiaRenderSurface.ForTesting(
            new TestCanvasAdapter(),
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(100, 100), zoom));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
    }

    private static (SkiaPaintSnapshot Snapshot, SKMatrix Matrix) Capture(
        SkiaTileRenderer renderer,
        SkiaPreparedTile prepared,
        double zoom)
    {
        var snapshots = new List<SkiaPaintSnapshot>();
        var canvas = new TestCanvasAdapter();
        SkiaTileRenderer.PaintSnapshotForTesting = snapshots.Add;
        try
        {
            using var surface = SkiaRenderSurface.ForTesting(
                canvas,
                new SizeD(100, 100),
                new PhysicalPoint(0, 0));
            using var frame = renderer.BeginFrame(
                surface,
                SkiaTestFixtures.Viewport(new SizeD(100, 100), zoom));
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        }
        finally
        {
            SkiaTileRenderer.PaintSnapshotForTesting = null;
        }

        return (Assert.Single(snapshots), Assert.Single(canvas.ConcatenatedMatrices));
    }
}
