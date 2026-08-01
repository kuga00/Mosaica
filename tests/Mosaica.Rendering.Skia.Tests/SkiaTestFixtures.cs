using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

internal static class SkiaTestFixtures
{
    internal static CompiledStyle LineStyle() =>
        StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"l","type":"line","source":"s","source-layer":"roads","paint":{"line-width":2}}]}
            """);

    internal static DecodedVectorTile LineTile(
        double x1 = 0,
        double y1 = 0,
        double x2 = 10,
        double y2 = 10,
        uint extent = 512) =>
        new([
            new DecodedLayer(
                "roads",
                2,
                extent,
                [new DecodedFeature(
                    null,
                    new MvtLineGeometry([
                        [new TileLocalPoint(x1, y1), new TileLocalPoint(x2, y2)],
                    ]),
                    new Dictionary<string, MvtValue>())]),
        ]);

    internal static SkiaPreparedTile PreparedLineTile(
        TileId tile,
        CompiledStyle? style = null,
        CompiledLayer? layer = null,
        uint extent = 512)
    {
        style ??= LineStyle();
        layer ??= style.Layers[0];
        var path = new SKPath();
        path.MoveTo(0, 0);
        path.LineTo(10, 10);
        var line = layer.Line!;
        var feature = new SkiaPreparedFeature(
            MvtGeometryKind.LineString,
            [path],
            new SkiaPaintDescriptor(line.Color, line.Opacity, line.Width),
            null);
        var batch = new SkiaExtentBatch(extent, [feature]);
        var drawable = new SkiaPreparedDrawable(layer, [batch]);
        return new SkiaPreparedTile(
            new PreparedTileKey("s", tile, default, style.Revision, RenderBackendKind.Skia),
            [drawable]);
    }

    internal static ViewportSnapshot Viewport(
        SizeD size,
        double zoom = 0,
        double deviceScale = 1,
        Insets? padding = null) =>
        new(
            new CameraState(new WorldXY(0, 0), zoom, 0, padding ?? Insets.Zero),
            new ViewportMetrics(size, deviceScale));
}
