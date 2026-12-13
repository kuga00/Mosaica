using System.Text.Json;

namespace Mosaica.Style.Tests;

public sealed class MapExpressionTests
{
    [Theory]
    [InlineData("Latinかな漢字한글Кириллицаไทย", true)]
    [InlineData("مرحبا", false)]
    [InlineData("שלום", false)]
    [InlineData("दिल्ली", false)]
    [InlineData("Aក", false)]
    [InlineData("地名ع", false)]
    [InlineData("😀", true)]
    public void ScriptCheckWithoutRtlPlugin(string name, bool supported)
    {
        var node = StyleExpression.Parse(JsonSerializer.SerializeToElement(new[] { "is-supported-script", name }), "script");
        Assert.Equal("constant", node.Operation);
        Assert.Equal(supported, node.Literal);
    }

    [Theory]
    [InlineData("""["is-supported-script",123]""")]
    [InlineData("""["typeof",1,2]""")]
    [InlineData("""["length",null]""")]
    public void InvalidOperandsAreRejected(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<StyleCompileException>(() => StyleExpression.Parse(doc.RootElement, "test"));
    }

    private static CompiledStyle Symbol(string layout) =>
        StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"layout\":{\"text-field\":\"A\"," + layout + "}", "symbol"));

    [Theory]
    [InlineData(10.99, "Point")]
    [InlineData(11, "Line")]
    [InlineData(11.01, "Line")]
    [InlineData(13, "LineCenter")]
    public void PlacementStepMatchesDiscreteStops(double zoom, string expected)
    {
        var step = Assert.Single(Symbol(""" "symbol-placement":["step",["zoom"],"point",11,"line",13,"line-center"]""").Layers).Symbol!;
        var old = Assert.Single(Symbol(""" "symbol-placement":{"stops":[[0,"point"],[11,"line"],[13,"line-center"]]}""").Layers).Symbol!;
        var context = new StyleEvaluationContext(zoom, null);
        Assert.Equal(expected, step.Placement.Evaluate(context).Value.ToString());
        Assert.Equal(old.Placement.Evaluate(context).Value, step.Placement.Evaluate(context).Value);
    }

    [Theory]
    [InlineData(""" "symbol-placement":["step",["get","rank"],"point",11,"line"] """)]
    [InlineData(""" "symbol-placement":["step",["zoom"],"point",11,"bogus"] """)]
    [InlineData(""" "symbol-placement":["step",["zoom"],"point",11,"line",11,"point"] """)]
    [InlineData(""" "symbol-placement":["step",["zoom"],"point",11,["get","placement"]] """)]
    [InlineData(""" "text-padding":["step",["zoom"],2,11,["get","p"]] """)]
    [InlineData(""" "icon-padding":["get","p"] """)]
    [InlineData(""" "icon-padding":[1,2,3,4] """)]
    public void UnsupportedLayoutSkipsLayer(string layout) => Assert.Empty(Symbol(layout).Layers);

    [Theory]
    [InlineData("""["step",["zoom"],2,15.5,20]""", 20)]
    [InlineData("""["interpolate",["linear"],["zoom"],15,2,16,20]""", 11)]
    public void PaddingCurveIsNumeric(string curve, double middle)
    {
        var symbol = Assert.Single(Symbol($"\"text-padding\":{curve},\"icon-padding\":{curve}").Layers).Symbol!;
        foreach (var padding in new[] { symbol.TextPadding, symbol.IconPadding })
        {
            Assert.Equal(2, padding.Evaluate(new(15, null)).Value);
            Assert.Equal(middle, padding.Evaluate(new(15.5, null)).Value);
            Assert.Equal(20, padding.Evaluate(new(16, null)).Value);
        }
    }

    private static CompiledStyle Extrusion(string value) => StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
        ",\"paint\":{\"fill-extrusion-base\":" + value + ",\"fill-extrusion-height\":" + value + "}", "fill-extrusion"));

    [Fact]
    public void GetMapsToIdentity()
    {
        var model = Assert.Single(Extrusion("""["get","h"]""").Layers).FillExtrusion!;
        var old = Assert.Single(Extrusion("""{"type":"identity","property":"h"}""").Layers).FillExtrusion!;
        Assert.True(model.Base.IsIdentity && model.Height.IsIdentity);
        Assert.Equal(old.Base.Property, model.Base.Property);
        Assert.Equal(old.Height.Property, model.Height.Property);
    }

    [Theory]
    [InlineData("""["get"," "]""")]
    [InlineData("""["get",["get","x"]]""")]
    [InlineData("""["get","x",["literal",{}]]""")]
    public void ComplexOrBlankHeightIsNotAccepted(string value) => Assert.Empty(Extrusion(value).Layers);
}
