using Mosaica.Core.Mvt;

namespace Mosaica.Style.Tests;

public sealed class FeaturePaintTests
{
    [Fact]
    public void DataIsEvaluatedDuringPreparationAndReusedAtEveryZoom()
    {
        var layer = Line("[\"get\",\"width\"]");
        var properties = new CountingProperties(new Dictionary<string, MvtValue> { ["width"] = MvtValue.FromDouble(4) });
        var bound = layer.BindFeaturePaint(StyleTestData.Feature(MvtGeometryKind.LineString, properties))!;
        var reads = properties.Reads;
        Assert.True(reads > 0);
        foreach (var zoom in new[] { 0d, 12.5, 20 }) Assert.Equal(4, bound.Width(1, zoom, Math.Floor(zoom)));
        Assert.Equal(reads, properties.Reads);
    }

    [Fact]
    public void CompositeReusesEndpointsAndIsNotDirectDisplayEvaluation()
    {
        var layer = Line("""["interpolate",["linear"],["zoom"],12,["get","a"],12.5,["get","b"],13,["get","a"]]""");
        var properties = new CountingProperties(new Dictionary<string, MvtValue>
            { ["a"] = MvtValue.FromDouble(2), ["b"] = MvtValue.FromDouble(100) });
        var feature = StyleTestData.Feature(MvtGeometryKind.LineString, properties);
        var bound = layer.BindFeaturePaint(feature)!;
        Assert.Equal(0, properties.Reads);
        Assert.Equal(2, bound.Width(1, 12.25, 12));
        var reads = properties.Reads;
        Assert.Equal(2, bound.Width(1, 12.75, 12));
        Assert.Equal(reads, properties.Reads);
        Assert.Equal(51, layer.EvaluateLine(new(12.25, feature)).Value.Width);
        bound.Width(1, 13.25, 13);
        Assert.True(properties.Reads > reads);
    }

    [Theory]
    [InlineData(11, 2)]
    [InlineData(12.5, 6)]
    [InlineData(14, 10)]
    public void RetainedBucketInterpolationClampsAtBothEndpoints(double displayZoom, double expected)
    {
        var layer = Line("""["interpolate",["linear"],["zoom"],12,["get","a"],13,["get","b"]]""");
        var bound = layer.BindFeaturePaint(StyleTestData.Feature(MvtGeometryKind.LineString, new Dictionary<string, MvtValue>
            { ["a"] = MvtValue.FromDouble(2), ["b"] = MvtValue.FromDouble(10) }))!;
        Assert.Equal(expected, bound.Width(1, displayZoom, 12));
    }

    [Fact]
    public void OldCameraPaintDoesNotCreateFeatureValues()
    {
        var layer = Line("""{"stops":[[12,2],[14,10]]}""");
        Assert.Null(layer.BindFeaturePaint(StyleTestData.Feature(MvtGeometryKind.LineString)));
        Assert.Equal(6, layer.EvaluateLine(new(13, null)).Value.Width);
    }

    [Fact]
    public void DataBoundReleasesOriginalFeatureButCompositeKeepsItForNewBuckets()
    {
        var feature = StyleTestData.Feature(MvtGeometryKind.LineString,
            new Dictionary<string, MvtValue> { ["width"] = MvtValue.FromDouble(4) });
        using var dataJson = System.Text.Json.JsonDocument.Parse("""["get","width"]""");
        using var compositeJson = System.Text.Json.JsonDocument.Parse("""["interpolate",["linear"],["zoom"],0,["get","width"],2,8]""");
        BoundPaintValue<double> Bind(System.Text.Json.JsonElement json)
        {
            var expression = StyleExpression.Parse(json, "$", ExpressionType.Number);
            expression.ValidatePropertyZoom("$");
            return new(new ExpressionStyleValue<double>(expression, 1, v => (double)v!), feature, 1, StyleValueInterpolation.Number);
        }
        static IEnumerable<DecodedFeature> Retained(BoundPaintValue<double> bound) => typeof(BoundPaintValue<double>)
            .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Select(field => field.GetValue(bound)).OfType<DecodedFeature>();
        var data = Bind(dataJson.RootElement);
        Assert.Empty(Retained(data));
        Assert.Equal(4, data.Evaluate(12.5, 12));
        var composite = Bind(compositeJson.RootElement);
        Assert.Same(feature, Assert.Single(Retained(composite)));
        Assert.Equal(5, composite.Evaluate(0.5, 0));
        Assert.Equal(7, composite.Evaluate(1.5, 1));
    }

