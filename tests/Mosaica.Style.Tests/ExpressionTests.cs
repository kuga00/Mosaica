using System.Text.Json;
using Mosaica.Core.Mvt;

namespace Mosaica.Style.Tests;

public sealed class ExpressionTests
{
    public static IEnumerable<object[]> OracleCases()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "expression-oracle-26.4.4.json")));
        Assert.Equal("26.4.4", json.RootElement.GetProperty("version").GetString());
        foreach (var item in json.RootElement.GetProperty("cases").EnumerateArray())
            yield return [item.GetProperty("name").GetString()!, item.GetRawText()];
    }

    [Theory]
    [MemberData(nameof(OracleCases))]
    public void MatchesPinnedStyleSpec(string name, string record)
    {
        using var json = JsonDocument.Parse(record);
        var c = json.RootElement;
        var type = Enum.Parse<ExpressionType>(c.GetProperty("type").GetString()!, true);
        StyleExpression Parse()
        {
            var expression = StyleExpression.Parse(c.GetProperty("expression"), name, type);
            if (c.GetProperty("property").GetBoolean()) expression.ValidatePropertyZoom(name);
            return expression;
        }
        if (c.TryGetProperty("errors", out _)) { Assert.Throws<StyleCompileException>(Parse); return; }
        var properties = c.GetProperty("properties").EnumerateObject().ToDictionary(p => p.Name, p => Value(p.Value));
        var context = new StyleEvaluationContext(c.GetProperty("zoom").GetDouble(), StyleTestData.Feature(MvtGeometryKind.LineString, properties));
        object? actual;
        try { actual = Parse().Evaluate(context); }
        catch (ExpressionEvaluationException) { actual = Read(c.GetProperty("default")); }
        if (actual is null || actual is double n && double.IsNaN(n)) actual = Read(c.GetProperty("default"));
        if (actual is ExpressionColor color) actual = new object?[] {color.R, color.G, color.B, color.A};
        if (c.TryGetProperty("expectedNonFinite", out var nonFinite))
        {
            Assert.Equal("Infinity", nonFinite.GetString());
            Assert.Equal(double.PositiveInfinity, Assert.IsType<double>(actual));
            return;
        }
        Equal(c.GetProperty("expected"), actual);
    }

    [Theory]
    [InlineData(12, 1)]
    [InlineData(13, 2)]
    [InlineData(14, 3)]
    public void CameraPaintExpressionUsesExistingLayerEvaluation(double zoom, double expected)
    {
        var layer = Assert.Single(StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            """, "paint":{"line-width":["interpolate",["linear"],["zoom"],12,1,14,3]}""", "line")).Layers);
        Assert.Equal(ExpressionClass.Camera, layer.PaintClass);
        Assert.Equal(expected, layer.EvaluateLine(new(zoom, null)).Value.Width);
    }

    [Fact]
    public void MissingFeatureInCameraOnlyBranchUsesPropertyDefault()
    {
        // A non-numeric arithmetic result is handled by the property wrapper.
        var layer = Assert.Single(StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            """, "paint":{"line-width":["/",0,0]}""", "line")).Layers);
        Assert.Equal(1, layer.EvaluateLine(new(12, null)).Value.Width);
    }

    [Fact]
    public void FeatureDependentPaintExpressionsRemainUnsupported()
    {
        foreach (var value in new[] {"[\"get\",\"width\"]", "[\"interpolate\",[\"linear\"],[\"zoom\"],10,[\"get\",\"width\"],14,3]"})
            Assert.Equal(StyleErrorCode.Unsupported, Assert.Throws<StyleCompileException>(() =>
                StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
                    ",\"paint\":{\"line-width\":" + value + "}", "line"))).Code);
    }

    [Theory]
    [InlineData(10, 0, 0.25)]
    [InlineData(12, 128, 0.5)]
    [InlineData(14, 255, 0.75)]
    public void BackgroundExpressionsUseExistingDisplayEvaluation(double zoom, byte channel, double opacity)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{
            "background-color":["interpolate",["linear"],["zoom"],10,"#000000",14,"#ffffff"],
            "background-opacity":["interpolate",["linear"],["zoom"],10,0.25,14,0.75]}}]}
            """);
        Assert.Empty(style.Diagnostics);
        var paint = Assert.Single(style.EvaluateBackgrounds(zoom));
        Assert.Equal(channel, paint.Color.R);
        Assert.Equal(opacity, paint.Opacity, 8);
    }

    [Fact]
    public void PropertyAllowsLetCurveButRejectsZoomUsedAsArithmetic()
    {
        var good = """, "paint":{"line-width":["let","a",2,["interpolate",["linear"],["zoom"],10,["var","a"],14,10]]}""";
        Assert.Equal(6, Assert.Single(StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(good, "line")).Layers)
            .EvaluateLine(new(12, null)).Value.Width);
        var bad = """, "paint":{"line-width":["+",2,["zoom"]]}""";
        Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(bad, "line")));
    }

    [Fact]
    public void FilterUsesBucketZoomWithoutDiscardingAtParentAndDoesNotApplyPropertyZoomRule()
    {
        var layer = Assert.Single(StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            """, "filter":["all",[">=",["zoom"],15],["in",["get","kind"],["literal",["road","rail"]]]]""", "line")).Layers);
        var feature = StyleTestData.Feature(MvtGeometryKind.LineString, new Dictionary<string, MvtValue> { ["kind"] = MvtValue.FromString("road") });
        Assert.True(layer.MatchesForPreparation(feature));
        Assert.False(layer.MatchesAtBucketZoom(feature, 14));
        Assert.True(layer.MatchesAtBucketZoom(feature, 15));
        Assert.True(layer.MatchesAtBucketZoom(feature, 19));
        Assert.Throws<InvalidOperationException>(() => layer.Matches(feature));
    }

    [Theory]
    [InlineData("\"bad\"")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("1e400")]
    public void ExponentialBaseHasStructuredCompilerError(string value)
    {
        var error = Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            ",\"paint\":{\"line-width\":[\"interpolate\",[\"exponential\"," + value + "],[\"zoom\"],0,1,10,11]}", "line")));
        Assert.Equal(StyleErrorCode.InvalidValue, error.Code);
        Assert.Equal("layers[0].paint.line-width[1][1]", error.JsonPath);
    }

    [Theory]
    [InlineData("[\"all\",[\">=\",[\"get\",\"vt_railstate\"],\"橋・高架\"],[\"==\",[\"get\",\"vt_lvorder\"],4]]", true)]
    [InlineData("[\"==\",[\"get\",\"a\"],[\"get\",\"b\"]]", true)]
    [InlineData("[\"!=\",[\"get\",\"a\"],[\"get\",\"b\"]]", false)]
    [InlineData("[\"==\",[\"get\",\"absent\"],null]", true)]
    [InlineData("[\"!\",[\"get\",\"flag\"]]", true)]
    [InlineData("[\"!\",[\"in\",[\"get\",\"a\"],[\"get\",\"absent\"]]]", true)]
    [InlineData("[\"==\",[\"case\",[\"in\",[\"get\",\"a\"],[\"get\",\"absent\"]],7,8],8]", true)]
    [InlineData("[\"in\",1,\"123\"]", true)]
    [InlineData("[\"in\",null,\"null-value\"]", true)]
    [InlineData("[\"!\",[\"in\",1,false]]", true)]
    [InlineData("[\"!\",[\"in\",1,0]]", true)]
    [InlineData("[\"!\",[\"in\",1,null]]", true)]
    public void ExpressionFilterFormsReachTheTypedParser(string filter, bool expected)
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"filter\":" + filter, "line"));
        Assert.Empty(style.Diagnostics);
        var layer = Assert.Single(style.Layers);
        var properties = new Dictionary<string, MvtValue>
        {
            ["a"] = MvtValue.FromDouble(3), ["b"] = MvtValue.FromDouble(3), ["flag"] = MvtValue.FromBool(false),
            ["vt_railstate"] = MvtValue.FromString("橋・高架"), ["vt_lvorder"] = MvtValue.FromDouble(4)
        };
        Assert.Equal(expected, layer.Matches(StyleTestData.Feature(MvtGeometryKind.LineString, properties)));
        properties["b"] = MvtValue.FromDouble(9);
        properties["vt_lvorder"] = MvtValue.FromDouble(3);
        if (filter.StartsWith("[\"all\"", StringComparison.Ordinal) || filter == "[\"==\",[\"get\",\"a\"],[\"get\",\"b\"]]")
            Assert.False(layer.Matches(StyleTestData.Feature(MvtGeometryKind.LineString, properties)));
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(-1, 3)]
    [InlineData(1e300, 2)]
    public void InterpolationUpperEndpointReturnsTheDeclaredValueWithoutArithmetic(double exponentialBase, double zoom)
    {
        var baseJson = JsonSerializer.Serialize(exponentialBase);
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            ",\"paint\":{\"line-width\":[\"interpolate\",[\"exponential\"," + baseJson + "],[\"zoom\"],0,1,2,11]}", "line"));
        Assert.Empty(style.Diagnostics);
        Assert.Equal(11, Assert.Single(style.Layers).EvaluateLine(new(zoom, null)).Value.Width);
    }

    private static MvtValue Value(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => MvtValue.FromString(element.GetString()!),
        JsonValueKind.True or JsonValueKind.False => MvtValue.FromBool(element.GetBoolean()),
        _ => MvtValue.FromDouble(element.GetDouble())
    };
    private static object? Read(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number => e.GetDouble(), JsonValueKind.String => e.GetString(),
        JsonValueKind.True or JsonValueKind.False => e.GetBoolean(), JsonValueKind.Array => e.EnumerateArray().Select(Read).ToArray(), _ => null
    };
    private static void Equal(JsonElement expected, object? actual)
    {
        if (expected.ValueKind == JsonValueKind.Array)
        {
            var items = Assert.IsType<object?[]>(actual);
            Assert.Equal(expected.GetArrayLength(), items.Length);
            foreach (var (e, a) in expected.EnumerateArray().Zip(items)) Equal(e, a);
        }
        else if (expected.ValueKind == JsonValueKind.Number) Assert.Equal(expected.GetDouble(), Assert.IsType<double>(actual), 8);
        else Assert.Equal(Read(expected), actual);
    }
}
