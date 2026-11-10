using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class MaskedRoundStrokeTests
{
    private const string Round = "\"line-join\":\"round\",\"line-round-limit\":1.57";
    private static TileLocalPoint[] Sharp => [new(96, 192), new(256, 256), new(96, 320)];

    [Theory]
    [InlineData(0, 251, 260)]
    [InlineData(12, 247, 264)]
    public void StraightDashesMaskBothSidesAndPreserveTheBackground(int gap, int top, int bottom)
    {
        using var image = Render($"\"line-width\":10,\"line-gap-width\":{gap},\"line-dasharray\":[5,5]",
            [Feature([[new(100, 256), new(400, 256)]])], background: SKColors.Blue);
        Assert.Equal(SKColors.Red, image.GetPixel(125, top));
        Assert.Equal(SKColors.Red, image.GetPixel(125, bottom));
        Assert.Equal(SKColors.Blue, image.GetPixel(175, top));
        Assert.Equal(SKColors.Blue, image.GetPixel(175, bottom));
        Assert.Equal(gap > 0 ? SKColors.Blue : SKColors.Red, image.GetPixel(125, 256));
    }

    [Theory]
    [InlineData(0, 40, 274)]
    [InlineData(12, 8, 268)]
    public void SharpCornerCirclesAreMaskedInDashGaps(int gap, int width, int outsideX)
    {
        var feature = Feature([Sharp]);
        using var blank = Render($"\"line-width\":{width},\"line-gap-width\":{gap},\"line-dasharray\":[1,50]", [feature]);
        Assert.Equal(0, blank.GetPixel(outsideX, 256).Alpha);
        using var ink = Render($"\"line-width\":{width},\"line-gap-width\":{gap},\"line-dasharray\":[100,50]", [feature]);
        Assert.Equal(SKColors.Red, ink.GetPixel(outsideX, 256));
        Assert.Equal(gap > 0 ? 0 : 255, ink.GetPixel(256, 256).Alpha);
    }

    [Fact]
    public void NearCornerDashBoundaryKeepsInkAndGapsAwayFromTheJoin()
    {
        using var image = Render("\"line-width\":4,\"line-dasharray\":[40,40]",
            [Feature([[new(80, 256), new(256, 256), new(100, 290)]])]);
        // The dash ends 16 px before the turn. Observe away from both the
        // approximate cut at the corner and the nearby returning arm.
        Assert.Equal(SKColors.Red, image.GetPixel(224, 256));
        Assert.Equal(0, image.GetPixel(246, 256).Alpha);
    }

    [Theory]
    [InlineData(1, 255)]
    [InlineData(0.5, 128)]
    public void SolidRoundedBandUsesFullRadiusAndErasesInnerCircle(double opacity, int alpha)
    {
        using var image = Render(FormattableString.Invariant(
            $"\"line-width\":8,\"line-gap-width\":12,\"line-opacity\":{opacity}"), [Feature([Sharp])]);
        Assert.InRange(image.GetPixel(268, 256).Alpha, alpha - 1, alpha);
        Assert.InRange(image.GetPixel(176, 215).Alpha, alpha - 1, alpha);
        Assert.Equal(0, image.GetPixel(260, 256).Alpha); // Outside the inner bevel, inside its circle.
        Assert.Equal(0, image.GetPixel(271, 256).Alpha);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void APartCannotUseItsNeighborsRoundJoinVertices(int offset)
    {
        TileLocalPoint[] straight = [new(252, 200), new(252, 310)];
        var paint = $"\"line-width\":8,\"line-gap-width\":12,\"line-offset\":{offset}";
        using var combined = Render(paint, [Feature([Sharp, straight])]);
        using var separate = Render(paint, [Feature([Sharp]), Feature([straight])]);
        Assert.Equal(separate.Pixels, combined.Pixels);
    }

    [Fact]
    public void ClosedContourKeepsItsFirstVertexRoundJoin()
    {
        var polygon = new DecodedFeature(null, new MvtPolygonGeometry([
            new MvtPolygon([new(256, 256), new(96, 192), new(32, 220), new(32, 292), new(96, 320)], [])]),
            new Dictionary<string, MvtValue>());
        using var image = Render("\"line-width\":8,\"line-gap-width\":12", [polygon]);
        Assert.Equal(SKColors.Red, image.GetPixel(268, 256));
        Assert.Equal(0, image.GetPixel(260, 256).Alpha);
    }

    [Fact]
    public void CompositeGapChangesBandAtFractionalZoomWithoutChangingTheDashPeriod()
    {
        const string expression = """
            ["let","w",["get","width"],["interpolate",["exponential",2],["zoom"],0,2,1,["var","w"]]]
            """;
        var feature = Feature([[new(100, 256), new(400, 256)]]);
        foreach (var zoom in new[] { 0.25, 0.75 })
        {
            var gap = 2 + 10 * (Math.Pow(2, zoom) - 1);
            using var actual = Render($"\"line-width\":1,\"line-gap-width\":{expression},\"line-dasharray\":[5,5]", [feature], zoom);
            using var expected = Render(FormattableString.Invariant(
                $"\"line-width\":1,\"line-gap-width\":{gap},\"line-dasharray\":[5,5]"), [feature], zoom);
            Assert.Equal(expected.Pixels, actual.Pixels);
        }
    }

    private static DecodedFeature Feature(TileLocalPoint[][] parts) => new(null, new MvtLineGeometry(parts),
        new Dictionary<string, MvtValue> { ["width"] = MvtValue.FromDouble(12) });

    private static SKBitmap Render(string paint, DecodedFeature[] features, double zoom = 0, SKColor? background = null)
    {
        var style = StyleCompiler.Compile($$$"""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"road","type":"line","source":"s","source-layer":"roads","layout":{ {{{Round}}} },
             "paint":{"line-color":"#ff0000",{{{paint}}}}}]}
            """);
        Assert.Empty(style.Diagnostics);
        var renderer = new SkiaTileRenderer();
        var size = new SizeD(512, 512);
        using var tile = renderer.PrepareTile("s", new(0, 0, 0),
            new DecodedVectorTile([new DecodedLayer("roads", 2, 512, features)]), style, default);
        using var surface = SkiaRenderSurface.CreateOwned(size, 1);
        surface.Canvas.Clear(background ?? SKColors.Transparent);
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(size, zoom)))
            renderer.DrawTile(frame, tile, new TilePlacement(tile.Key.Tile, 0));
        using var image = surface.OwnedSurface!.Snapshot();
        return SKBitmap.FromImage(image);
    }
}
