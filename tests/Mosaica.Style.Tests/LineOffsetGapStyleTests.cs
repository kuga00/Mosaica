using Mosaica.Core.Mvt;

namespace Mosaica.Style.Tests;

public sealed class LineOffsetGapStyleTests
{
    [Theory]
    [InlineData("2")]
    [InlineData("{\"stops\":[[0,0],[20,4]]}")]
    [InlineData("[\"literal\",0]")]
    [InlineData("[\"get\",\"distance\"]")]
    [InlineData("[\"interpolate\",[\"linear\"],[\"zoom\"],0,2,1,10]")]
    [InlineData("[\"interpolate\",[\"exponential\",2],[\"zoom\"],0,[\"get\",\"distance\"],1,[\"*\",5,[\"get\",\"distance\"]]]")]
    public void SupportedPaintsAreAccepted(string value)
    {
        var style = Compile($"\"line-offset\":{value},\"line-gap-width\":{value}");
        Assert.Single(style.Layers);
        Assert.Empty(style.Diagnostics);
    }

    [Theory]
    [InlineData("line-offset", "1e400")]
    [InlineData("line-gap-width", "1e400")]
    [InlineData("line-gap-width", "-1")]
    public void InvalidDistancesSkipLayer(string property, string value)
    {
        var style = Compile($"\"{property}\":{value}");
        Assert.Empty(style.Layers);
        Assert.Equal($"layers[0].paint.{property}", Assert.Single(style.Diagnostics).JsonPath);
    }

    [Theory]
    [InlineData("\"line-offset\":1,\"line-dasharray\":[1,1]", "", "line-offset")]
    [InlineData("\"line-offset\":[\"get\",\"distance\"],\"line-dasharray\":[1,1]", "", "line-offset")]
    [InlineData("\"line-gap-width\":2", "\"line-cap\":\"square\"", "line-gap-width")]
    [InlineData("\"line-gap-width\":2", "\"line-cap\":\"round\"", "line-gap-width")]
    [InlineData("\"line-gap-width\":2", "\"line-join\":\"round\",\"line-round-limit\":1.57,\"line-cap\":\"round\"", "line-gap-width")]
    [InlineData("\"line-dasharray\":[5,5]", "\"line-join\":\"round\",\"line-round-limit\":1.57,\"line-cap\":\"square\"", "line-round-limit")]
    [InlineData("\"line-dasharray\":[5,5]", "\"line-join\":\"round\",\"line-round-limit\":1.57,\"line-cap\":\"round\"", "line-round-limit")]
    public void UnsupportedCombinationsRemainSkipped(string paint, string layout, string property)
    {
        var style = Compile(paint, layout);
        Assert.Empty(style.Layers);
        Assert.EndsWith(property, Assert.Single(style.Diagnostics).JsonPath);
    }

    [Fact]
    public void ExplicitZeroRetainsExistingCapAndDashCombinations()
    {
        var style = Compile("\"line-offset\":0,\"line-gap-width\":0,\"line-dasharray\":[1,1]", "\"line-cap\":\"square\"");
        Assert.Single(style.Layers);
        Assert.Empty(style.Diagnostics);
    }

    [Fact]
    public void DataDistancesAreBoundOnceAndNegativeGapIsClamped()
    {
        var layer = Assert.Single(Compile("\"line-offset\":[\"get\",\"offset\"],\"line-gap-width\":[\"get\",\"gap\"]").Layers);
        var properties = new Dictionary<string, MvtValue> { ["offset"] = MvtValue.FromDouble(-2), ["gap"] = MvtValue.FromDouble(-3) };
        var bound = layer.BindFeaturePaint(StyleTestData.Feature(MvtGeometryKind.LineString, properties))!;
        properties["offset"] = MvtValue.FromDouble(9);
        properties["gap"] = MvtValue.FromDouble(9);
        Assert.Equal(-2, bound.Offset(0, 12.25, 12));
        Assert.Equal(0, bound.GapWidth(0, 12.25, 12));
        Assert.Equal(ExpressionClass.Data, layer.PaintClass);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CameraAndCompositeDistancesInterpolateAtDisplayZoom(bool composite)
    {
        var low = composite ? "[\"get\",\"distance\"]" : "2";
        var high = composite ? "[\"*\",5,[\"get\",\"distance\"]]" : "10";
        var expression = $"[\"interpolate\",[\"linear\"],[\"zoom\"],0,{low},1,{high}]";
        var layer = Assert.Single(Compile($"\"line-offset\":{expression},\"line-gap-width\":{expression}").Layers);
        var feature = StyleTestData.Feature(MvtGeometryKind.LineString, new Dictionary<string, MvtValue> { ["distance"] = MvtValue.FromDouble(2) });
        if (composite)
        {
            var bound = layer.BindFeaturePaint(feature)!;
            Assert.Equal(4, bound.Offset(0, 0.25, 0));
            Assert.Equal(8, bound.GapWidth(0, 0.75, 0));
        }
        else
        {
            Assert.Equal(4, layer.EvaluateLine(new(0.25, null)).Value.Offset);
            Assert.Equal(8, layer.EvaluateLine(new(0.75, null)).Value.GapWidth);
        }
    }

    private static CompiledStyle Compile(string paint, string layout = "") => StyleCompiler.Compile($$$"""
        {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
        {"id":"line","type":"line","source":"s","source-layer":"features","layout":{ {{{layout}}} },"paint":{ {{{paint}}} }}]}
        """);
}