    [Theory]
    [InlineData("[\"interpolate\",[\"linear\"],[\"zoom\"],12,[\"get\",\"a\"],13,[\"get\",\"b\"]]", 6)]
    [InlineData("[\"let\",\"x\",1,[\"interpolate\",[\"exponential\",2],[\"zoom\"],12,[\"get\",\"a\"],13,[\"get\",\"b\"]]]", 5.313708498984761)]
    [InlineData("[\"step\",[\"zoom\"],[\"get\",\"a\"],13,[\"get\",\"b\"]]", 2)]
    public void ValidatedInterpolationTypeIsReusedWithoutChangingResults(string width, double expected)
    {
        var layer = Line(width);
        var bound = layer.BindFeaturePaint(StyleTestData.Feature(MvtGeometryKind.LineString,
            new Dictionary<string, MvtValue> { ["a"] = MvtValue.FromDouble(2), ["b"] = MvtValue.FromDouble(10) }))!;
        for (var i = 0; i < 3; i++) Assert.Equal(expected, bound.Width(1, 12.5, 12), 10);
    }

    private static CompiledLayer Line(string width) => Assert.Single(StyleCompiler.Compile(
        StyleTestData.StyleWithLayerFields(",\"paint\":{\"line-width\":" + width + "}", "line")).Layers);

    [Fact]
    public void MixedLayerSharesCameraOnceWhileBindingDataOncePerFeature()
    {
        var color = new CountedValue<StyleColor>(StyleDependencies.Zoom, _ => new StyleColor(255, 0, 0, 255));
        var width = new CountedValue<double>(StyleDependencies.FeatureProperties, c => c.Feature!.Properties["width"].DoubleValue);
        var layer = CompiledLayer.CreateLine("l", "s", "f", 0, 24, true, CompiledFilter.AlwaysTrue,
            color, StyleValue<double>.Constant(1), width);
        var feature = StyleTestData.Feature(MvtGeometryKind.LineString, new Dictionary<string, MvtValue> { ["width"] = MvtValue.FromDouble(4) });
        var first = layer.BindFeaturePaint(feature)!;
        var second = layer.BindFeaturePaint(feature)!;
        Assert.Equal(2, width.Evaluations);
        Assert.Equal(0, color.Evaluations);
        var shared = layer.EvaluateSharedLine(new(12.25, null));
        foreach (var bound in new[] { first, second })
        {
            Assert.Equal(shared.Color, bound.Color(shared.Color, 12.25, 12));
            Assert.Equal(4, bound.Width(shared.Width, 12.25, 12));
        }
        Assert.Equal(2, width.Evaluations);
        Assert.Equal(1, color.Evaluations);
    }

    private sealed class CountedValue<T>(StyleDependencies dependencies, Func<StyleEvaluationContext, T> evaluate) : StyleValue<T>
    {
        internal int Evaluations { get; private set; }
        internal override StyleDependencies Dependencies => dependencies;
        internal override bool IsConstant => false;
        internal override bool TryGetConstant(out T value) { value = default!; return false; }
        internal override EvaluationResult<T> Evaluate(StyleEvaluationContext context)
        {
            Evaluations++;
            return EvaluationResult<T>.Success(evaluate(context));
        }
    }
}
