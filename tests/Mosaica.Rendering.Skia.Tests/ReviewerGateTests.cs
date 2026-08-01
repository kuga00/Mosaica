using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class ReviewerGateTests
{
    [Fact]
    public void BorrowedCanvasWithCallerSaveRestoresOnlyFrameSave()
    {
        using var native = SKSurface.Create(new SKImageInfo(8, 8));
        native.Canvas.Save();
        var callerSaveCount = native.Canvas.SaveCount;
        using var surface = SkiaRenderSurface.Borrow(
            native.Canvas,
            new SizeD(8, 8),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();

        using (renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(8, 8))))
        {
        }

        Assert.Equal(callerSaveCount, native.Canvas.SaveCount);
        native.Canvas.Restore();
        Assert.Equal(1, native.Canvas.SaveCount);
    }

    [Fact]
    public void NoOpFrameStillOwnsSurfaceClaim()
    {
        var renderer = new SkiaTileRenderer();
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(8, 8), 1);
        var viewport = SkiaTestFixtures.Viewport(new SizeD(0, 8));
        using var frame = renderer.BeginFrame(surface, viewport);

        Assert.True(frame.IsNoOp);
        Assert.Throws<InvalidOperationException>(() =>
            renderer.BeginFrame(surface, viewport));
    }

    [Fact]
    public void NoOpDecisionDoesNotBypassDisposedOrFaultedSurfaceState()
    {
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(0, 8));

        var disposed = SkiaRenderSurface.CreateOwned(new SizeD(8, 8), 1);
        disposed.Dispose();
        Assert.Throws<ObjectDisposedException>(() =>
            renderer.BeginFrame(disposed, viewport));

        using var faulted = SkiaRenderSurface.CreateOwned(new SizeD(8, 8), 1);
        faulted.MarkFaulted(new InvalidOperationException("injected fault"));
        Assert.Throws<InvalidOperationException>(() =>
            renderer.BeginFrame(faulted, viewport));
    }

    [Fact]
    public void DrawFailurePreservesOriginalAdapterStackFrame()
    {
        var renderer = new SkiaTileRenderer();
        var canvas = new TestCanvasAdapter { ThrowOnDraw = true };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0)));

        Assert.Contains(
            $"{nameof(TestCanvasAdapter)}.{nameof(TestCanvasAdapter.DrawPath)}",
            exception.StackTrace);
    }

    [Fact]
    public void OverlappingMvtPolygonsRemainSeparatePathsAndFillTheirOverlap()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#00ff00"}}]}
            """);
        var feature = PolygonFeature(
            Rectangle(220, 220, 270, 270),
            Rectangle(245, 245, 290, 290));
        var decoded = new DecodedVectorTile([
            new DecodedLayer("land", 2, 512, [feature]),
        ]);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            decoded,
            style,
            default);

        Assert.Equal(
            2,
            prepared.TypedDrawables[0].Batches[0].Features[0].Paths.Count);

        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(64, 64))))
        {
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0));
        }

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.True(pixels!.GetPixelAlpha(32, 32) > 0);
    }

    [Fact]
    public void EachFillFeatureDrawsFillThenOutlineBeforeNextFeature()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#00ff00","fill-outline-color":"#ff0000"}}]}
            """);
        var decoded = new DecodedVectorTile([
            new DecodedLayer(
                "land",
                2,
                512,
                [
                    PolygonFeature(Rectangle(220, 220, 270, 270)),
                    PolygonFeature(Rectangle(245, 245, 290, 290)),
                ]),
        ]);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            decoded,
            style,
            default);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20)));

        renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0));

        Assert.Equal(
            [
                SKPaintStyle.Fill,
                SKPaintStyle.Stroke,
                SKPaintStyle.Fill,
                SKPaintStyle.Stroke,
            ],
            canvas.DrawnStyles);
    }

    [Fact]
    public void ScreenPointCoordinatesAreDouble()
    {
        Assert.Equal(typeof(double), typeof(ScreenPoint).GetProperty(nameof(ScreenPoint.X))!.PropertyType);
        Assert.Equal(typeof(double), typeof(ScreenPoint).GetProperty(nameof(ScreenPoint.Y))!.PropertyType);
    }

    [Fact]
    public void ScreenProjectionRetainsDifferenceThatFloatWouldCollapse()
    {
        const double zoom = 24;
        var viewport = new ViewportSnapshot(
            new CameraState(
                new WorldXY(-WebMercator.WorldExtentMeters, 0),
                zoom,
                0,
                Insets.Zero),
            new ViewportMetrics(new SizeD(100, 100), 1));
        var worldPixelsPerMeter = RenderMath.ComputeWorldPixelsPerMeter(zoom);
        var projector = new ScreenProjector(viewport);
        var first = projector.Project(new RenderInputPoint.World(new WorldXY(0, 0)));
        var second = projector.Project(new RenderInputPoint.World(
            new WorldXY(0.25 / worldPixelsPerMeter, 0)));

        Assert.Equal(0.25, second.X - first.X, precision: 6);
        Assert.Equal((float)first.X, (float)second.X);
    }

    [Fact]
    public void DisposeRestoreFailureFaultsSurfaceRejectsNewFrameAndReleasesForDispose()
    {
        var renderer = new SkiaTileRenderer();
        var canvas = new TestCanvasAdapter
        {
            RestoreFailure = count => count == 1
                ? new InvalidOperationException("injected frame restore failure")
                : null,
        };
        var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));
        var frame = renderer.BeginFrame(surface, viewport);

        var exception = Assert.Throws<InvalidOperationException>(frame.Dispose);

        Assert.Equal("injected frame restore failure", exception.Message);
        Assert.True(surface.IsFaulted);
        Assert.Same(exception, surface.FaultCause);
        Assert.Throws<InvalidOperationException>(() =>
            renderer.BeginFrame(surface, viewport));
        surface.Dispose();
    }

    private static DecodedFeature PolygonFeature(params MvtPolygon[] polygons) =>
        new(
            null,
            new MvtPolygonGeometry(polygons),
            new Dictionary<string, MvtValue>());

    private static MvtPolygon Rectangle(double left, double top, double right, double bottom) =>
        new(
            [
                new TileLocalPoint(left, top),
                new TileLocalPoint(right, top),
                new TileLocalPoint(right, bottom),
                new TileLocalPoint(left, bottom),
            ],
            MvtPolygon.NoHoles);
}
