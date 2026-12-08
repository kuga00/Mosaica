using System.Text.Json.Nodes;
using Mosaica.Core.Mvt;

namespace Mosaica.Style.Tests;

public sealed class FeatureTokenTests
{
    [Fact]
    public void A1_ResolvesTheThreeFixtureKeysWithOrdinalSemantics()
    {
        var feature = Feature(new Dictionary<string, MvtValue>(StringComparer.Ordinal)
        {
            ["name"] = MvtValue.FromString("Tokyo"),
            ["name:ja"] = MvtValue.FromString("東京"),
            ["ref"] = MvtValue.FromString("R1"),
        });

        var name = FeatureTokenParser.ParseStringTemplate("{name}", "layout.text-field");
        var nameAtMinimumZoom = name.Evaluate(new StyleEvaluationContext(0, feature));
        var nameAtMaximumZoom = name.Evaluate(new StyleEvaluationContext(24, feature));

        Assert.True(nameAtMinimumZoom.IsSuccess);
        Assert.True(nameAtMaximumZoom.IsSuccess);
        Assert.Equal("Tokyo", nameAtMinimumZoom.Value);
        Assert.Equal(nameAtMinimumZoom.Value, nameAtMaximumZoom.Value);
        Assert.Equal("東京", Resolve("{name:ja}", feature, zoom: 24).Value);
        Assert.Equal("R1", Resolve("{ref}", feature, zoom: 12).Value);
    }

    [Fact]
    public void A2_PreservesOpaqueWhitespaceColonAndRepeatedTokenSegments()
    {
        var feature = Feature(new Dictionary<string, MvtValue>(StringComparer.Ordinal)
        {
            [" name "] = MvtValue.FromString("A"),
            ["name:ja"] = MvtValue.FromString("B"),
            ["name"] = MvtValue.FromString("C"),
        });

        var result = Resolve("prefix-{ name }/{name:ja}/{name}-{name}-suffix", feature, zoom: 7);

        Assert.True(result.IsSuccess);
        Assert.Equal("prefix-A/B/C-C-suffix", result.Value);
    }

    [Fact]
    public void A3_LiteralAndEmptyTemplatesAreConstantAndFeatureIndependent()
    {
        foreach (var template in new[] { "plain text", string.Empty })
        {
            var value = FeatureTokenParser.ParseStringTemplate(template, "layout.text-field");

            Assert.True(value.IsConstant);
            Assert.Equal(StyleDependencies.None, value.Dependencies);
            Assert.Equal(ExpressionClass.Constant, value.Class);
            Assert.True(value.TryGetConstant(out var constant));
            Assert.Equal(template, constant);
            Assert.Equal(template, value.Evaluate(new StyleEvaluationContext(15, null)).Value);
        }
    }

    [Fact]
    public void A3_TokenTemplateIsNotConstant()
    {
        var token = FeatureTokenParser.ParseStringTemplate("{name}", "layout.text-field");

        Assert.False(token.IsConstant);
        var hasConstant = token.TryGetConstant(out var nonConstantValue);
        Assert.False(hasConstant);
        Assert.NotEqual("name", nonConstantValue);
    }

