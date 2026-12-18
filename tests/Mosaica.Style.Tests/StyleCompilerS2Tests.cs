using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mosaica.Core.Mvt;

namespace Mosaica.Style.Tests;

/// <summary>Acceptance and mutation-sensitive tests for the S2 legacy filter normalizer.</summary>
public sealed class StyleCompilerS2Tests
{
    private const string FixtureEnvironmentVariable = "MOSAICA_STYLE_FIXTURE";
    private const string ExpectedSha256 = "5bfd3dcd24ea8bff8f0e02eb228a20c3a8cd5d26a3eee104a42f8d50c18348c1";

    [Fact]
    public void A1_AggregateIdentitiesAndShortCircuitAreStable()
    {
        Assert.True(CompileFilter("[\"all\"]").Matches(StyleTestData.Feature(MvtGeometryKind.Point)));
        Assert.False(CompileFilter("[\"any\"]").Matches(StyleTestData.Feature(MvtGeometryKind.Point)));
        Assert.True(CompileFilter("[\"none\"]").Matches(StyleTestData.Feature(MvtGeometryKind.Point)));

        var present = new CountingProperties(new Dictionary<string, MvtValue>
        {
            ["first"] = MvtValue.FromBool(true),
        });
        var noneShortCircuit = CompileFilter("[\"none\",[\"has\",\"first\"],[\"has\",\"second\"]]");
        Assert.False(noneShortCircuit.Matches(StyleTestData.Feature(MvtGeometryKind.Point, present)));
        Assert.Equal(1, present.Reads);

        var allFalseProperties = new CountingProperties(new Dictionary<string, MvtValue>());
        var all = CompileFilter("[\"all\",[\"has\",\"first\"],[\"has\",\"second\"]]");
        Assert.False(all.Matches(StyleTestData.Feature(MvtGeometryKind.Point, allFalseProperties)));
        Assert.Equal(1, allFalseProperties.Reads);

        var noneAllFalseProperties = new CountingProperties(new Dictionary<string, MvtValue>());
        Assert.True(noneShortCircuit.Matches(StyleTestData.Feature(MvtGeometryKind.Point, noneAllFalseProperties)));
        Assert.Equal(2, noneAllFalseProperties.Reads);
    }

