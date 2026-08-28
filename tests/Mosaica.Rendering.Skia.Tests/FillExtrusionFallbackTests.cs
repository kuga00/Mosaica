using System.Security.Cryptography;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class FillExtrusionFallbackTests
{
    [Fact]
    public void A1_PrepareRetainsFillExtrusionTypeAndPolygonPathWithoutOutline()
    {
        var style = StyleCompiler.Compile(Style(
            "\"id\":\"building-3d\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"building\""));
        var tile = PolygonTile();
        using var prepared = new SkiaTileRenderer().PrepareTile("s", new TileId(0, 0, 0), tile, style, default);
        var drawable = Assert.Single(prepared.TypedDrawables);
        var feature = Assert.Single(Assert.Single(drawable.Batches).Features);

        Assert.Equal(StyleLayerType.FillExtrusion, drawable.Layer.Type);
        Assert.Equal(MvtGeometryKind.Polygon, feature.Kind);
        Assert.Single(feature.Paths);
        Assert.NotNull(feature.Paint);
        Assert.Null(feature.Outline);
    }

    [Fact]
    public void A2_FlatFallbackUsesExtrusionOpacityOnlyForPixelAlpha()
    {
        var style = StyleCompiler.Compile(Style(
            "\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"building\",\"paint\":{\"fill-extrusion-color\":\"rgba(255,0,0,0.25)\",\"fill-extrusion-opacity\":0.4}"));
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0), PolygonTile(), style, default);
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64))))
        {
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        }

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var color = pixels!.GetPixelColor(32, 32);
        Assert.InRange(color.Alpha, 101, 103);
        Assert.Equal((byte)255, color.Red);
        Assert.Equal((byte)0, color.Green);
    }

    [Fact]
    public void A3_BaseAndHeightDoNotChangeFlatFootprint()
    {
        var first = StyleCompiler.Compile(Style(
            "\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"building\",\"paint\":{\"fill-extrusion-base\":0,\"fill-extrusion-height\":1}"));
        var second = StyleCompiler.Compile(Style(
            "\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"building\",\"paint\":{\"fill-extrusion-base\":100,\"fill-extrusion-height\":1000}"));
        using var firstTile = new SkiaTileRenderer().PrepareTile("s", new TileId(0, 0, 0), PolygonTile(), first, default);
        using var secondTile = new SkiaTileRenderer().PrepareTile("s", new TileId(0, 0, 0), PolygonTile(), second, default);
        var firstPath = Assert.Single(Assert.Single(Assert.Single(firstTile.TypedDrawables).Batches).Features).Paths[0].Bounds;
        var secondPath = Assert.Single(Assert.Single(Assert.Single(secondTile.TypedDrawables).Batches).Features).Paths[0].Bounds;
        Assert.Equal(firstPath, secondPath);
    }

    [Fact]
    public void A4_UnknownPaintIsLayerDiagnosticAndDoesNotFallThroughToLine()
    {
        var style = StyleCompiler.Compile(Style(
            "\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"building\",\"paint\":{\"fill-extrusion-pattern\":\"x\"}"));
        Assert.Empty(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(StyleErrorCode.Unsupported, diagnostic.Code);
        Assert.Equal("layers[0].paint.fill-extrusion-pattern", diagnostic.JsonPath);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void A5_PointAndLineGeometryAreRejectedForExtrusion()
    {
        var style = StyleCompiler.Compile(Style("\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"building\""));
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0),
            new DecodedVectorTile([new DecodedLayer("building", 2, 512, [new DecodedFeature(null, new MvtPointGeometry([new TileLocalPoint(1, 1)]), new Dictionary<string, MvtValue>())])]), style, default);
        Assert.Empty(Assert.Single(prepared.TypedDrawables).Batches.SelectMany(static batch => batch.Features));
    }

    [Fact]
    public void A6_ZoomVisibilitySelectsFillOrExtrusionWithoutChangingLayerType()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"building","type":"fill","source":"s","source-layer":"building","minzoom":13,"maxzoom":14,"paint":{"fill-color":"#ff0000"}},
              {"id":"building-3d","type":"fill-extrusion","source":"s","source-layer":"building","minzoom":14,"paint":{"fill-extrusion-color":"#00ff00"}}
            ]}
            """);
        using var prepared = new SkiaTileRenderer().PrepareTile("s", new TileId(0, 0, 0), PolygonTile(), style, default);
        Assert.Equal([StyleLayerType.Fill, StyleLayerType.FillExtrusion], prepared.TypedDrawables.Select(static drawable => drawable.Layer.Type));
        Assert.True(style.Layers[0].IsVisibleAt(13.99));
        Assert.False(style.Layers[0].IsVisibleAt(14.0));
        Assert.False(style.Layers[1].IsVisibleAt(13.99));
        Assert.True(style.Layers[1].IsVisibleAt(14.0));
    }

    [Fact]
    public void A7_HermeticMvtBytesAreDeterministicAndDecodeForExtrusion()
    {
        var bytes = MvtTileWithHide();
        Assert.Equal(bytes, MvtTileWithHide());
        Assert.Equal(88, bytes.Length);
        Assert.Equal("d88e7ed75ae4d7c6e439784d175c3150718eb0390e0d65328e61ddd11e522856", Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        var decoded = MvtDecoder.Decode(bytes);
        var layer = Assert.Single(decoded.Layers);
        Assert.Equal("building", layer.Name);
        Assert.Equal((uint)2, layer.Version);
        Assert.Equal((uint)4096, layer.Extent);
        Assert.Equal(2, layer.Features.Count);

        var first = layer.Features[0];
        Assert.Equal((ulong)1, first.Id);
        Assert.Empty(first.Properties);
        var firstPolygon = Assert.IsType<MvtPolygonGeometry>(first.Geometry);
        Assert.Empty(firstPolygon.Polygons.Single().Holes);
        Assert.Equal(
            new[]
            {
                new TileLocalPoint(512, 512),
                new TileLocalPoint(1536, 512),
                new TileLocalPoint(1536, 1536),
                new TileLocalPoint(512, 1536),
            },
            firstPolygon.Polygons.Single().Exterior);

        var second = layer.Features[1];
        Assert.Equal((ulong)2, second.Id);
        Assert.True(second.Properties.TryGetValue("hide_3d", out var hide));
        Assert.True(hide.BoolValue);
        var secondPolygon = Assert.IsType<MvtPolygonGeometry>(second.Geometry);
        Assert.Empty(secondPolygon.Polygons.Single().Holes);
        Assert.Equal(
            new[]
            {
                new TileLocalPoint(2048, 2048),
                new TileLocalPoint(3072, 2048),
                new TileLocalPoint(3072, 3072),
                new TileLocalPoint(2048, 3072),
            },
            secondPolygon.Polygons.Single().Exterior);
    }

    [Fact]
    public void A7_ZoomBoundaryRendersBuildingOrFlatExtrusionAndHonorsHideFilter()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"openmaptiles":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"building","type":"fill","source":"openmaptiles","source-layer":"building","minzoom":13,"maxzoom":14,"paint":{"fill-color":"#ff0000","fill-opacity":0.4}},
              {"id":"building-3d","type":"fill-extrusion","source":"openmaptiles","source-layer":"building","minzoom":14,"filter":["all",["!has","hide_3d"]],"paint":{"fill-extrusion-color":"rgba(0,255,0,0.25)","fill-extrusion-opacity":0.4,"fill-extrusion-base":{"type":"identity","property":"render_min_height"},"fill-extrusion-height":{"type":"identity","property":"render_height"}}}
            ]}
            """);
        var bytes = MvtTileWithHide();
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(256, 256), 1);
        var renderer = new SkiaTileRenderer();
        // Test-only one-level child-tile half-scale placement: at camera z14,
        // the z15 child tile maps the canonical 4096 extent onto the 256-pixel gate.
        var tile = new TileId(15, 0, 0);
        var renderPlacement = new TilePlacement(tile, 0);
        var renderTileCenter = ViewportAtTileCenter(new SizeD(256, 256), tile, 14.0);
        var decoded = MvtDecoder.Decode(bytes);
        Assert.Equal(2, decoded.Layers[0].Features.Count);
        Assert.True(decoded.Layers[0].Features[1].Properties.TryGetValue("hide_3d", out var hideValue));
        Assert.True(hideValue.BoolValue);
        Assert.False(decoded.Layers[0].Features[0].Properties.ContainsKey("hide_3d"));
        using var prepared = renderer.PrepareTile("openmaptiles", tile, decoded, style, default);
        Assert.Single(Assert.Single(prepared.TypedDrawables, static drawable => drawable.Layer.Type == StyleLayerType.FillExtrusion).Batches.Single().Features);

        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, ViewportAtTileCenter(new SizeD(256, 256), renderPlacement.Tile, 13.99)))
        {
            renderer.DrawTile(frame, prepared, renderPlacement);
        }
        using (var image = surface.OwnedSurface!.Snapshot())
        using (var pixels = image.PeekPixels())
        {
            Assert.NotNull(pixels);
            var color = pixels!.GetPixelColor(64, 64);
            Assert.InRange(color.Alpha, 101, 103);
            Assert.Equal((byte)255, color.Red);
            Assert.Equal((byte)0, color.Green);
        }

        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, renderTileCenter))
        {
            renderer.DrawTile(frame, prepared, renderPlacement);
        }
        using (var image = surface.OwnedSurface!.Snapshot())
        using (var pixels = image.PeekPixels())
        {
            Assert.NotNull(pixels);
            var color = pixels!.GetPixelColor(64, 64);
            Assert.InRange(color.Alpha, 101, 103);
            Assert.Equal((byte)0, color.Red);
            Assert.Equal((byte)255, color.Green);
            var hidden = pixels.GetPixelColor(160, 160);
            Assert.Equal((byte)0, hidden.Alpha);
        }

        var controlStyle = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"openmaptiles\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        using var control = renderer.PrepareTile("openmaptiles", tile, decoded, controlStyle, default);
        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, renderTileCenter))
        {
            renderer.DrawTile(frame, control, renderPlacement);
        }
        using (var image = surface.OwnedSurface!.Snapshot())
        using (var pixels = image.PeekPixels())
        {
            Assert.NotNull(pixels);
            Assert.Equal((byte)0, pixels!.GetPixelColor(64, 64).Alpha);
            Assert.Equal((byte)0, pixels.GetPixelColor(160, 160).Alpha);
        }
    }

    [Fact]
    public void A8_OverzoomKeepsZ14TileAndScalesTheSameBuildingByCameraZoom()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"openmaptiles":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"building-3d","type":"fill-extrusion","source":"openmaptiles","source-layer":"building","filter":["!has","hide_3d"],"paint":{"fill-extrusion-color":"#00ff00","fill-extrusion-opacity":1}}
            ]}
            """);
        var bytes = MvtTileWithHide();
        var tile = new TileId(14, 0, 0);
        var placement = new TilePlacement(tile, 0);
        var decoded = MvtDecoder.Decode(bytes);
        var geometry = Assert.IsType<MvtPolygonGeometry>(decoded.Layers[0].Features[0].Geometry);
        Assert.Equal(4, geometry.Polygons.Single().Exterior.Count);

        // Keep the camera over the first building so both the native and
        // overzoomed views inspect the exact same z14 tile and geometry.
        var center = TileGrid.TileLocalToWorld(
            new TileLocalPoint(1024, 1024),
            new TileGeometryContext(placement, decoded.Layers[0].Extent));
        var lowViewport = new ViewportSnapshot(
            new CameraState(center, 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(1024, 1024), 1));
        var highViewport = new ViewportSnapshot(
            new CameraState(center, 16, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(1024, 1024), 1));

        // A 1024px raster keeps the 4x overzoomed square away from every clip
        // edge. This makes the raster measurement about the same geometry,
        // rather than about viewport clipping; 5x/6x mutations remain visible.
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(1024, 1024), 1);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("openmaptiles", tile, decoded, style, default);
        Assert.Equal(tile, prepared.Key.Tile);
        Assert.Single(Assert.Single(prepared.TypedDrawables).Batches.Single().Features);

        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, lowViewport))
        {
            renderer.DrawTile(frame, prepared, placement);
        }

        RasterMetrics lowMetrics;
        SKColor lowCenterColor;
        using (var image = surface.OwnedSurface!.Snapshot())
        {
            lowMetrics = MeasureNonTransparentPixels(image);
            lowCenterColor = ReadPixel(image, 512, 512);
        }

        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, highViewport))
        {
            renderer.DrawTile(frame, prepared, placement);
        }

        RasterMetrics highMetrics;
        SKColor highCenterColor;
        using (var image = surface.OwnedSurface!.Snapshot())
        {
            highMetrics = MeasureNonTransparentPixels(image);
            highCenterColor = ReadPixel(image, 512, 512);
        }

        Assert.InRange(lowCenterColor.Alpha, 254, 255);
        Assert.Equal((byte)0, lowCenterColor.Red);
        Assert.Equal((byte)255, lowCenterColor.Green);
        Assert.Equal((byte)0, lowCenterColor.Blue);
        Assert.InRange(highCenterColor.Alpha, 254, 255);
        Assert.Equal((byte)0, highCenterColor.Red);
        Assert.Equal((byte)255, highCenterColor.Green);
        Assert.Equal((byte)0, highCenterColor.Blue);
        Assert.InRange(lowMetrics.CenterX, 511.0, 513.0);
        Assert.InRange(lowMetrics.CenterY, 511.0, 513.0);
        Assert.InRange(highMetrics.CenterX, 511.0, 513.0);
        Assert.InRange(highMetrics.CenterY, 511.0, 513.0);
        Assert.True(highMetrics.MinX > 0 && highMetrics.MinY > 0
                    && highMetrics.MaxX < 1023 && highMetrics.MaxY < 1023,
            $"4x footprint must retain an all-around margin: "
            + $"[{highMetrics.MinX},{highMetrics.MinY}]..[{highMetrics.MaxX},{highMetrics.MaxY}]");
        Assert.InRange(Math.Abs(highMetrics.CenterX - lowMetrics.CenterX), 0.0, 1.0);
        Assert.InRange(Math.Abs(highMetrics.CenterY - lowMetrics.CenterY), 0.0, 1.0);
        Assert.InRange((double)highMetrics.Width / lowMetrics.Width, 3.8, 4.2);
        Assert.InRange((double)highMetrics.Height / lowMetrics.Height, 3.8, 4.2);
        Assert.InRange((double)highMetrics.Count / lowMetrics.Count, 14.0, 18.0);
        Assert.True(lowMetrics.Count > 0);
        Assert.True(highMetrics.Count > lowMetrics.Count);
        Assert.Equal(bytes, MvtTileWithHide());
    }

    private readonly record struct RasterMetrics(
        int MinX,
        int MinY,
        int MaxX,
        int MaxY,
        int Count)
    {
        internal int Width => MaxX - MinX + 1;
        internal int Height => MaxY - MinY + 1;
        internal double CenterX => (MinX + MaxX) / 2.0;
        internal double CenterY => (MinY + MaxY) / 2.0;
    }

    private static RasterMetrics MeasureNonTransparentPixels(SKImage image)
    {
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var minX = image.Width;
        var minY = image.Height;
        var maxX = -1;
        var maxY = -1;
        var count = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                if (pixels!.GetPixelColor(x, y).Alpha == 0)
                {
                    continue;
                }

                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
                count++;
            }
        }

        Assert.True(count > 0, "the extrusion must paint at least one non-transparent pixel");
        return new RasterMetrics(minX, minY, maxX, maxY, count);
    }

    private static SKColor ReadPixel(SKImage image, int x, int y)
    {
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        return pixels!.GetPixelColor(x, y);
    }

    private static string Style(string layer) => $"{{\"version\":8,\"sources\":{{\"s\":{{\"type\":\"vector\",\"url\":\"x\"}}}},\"layers\":[{{{layer}}}]}}";

    private static ViewportSnapshot ViewportAtTileCenter(SizeD size, TileId tile, double zoom)
    {
        var span = 2.0 * WebMercator.WorldExtentMeters / TileId.TileCount(tile.Z);
        var center = new WorldXY(
            -WebMercator.WorldExtentMeters + span / 2.0,
            WebMercator.WorldExtentMeters - span / 2.0);
        return new ViewportSnapshot(
            new CameraState(center, zoom, 0, Insets.Zero),
            new ViewportMetrics(size, 1));
    }

    private static DecodedVectorTile PolygonTile() => new([
        new DecodedLayer("building", 2, 512, [new DecodedFeature(null, new MvtPolygonGeometry([
            new MvtPolygon([new TileLocalPoint(64, 64), new TileLocalPoint(448, 64), new TileLocalPoint(448, 448), new TileLocalPoint(64, 448)], MvtPolygon.NoHoles)]), new Dictionary<string, MvtValue>())])]);

    private static byte[] MvtTileWithHide()
    {
        var layer = new List<byte>();
        Tag(layer, 1, 2); Bytes(layer, Encoding.UTF8.GetBytes("building"));
        Tag(layer, 3, 2); Bytes(layer, Encoding.UTF8.GetBytes("hide_3d"));
        Tag(layer, 4, 2); Bytes(layer, Value(false));
        Tag(layer, 4, 2); Bytes(layer, Value(true));
        Tag(layer, 2, 2); Bytes(layer, FeatureWithTags(1, [], [MoveTo(1), ZigZag(512), ZigZag(512), LineTo(3), ZigZag(1024), 0, 0, ZigZag(1024), ZigZag(-1024), 0, ClosePath()]));
        Tag(layer, 2, 2); Bytes(layer, FeatureWithTags(2, [0, 1], [MoveTo(1), ZigZag(2048), ZigZag(2048), LineTo(3), ZigZag(1024), 0, 0, ZigZag(1024), ZigZag(-1024), 0, ClosePath()]));
        Tag(layer, 5, 0); Varint(layer, 4096); Tag(layer, 15, 0); Varint(layer, 2);
        var tile = new List<byte>(); Tag(tile, 3, 2); Bytes(tile, layer.ToArray()); return tile.ToArray();
    }

    private static byte[] Value(bool value)
    {
        var result = new List<byte>();
        Tag(result, 7, 0); Varint(result, value ? 1u : 0u); return result.ToArray();
    }

    private static byte[] FeatureWithTags(ulong id, uint[] tags, uint[] geometry)
    {
        var feature = new List<byte>();
        Tag(feature, 1, 0); Varint(feature, (uint)id);
        Tag(feature, 2, 2); var packedTags = new List<byte>(); foreach (var tag in tags) Varint(packedTags, tag); Bytes(feature, packedTags.ToArray());
        Tag(feature, 3, 0); Varint(feature, 3); Tag(feature, 4, 2); var packed = new List<byte>(); foreach (var value in geometry) Varint(packed, value); Bytes(feature, packed.ToArray());
        return feature.ToArray();
    }

    private static uint MoveTo(uint count) => (count << 3) | 1;
    private static uint LineTo(uint count) => (count << 3) | 2;
    private static uint ClosePath() => (1u << 3) | 7;
    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));
    private static void Tag(List<byte> output, int field, int wireType) => Varint(output, (uint)((field << 3) | wireType));
    private static void Bytes(List<byte> output, byte[] value) { Varint(output, (uint)value.Length); output.AddRange(value); }
    private static void Varint(List<byte> output, uint value) { while (value >= 0x80) { output.Add((byte)(value | 0x80)); value >>= 7; } output.Add((byte)value); }
}