    [Fact]
    public void A4_NullFeatureIsARecoverableFailure()
    {
        var result = Resolve("before-{name}-after", null, zoom: 3);

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.FeatureRequiredButNull, result.Failure);
    }

    [Fact]
    public void A5_MissingValuesAreEmptyAndUnsetShortCircuits()
    {
        var properties = new CountingProperties(new Dictionary<string, MvtValue>
        {
            ["unset"] = default,
            ["number"] = MvtValue.FromInt64(4),
        });
        var result = FeatureTokenParser.ParseStringTemplate("{unset}{number}", "x")
            .Evaluate(new StyleEvaluationContext(0, StyleTestData.Feature(MvtGeometryKind.Point, properties)));
        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.PropertyTypeMismatch, result.Failure);
        Assert.Equal(1, properties.Reads);
        var feature = Feature(new Dictionary<string, MvtValue>
        {
            ["a"] = MvtValue.FromString("A"), ["b"] = MvtValue.FromBool(false),
            ["ref_length"] = MvtValue.FromInt64(3),
        });
        Assert.Equal("Afalse", Resolve("{a}{missing}{b}", feature, 0).Value);
        Assert.Equal("prefix_", Resolve("prefix_{missing}", feature, 0).Value);
        Assert.Equal("", Resolve("{missing}", feature, 0).Value);
        Assert.Equal("road_3", Resolve("road_{ref_length}", feature, 0).Value);
    }

    public static IEnumerable<object[]> TokenValues()
    {
        yield return [MvtValue.FromString("unchanged"), "unchanged"];
        yield return [MvtValue.FromFloat(0.1f), "0.10000000149011612"];
        yield return [MvtValue.FromFloat(float.MaxValue), "3.4028234663852886e+38"];
        yield return [MvtValue.FromInt64(-123), "-123"];
        yield return [MvtValue.FromUInt64(123), "123"];
        yield return [MvtValue.FromUInt64(ulong.MaxValue), "18446744073709552000"];
        yield return [MvtValue.FromSInt64(-42), "-42"];
        yield return [MvtValue.FromBool(true), "true"];
        yield return [MvtValue.FromBool(false), "false"];
        foreach (var (number, text) in new (double, string)[]
        {
            (1.5,"1.5"), (1,"1"), (1e21,"1e+21"), (1e20,"100000000000000000000"),
            (1e-7,"1e-7"), (1e-6,"0.000001"), (-0.0,"0"), (-1.5e-7,"-1.5e-7"),
            (double.NaN,"NaN"), (double.PositiveInfinity,"Infinity"), (double.NegativeInfinity,"-Infinity"),
            (double.Epsilon,"5e-324"), (double.MaxValue,"1.7976931348623157e+308"),
            (0.0000012,"0.0000012"), (9.99e-7,"9.99e-7"), (1.5e20,"150000000000000000000"),
            (999999999999999900000d,"999999999999999900000"),
        }) yield return [MvtValue.FromDouble(number), text];
    }

    [Theory]
    [MemberData(nameof(TokenValues))]
    public void A5_ValuesMatchEcmaScriptUnderNonEnglishCultures(object valueValue, string expected)
    {
        var value = (MvtValue)valueValue;
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "de-DE", "fr-FR" })
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
                var feature = Feature(new Dictionary<string, MvtValue> { ["value"] = value });
                var result = Resolve("v_{value}/{value}", feature, 0);
                Assert.True(result.IsSuccess);
                Assert.Equal($"v_{expected}/{expected}", result.Value);
            }
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void A6_ExistingEmptyStringIsSuccessfulAndLiteralTextIsRetained()
    {
        var result = Resolve("label:{empty}!", Feature(new Dictionary<string, MvtValue>
        {
            ["empty"] = MvtValue.FromString(string.Empty),
        }), zoom: 0);

        Assert.True(result.IsSuccess);
        Assert.Equal("label:!", result.Value);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{name")]
    [InlineData("name}")]
    [InlineData("{{name}}")]
    [InlineData("{a{b}c}")]
    [InlineData("{{")]
    [InlineData("}}")]
    public void A7_InvalidBracesReportTheExactPath(string template)
    {
        var exception = Assert.Throws<StyleCompileException>(() =>
            FeatureTokenParser.ParseStringTemplate(template, "layers[2].layout.text-field"));

        Assert.Equal(StyleErrorCode.InvalidValue, exception.Code);
        Assert.Equal("layers[2].layout.text-field", exception.JsonPath);
    }

    [Fact]
    public void A7_BackslashIsLiteralAndBlankNameIsOpaque()
    {
        var feature = Feature(new Dictionary<string, MvtValue>(StringComparer.Ordinal)
        {
            ["name"] = MvtValue.FromString("N"),
            [" "] = MvtValue.FromString("blank-key"),
        });

        Assert.Equal("\\N", Resolve("\\{name}", feature, 0).Value);
        Assert.Equal("blank-key", Resolve("{ }", feature, 0).Value);
    }

    [Fact]
    public void A8_AllVariantsExposeDependencyAndClassContracts()
    {
        var constant = StyleValue<int>.Constant(1);
        var camera = StyleValue<int>.CameraStops(
            new[] { new CameraStop<int>(0, 1), new CameraStop<int>(10, 2) },
            1,
            (lower, upper, t) => (int)StyleValueInterpolation.Number(lower, upper, t));
        var feature = FeatureTokenParser.ParseStringTemplate("{name}", "x");

        AssertVariant(constant, StyleDependencies.None, ExpressionClass.Constant);
        AssertVariant(camera, StyleDependencies.Zoom, ExpressionClass.Camera);
        AssertVariant(feature, StyleDependencies.FeatureProperties, ExpressionClass.Data);
    }

    [Fact]
    public void A8_CompiledLayerOrsEveryRetainedPaintValueDependency()
    {
        var dash = StyleValue<IReadOnlyList<double>>.CameraStops(
            new[]
            {
                new CameraStop<IReadOnlyList<double>>(0, new[] { 1.0 }),
                new CameraStop<IReadOnlyList<double>>(10, new[] { 2.0 }),
            },
            1,
            (lower, upper, _) => lower);

        var layer = CompiledLayer.CreateLine(
            "line",
            "source",
            "features",
            0,
            24,
            visible: true,
            CompiledFilter.AlwaysTrue,
            StyleValue<StyleColor>.Constant(new StyleColor(0, 0, 0, 255)),
            StyleValue<double>.Constant(1),
            StyleValue<double>.Constant(1),
            LineCap.Butt,
            LineJoin.Miter,
            dash);

        Assert.Equal(StyleDependencies.Zoom, layer.PaintDependencies);
        Assert.Equal(ExpressionClass.Camera, layer.PaintClass);
    }

    [Fact]
    public void A8_FeatureTokenFactoryTakesAnImmutableSegmentSnapshot()
    {
        var segments = new List<FeatureTokenSegment>
        {
            new(IsToken: true, "name"),
        };
        var value = StyleValue<string>.FeatureToken(segments);
        segments[0] = new FeatureTokenSegment(IsToken: true, "other");

        var result = value.Evaluate(new StyleEvaluationContext(
            0,
            Feature(new Dictionary<string, MvtValue>
            {
                ["name"] = MvtValue.FromString("stable"),
            })));

        Assert.True(result.IsSuccess);
        Assert.Equal("stable", result.Value);
    }

    [B1OptInFact]
    public void A9_RealFixtureHasFortyThreeTextFieldsAndThreeTemplates()
    {
        var path = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        Assert.False(string.IsNullOrWhiteSpace(path));
        Assert.True(File.Exists(path));

        var root = JsonNode.Parse(File.ReadAllText(path!)) as JsonObject;
        Assert.NotNull(root);
        var fields = root!["layers"]!.AsArray()
            .OfType<JsonObject>()
            .Select(layer => layer["layout"]?["text-field"]?.GetValue<string>())
            .Where(value => value is not null)
            .Cast<string>()
            .ToArray();

        Assert.Equal(43, fields.Length);
        var templates = fields.Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(3, templates.Count);
        Assert.True(templates.SetEquals(new[] { "{name}", "{name:ja}", "{ref}" }));

        foreach (var field in fields)
        {
            var property = field switch
            {
                "{name}" => "name",
                "{name:ja}" => "name:ja",
                "{ref}" => "ref",
                _ => throw new InvalidOperationException(field),
            };
            var value = FeatureTokenParser.ParseStringTemplate(field, "layer.layout.text-field")
                .Evaluate(new StyleEvaluationContext(0, Feature(new Dictionary<string, MvtValue>
                {
                    [property] = MvtValue.FromString("fixture"),
                })));
            Assert.True(value.IsSuccess);
            Assert.Equal("fixture", value.Value);
        }
    }

    private static EvaluationResult<string> Resolve(string template, DecodedFeature? feature, double zoom) =>
        FeatureTokenParser.ParseStringTemplate(template, "layout.text-field")
            .Evaluate(new StyleEvaluationContext(zoom, feature));

    private static void AssertVariant<T>(StyleValue<T> value, StyleDependencies dependencies, ExpressionClass @class)
    {
        Assert.Equal(dependencies, value.Dependencies);
        Assert.Equal(@class, value.Class);
        Assert.Equal(@class, DependencyClassifier.Classify(value.Dependencies));
    }

    private static DecodedFeature Feature(IReadOnlyDictionary<string, MvtValue> properties) =>
        StyleTestData.Feature(MvtGeometryKind.Point, properties);
}
