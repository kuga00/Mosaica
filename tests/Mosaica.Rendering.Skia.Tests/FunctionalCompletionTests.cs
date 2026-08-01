using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class FunctionalCompletionTests
{
    [Fact]
    public void MultiLineContoursRenderIndependently()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-color":"#ff0000","line-width":4}}]}
            """);
        var geometry = new MvtLineGeometry([
            [new TileLocalPoint(230, 240), new TileLocalPoint(280, 240)],
            [new TileLocalPoint(230, 272), new TileLocalPoint(280, 272)],
        ]);
        var decoded = new DecodedVectorTile([
            new DecodedLayer(
                "roads",
                2,
                512,
                [new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>())]),
        ]);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            decoded,
            style,
            default);
        Assert.Equal(4, prepared.TypedDrawables[0].Batches[0].Features[0].Paths[0].PointCount);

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
        Assert.True(pixels!.GetPixelAlpha(32, 16) > 0);
        Assert.True(pixels.GetPixelAlpha(32, 48) > 0);
        Assert.Equal(0, pixels.GetPixelAlpha(32, 32));
    }

    [Fact]
    public void SourceLayerFilterAndGeometryGatesLeaveOnlyMatchingFeature()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"major-roads","type":"line","source":"s","source-layer":"roads",
                         "filter":["==",["get","class"],"major"]}]}
            """);
        var major = new Dictionary<string, MvtValue>
        {
            ["class"] = MvtValue.FromString("major"),
        };
        var minor = new Dictionary<string, MvtValue>
        {
            ["class"] = MvtValue.FromString("minor"),
        };
        var matchingLine = new MvtLineGeometry([
            [new TileLocalPoint(0, 0), new TileLocalPoint(10, 10)],
        ]);
        var mismatchedPolygon = new MvtPolygonGeometry([
            new MvtPolygon(
                [
                    new TileLocalPoint(0, 0),
                    new TileLocalPoint(10, 0),
                    new TileLocalPoint(10, 10),
                ],
                MvtPolygon.NoHoles),
        ]);
        var decoded = new DecodedVectorTile([
            new DecodedLayer(
                "roads",
                2,
                512,
                [
                    new DecodedFeature(null, matchingLine, major),
                    new DecodedFeature(null, matchingLine, minor),
                    new DecodedFeature(null, mismatchedPolygon, major),
                ]),
            new DecodedLayer(
                "other",
                2,
                512,
                [new DecodedFeature(null, matchingLine, major)]),
        ]);

        using var prepared = new SkiaTileRenderer().PrepareTile(
            "s",
            new TileId(0, 0, 0),
            decoded,
            style,
            default);

        var drawable = Assert.Single(prepared.TypedDrawables);
        var batch = Assert.Single(drawable.Batches);
        Assert.Single(batch.Features);
        Assert.Equal(MvtGeometryKind.LineString, batch.Features[0].Kind);
    }

    [Fact]
    public void FillAndOutlineUseTheSameOpacity()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#00ff00","fill-outline-color":"#ff0000",
                                  "fill-opacity":0.5}}]}
            """);
        var polygon = new MvtPolygon(
            [
                new TileLocalPoint(0, 0),
                new TileLocalPoint(10, 0),
                new TileLocalPoint(10, 10),
            ],
            MvtPolygon.NoHoles);
        var decoded = new DecodedVectorTile([
            new DecodedLayer(
                "land",
                2,
                512,
                [new DecodedFeature(
                    null,
                    new MvtPolygonGeometry([polygon]),
                    new Dictionary<string, MvtValue>())]),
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

        Assert.Equal([SKPaintStyle.Fill, SKPaintStyle.Stroke], canvas.DrawnStyles);
        Assert.Equal(2, canvas.DrawnColors.Count);
        Assert.Equal((byte)128, canvas.DrawnColors[0].Alpha);
        Assert.Equal(canvas.DrawnColors[0].Alpha, canvas.DrawnColors[1].Alpha);
    }

    [Fact]
    public void DatelineAdjacentCanonicalAndWrappedTilePointsProjectTogether()
    {
        const uint extent = 512;
        var eastEdge = new TileGeometryContext(
            new TilePlacement(new TileId(1, 1, 0), 0),
            extent);
        var wrappedWestEdge = new TileGeometryContext(
            new TilePlacement(new TileId(1, 0, 0), 1),
            extent);
        var eastWorld = TileGrid.TileLocalToWorld(new TileLocalPoint(extent, 256), eastEdge);
        var wrappedWorld = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 256), wrappedWestEdge);
        var viewport = new ViewportSnapshot(
            new CameraState(eastWorld, 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(100, 100), 1));
        var projector = new ScreenProjector(viewport);

        var eastScreen = projector.Project(
            new RenderInputPoint.TileLocal(new TileLocalPoint(extent, 256), eastEdge));
        var wrappedScreen = projector.Project(
            new RenderInputPoint.TileLocal(new TileLocalPoint(0, 256), wrappedWestEdge));

        Assert.Equal(eastWorld, wrappedWorld);
        Assert.Equal(eastScreen.X, wrappedScreen.X, precision: 10);
        Assert.Equal(eastScreen.Y, wrappedScreen.Y, precision: 10);
        Assert.Equal(50, eastScreen.X, precision: 10);
    }
}
