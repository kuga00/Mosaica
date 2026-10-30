using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class VerticalSliceTests
{
    [Theory]
    [InlineData("")]
    [InlineData(",\"line-gap-width\":0")]
    public void ZeroGapRoadBodyCoversCasingButPreservesItsEdges(string gap)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"casing","type":"line","source":"s","source-layer":"roads",
             "paint":{"line-color":"#ff0000","line-width":10}},
            {"id":"body","type":"line","source":"s","source-layer":"roads",
             "paint":{"line-color":"#ffffff","line-width":4 GAP}}]}
            """.Replace(" GAP", gap));
        Assert.Equal(2, style.Layers.Count);
        Assert.Empty(style.Diagnostics);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(200, 256, 312, 256), style, default);
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64))))
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        using var image = surface.OwnedSurface!.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        Assert.Equal(SKColors.White, bitmap.GetPixel(32, 32));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(32, 35));
        Assert.Equal(0, bitmap.GetPixel(32, 40).Alpha);
    }

    [Fact]
    public void DecodedMvtLineRendersNonBackgroundPixelsToOffscreenSurface()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"roads","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-color":"#ff0000","line-width":4}}]}
            """);
        var decoded = MvtDecoder.Decode(MvtTile(
            "roads",
            512,
            MvtFeature(2, [MoveTo(1), ZigZag(200), ZigZag(200), LineTo(1), ZigZag(100), ZigZag(100)])));

        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0), decoded, style, default);
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.True(pixels!.GetPixelAlpha(32, 32) > 0);
    }

    [Fact]
    public void DecodedMvtPolygonRendersFilledCenterPixelToOffscreenSurface()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#00ff00","fill-opacity":1}}]}
            """);
        var decoded = MvtDecoder.Decode(MvtTile(
            "land",
            512,
            MvtFeature(
                3,
                [
                    MoveTo(1), ZigZag(200), ZigZag(200),
                    LineTo(3), ZigZag(112), ZigZag(0), ZigZag(0), ZigZag(112), ZigZag(-112), ZigZag(0),
                    ClosePath(),
                ])));

        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0), decoded, style, default);
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.True(pixels!.GetPixelAlpha(32, 32) > 0);
    }

    [Fact]
    public void DecodedMvtPolygonHoleLeavesBackgroundAtHoleCenter()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#00ff00","fill-opacity":1}}]}
            """);
        var decoded = MvtDecoder.Decode(MvtTile(
            "land",
            512,
            MvtFeature(
                3,
                [
                    MoveTo(1), ZigZag(128), ZigZag(128),
                    LineTo(3), ZigZag(256), ZigZag(0), ZigZag(0), ZigZag(256), ZigZag(-256), ZigZag(0),
                    ClosePath(),
                    MoveTo(1), ZigZag(64), ZigZag(-192),
                    LineTo(3), ZigZag(0), ZigZag(128), ZigZag(128), ZigZag(0), ZigZag(0), ZigZag(-128),
                    ClosePath(),
                ])));
        var polygonGeometry = Assert.IsType<MvtPolygonGeometry>(decoded.Layers[0].Features[0].Geometry);
        Assert.Single(polygonGeometry.Polygons);
        Assert.Single(polygonGeometry.Polygons[0].Holes);

        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new TileId(0, 0, 0), decoded, style, default);
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(64, 64)));
        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.Equal(0, pixels!.GetPixelAlpha(32, 32));
    }

    [Fact]
    public void SameWindingInnerRingDecodesAsSecondPolygonAndBothAreasRender()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#00ff00"}}]}
            """);
        var decoded = MvtDecoder.Decode(MvtTile(
            "land",
            512,
            MvtFeature(
                3,
                [
                    MoveTo(1), ZigZag(220), ZigZag(220),
                    LineTo(3), ZigZag(40), ZigZag(0), ZigZag(0), ZigZag(40), ZigZag(-40), ZigZag(0),
                    ClosePath(),
                    MoveTo(1), ZigZag(30), ZigZag(-30),
                    LineTo(3), ZigZag(40), ZigZag(0), ZigZag(0), ZigZag(40), ZigZag(-40), ZigZag(0),
                    ClosePath(),
                ])));
        var geometry = Assert.IsType<MvtPolygonGeometry>(decoded.Layers[0].Features[0].Geometry);
        Assert.Equal(2, geometry.Polygons.Count);
        Assert.All(geometry.Polygons, polygon => Assert.Empty(polygon.Holes));

        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            decoded,
            style,
            default);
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
        Assert.True(pixels!.GetPixelAlpha(6, 6) > 0);
        Assert.True(pixels.GetPixelAlpha(56, 16) > 0);
        Assert.True(pixels.GetPixelAlpha(31, 16) > 0);
    }

    private static byte[] MvtTile(string layerName, uint extent, params byte[][] features)
    {
        var layer = new List<byte>();
        Tag(layer, 1, 2);
        Bytes(layer, System.Text.Encoding.UTF8.GetBytes(layerName));
        foreach (var feature in features)
        {
            Tag(layer, 2, 2);
            Bytes(layer, feature);
        }

        Tag(layer, 5, 0);
        Varint(layer, extent);
        Tag(layer, 15, 0);
        Varint(layer, 2);

        var tile = new List<byte>();
        Tag(tile, 3, 2);
        Bytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static byte[] MvtFeature(uint geometryType, uint[] geometry)
    {
        var feature = new List<byte>();
        Tag(feature, 3, 0);
        Varint(feature, geometryType);
        Tag(feature, 4, 2);
        var packed = new List<byte>();
        foreach (var value in geometry)
        {
            Varint(packed, value);
        }

        Bytes(feature, packed.ToArray());
        return feature.ToArray();
    }

    private static uint MoveTo(uint count) => (count << 3) | 1;
    private static uint LineTo(uint count) => (count << 3) | 2;
    private static uint ClosePath() => (1u << 3) | 7;
    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    private static void Tag(List<byte> output, int field, int wireType) => Varint(output, (uint)((field << 3) | wireType));

    private static void Bytes(List<byte> output, byte[] value)
    {
        Varint(output, (uint)value.Length);
        output.AddRange(value);
    }

    private static void Varint(List<byte> output, uint value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }

        output.Add((byte)value);
    }
}
