using System.Reflection;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

[Collection("SharedHookSerial")]
public sealed class GeometryTimingTests
{
    [Theory]
    [InlineData("normal", 2, 2, 2)]
    [InlineData("prepare", 2, 1, 2)]
    [InlineData("draw", 2, 2, 2)]
    [InlineData("restore", 2, 2, 2)]
    [InlineData("cleanup", 2, 2, 2)]
    [InlineData("draw-cleanup", 2, 2, 2)]
    public void R0_D1_AccumulatesSuccessfulThenFaultSliceAndKeepsPrimary(
        string fault, int prepares, int draws, int cleanups)
    {
        long clock = 0;
        var failures = new List<Exception>();
        var capture = new GeometryTimingCapture(failures.Add, () => ++clock);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        var tile = new TileId(0, 0, 0);
        using var prepared = SkiaTestFixtures.PreparedLineTile(tile);
        renderer.DrawTileLayerSlice(frame, prepared, new TilePlacement(tile, 0), 0, capture);
        var primary = new InvalidOperationException(fault);
        Exception cleanupFailure = fault == "draw-cleanup" ? new IOException("secondary cleanup") : primary;
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => { if (fault == "prepare") throw primary; };
        canvas.BeforeDraw = () => { if (fault is "draw" or "draw-cleanup") throw primary; };
        canvas.RestoreFailure = count => fault == "restore" && count == 2 ? primary : null;
        SkiaTileRenderer.PaintDisposedForTesting = _ => { if (fault is "cleanup" or "draw-cleanup") throw cleanupFailure; };
        try
        {
            if (fault == "normal") renderer.DrawTileLayerSlice(frame, prepared, new TilePlacement(tile, 0), 0, capture);
            else Assert.Same(primary, Assert.Throws<InvalidOperationException>(() =>
                renderer.DrawTileLayerSlice(frame, prepared, new TilePlacement(tile, 0), 0, capture)));
        }
        finally
        {
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
            SkiaTileRenderer.PaintDisposedForTesting = null;
            canvas.RestoreFailure = null;
        }
        Assert.Equal(new GeometryTimingSnapshot(true, prepares, draws, cleanups, prepares, draws, cleanups), capture.Snapshot(100, 2));
        Assert.Empty(failures);
        Assert.False(prepared.IsDisposed);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("noop")]
    [InlineData("precheck")]
    public void R0_D1_EmptyReachedVersusUnreached(string shape)
    {
        var calls = 0;
        var capture = new GeometryTimingCapture(_ => Assert.Fail("Unexpected timing fault"), () => { calls++; return 100; });
        using var surface = SkiaRenderSurface.ForTesting(new TestCanvasAdapter(), new SizeD(100, 100), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(shape == "noop" ? new SizeD(0, 0) : new SizeD(20, 20)));
        var tile = new TileId(0, 0, 0);
        using var prepared = SkiaTestFixtures.PreparedLineTile(tile);
        if (shape == "precheck") Assert.Throws<ArgumentException>(() => renderer.DrawTileLayerSlice(
            frame, prepared, new TilePlacement(new TileId(1, 0, 0), 0), 0, capture));
        else renderer.DrawTileLayerSlice(frame, prepared, new TilePlacement(tile, 0), 999, capture);
        Assert.Equal(shape == "empty" ? new(true, 0, 0, 0, 1, 1, 1) : new GeometryTimingSnapshot(true, null, null, null, 0, 0, 0),
            capture.Snapshot(shape == "empty" ? 0 : null, 1));
        Assert.Equal(shape == "empty" ? 6 : 0, calls);
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("negative")]
    [InlineData("reverse")]
    [InlineData("tick-overflow")]
    [InlineData("sum-overflow")]
    [InlineData("count-overflow")]
    [InlineData("outer")]
    [InlineData("missing-outer")]
    public void R0_D1_TimingFailuresAreAtomicAndSinkCannotThrow(string fault)
    {
        var failures = 0;
        var ticks = new Queue<long>(fault switch
        {
            "negative" => [-1], "reverse" => [2, 1],
            "tick-overflow" => [0, long.MaxValue, 0, 1],
            "sum-overflow" => [0, long.MaxValue, 0, 1, 0, 0],
            _ => [0, 1, 0, 1, 0, 1],
        });
        var capture = new GeometryTimingCapture(_ => { failures++; throw new IOException("sink"); },
            () => fault == "throw" ? throw new IOException("clock") : ticks.Dequeue());
        if (fault == "count-overflow") typeof(GeometryTimingCapture).GetField("_prepareCount", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(capture, int.MaxValue);
        foreach (var stage in new[] { GeometryTimingStage.Prepare, fault == "tick-overflow" ? GeometryTimingStage.Prepare : GeometryTimingStage.Draw, GeometryTimingStage.Cleanup })
        {
            var start = capture.Begin(stage);
            capture.End(stage, start);
        }
        Assert.Equal(new GeometryTimingSnapshot(false, null, null, null, 0, 0, 0),
            capture.Snapshot(fault == "missing-outer" ? null : fault == "outer" ? 2 : long.MaxValue, 1));
        Assert.Equal(1, failures);
        capture.Snapshot(null, 0);
        Assert.Equal(1, failures);
    }

    [Fact]
    public void R0_D1_ClockAndCollectorFaultDoNotReplacePrimaryDrawFailure()
    {
        var faults = 0;
        var capture = new GeometryTimingCapture(_ => { faults++; throw new IOException("collector"); }, () => throw new IOException("clock"));
        var primary = new InvalidOperationException("draw");
        var adapter = new TestCanvasAdapter { BeforeDraw = () => throw primary };
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(100, 100), new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        var tile = new TileId(0, 0, 0);
        using var prepared = SkiaTestFixtures.PreparedLineTile(tile);
        var cleanupCount = 0;
        SkiaTileRenderer.PaintDisposedForTesting = _ => { cleanupCount++; throw new IOException("cleanup"); };
        try
        {
            Assert.Same(primary, Assert.Throws<InvalidOperationException>(() => renderer.DrawTileLayerSlice(
                frame, prepared, new TilePlacement(tile, 0), 0, capture)));
        }
        finally { SkiaTileRenderer.PaintDisposedForTesting = null; }
        Assert.Equal(1, faults);
        Assert.Equal(1, cleanupCount);
        Assert.Equal(new GeometryTimingSnapshot(false, null, null, null, 0, 0, 0), capture.Snapshot(100, 1));
        Assert.Contains("restore:2", adapter.Operations);
    }

    [Fact]
    public void R0_D1_OptInAndClockFailurePreservePixelsAndOperationOrder()
    {
        static byte[] Render(bool on, bool throwClock)
        {
            using var bitmap = new SKBitmap(64, 64);
            using var native = new SKCanvas(bitmap);
            bitmap.Erase(SKColors.Transparent);
            using var surface = SkiaRenderSurface.Borrow(native, new SizeD(64, 64), new PhysicalPoint(0, 0));
            var renderer = new SkiaTileRenderer();
            using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
            var tile = new TileId(0, 0, 0);
            using var prepared = renderer.PrepareTile("s", tile, SkiaTestFixtures.LineTile(256, 256, 276, 276), SkiaTestFixtures.LineStyle(), default);
            GeometryTimingCapture? capture = on ? new(_ => { }, () => throwClock ? throw new IOException() : 100) : null;
            renderer.DrawTileLayerSlice(frame, prepared, new TilePlacement(tile, 0), 0, capture);
            Assert.Contains(bitmap.Bytes, b => b != 0);
            return bitmap.Bytes;
        }
        Assert.Equal(Render(false, false), Render(true, false));
        Assert.Equal(Render(false, false), Render(true, true));
        var orders = new List<string[]>();
        foreach (var on in new[] { false, true })
        {
            var adapter = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(100, 100), new PhysicalPoint(0, 0));
            var renderer = new SkiaTileRenderer();
            using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
            var tile = new TileId(0, 0, 0);
            using var prepared = SkiaTestFixtures.PreparedLineTile(tile);
            renderer.DrawTileLayerSlice(frame, prepared, new TilePlacement(tile, 0), 0, on ? new(_ => { }, () => 100) : null);
            orders.Add(adapter.Operations.ToArray());
        }
        Assert.Equal(orders[0], orders[1]);
    }
}
