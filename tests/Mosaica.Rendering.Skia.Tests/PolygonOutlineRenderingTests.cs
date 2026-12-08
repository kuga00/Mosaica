using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class PolygonOutlineRenderingTests
{
    [Fact]
    public void LineLayerStrokesExteriorAndHoleWithoutFilling()
    {
        using var image = Render(Compile(),
            [Polygon(Rectangle(120, 120, 392, 392), [Rectangle(208, 208, 304, 304)])]);

        Assert.Equal(SKColors.Red, image.GetPixel(256, 120));
        Assert.Equal(SKColors.Red, image.GetPixel(256, 208));
        Assert.Equal(0, image.GetPixel(256, 160).Alpha);
        Assert.Equal(0, image.GetPixel(256, 256).Alpha);
    }

    [Fact]
    public void ClosedRingHasMiterJoinsAndNoCaps()
    {
        var features = new[] { Polygon(Rectangle(160, 160, 352, 352)) };
        using var butt = Render(Compile(layout: """ "line-cap":"butt" """, width: "20"), features);
        using var square = Render(Compile(layout: """ "line-cap":"square" """, width: "20"), features);
        Assert.Equal(butt.Pixels, square.Pixels);
        Assert.Equal(SKColors.Red, square.GetPixel(152, 152));
        Assert.Equal(SKColors.Red, square.GetPixel(256, 352));
        Assert.Equal(0, square.GetPixel(148, 148).Alpha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RingsWithFewerThanThreePointsAfterDeduplicationDoNotDraw(bool repeat)
    {
        TileLocalPoint[] ring = repeat
            ? [new(100, 100), new(100, 100), new(160, 100), new(100, 100)]
            : [new(100, 100), new(160, 100)];
        using var image = Render(Compile(), [Polygon(ring)]);
        Assert.All(image.Pixels, pixel => Assert.Equal(0, pixel.Alpha));
    }

    [Fact]
    public void BufferedClosingEdgeStaysOutsideTileButRealEdgesReachBoundary()
    {
        using var image = Render(Compile(width: "8"), [Polygon(Rectangle(-24, 128, 104, 384))], size: 640);
        const int tileLeft = 64;
        Assert.Equal(SKColors.Red, image.GetPixel(tileLeft, 192));
        Assert.Equal(SKColors.Red, image.GetPixel(tileLeft + 104, 320));
        Assert.Equal(0, image.GetPixel(tileLeft, 320).Alpha);
        Assert.Equal(0, image.GetPixel(tileLeft - 1, 192).Alpha);
    }

    [Fact]
    public void ZeroDataWidthSkipsPolygonAndOpenLineStrokes()
    {
        var first = Polygon(Rectangle(100, 120, 180, 180), properties: Properties(width: 1));
        var second = Polygon(Rectangle(250, 120, 330, 180), properties: Properties(width: 0));
        var line = new DecodedFeature(null, new MvtLineGeometry([[new(110, 300), new(200, 300)]]), Properties(width: 0));
        using var image = Render(Compile(width: """ ["get","width"] """), [first, second, line]);
        Assert.True(image.GetPixel(140, 120).Alpha > 0);
        Assert.Equal(0, image.GetPixel(290, 120).Alpha);
        Assert.Equal(0, image.GetPixel(140, 300).Alpha);
    }

    [Theory]
    [InlineData(""" ["==","$type","Polygon"] """, MvtGeometryKind.Polygon)]
    [InlineData(""" ["==","$type","LineString"] """, MvtGeometryKind.LineString)]
    [InlineData(""" ["all",[">=",["zoom"],0],["==",["geometry-type"],"Polygon"]] """, MvtGeometryKind.Polygon)]
    public void FiltersSeeOriginalGeometryAndNeverDrawPoints(string filter, object expectedValue)
    {
        var expected = (MvtGeometryKind)expectedValue;
        var renderer = new SkiaTileRenderer();
        var style = Compile(filter: filter);
        var polygon = Polygon(Rectangle(120, 120, 180, 180));
        var line = new DecodedFeature(null, new MvtLineGeometry([[new(120, 240), new(180, 240)]]), Properties());
        var point = new DecodedFeature(null, new MvtPointGeometry([new(160, 320)]), Properties());
        using var prepared = Prepare(renderer, style, [polygon, line, point]);
        var batch = Assert.Single(Assert.Single(prepared.TypedDrawables).Batches);
        if (!style.Layers[0].Filter.Dependencies.HasFlag(StyleDependencies.Zoom))
            Assert.Equal(expected, Assert.Single(batch.Features).Kind);
        else
            Assert.DoesNotContain(batch.Features, feature => feature.Kind == MvtGeometryKind.Point);
        using var image = Render(style, [polygon, line, point]);
        Assert.Equal(expected == MvtGeometryKind.Polygon, image.GetPixel(150, 120).Alpha > 0);
        Assert.Equal(expected == MvtGeometryKind.LineString, image.GetPixel(150, 240).Alpha > 0);
        Assert.Equal(0, image.GetPixel(160, 320).Alpha);
    }

    [Fact]
    public void PolygonOutlineUsesDeviceSpaceStrokeAndDashPreflight()
    {
        var renderer = new SkiaTileRenderer();
        var canvas = new TestCanvasAdapter();
        var polygon = Polygon(Rectangle(80, 80, 160, 160));
        using var prepared = Prepare(renderer, Compile(width: "3e38", extraPaint: ""","line-dasharray":[0.5,0.5]"""), [polygon], extent: 1024);
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(100, 100), new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(100, 100)));
        renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));
        Assert.Equal(SKPaintStyle.Stroke, Assert.Single(canvas.DrawnStyles));
        Assert.Equal(1, Assert.Single(canvas.ConcatenatedMatrices).ScaleX);
        Assert.Equal(3e38f, Assert.Single(canvas.DrawnStrokeWidths));
        Assert.Equal(new SKRect(40, 40, 80, 80), Assert.Single(canvas.DrawnPathBounds));
    }

    [Fact]
    public void FirstVertexOfClosedRingParticipatesInRoundLimit()
    {
        var sharp = Polygon([new(256, 256), new(96, 192), new(32, 220), new(32, 292), new(96, 320)]);
        const string layout = """ "line-join":"round","line-round-limit":1.57 """;
        var style = Compile(layout, width: "40");
        using var prepared = Prepare(new SkiaTileRenderer(), style, [sharp]);
        var feature = Assert.Single(Assert.Single(Assert.Single(prepared.TypedDrawables).Batches).Features);
        Assert.Contains(new TileLocalPoint(256, 256), feature.RoundJoinVertices);
        Assert.DoesNotContain(new TileLocalPoint(96, 192), feature.RoundJoinVertices);
        using var image = Render(style, [sharp]);
        Assert.Equal(SKColors.Red, image.GetPixel(274, 256));
        Assert.Equal(0, image.GetPixel(290, 256).Alpha);
    }

    [Fact]
    public void DataColorAndSortKeyApplyToOverlappingPolygonOutlines()
    {
        var ring = Rectangle(120, 120, 392, 392);
        var high = Polygon(ring, properties: Properties(color: "#0000ff", order: 5));
        var low = Polygon(ring, properties: Properties(color: "#ff0000", order: 1));
        using var image = Render(Compile(layout: """ "line-sort-key":["get","order"] """, color: """ ["get","color"] """), [high, low]);
        Assert.Equal(SKColors.Blue, image.GetPixel(256, 120));
    }

    [Fact]
    public void DashOnFirstEdgeStartsAfterTheLengthOfClosingEdge()
    {
        // Width 4 and dash [1, 2] give period 12; the closing edge has length 56.
        var ring = Rectangle(160, 160, 352, 216);
        using var image = Render(Compile(width: "4", extraPaint: ""","line-dasharray":[1,2]"""), [Polygon(ring)]);
        Assert.Equal(0, image.GetPixel(173, 160).Alpha);
        Assert.Equal(SKColors.Red, image.GetPixel(177, 160));
    }

    private static TileLocalPoint[] Rectangle(int left, int top, int right, int bottom) =>
        [new(left, top), new(right, top), new(right, bottom), new(left, bottom)];

    private static Dictionary<string, MvtValue> Properties(int width = 8, string color = "#ff0000", int order = 0) =>
        new() { ["width"] = MvtValue.FromInt64(width), ["color"] = MvtValue.FromString(color), ["order"] = MvtValue.FromInt64(order) };

    private static DecodedFeature Polygon(TileLocalPoint[] exterior, IReadOnlyList<TileLocalPoint[]>? holes = null,
        Dictionary<string, MvtValue>? properties = null) =>
        new(null, new MvtPolygonGeometry([new MvtPolygon(exterior, holes ?? [])]), properties ?? Properties());

    private static CompiledStyle Compile(string layout = "", string filter = "true", string width = "8",
        string color = "\"#ff0000\"", string extraPaint = "") =>
        StyleCompiler.Compile($$$"""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"outline","type":"line","source":"s","source-layer":"features",
             "layout":{ {{{layout}}} },"filter":{{{filter}}},
             "paint":{"line-color":{{{color}}},"line-width":{{{width}}}{{{extraPaint}}}} }]}
            """);

    private static SkiaPreparedTile Prepare(SkiaTileRenderer renderer, CompiledStyle style, DecodedFeature[] features, uint extent = 512)
    {
        Assert.Empty(style.Diagnostics);
        return renderer.PrepareTile("s", new(0, 0, 0),
            new DecodedVectorTile([new DecodedLayer("features", 2, extent, features)]), style, default);
    }

    private static SKBitmap Render(CompiledStyle style, DecodedFeature[] features, int size = 512)
    {
        var renderer = new SkiaTileRenderer();
        using var prepared = Prepare(renderer, style, features);
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(size, size), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(size, size))))
            renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));
        using var image = surface.OwnedSurface!.Snapshot();
        return SKBitmap.FromImage(image);
    }
}