    [Fact]
    public void A1_LegacyHasAndTypeOperandsUseStrictSemantics()
    {
        var properties = new Dictionary<string, MvtValue>
        {
            ["class"] = MvtValue.FromString("park"),
        };

        Assert.True(Evaluate("[\"==\",\"class\",\"park\"]", properties));
        Assert.False(Evaluate("[\"==\",\"class\",\"Park\"]", properties));
        Assert.False(Evaluate("[\"!has\",\"class\"]", properties));
        Assert.True(Evaluate("[\"!has\",\"missing\"]", properties));

        var expected = new Dictionary<MvtGeometryKind, string>
        {
            [MvtGeometryKind.Point] = "Point",
            [MvtGeometryKind.LineString] = "LineString",
            [MvtGeometryKind.Polygon] = "Polygon",
        };
        foreach (var (kind, name) in expected)
        {
            Assert.True(Evaluate($"[\"==\",\"$type\",\"{name}\"]", properties, kind));
            Assert.True(Evaluate($"[\"in\",\"$type\",\"Point\",\"{name}\"]", properties, kind));
            Assert.False(Evaluate($"[\"!in\",\"$type\",\"Point\",\"{name}\"]", properties, kind));
        }

        var idStyle = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"filter\":[\"==\",\"$id\",1]"));
        var idDiagnostic = Assert.Single(idStyle.Diagnostics);
        Assert.Empty(idStyle.Layers);
        Assert.Equal(StyleErrorCode.Unsupported, idDiagnostic.Code);
        Assert.Equal(RecoveryScope.Layer, idDiagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, idDiagnostic.Disposition);
    }

    [Fact]
    public void A1_NumericComparatorIsExactAcrossAllRoutes()
    {
        var signed = MvtValue.FromInt64(3);
        var zigzag = MvtValue.FromSInt64(3);
        Assert.True(Evaluate("[\"==\",\"value\",3]", new Dictionary<string, MvtValue> { ["value"] = signed }));
        Assert.True(Evaluate("[\"==\",\"value\",3]", new Dictionary<string, MvtValue> { ["value"] = zigzag }));
        Assert.True(Evaluate("[\"in\",\"value\",2,3]", new Dictionary<string, MvtValue> { ["value"] = zigzag }));
        Assert.False(Evaluate("[\"!in\",\"value\",2,3]", new Dictionary<string, MvtValue> { ["value"] = zigzag }));

        var maxUnsigned = MvtValue.FromUInt64(ulong.MaxValue);
        var maxUnsignedLiteral = ulong.MaxValue.ToString(CultureInfo.InvariantCulture);
        Assert.True(Evaluate($"[\"==\",\"value\",{maxUnsignedLiteral}]", new Dictionary<string, MvtValue> { ["value"] = maxUnsigned }));
        Assert.True(Evaluate($"[\"in\",\"value\",0,{maxUnsignedLiteral}]", new Dictionary<string, MvtValue> { ["value"] = maxUnsigned }));

        var aboveTwoToThePowerOf53 = MvtValue.FromInt64(9_007_199_254_740_993L);
        Assert.True(Evaluate("[\"==\",\"value\",9007199254740993]", new Dictionary<string, MvtValue> { ["value"] = aboveTwoToThePowerOf53 }));
        Assert.False(Evaluate("[\"==\",\"value\",9007199254740992]", new Dictionary<string, MvtValue> { ["value"] = aboveTwoToThePowerOf53 }));
        Assert.True(Evaluate("[\">\",\"value\",9007199254740992]", new Dictionary<string, MvtValue> { ["value"] = aboveTwoToThePowerOf53 }));

        var adjacentDouble = MvtValue.FromDouble(double.BitIncrement(1.0));
        Assert.False(Evaluate("[\"==\",\"value\",1.0000000000000002]", new Dictionary<string, MvtValue> { ["value"] = adjacentDouble }));
        Assert.True(Evaluate("[\"!=\",\"value\",1.0000000000000002]", new Dictionary<string, MvtValue> { ["value"] = adjacentDouble }));
        Assert.True(Evaluate("[\">\",\"value\",1.0000000000000002]", new Dictionary<string, MvtValue> { ["value"] = adjacentDouble }));
        Assert.False(Evaluate("[\"in\",\"value\",1.0000000000000002]", new Dictionary<string, MvtValue> { ["value"] = adjacentDouble }));

        var notANumber = new Dictionary<string, MvtValue> { ["value"] = MvtValue.FromDouble(double.NaN) };
        Assert.False(Evaluate("[\"==\",\"value\",0]", notANumber));
        Assert.True(Evaluate("[\"!=\",\"value\",0]", notANumber));
        Assert.False(Evaluate("[\"<\",\"value\",0]", notANumber));
        Assert.False(Evaluate("[\">=\",\"value\",0]", notANumber));
        Assert.False(Evaluate("[\"in\",\"value\",0]", notANumber));
        Assert.True(Evaluate("[\"!in\",\"value\",0]", notANumber));

        var positiveInfinity = new Dictionary<string, MvtValue> { ["value"] = MvtValue.FromDouble(double.PositiveInfinity) };
        Assert.True(Evaluate("[\">\",\"value\",100]", positiveInfinity));
        Assert.False(Evaluate("[\"<\",\"value\",100]", positiveInfinity));
        Assert.False(Evaluate("[\"in\",\"value\",100]", positiveInfinity));
        Assert.True(Evaluate("[\"!in\",\"value\",100]", positiveInfinity));

        var negativeInfinity = new Dictionary<string, MvtValue> { ["value"] = MvtValue.FromDouble(double.NegativeInfinity) };
        Assert.True(Evaluate("[\"<\",\"value\",-100]", negativeInfinity));
        Assert.False(Evaluate("[\">\",\"value\",-100]", negativeInfinity));
    }

    [Fact]
    public void A1_NumericComparatorMatrixCoversEveryRequiredBoundaryAndRoute()
    {
        var cases = new[]
        {
            new NumericCase("2^53-1", MvtValue.FromInt64(9_007_199_254_740_991L), "9007199254740991", Equal: true, Less: false, Greater: false),
            new NumericCase("2^53", MvtValue.FromInt64(9_007_199_254_740_992L), "9007199254740991", Equal: false, Less: false, Greater: true),
            new NumericCase("2^53+1", MvtValue.FromInt64(9_007_199_254_740_993L), "9007199254740992", Equal: false, Less: false, Greater: true),
            new NumericCase("long.MaxValue", MvtValue.FromInt64(long.MaxValue), "9223372036854775807", Equal: true, Less: false, Greater: false),
            new NumericCase("ulong.MaxValue", MvtValue.FromUInt64(ulong.MaxValue), "18446744073709551615", Equal: true, Less: false, Greater: false),
            new NumericCase("adjacent double", MvtValue.FromDouble(double.BitIncrement(1.0)), "1.0000000000000002", Equal: false, Less: false, Greater: true),
            new NumericCase("fractional", MvtValue.FromDouble(0.1), "0.1", Equal: false, Less: false, Greater: true),
            new NumericCase("-0", MvtValue.FromDouble(BitConverter.Int64BitsToDouble(long.MinValue)), "0", Equal: true, Less: false, Greater: false),
            new NumericCase("NaN", MvtValue.FromDouble(double.NaN), "0", Equal: false, Less: false, Greater: false),
            new NumericCase("+Infinity", MvtValue.FromDouble(double.PositiveInfinity), "100", Equal: false, Less: false, Greater: true),
            new NumericCase("-Infinity", MvtValue.FromDouble(double.NegativeInfinity), "-100", Equal: false, Less: true, Greater: false),
        };

        foreach (var testCase in cases)
        {
            var properties = new Dictionary<string, MvtValue> { ["value"] = testCase.Value };
            var equal = Evaluate($"[\"==\",\"value\",{testCase.Literal}]", properties);
            var notEqual = Evaluate($"[\"!=\",\"value\",{testCase.Literal}]", properties);
            var less = Evaluate($"[\"<\",\"value\",{testCase.Literal}]", properties);
            var lessOrEqual = Evaluate($"[\"<=\",\"value\",{testCase.Literal}]", properties);
            var greater = Evaluate($"[\">\",\"value\",{testCase.Literal}]", properties);
            var greaterOrEqual = Evaluate($"[\">=\",\"value\",{testCase.Literal}]", properties);
            var inResult = Evaluate($"[\"in\",\"value\",{testCase.Literal}]", properties);
            var notIn = Evaluate($"[\"!in\",\"value\",{testCase.Literal}]", properties);

            Assert.Equal(testCase.Equal, equal);
            Assert.Equal(!testCase.Equal, notEqual);
            Assert.Equal(testCase.Less, less);
            Assert.Equal(testCase.Less || testCase.Equal, lessOrEqual);
            Assert.Equal(testCase.Greater, greater);
            Assert.Equal(testCase.Greater || testCase.Equal, greaterOrEqual);
            Assert.Equal(testCase.Equal, inResult);
            Assert.Equal(!testCase.Equal, notIn);
        }
    }

    [Fact]
    public void A1_GetExpressionsTreatDollarNamesAsOrdinaryProperties()
    {
        var properties = new Dictionary<string, MvtValue>
        {
            ["$type"] = MvtValue.FromString("stored-type"),
            ["$id"] = MvtValue.FromString("stored-id"),
        };

        Assert.True(Evaluate("[\"==\",[\"get\",\"$type\"],\"stored-type\"]", properties));
        Assert.True(Evaluate("[\"==\",[\"get\",\"$id\"],\"stored-id\"]", properties));
        Assert.True(Evaluate("[\"==\",[\"geometry-type\"],\"Polygon\"]", properties));
    }

    [Fact]
    public void A1_RightHandDataExpressionInvertsOrderingOperator()
    {
        var properties = new Dictionary<string, MvtValue> { ["value"] = MvtValue.FromInt64(6) };

        Assert.True(Evaluate("[\"<\",5,[\"get\",\"value\"]]", properties));
        Assert.True(Evaluate("[\"<=\",6,[\"get\",\"value\"]]", properties));
        Assert.False(Evaluate("[\">\",5,[\"get\",\"value\"]]", properties));
        Assert.True(Evaluate("[\">=\",6,[\"get\",\"value\"]]", properties));
    }

    [Theory]
    [InlineData("1e1000000000")]
    [InlineData("1e-1000000000")]
    [InlineData("1e-2147483648")]
    public void NumericLiteralWithUnsafeExponentBecomesLayerDiagnostic(string literal)
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            $",\"filter\":[\"==\",\"value\",{literal}]"));

        Assert.Empty(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(StyleErrorCode.InvalidValue, diagnostic.Code);
        Assert.Equal("layers[0].filter[2]", diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void A1_MissingAndStrictTypeMismatchRemainOrdinaryFilterResults()
    {
        var properties = new Dictionary<string, MvtValue>
        {
            ["number"] = MvtValue.FromInt64(5),
            ["text"] = MvtValue.FromString("5"),
            ["truth"] = MvtValue.FromBool(true),
        };

        Assert.False(Evaluate("[\"==\",\"missing\",5]", properties));
        Assert.True(Evaluate("[\"!=\",\"missing\",5]", properties));
        Assert.False(Evaluate("[\"==\",\"number\",\"5\"]", properties));
        Assert.True(Evaluate("[\"!=\",\"number\",\"5\"]", properties));
        Assert.False(Evaluate("[\"==\",\"truth\",1]", properties));
        Assert.True(Evaluate("[\"!=\",\"truth\",1]", properties));
    }

    [B1OptInFact]
    public void A2_AllFixtureFilterLeavesReachProductionParser()
    {
        var fixture = LoadFixture();
        var leaves = CollectFilterLeaves(fixture);
        Assert.Equal(378, leaves.Count);
        Assert.Equal(2, CountFilters(fixture, "none"));
        Assert.Equal(ExpectedShapeCounts(), ShapeCounts(leaves));

        foreach (var filter in leaves)
        {
            var style = StyleCompiler.Compile(StyleForFilter(filter));
            Assert.Single(style.Layers);
            Assert.Empty(style.Diagnostics);
        }

        var positiveControl = StyleCompiler.Compile(StyleForFilter(JsonNode.Parse("[\"nonsense-op\"]")!));
        Assert.Empty(positiveControl.Layers);
        Assert.Equal(StyleErrorCode.Unsupported, Assert.Single(positiveControl.Diagnostics).Code);
    }

    [B1OptInFact]
    public void B_UnmodifiedFixtureKeepsAllFillAndLineLayersExceptPaintSkips()
    {
        var fixture = LoadFixture();
        var style = StyleCompiler.Compile(File.ReadAllText(FixturePath()));
        var sourceLayers = ((JsonArray)fixture["layers"]!).OfType<JsonObject>().ToArray();
        var sourceFillLine = sourceLayers.Where(IsFillOrLine).ToArray();
        var expectedSkipped = sourceFillLine
            .Where(layer => ((JsonObject?)layer["paint"])?.Any(property => IsUnsupportedPaint(layer, property)) == true)
            .Select(layer => layer["id"]!.GetValue<string>())
            .ToArray();
        var compiledFillLine = style.Layers
            .Where(layer => layer.Type is StyleLayerType.Fill or StyleLayerType.Line)
            .ToArray();

        var restored = sourceFillLine.Where(layer => layer["type"]?.GetValue<string>() == "line"
                && layer["paint"] is JsonObject paint && paint["line-gap-width"] is JsonValue number
                && number.TryGetValue<double>(out var gap) && double.IsFinite(gap) && gap == 0)
            .Select(layer => layer["id"]!.GetValue<string>()).ToArray();
        Assert.Equal(["road_minor"], restored);
        Assert.Equal("road_minor", sourceLayers[70]["id"]!.GetValue<string>());
        Assert.Contains(compiledFillLine, layer => layer.Id == "road_minor");
        Assert.Contains(compiledFillLine, layer => layer.Id == "waterway-bridge-case");
        Assert.Contains(compiledFillLine, layer => layer.Id == "road_area_pattern");
        Assert.Equal(111, compiledFillLine.Count(layer => layer.Id != "road_minor"));
        Assert.Equal(112, compiledFillLine.Length);
        Assert.DoesNotContain(style.Diagnostics, d =>
            d.Disposition == DiagnosticDisposition.SkipLayer
            && d.JsonPath.Contains(".filter", StringComparison.Ordinal));
        Assert.Equal(
            sourceFillLine
                .Select(layer => layer["id"]!.GetValue<string>())
                .Except(expectedSkipped, StringComparer.Ordinal)
                .ToArray(),
            compiledFillLine.Select(layer => layer.Id).ToArray());

        var paintSkipPaths = style.Diagnostics
            .Where(d => d.Disposition == DiagnosticDisposition.SkipLayer && d.JsonPath.Contains(".paint.", StringComparison.Ordinal))
            .Select(d => d.JsonPath)
            .ToArray();
        var expectedPaintSkipPaths = sourceFillLine
            .SelectMany((layer, index) =>
            {
                var sourceIndex = Array.IndexOf(sourceLayers, layer);
                return ((JsonObject?)layer["paint"]) is { } paint
                    ? paint.Where(property => IsUnsupportedPaint(layer, property))
                        .Select(property => $"layers[{sourceIndex}].paint.{property.Key}")
                    : [];
            })
            .ToArray();
        Assert.Equal(expectedPaintSkipPaths, paintSkipPaths);
        // This is the complete removed SkipLayer path set for the fixed fixture.
        var oldGapSkipPaths = sourceLayers.SelectMany((layer, index) =>
                layer["paint"] is JsonObject paint && paint.ContainsKey("line-gap-width") && IsFillOrLine(layer)
                    ? new[] { $"layers[{index}].paint.line-gap-width" } : [])
            .Where(path => !expectedPaintSkipPaths.Contains(path, StringComparer.Ordinal)).ToArray();
        Assert.Equal(["layers[70].paint.line-gap-width", "layers[82].paint.line-gap-width"], oldGapSkipPaths);
    }

    private static bool IsUnsupportedPaint(JsonObject layer, KeyValuePair<string, JsonNode?> property) =>
        property.Key == "fill-pattern"
            && (layer["type"]?.GetValue<string>() != "fill" || property.Value is not JsonValue value
                || !value.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name))
        || property.Key == "line-gap-width" && layer["type"]?.GetValue<string>() != "line";

    [Fact]
    public void FilterDiagnosticsFollowPropertyOccurrenceOrderAndLayerIsSkippedOnce()
    {
        var paintThenFilter = StyleCompiler.Compile("""
            {
              "version": 8,
              "sources": {"source": {"type": "vector", "tiles": ["x"]}},
              "layers": [
                {"id":"bad-a", "type":"fill", "source":"source", "source-layer":"features",
                 "paint":{"fill-pattern":["get","pattern"]},
                 "filter":["nonsense-op"]},
                {"id":"good-a", "type":"fill", "source":"source", "source-layer":"features"}
              ]
            }
            """);
        Assert.DoesNotContain(paintThenFilter.Layers, layer => layer.Id == "bad-a");
        Assert.Contains(paintThenFilter.Layers, layer => layer.Id == "good-a");
        Assert.Equal(
            ["layers[0].paint.fill-pattern", "layers[0].filter"],
            paintThenFilter.Diagnostics.Select(d => d.JsonPath).ToArray());

        var filterThenPaint = StyleCompiler.Compile("""
            {
              "version": 8,
              "sources": {"source": {"type": "vector", "tiles": ["x"]}},
              "layers": [
                {"id":"bad-b", "type":"fill", "source":"source", "source-layer":"features",
                 "filter":["nonsense-op"],
                 "paint":{"fill-pattern":["get","pattern"]}},
                {"id":"good-b", "type":"fill", "source":"source", "source-layer":"features"}
              ]
            }
            """);
        Assert.DoesNotContain(filterThenPaint.Layers, layer => layer.Id == "bad-b");
        Assert.Contains(filterThenPaint.Layers, layer => layer.Id == "good-b");
        Assert.Equal(
            ["layers[0].filter", "layers[0].paint.fill-pattern"],
            filterThenPaint.Diagnostics.Select(d => d.JsonPath).ToArray());
        Assert.All(filterThenPaint.Diagnostics, diagnostic =>
        {
            Assert.Equal(StyleErrorCode.Unsupported, diagnostic.Code);
            Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
            Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
        });
    }

    private static CompiledFilter CompileFilter(string expression) =>
        StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"filter\":" + expression)).Layers[0].Filter;

    private static bool Evaluate(
        string expression,
        IReadOnlyDictionary<string, MvtValue> properties,
        MvtGeometryKind kind = MvtGeometryKind.Polygon) =>
        CompileFilter(expression).Matches(StyleTestData.Feature(kind, properties));

    private static string FixturePath() =>
        Environment.GetEnvironmentVariable(FixtureEnvironmentVariable)
        ?? throw new InvalidOperationException($"{FixtureEnvironmentVariable} is not set.");

    private static JsonObject LoadFixture()
    {
        var path = FixturePath();
        Assert.True(File.Exists(path), $"The S2 fixture does not exist: {path}");
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(ExpectedSha256, Convert.ToHexString(SHA256.HashData(bytes)), ignoreCase: true);
        return JsonNode.Parse(bytes) as JsonObject
            ?? throw new InvalidOperationException("The S2 fixture root is not an object.");
    }

    private static string StyleForFilter(JsonNode filter) =>
        """
        {
          "version":8,
          "sources":{"source":{"type":"vector","tiles":["x"]}},
          "layers":[{"id":"filter","type":"fill","source":"source","source-layer":"features","filter":
        """
        + filter.ToJsonString()
        + """
          }]
        }
        """;

    private static List<JsonArray> CollectFilterLeaves(JsonObject fixture)
    {
        var leaves = new List<JsonArray>();
        foreach (var layer in ((JsonArray)fixture["layers"]!).OfType<JsonObject>())
        {
            if (layer["filter"] is JsonNode filter)
            {
                CollectFilterLeaves(filter, leaves);
            }
        }

        return leaves;
    }

    private static void CollectFilterLeaves(JsonNode? node, List<JsonArray> leaves)
    {
        if (node is not JsonArray expression
            || expression.Count == 0
            || expression[0] is not JsonValue operationValue
            || !operationValue.TryGetValue<string>(out var operation))
        {
            return;
        }

        switch (operation)
        {
            case "all":
            case "any":
            case "none":
                for (var index = 1; index < expression.Count; index++)
                {
                    CollectFilterLeaves(expression[index], leaves);
                }

                break;
            case "!":
                if (expression.Count > 1)
                {
                    CollectFilterLeaves(expression[1], leaves);
                }

                break;
            case "==":
            case "!=":
            case "<":
            case "<=":
            case ">":
            case ">=":
            case "in":
            case "!in":
            case "has":
            case "!has":
                leaves.Add(expression);
                break;
        }
    }

    private static int CountFilters(JsonObject fixture, string operation)
    {
        var count = 0;
        foreach (var layer in ((JsonArray)fixture["layers"]!).OfType<JsonObject>())
        {
            CountFilters(layer["filter"], operation, ref count);
        }

        return count;
    }

    private static void CountFilters(JsonNode? node, string operation, ref int count)
    {
        if (node is not JsonArray expression
            || expression.Count == 0
            || expression[0] is not JsonValue operationValue
            || !operationValue.TryGetValue<string>(out var current))
        {
            return;
        }

        if (string.Equals(operation, current, StringComparison.Ordinal))
        {
            count++;
        }

        foreach (var child in expression.Skip(1))
        {
            CountFilters(child, operation, ref count);
        }
    }

    private static IReadOnlyDictionary<string, int> ShapeCounts(IEnumerable<JsonArray> leaves)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var filter in leaves)
        {
            var key = FilterShape(filter);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        return counts;
    }

    private static IReadOnlyDictionary<string, int> ExpectedShapeCounts() =>
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["==:property:string"] = 112,
            ["in:property:string"] = 68,
            ["==:property:number"] = 35,
            ["!has:property"] = 34,
            ["==:$type:string"] = 33,
            ["!in:property:string"] = 28,
            ["has:property"] = 28,
            ["!=:property:number"] = 14,
            ["!=:property:string"] = 10,
            [">=:property:number"] = 8,
            ["<:property:number"] = 4,
            ["<=:property:number"] = 3,
            ["in:property:number"] = 1,
        };

    private static string FilterShape(JsonArray filter)
    {
        var operation = filter[0]!.GetValue<string>();
        if (operation is "has" or "!has")
        {
            return $"{operation}:property";
        }

        var property = filter[1]!.GetValue<string>();
        var literal = filter[2]!;
        var literalKind = JsonDocument.Parse(literal.ToJsonString()).RootElement.ValueKind switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            _ => "other",
        };
        return $"{operation}:{(property == "$type" ? "$type" : "property")}:{literalKind}";
    }

    private static bool IsFillOrLine(JsonObject layer) =>
        layer["type"]?.GetValue<string>() is "fill" or "line";

    private sealed record NumericCase(
        string Name,
        MvtValue Value,
        string Literal,
        bool Equal,
        bool Less,
        bool Greater);
}
