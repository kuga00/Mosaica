using Mosaica.Core.Mvt;

namespace Mosaica.Style.Tests;

/// <summary>Source validation and pure filter evaluation tests.</summary>
public class SourceAndFilterTests
{
    [Theory]
    [InlineData(",\"tiles\":[\"x\"],\"minzoom\":1e400")]
    [InlineData(",\"tiles\":[\"x\"],\"maxzoom\":1e400")]
    [InlineData(",\"tiles\":[\"x\"],\"minzoom\":5,\"maxzoom\":4")]
    [InlineData(",\"tiles\":[]")]
    [InlineData(",\"tiles\":[\" \"]")]
    [InlineData(",\"url\":\" \"")]
    [InlineData(",\"tiles\":[\"x\"],\"scheme\":\"tms\"")]
    [InlineData(",\"tiles\":[\"x\"],\"encoding\":\"mlt\"")]
    [InlineData(",\"tiles\":[\"x\"],\"unknown\":1")]
    public void InvalidSourceValues_AreRejected(string fields)
    {
        Assert.Throws<StyleCompileException>(() =>
            StyleCompiler.Compile(StyleTestData.StyleWithSourceFields(fields)));
    }

    [Fact]
    public void SourceWithoutUrlOrTiles_IsRejected()
    {
        Assert.Throws<StyleCompileException>(() =>
            StyleCompiler.Compile(StyleTestData.StyleWithSourceFields("")));
    }

