using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class LineOffsetGapRenderingTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(10, 1)]
    [InlineData(0, 0.5)]
    public void CrossingPartsKeepTheirIndependentGapBands(double offset, double opacity)
    {
        var feature = new DecodedFeature(null, new MvtLineGeometry([
            [new(100,256),new(400,256)], [new(250,100),new(250,400)]]), new Dictionary<string, MvtValue>());
        using var image = Render(Style($"\"line-offset\":{offset},\"line-gap-width\":12,\"line-width\":4,\"line-opacity\":{opacity}"), [feature]);
        var band = image.GetPixel((int)(250 - offset), (int)(264 + offset));
        Assert.InRange(band.Alpha, opacity == 1 ? 255 : 127, opacity == 1 ? 255 : 128);
        // Both parts have ink here; each part contributes its own alpha.
        var crossing = image.GetPixel((int)(258 - offset), (int)(264 + offset));
        Assert.InRange(crossing.Alpha, opacity == 1 ? 255 : 191, opacity == 1 ? 255 : 192);
    }

    [Fact]
    public void UnrepresentableInnerGapFailsBeforeAnyCanvasChange()
    {
        var style = Style("\"line-gap-width\":[\"get\",\"gap\"],\"line-width\":4");
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        var renderer = new SkiaTileRenderer(diagnostics);
        using var prepared = Prepare(renderer, style, [Line([new(100,100),new(400,100)],gap:0),
            Line([new(100,256),new(400,256)],gap:1e-300)]);
        var canvas = new TestCanvasAdapter { DeviceClipBounds = new SKRectI(0, 0, 512, 512) };
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(512, 512), new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(512, 512)));
        var before = canvas.Operations.ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0)));
        Assert.Equal(0, diagnostics.DrawSubmitCount);
        Assert.Equal(0, diagnostics.PaintCreateCount);
        Assert.Equal(before, canvas.Operations);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-2)]
    public void StraightOffsetUsesDirectedRightNormal(int offset)
    {
        using var image = Render(Style($"\"line-offset\":{offset},\"line-width\":2"), [Line([new(100, 200), new(400, 200)])]);
        Assert.Equal(SKColors.Red, image.GetPixel(250, 200 + offset));
        Assert.Equal(0, image.GetPixel(250, 200).Alpha);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(120)]
    public void OffsetCornerMatchesParallelSegmentIntersection(double degrees)
    {
        var angle = degrees * Math.PI / 180;
        TileLocalPoint[] points = [new(100, 200), new(200, 200), new(200 + 100 * Math.Cos(angle), 200 + 100 * Math.Sin(angle))];
        TileLocalPoint[] expected = [new(100,210),new(200-10*Math.Tan(angle/2),210),
            new(points[2].X-10*Math.Sin(angle),points[2].Y+10*Math.Cos(angle))];
        using var actual = Render(Style("\"line-offset\":10,\"line-width\":4"), [Line(points)]);
        using var reference = Render(Style("\"line-width\":4"), [Line(expected)]);
        Assert.InRange(actual.Pixels.Zip(reference.Pixels).Count(pair => Math.Abs(pair.First.Alpha - pair.Second.Alpha) > 2), 0, 4);
    }

    [Fact]
    public void SharpOffsetNormalIsCappedAndCacheReusesOnlyLatestPair()
    {
        var angle = 150 * Math.PI / 180;
        var geometry = new MvtLineGeometry([[new(100, 200), new(200, 200), new(200 + 100 * Math.Cos(angle), 200 + 100 * Math.Sin(angle))]]);
        using var offsets = new SkiaOffsetLineGeometry(geometry, null);
        SKPath first;
        using (var lease = offsets.Acquire(10, 1)!)
        {
            first = Assert.Single(lease.Paths);
            var corner = first.Points[1];
            Assert.Equal(200 - 20 * Math.Sin(angle / 2), corner.X, 4);
            Assert.Equal(200 + 20 * Math.Cos(angle / 2), corner.Y, 4);
        }
        using (var lease = offsets.Acquire(10, 1)!) Assert.Same(first, Assert.Single(lease.Paths));
        using (var lease = offsets.Acquire(10, 2)!) Assert.NotSame(first, Assert.Single(lease.Paths));
        Assert.Equal(IntPtr.Zero, first.Handle);
    }

    [Fact]
    public void PreparedTileReleasesItsCachedShiftedPath()
    {
        var renderer = new SkiaTileRenderer();
        var prepared = Prepare(renderer, Style("\"line-offset\":2,\"line-width\":2"), [Line([new(100, 200), new(400, 200)])]);
        var feature = Assert.Single(Assert.Single(Assert.Single(prepared.TypedDrawables).Batches).Features);
        SKPath path;
        using (var lease = feature.OffsetGeometry!.Acquire(2, 1)!) path = Assert.Single(lease.Paths);
        prepared.Dispose();
        Assert.Equal(IntPtr.Zero, path.Handle);
    }

    [Fact]
    public void GapHasCorrectWidthAndPreservesCenterAndButtEndpoint()
    {
        using var image = Render(Style("\"line-gap-width\":3,\"line-width\":1"), [Line([new(100, 256.5), new(400, 256.5)])], SKColors.Blue);
        Assert.Equal(SKColors.Red, image.GetPixel(250, 254));
        Assert.Equal(SKColors.Red, image.GetPixel(250, 258));
        foreach (var x in new[] { 100, 250, 399 })
            foreach (var y in new[] { 255, 256, 257 }) Assert.Equal(SKColors.Blue, image.GetPixel(x, y));
        Assert.Equal(SKColors.Blue, image.GetPixel(250, 253));
        Assert.Equal(SKColors.Blue, image.GetPixel(250, 259));
    }

    [Fact]
    public void GapOpacityAppliesOnceWithoutErasingUnderlyingMap()
    {
        using var image = Render(Style("\"line-gap-width\":12,\"line-width\":4,\"line-opacity\":0.5"),
            [Line([new(100, 256), new(400, 256)])], SKColors.Blue);
        var color = image.GetPixel(250, 248);
        Assert.InRange(color.Red, 126, 128);
        Assert.InRange(color.Blue, 126, 128);
        Assert.Equal(255, color.Alpha);
        Assert.Equal(SKColors.Blue, image.GetPixel(250, 256));
    }

    [Fact]
    public void GapDashesRetainOriginalWidthAndSynchronizedPhase()
    {
        using var image = Render(Style("\"line-gap-width\":2,\"line-width\":2,\"line-dasharray\":[0.5,15]"),
            [Line([new(100, 256), new(450, 256)])]);
        foreach (var x in new[] { 100, 131, 162 })
        {
            Assert.True(image.GetPixel(x, 254).Alpha > 200);
            Assert.True(image.GetPixel(x, 258).Alpha > 200);
            Assert.Equal(0, image.GetPixel(x, 256).Alpha);
        }
        foreach (var x in new[] { 105, 120, 140, 150 })
        {
            Assert.Equal(0, image.GetPixel(x, 254).Alpha);
            Assert.Equal(0, image.GetPixel(x, 258).Alpha);
        }
    }

    [Fact]
    public void DataOffsetAndGapAreFeatureSpecificAndZeroIsUnchanged()
    {
        var first = Line([new(100, 160), new(400, 160)], 2, 12);
        var second = Line([new(100, 320), new(400, 320)], 0, 0);
        using var image = Render(Style("\"line-offset\":[\"get\",\"offset\"],\"line-gap-width\":[\"get\",\"gap\"],\"line-width\":4"), [first, second]);
        Assert.Equal(SKColors.Red, image.GetPixel(250, 154));
        Assert.Equal(0, image.GetPixel(250, 162).Alpha);
        using var reference = Render(Style("\"line-width\":4"), [second]);
        for (var y = 300; y < 340; y++) for (var x = 90; x < 410; x++) Assert.Equal(reference.GetPixel(x, y), image.GetPixel(x, y));
    }

    [Fact]
    public void NegativeDataGapIsClampedAndDrawsOrdinaryLine()
    {
        var feature = Line([new(100, 256), new(400, 256)], gap: -4);
        var style = Style("\"line-gap-width\":[\"get\",\"gap\"],\"line-width\":4");
        using var actual = Render(style, [feature]);
        using var reference = Render(Style("\"line-width\":4"), [feature]);
        Assert.Equal(reference.Pixels, actual.Pixels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FractionalZoomChangesOffsetAndGap(bool composite)
    {
        var low = composite ? "[\"get\",\"offset\"]" : "2";
        var high = composite ? "[\"*\",5,[\"get\",\"offset\"]]" : "10";
        var expression = $"[\"interpolate\",[\"linear\"],[\"zoom\"],0,{low},1,{high}]";
        var style = Style($"\"line-offset\":{expression},\"line-gap-width\":{expression},\"line-width\":2");
        var renderer = new SkiaTileRenderer();
        using var prepared = Prepare(renderer, style, [Line([new(100, 256), new(400, 256)], 2)]);
        foreach (var zoom in new[] { 0.25, 0.75 })
        {
            using var actual = Draw(renderer, prepared, zoom);
            var value = 2 + 8 * zoom;
            using var expected = Render(Style($"\"line-offset\":{value},\"line-gap-width\":{value},\"line-width\":2"),
                [Line([new(100, 256), new(400, 256)])], zoom: zoom);
            Assert.Equal(expected.Pixels, actual.Pixels);
        }
    }

    [Fact]
    public void GapLayerBoundsIncludeShiftAndWholeBand()
    {
        using var image = Render(Style("\"line-offset\":30,\"line-gap-width\":80,\"line-width\":4"),
            [Line([new(100, 220), new(400, 220)])]);
        Assert.Equal(SKColors.Red, image.GetPixel(250, 208));
        Assert.Equal(SKColors.Red, image.GetPixel(250, 292));
        Assert.Equal(0, image.GetPixel(250, 250).Alpha);
    }

    [Fact]
    public void PolygonExteriorAndHoleFollowTheirDirectedNormals()
    {
        TileLocalPoint[] exterior = [new(100, 100), new(400, 100), new(400, 400), new(100, 400)];
        TileLocalPoint[] hole = [new(200, 200), new(200, 300), new(300, 300), new(300, 200)];
        var feature = new DecodedFeature(null, new MvtPolygonGeometry([new MvtPolygon(exterior, [hole])]), new Dictionary<string, MvtValue>());
        using var image = Render(Style("\"line-offset\":10,\"line-width\":2"), [feature]);
        Assert.Equal(SKColors.Red, image.GetPixel(250, 110));
        Assert.Equal(SKColors.Red, image.GetPixel(190, 250));
        Assert.Equal(0, image.GetPixel(250, 100).Alpha);
        Assert.Equal(0, image.GetPixel(200, 250).Alpha);
    }

    private static CompiledStyle Style(string paint) => StyleCompiler.Compile($$$"""
        {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
        {"id":"line","type":"line","source":"s","source-layer":"features","paint":{"line-color":"#ff0000",{{{paint}}}}}]}
        """);
    private static DecodedFeature Line(TileLocalPoint[] points, double offset = 0, double gap = 0) => new(null,
        new MvtLineGeometry([points]), new Dictionary<string, MvtValue> { ["offset"] = MvtValue.FromDouble(offset), ["gap"] = MvtValue.FromDouble(gap) });
    private static SkiaPreparedTile Prepare(SkiaTileRenderer renderer, CompiledStyle style, DecodedFeature[] features)
    {
        Assert.Empty(style.Diagnostics);
        return renderer.PrepareTile("s", new(0, 0, 0), new DecodedVectorTile([new DecodedLayer("features", 2, 512, features)]), style, default);
    }
    private static SKBitmap Render(CompiledStyle style, DecodedFeature[] features, SKColor? background = null, double zoom = 0)
    {
        var renderer = new SkiaTileRenderer();
        using var prepared = Prepare(renderer, style, features);
        return Draw(renderer, prepared, zoom, background);
    }
    private static SKBitmap Draw(SkiaTileRenderer renderer, SkiaPreparedTile prepared, double zoom, SKColor? background = null)
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(512, 512), 1);
        surface.Canvas.Clear(background ?? SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(512, 512), zoom)))
            renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));
        using var image = surface.OwnedSurface!.Snapshot();
        return SKBitmap.FromImage(image);
    }
}
