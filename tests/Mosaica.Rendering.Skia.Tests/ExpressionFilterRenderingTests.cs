using Mosaica.Core;
using Mosaica.Style;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class ExpressionFilterRenderingTests
{
    [Theory]
    [InlineData("[\"/\",1,0]", 15, 1)]
    [InlineData("[\"step\",[\"zoom\"],[\"/\",1,0],16,3]", 15, 1)]
    [InlineData("[\"step\",[\"zoom\"],[\"/\",1,0],16,3]", 16, 3)]
    public void NonFiniteExpressionPaintUsesFiniteDefaultAndDoesNotStopDrawing(string expression, double zoom, double expected)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"l","type":"line","source":"s","source-layer":"roads","paint":{"line-width":WIDTH}}]}
            """.Replace("WIDTH", expression, StringComparison.Ordinal));
        Assert.Empty(style.Diagnostics);
        Assert.Equal(expected, Assert.Single(style.Layers).EvaluateLine(new(zoom, null)).Value.Width);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(14, 8192, 8192), SkiaTestFixtures.LineTile(), style, default);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100), zoom));
        renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));
        Assert.Single(canvas.DrawnPaints);
        Assert.All(canvas.DrawnStrokeWidths, width => Assert.True(float.IsFinite(width)));
    }

    [Fact]
    public void ParentGeometrySurvivesAndBucketFilterUsesIntegerZoomOnEveryDraw()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"],"maxzoom":14}},"layers":[
            {"id":"l","type":"line","source":"s","source-layer":"roads",
             "filter":["all",[">=",["zoom"],15],["<",["zoom"],19.5]],
             "paint":{"line-width":["interpolate",["linear"],["zoom"],14,2,20,8]}}]}
            """);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(14, 8192, 8192), SkiaTestFixtures.LineTile(), style, default);
        Assert.Single(Assert.Single(Assert.Single(prepared.TypedDrawables).Batches).Features);
        foreach (var (zoom, count) in new[] {(14.99, 0), (15.0, 1), (19.75, 1), (20.0, 0), (15.0, 1)})
        {
            var canvas = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
            using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100), zoom));
            renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));
            Assert.Equal(count, canvas.DrawnPaints.Count);
        }
    }
}
