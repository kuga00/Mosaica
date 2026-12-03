using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class FeaturePaintRenderingTests
{
    [Theory]
    [InlineData("line")]
    [InlineData("fill")]
    public void FeaturesInOneLayerUseDifferentColorsOpacityAndLineWidthsInPixels(string type)
    {
        var paint = type == "line"
            ? """{"line-color":["get","color"],"line-opacity":["get","opacity"],"line-width":["get","width"]}"""
            : """{"fill-color":["get","color"],"fill-opacity":["get","opacity"]}""";
        var style = Compile(type, paint);
        Assert.Empty(style.Diagnostics);
        var decoded = new DecodedVectorTile([new DecodedLayer("features", 2, 512,
            [Feature(type, 208, 240, "#ff0000", 1, 4), Feature(type, 272, 304, "#0000ff", 0.5, 12)])]);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0), decoded, style, default);
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(128, 128), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(128, 128))))
            renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));
        using var image = surface.OwnedSurface!.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        Assert.Equal(SKColors.Red, bitmap.GetPixel(32, 64));
        var blue = bitmap.GetPixel(96, 64);
        Assert.Equal((byte)255, blue.Blue);
        Assert.InRange(blue.Alpha, (byte)127, (byte)128);
        if (type == "line")
        {
            Assert.Equal((byte)0, bitmap.GetPixel(32, 68).Alpha);
            Assert.True(bitmap.GetPixel(96, 68).Alpha > 0);
        }
    }

    [Fact]
    public void CompositeColorDrawsInterpolatedBucketEndpointsNotTheExpressionAtDisplayZoom()
    {
        var style = Compile("line", """{"line-width":4,"line-color":["interpolate",["linear"],["zoom"],12,["get","color"],12.5,"#0000ff",13,["get","color"]]}""");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(12, 2048, 2048),
            new DecodedVectorTile([new DecodedLayer("features", 2, 512, [Feature("line", 208, 240, "#ff0000", 1, 4)])]), style, default);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100), 12.25));
        renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));
        Assert.Equal(SKColors.Red, Assert.Single(canvas.DrawnColors));
        Assert.True(style.Layers[0].EvaluateLine(new(12.25,
            Feature("line", 208, 240, "#ff0000", 1, 4))).Value.Color.B > 0);
    }

    [Fact]
    public void RoadWithoutMaxZoomDrawsFromFixedZ16TileAtZoom24Point5()
    {
        var tile = new TileId(16, 32768, 32768);
        var placement = new TilePlacement(tile, 0);
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
            new TileGeometryContext(placement, 512));
        var size = new SizeD(64, 64);
        var viewport = new ViewportSnapshot(new CameraState(center, 24.5, 0, Insets.Zero),
            new ViewportMetrics(size, 1));
        var decoded = new DecodedVectorTile([new DecodedLayer("features", 2, 512,
            [Feature("line", 240, 272, "#ff0000", 1, 6)])]);
        var renderer = new SkiaTileRenderer();
        var style = Compile("line", """{"line-color":"#ff0000","line-width":6}""");
        using var prepared = renderer.PrepareTile("s", tile, decoded, style, default);
        using var surface = SkiaRenderSurface.CreateOwned(size, 1);
        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, viewport))
            renderer.DrawTile(frame, prepared, placement);
        using var image = surface.OwnedSurface!.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        Assert.Equal(SKColors.Red, bitmap.GetPixel(32, 32));
        Assert.Equal((byte)0, bitmap.GetPixel(32, 12).Alpha);
    }

    [Fact]
    public void LiteralDashUsesTheExistingWidthRelativeRasterPath()
    {
        var literal = CaptureDash("[\"literal\",[5,5]]");
        var original = CaptureDash("[5,5]");
        Assert.NotEmpty(literal);
        Assert.Equal(original, literal);
        Assert.Contains(literal, value => value != 0);
        Assert.True(literal.Distinct().Count() > 1);
    }

    [Fact]
    public void CompositeColorUsesPremultipliedEndpointsForTransparentColors()
    {
        var style = Compile("line", """{"line-width":4,"line-color":["interpolate",["linear"],["zoom"],0,["get","color"],1,"#0000ff00"]}""");
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0),
            new DecodedVectorTile([new DecodedLayer("features", 2, 512, [Feature("line", 208, 240, "#ff0000", 1, 4)])]), style, default);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100), 0.5));
        renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));
        var color = Assert.Single(canvas.DrawnColors);
        Assert.Equal((byte)255, color.Red);
        Assert.Equal((byte)0, color.Blue);
        Assert.InRange(color.Alpha, (byte)127, (byte)128);
    }

    private static byte[] CaptureDash(string dash)
    {
        var style = Compile("line", "{\"line-color\":\"#ff0000\",\"line-width\":4,\"line-dasharray\":" + dash + "}");
        Assert.Empty(style.Diagnostics);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0),
            new DecodedVectorTile([new DecodedLayer("features", 2, 512, [Feature("line", 200, 312, "#ff0000", 1, 4)])]), style, default);
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(128, 128), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(128, 128))))
            renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));
        using var image = surface.OwnedSurface!.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        return Enumerable.Range(12, 100).Select(x => bitmap.GetPixel(x, 64).Alpha).ToArray();
    }

    private static CompiledStyle Compile(string type, string paint) => StyleCompiler.Compile(
        "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"l\",\"type\":\"" + type
        + "\",\"source\":\"s\",\"source-layer\":\"features\",\"paint\":" + paint + "}]}");

    private static DecodedFeature Feature(string type, double left, double right, string color, double opacity, double width) => new(null,
        type == "line" ? new MvtLineGeometry([[new(left, 256), new(right, 256)]])
            : new MvtPolygonGeometry([new MvtPolygon([new(left, 248), new(right, 248), new(right, 264), new(left, 264)], MvtPolygon.NoHoles)]),
        new Dictionary<string, MvtValue> { ["color"] = MvtValue.FromString(color), ["opacity"] = MvtValue.FromDouble(opacity), ["width"] = MvtValue.FromDouble(width) });
}