    [Theory]
    [InlineData("""{"version":8,"sources":{" ":{"type":"vector","url":"x"}},"layers":[]}""")]
    [InlineData("""{"version":8,"sources":{"s":{"type":"raster","url":"x"}},"layers":[]}""")]
    [InlineData("""{"version":8,"sources":{"s":{"url":"x"}},"layers":[]}""")]
    public void InvalidSourceIdentityOrType_IsRejected(string json)
    {
        Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(json));
    }

    [Theory]
    [InlineData(",\"tiles\":[\"x\"],\"bounds\":[0,1,2]")]
    [InlineData(",\"tiles\":[\"x\"],\"bounds\":[0,1,2,3,4]")]
    [InlineData(",\"tiles\":[\"x\"],\"bounds\":[0,10,2,-10]")]
    [InlineData(",\"tiles\":[\"x\"],\"bounds\":[-181,-10,20,10]")]
    public void InvalidBounds_AreRejected(string fields)
    {
        Assert.Throws<StyleCompileException>(() =>
            StyleCompiler.Compile(StyleTestData.StyleWithSourceFields(fields)));
    }

    [Fact]
    public void AntimeridianCrossingBounds_AreAccepted()
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithSourceFields(
                ",\"tiles\":[\"x\"],\"bounds\":[170,-10,-170,10],\"scheme\":\"xyz\",\"encoding\":\"mvt\""));

        Assert.True(style.Sources[0].Bounds.CrossesAntimeridian);
    }

    [Fact]
    public void FilterWithoutExpression_IsAlwaysTrue()
    {
        var filter = StyleCompiler.Compile(StyleTestData.Minimal).Layers[0].Filter;

        Assert.True(filter.Matches(StyleTestData.Feature(MvtGeometryKind.Point)));
        Assert.Equal(ExpressionClass.Constant, filter.Class);
        Assert.Equal(StyleDependencies.None, filter.Dependencies);
    }

    [Fact]
    public void HasAndNotHas_CheckExistence()
    {
        var present = Filter(
            """["has","x"]""",
            new Dictionary<string, MvtValue> { ["x"] = MvtValue.FromInt64(3) });
        var absent = Filter(
            """["!",["has","x"]]""",
            new Dictionary<string, MvtValue>());

        Assert.True(present.result);
        Assert.True(absent.result);
        Assert.Equal(StyleDependencies.FeatureProperties, present.filter.Dependencies);
        Assert.Equal(ExpressionClass.Data, present.filter.Class);
    }

    [Theory]
    [InlineData("""["==",["get","x"],"yes"]""", true)]
    [InlineData("""["!=",["get","x"],"yes"]""", false)]
    [InlineData("""["==","yes",["get","x"]]""", true)]
    [InlineData("""["==",["get","x"],"no"]""", false)]
    [InlineData("""["!=",["get","x"],"no"]""", true)]
    public void StringComparisons_AreStrictAndAllowReversedOperands(string expression, bool expected)
    {
        var properties = new Dictionary<string, MvtValue> { ["x"] = MvtValue.FromString("yes") };

        Assert.Equal(expected, Filter(expression, properties).result);
    }

    [Theory]
    [InlineData("""["==",["get","x"],true]""", true)]
    [InlineData("""["!=",["get","x"],true]""", false)]
    [InlineData("""["==",["get","x"],false]""", false)]
    [InlineData("""["!=",["get","x"],false]""", true)]
    public void BooleanComparisons_AreStrict(string expression, bool expected)
    {
        var properties = new Dictionary<string, MvtValue> { ["x"] = MvtValue.FromBool(true) };

        Assert.Equal(expected, Filter(expression, properties).result);
    }

    [Theory]
    [InlineData("""["==",["get","missing"],"x"]""", false)]
    [InlineData("""["!=",["get","missing"],"x"]""", true)]
    [InlineData("""["==",["get","x"],"true"]""", false)]
    [InlineData("""["!=",["get","x"],"true"]""", true)]
    public void MissingAndTypeMismatch_AreUnequalWithoutThrowing(string expression, bool expected)
    {
        var properties = new Dictionary<string, MvtValue> { ["x"] = MvtValue.FromBool(true) };

        Assert.Equal(expected, Filter(expression, properties).result);
    }

    [Theory]
    [InlineData("""["==",["get","width"],"wide"]""", false)]
    [InlineData("""["!=",["get","width"],"wide"]""", true)]
    public void NumericPropertyAgainstString_IsOrdinaryTypeMismatch(string expression, bool expected)
    {
        var properties = new Dictionary<string, MvtValue> { ["width"] = MvtValue.FromInt64(5) };

        Assert.Equal(expected, Filter(expression, properties).result);
    }

    [Theory]
    [InlineData("""["all",true,["has","x"]]""", true)]
    [InlineData("""["all",true,false]""", false)]
    [InlineData("""["any",false,["has","x"]]""", true)]
    [InlineData("""["any",false,false]""", false)]
    [InlineData("""["!",false]""", true)]
    [InlineData("""["all"]""", true)]
    [InlineData("""["any"]""", false)]
    public void BooleanCombinators_EvaluateAsSpecified(string expression, bool expected)
    {
        var properties = new Dictionary<string, MvtValue> { ["x"] = MvtValue.FromString("present") };

        Assert.Equal(expected, Filter(expression, properties).result);
    }

    [Theory]
    [InlineData("""["all",false,["has","x"]]""")]
    [InlineData("""["any",true,["has","x"]]""")]
    public void BooleanCombinators_ShortCircuit(string expression)
    {
        var properties = new CountingProperties(
            new Dictionary<string, MvtValue> { ["x"] = MvtValue.FromString("present") });
        var feature = StyleTestData.Feature(MvtGeometryKind.Polygon, properties);
        var filter = CompileFilter(expression);

        Assert.Equal(expression.StartsWith("[\"any\"", StringComparison.Ordinal), filter.Matches(feature));
        Assert.Equal(0, properties.Reads);
    }

    [Theory]
    [InlineData("""["==",["geometry-type"],"Polygon"]""", MvtGeometryKind.Polygon, true)]
    [InlineData("""["==",["geometry-type"],"Polygon"]""", MvtGeometryKind.LineString, false)]
    [InlineData("""["!=",["geometry-type"],"LineString"]""", MvtGeometryKind.Polygon, true)]
    public void GeometryTypeExpression_UsesFeatureKind(
        string expression,
        MvtGeometryKind kind,
        bool expected)
    {
        var filter = CompileFilter(expression);

        Assert.Equal(expected, filter.Matches(StyleTestData.Feature(kind)));
        Assert.Equal(StyleDependencies.GeometryType, filter.Dependencies);
    }

    [Fact]
    public void CompiledLayerMatches_AlwaysEnforcesGeometryWithoutFilter()
    {
        var fill = StyleCompiler.Compile(StyleTestData.Minimal).Layers[0];
        var line = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields("", "line")).Layers[0];

        Assert.True(fill.Matches(StyleTestData.Feature(MvtGeometryKind.Polygon)));
        Assert.False(fill.Matches(StyleTestData.Feature(MvtGeometryKind.LineString)));
        Assert.True(line.Matches(StyleTestData.Feature(MvtGeometryKind.LineString)));
        Assert.False(line.Matches(StyleTestData.Feature(MvtGeometryKind.Polygon)));
    }

    [Theory]
    [InlineData("""["==",["get","x"],5]""")]
    [InlineData("""["==","x","y"]""")]
    [InlineData("""["==",["get","x"],["get","y"]]""")]
    [InlineData("""["==",["geometry-type"],true]""")]
    [InlineData("""["==","x"]""")]
    [InlineData("""["!",true,false]""")]
    [InlineData("""["get"]""")]
    [InlineData("""["!",["get","x"]]""")]
    [InlineData("""["==","rdCtg","trunk"]""")]
    [InlineData("""["!has","x"]""")]
    [InlineData("""["literal",["x"]]""")]
    [InlineData("""["<",["get","x"],5]""")]
    public void UnsupportedOrMalformedFilters_AreRejected(string expression)
    {
        Assert.Throws<StyleCompileException>(() => CompileFilter(expression));
    }

    [Theory]
    [InlineData("""["interpolate",["linear"],["zoom"],0,false,10,true]""")]
    [InlineData("""["feature-state","selected"]""")]
    [InlineData("""["all",["==",["get","x"],"y"],["zoom"]]""")]
    public void CameraStateAndCompositeFilters_AreRecognizedAndRejected(string expression)
    {
        Assert.Equal(
            StyleErrorCode.Unsupported,
            Assert.Throws<StyleCompileException>(() => CompileFilter(expression)).Code);
    }

    private static (CompiledFilter filter, bool result) Filter(
        string expression,
        IReadOnlyDictionary<string, MvtValue> properties)
    {
        var filter = CompileFilter(expression);
        var result = filter.Matches(StyleTestData.Feature(MvtGeometryKind.Polygon, properties));
        return (filter, result);
    }

    private static CompiledFilter CompileFilter(string expression)
    {
        var json = StyleTestData.StyleWithLayerFields(",\"filter\":" + expression);
        return StyleCompiler.Compile(json).Layers[0].Filter;
    }
}
