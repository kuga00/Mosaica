using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class CameraStopsRenderingTests
{
    [Fact]
    public void PreparedTile_ResolvesTheSameCameraStopsAtEachDrawZoom()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":{"stops":[[10,0.001],[20,1e-41]]}}}]}
            """);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 4096),
            style,
            default);

        Assert.Null(prepared.TypedDrawables[0].Batches[0].Features[0].Paint);

        var transientAtZoom10 = DrawAndCountTransientPaths(renderer, prepared, 10);
        var transientAtZoom20 = DrawAndCountTransientPaths(renderer, prepared, 20);

        Assert.Equal(0, transientAtZoom10);
        Assert.True(transientAtZoom20 > 0);
    }

    [Fact]
    public void PreparedTile_ReusesGeometryWhileEveryCameraPaintSlotChangesWithZoom()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[
               {"id":"roads","type":"line","source":"s","source-layer":"roads",
                "paint":{
                  "line-color":{"stops":[[13,"#ff0000"],[14,"#0000ff"]]},
                  "line-opacity":{"stops":[[13,0.2],[14,0.8]]},
                  "line-width":{"stops":[[13,1],[14,5]]}}},
               {"id":"land","type":"fill","source":"s","source-layer":"land",
                "paint":{
                  "fill-color":{"stops":[[13,"#00ff00"],[14,"#ffff00"]]},
                  "fill-opacity":{"stops":[[13,0.25],[14,0.75]]},
                  "fill-outline-color":{"stops":[[13,"#000000"],[14,"#ffffff"]]}}}
             ]}
            """);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            CameraPaintTile(),
            style,
            default);

        Assert.Null(prepared.TypedDrawables[0].Batches[0].Features[0].Paint);
        Assert.Null(prepared.TypedDrawables[1].Batches[0].Features[0].Paint);
        Assert.Null(prepared.TypedDrawables[1].Batches[0].Features[0].Outline);

        var at13 = DrawAndCapture(renderer, prepared, 13.0);
        var at13_5 = DrawAndCapture(renderer, prepared, 13.5);

        Assert.Equal([SKPaintStyle.Stroke, SKPaintStyle.Fill, SKPaintStyle.Stroke], at13.Styles);
        Assert.Equal(at13.Styles, at13_5.Styles);
        Assert.Equal(3, at13.Colors.Length);
        Assert.Equal(3, at13_5.Colors.Length);
        Assert.Equal(3, at13.StrokeWidths.Length);
        Assert.Equal(3, at13_5.StrokeWidths.Length);

        // The same prepared paths are drawn, while all six camera slots are
        // resolved at the frame zoom.  The first stroke is line width/color;
        // the fill and outline entries cover the remaining four slots.
        Assert.NotEqual(at13.Colors[0], at13_5.Colors[0]);
        Assert.NotEqual(at13.Colors[1], at13_5.Colors[1]);
        Assert.NotEqual(at13.Colors[2], at13_5.Colors[2]);
        Assert.NotEqual(at13.StrokeWidths[0], at13_5.StrokeWidths[0]);
        Assert.Equal(at13.StrokeWidths[1], at13_5.StrokeWidths[1]);
        Assert.NotEqual(at13.StrokeWidths[2], at13_5.StrokeWidths[2]);
        Assert.NotEqual(at13.Colors[0].Alpha, at13_5.Colors[0].Alpha);
        Assert.NotEqual(at13.Colors[1].Alpha, at13_5.Colors[1].Alpha);
        Assert.NotEqual(at13.Colors[2].Alpha, at13_5.Colors[2].Alpha);
    }

    [Fact]
    public void CameraWidthThatUnderflowsFloatThrowsAtDrawTime()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":{"stops":[[10,1.0],[20,1e-50]]}}}]}
            """);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 4096),
            style,
            default);

        var at10 = Record.Exception(() => DrawAndCountTransientPaths(renderer, prepared, 10));
        var at20 = Record.Exception(() => DrawAndCountTransientPaths(renderer, prepared, 20));

        Assert.Null(at10);
        Assert.IsType<ArgumentOutOfRangeException>(at20);
    }

    private static int DrawAndCountTransientPaths(
        SkiaTileRenderer renderer,
        SkiaPreparedTile prepared,
        double zoom)
    {
        var transientPaths = 0;
        SkiaPathBuilder.TransientPathCreatedForTesting = _ => transientPaths++;
        try
        {
            var canvas = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(
                canvas,
                new SizeD(100, 100),
                new PhysicalPoint(0, 0));
            using var frame = renderer.BeginFrame(
                surface,
                SkiaTestFixtures.Viewport(new SizeD(100, 100), zoom));
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
            return transientPaths;
        }
        finally
        {
            SkiaPathBuilder.TransientPathCreatedForTesting = null;
        }
    }

    private static RenderCapture DrawAndCapture(
        SkiaTileRenderer renderer,
        SkiaPreparedTile prepared,
        double zoom)
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(100, 100), zoom));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        return new RenderCapture(
            canvas.DrawnColors.ToArray(),
            canvas.DrawnStrokeWidths.ToArray(),
            canvas.DrawnStyles.ToArray());
    }

    private static DecodedVectorTile CameraPaintTile()
    {
        var line = new MvtLineGeometry([
            [new TileLocalPoint(100, 100), new TileLocalPoint(300, 300)],
        ]);
        var polygon = new MvtPolygon(
            [
                new TileLocalPoint(100, 100),
                new TileLocalPoint(300, 100),
                new TileLocalPoint(300, 300),
                new TileLocalPoint(100, 300),
            ],
            MvtPolygon.NoHoles);
        var properties = new Dictionary<string, MvtValue>();
        return new DecodedVectorTile([
            new DecodedLayer(
                "roads",
                2,
                512,
                [new DecodedFeature(null, line, properties)]),
            new DecodedLayer(
                "land",
                2,
                512,
                [new DecodedFeature(null, new MvtPolygonGeometry([polygon]), properties)]),
        ]);
    }

    private sealed record RenderCapture(
        SKColor[] Colors,
        float[] StrokeWidths,
        SKPaintStyle[] Styles);
}
