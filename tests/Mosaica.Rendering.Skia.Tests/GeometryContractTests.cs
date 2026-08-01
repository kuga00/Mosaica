using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class GeometryContractTests
{
    [Fact]
    public void SameDecodedLayerNameWithDifferentExtentsCreatesSeparateBatches()
    {
        var style = SkiaTestFixtures.LineStyle();
        var decoded = new DecodedVectorTile([
            SkiaTestFixtures.LineTile(extent: 256).Layers[0],
            SkiaTestFixtures.LineTile(extent: 4096).Layers[0],
        ]);

        using var prepared = new SkiaTileRenderer().PrepareTile(
            "s",
            new TileId(0, 0, 0),
            decoded,
            style,
            default);

        var drawable = Assert.Single(prepared.TypedDrawables);
        Assert.Equal([256u, 4096u], drawable.Batches.Select(batch => batch.Extent));
    }

    [Fact]
    public void StyleLayerOrderIsRetainedInPreparedDrawables()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[
               {"id":"first","type":"line","source":"s","source-layer":"roads"},
               {"id":"second","type":"line","source":"s","source-layer":"roads"}
             ]}
            """);
        using var prepared = new SkiaTileRenderer().PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(),
            style,
            default);

        Assert.Equal(["first", "second"], prepared.TypedDrawables.Select(drawable => drawable.Layer.Id));
    }

    [Fact]
    public void FeatureOpacityAccumulatesForOverlappingFills()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#00ff00","fill-opacity":0.5}}]}
            """);
        var decoded = new DecodedVectorTile([
            new DecodedLayer(
                "land",
                2,
                512,
                [
                    Feature(224, 224, 272, 272),
                    Feature(248, 248, 296, 296),
                ]),
        ]);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0), decoded, style, default);
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var single = pixels!.GetPixelAlpha(10, 10);
        var overlap = pixels.GetPixelAlpha(32, 32);
        Assert.True(single > 0);
        Assert.True(overlap > single);
    }

    private static DecodedFeature Feature(double left, double top, double right, double bottom) =>
        new(
            null,
            new MvtPolygonGeometry([
                new MvtPolygon(
                    [
                        new TileLocalPoint(left, top),
                        new TileLocalPoint(right, top),
                        new TileLocalPoint(right, bottom),
                        new TileLocalPoint(left, bottom),
                    ],
                    MvtPolygon.NoHoles),
            ]),
            new Dictionary<string, MvtValue>());
}
