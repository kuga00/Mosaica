using System.Collections;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Mosaica.Core.Sources;

namespace Mosaica.Style.Tests;

/// <summary>Compilation, validation, immutable-IR, and dependency tests.</summary>
public class StyleCompilerTests
{
    [B1OptInFact]
    public void FixtureZeroGapRoadIsNotSkipped()
    {
        var json = File.ReadAllText(Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE")!);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var layers = document.RootElement.GetProperty("layers").EnumerateArray().ToArray();
        var index = Array.FindIndex(layers, layer => layer.GetProperty("id").GetString() == "road_minor");
        Assert.True(index >= 0);
        Assert.Equal(0, layers[index].GetProperty("paint").GetProperty("line-gap-width").GetDouble());
        var style = StyleCompiler.Compile(json);
        var road = Assert.Single(style.Layers, layer => layer.Id == "road_minor");
        Assert.Equal(StyleLayerType.Line, road.Type);
        var paint = road.EvaluateLine(new StyleEvaluationContext(14, null));
        Assert.True(paint.IsSuccess);
        Assert.Equal((byte)255, paint.Value.Color.R);
        Assert.Equal((byte)255, paint.Value.Color.G);
        Assert.Equal((byte)255, paint.Value.Color.B);
        Assert.DoesNotContain(style.Diagnostics, diagnostic => diagnostic.Disposition == DiagnosticDisposition.SkipLayer
            && diagnostic.JsonPath.StartsWith($"layers[{index}].", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("0.0")]
    public void ZeroLineGapIsEquivalentToOmission(string gap)
    {
        const string paint = "\"line-color\":\"#ffffff\",\"line-opacity\":0.7,\"line-width\":3";
        var omitted = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"paint\":{" + paint + "}", "line"));
        var explicitZero = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            ",\"paint\":{\"line-gap-width\":" + gap + "," + paint + "}", "line"));
        var expected = Assert.Single(omitted.Layers).Line!;
        var actual = Assert.Single(explicitZero.Layers).Line!;
        Assert.Empty(explicitZero.Diagnostics);
        Assert.Equal(expected.Color, actual.Color);
        Assert.Equal(expected.Opacity, actual.Opacity);
        Assert.Equal(expected.Width, actual.Width);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("\"0\"")]
    [InlineData("null")]
    [InlineData("false")]
    public void InvalidLineGapStillSkipsLayer(string gap)
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            ",\"paint\":{\"line-gap-width\":" + gap + "}", "line"));
        Assert.Empty(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal("layers[0].paint.line-gap-width", diagnostic.JsonPath);
        Assert.Equal(StyleErrorCode.InvalidValue, diagnostic.Code);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void ZeroLineGapDoesNotBypassFollowingPaintValidation()
    {
        var error = Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"line-gap-width\":0,\"line-width\":-1}", "line")));
        Assert.Equal("layers[0].paint.line-width", error.JsonPath);
    }

    [Fact]
    public void MinimalStyle_Compiles()
    {
        var style = StyleCompiler.Compile(StyleTestData.Minimal);

        Assert.Single(style.Sources);
        Assert.Single(style.Layers);
    }

    [Fact]
    public void Utf8Overload_Compiles()
    {
        var style = StyleCompiler.Compile(Encoding.UTF8.GetBytes(StyleTestData.Minimal));

        Assert.Single(style.Layers);
    }

    [Fact]
    public void Layers_PreserveJsonOrder()
    {
        var json = """
            {
              "version": 8,
              "sources": {"s":{"type":"vector","url":"map://source"}},
              "layers": [
                {"id":"first","type":"line","source":"s","source-layer":"road"},
                {"id":"second","type":"line","source":"s","source-layer":"road"}
              ]
            }
            """;

        var style = StyleCompiler.Compile(json);

        Assert.Equal(["first", "second"], style.Layers.Select(layer => layer.Id));
        Assert.Equal(["first", "second"], style.GetLayersFor("s", "road", 1).Select(layer => layer.Id));
    }

    [Fact]
    public void SourceFields_AreRetainedWithDefaults()
    {
        var source = StyleCompiler.Compile(StyleTestData.Minimal).Sources[0];

        Assert.Equal("source", source.Id);
        Assert.Equal(StyleSourceType.Vector, source.Type);
        Assert.Null(source.Reference.SingleReference);
        Assert.Single(source.Reference.TileTemplates);
        Assert.Equal(0, source.MinZoom);
        Assert.Equal(22, source.MaxZoom);
        Assert.Equal(new GeoBounds(-180, -85.051129, 180, 85.051129), source.Bounds);
        Assert.False(source.HasExplicitMinZoom);
        Assert.False(source.HasExplicitMaxZoom);
        Assert.False(source.HasExplicitBounds);
    }

    [Fact]
    public void Source_ExplicitFlagsAreRetainedForValidatedMembers()
    {
        var json = StyleTestData.StyleWithSourceFields(
            ",\"url\":\"map://source\",\"tiles\":[\"relative/{z}/{x}/{y}\"],\"minzoom\":3,\"maxzoom\":20,\"bounds\":[-10,-20,30,40]");

        var source = StyleCompiler.Compile(json).Sources[0];

        Assert.Equal("map://source", source.Reference.SingleReference);
        Assert.Single(source.Reference.TileTemplates);
        Assert.Equal(3, source.MinZoom);
        Assert.Equal(20, source.MaxZoom);
        Assert.Equal(new GeoBounds(-10, -20, 30, 40), source.Bounds);
        Assert.True(source.HasExplicitMinZoom);
        Assert.True(source.HasExplicitMaxZoom);
        Assert.True(source.HasExplicitBounds);
    }

    [Fact]
    public void FillDefaults_AreStable()
    {
        var layer = StyleCompiler.Compile(StyleTestData.Minimal).Layers[0];

        Assert.Equal(StyleLayerType.Fill, layer.Type);
        Assert.Equal(0, layer.MinZoom);
        Assert.Equal(24, layer.MaxZoom);
        Assert.NotNull(layer.Fill);
        Assert.Null(layer.Line);
        Assert.Equal((byte)0, layer.Fill.Color.R);
        Assert.Equal((byte)255, layer.Fill.Color.A);
        Assert.Equal(1, layer.Fill.Opacity);
        Assert.Equal(layer.Fill.Color, layer.Fill.OutlineColor);
    }

    [Fact]
    public void LineDefaults_AreStable()
    {
        var layer = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields("", "line")).Layers[0];

        Assert.Null(layer.Fill);
        Assert.NotNull(layer.Line);
        Assert.Equal((byte)0, layer.Line.Color.R);
        Assert.Equal((byte)255, layer.Line.Color.A);
        Assert.Equal(1, layer.Line.Opacity);
        Assert.Equal(1, layer.Line.Width);
    }

    [Fact]
    public void ExplicitFillPaint_IsRetained()
    {
        var json = StyleTestData.StyleWithLayerFields(
            ",\"paint\":{\"fill-color\":\"#a0c8f0\",\"fill-opacity\":0.8,\"fill-outline-color\":\"#01020304\"}");

        var paint = StyleCompiler.Compile(json).Layers[0].Fill!;

        Assert.Equal((byte)0xa0, paint.Color.R);
        Assert.Equal((byte)0xc8, paint.Color.G);
        Assert.Equal((byte)0xf0, paint.Color.B);
        Assert.Equal((byte)255, paint.Color.A);
        Assert.Equal(0.8, paint.Opacity);
        Assert.Equal((byte)4, paint.OutlineColor.A);
    }

    [Fact]
    public void VisibilityAndLayerZoom_AreRetained()
    {
        var json = StyleTestData.StyleWithLayerFields(
            ",\"minzoom\":3,\"maxzoom\":7,\"layout\":{\"visibility\":\"none\"}");

        var layer = StyleCompiler.Compile(json).Layers[0];

        Assert.False(layer.Visible);
        Assert.Equal(3, layer.MinZoom);
        Assert.Equal(7, layer.MaxZoom);
        Assert.False(layer.IsVisibleAt(3));
    }

    [Fact]
    public void LayerZoomBounds_AreInclusiveThenExclusive()
    {
        var layer = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(",\"minzoom\":3,\"maxzoom\":7")).Layers[0];

        Assert.True(layer.IsVisibleAt(3));
        Assert.False(layer.IsVisibleAt(7));
    }

    [Fact]
    public void GetLayersFor_FiltersAllCandidateDimensionsOrdinally()
    {
        var json = """
            {
              "version":8,
              "sources":{
                "lower":{"type":"vector","url":"x"},
                "upper":{"type":"vector","url":"y"}
              },
              "layers":[
                {"id":"yes","type":"fill","source":"lower","source-layer":"land"},
                {"id":"source","type":"fill","source":"upper","source-layer":"land"},
                {"id":"source-layer","type":"fill","source":"lower","source-layer":"LAND"},
                {"id":"zoom","type":"fill","source":"lower","source-layer":"land","minzoom":5},
                {"id":"hidden","type":"fill","source":"lower","source-layer":"land","layout":{"visibility":"none"}}
              ]
            }
            """;

        var layers = StyleCompiler.Compile(json).GetLayersFor("lower", "land", 4);

        Assert.Single(layers);
        Assert.Equal("yes", layers[0].Id);
    }

    [Fact]
    public void ReturnedCollections_AreActuallyReadOnly()
    {
        var style = StyleCompiler.Compile(StyleTestData.Minimal);

        AssertReadOnly(style.Sources);
        AssertReadOnly(style.Layers);
        AssertReadOnly(style.Sources[0].Reference.TileTemplates);
        AssertReadOnly(style.GetLayersFor("source", "features", 0));
    }

    [Fact]
    public void ConstantPaint_HasNoDependencies()
    {
        var layer = StyleCompiler.Compile(StyleTestData.Minimal).Layers[0];

        Assert.Equal(ExpressionClass.Constant, layer.PaintClass);
        Assert.Equal(StyleDependencies.None, layer.PaintDependencies);
    }

    [Fact]
    public void Revisions_AreSequentiallyMonotonicAndHaveNoSetter()
    {
        var first = StyleCompiler.Compile(StyleTestData.Minimal);
        var second = StyleCompiler.Compile(StyleTestData.Minimal);

        Assert.True(first.Revision < second.Revision);
        Assert.Null(typeof(CompiledStyle).GetProperty(nameof(CompiledStyle.Revision))!.SetMethod);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Revisions_AreUniqueUnderConcurrency()
    {
        const int count = 500;
        using var start = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, count)
            .Select(_ => Task.Run(() =>
            {
                start.Wait();
                return StyleCompiler.Compile(StyleTestData.Minimal).Revision;
            }))
            .ToArray();

        start.Set();
        var revisions = await Task.WhenAll(tasks);

        Assert.Equal(count, revisions.Distinct().Count());
    }

    [Fact]
    public void Parsing_IsCultureIndependent()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var layer = StyleCompiler.Compile(
                StyleTestData.StyleWithLayerFields(
                    ",\"paint\":{\"fill-color\":\"#a0c8f0\",\"fill-opacity\":0.8}")).Layers[0];

            Assert.Equal(0.8, layer.Fill!.Opacity);
            Assert.Equal((byte)0xa0, layer.Fill.Color.R);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    public void OpacityOutsideRange_IsRejected(double opacity)
    {
        var json = StyleTestData.StyleWithLayerFields(
            ",\"paint\":{\"fill-opacity\":"
            + opacity.ToString(CultureInfo.InvariantCulture)
            + "}");

        Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(json));
    }

    [Fact]
    public void NonFiniteOpacityAndWidth_AreRejected()
    {
        Assert.Throws<StyleCompileException>(() =>
            StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"fill-opacity\":1e400}")));
        Assert.Throws<StyleCompileException>(() =>
            StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"line-width\":1e400}", "line")));
    }

    [Fact]
    public void WidthZero_IsAcceptedAndNegativeRejected()
    {
        var accepted = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(",\"paint\":{\"line-width\":0}", "line"));

        Assert.Equal(0, accepted.Layers[0].Line!.Width);
        Assert.Throws<StyleCompileException>(() =>
            StyleCompiler.Compile(
                StyleTestData.StyleWithLayerFields(",\"paint\":{\"line-width\":-1}", "line")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void OpacityBoundary_IsAccepted(double opacity)
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"fill-opacity\":"
                + opacity.ToString(CultureInfo.InvariantCulture)
                + "}"));

        Assert.Equal(opacity, style.Layers[0].Fill!.Opacity);
    }

    [Theory]
    [InlineData(",\"minzoom\":-1")]
    [InlineData(",\"maxzoom\":25")]
    [InlineData(",\"minzoom\":5,\"maxzoom\":4")]
    public void InvalidLayerZoom_IsRejected(string fields)
    {
        Assert.Throws<StyleCompileException>(() =>
            StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(fields)));
    }

    [Theory]
    [InlineData("""{"version":7,"sources":{},"layers":[]}""")]
    [InlineData("""{"version":9,"sources":{},"layers":[]}""")]
    [InlineData("""{"sources":{},"layers":[]}""")]
    [InlineData("""{"version":8,"layers":[]}""")]
    [InlineData("""{"version":8,"sources":{}}""")]
    public void MissingOrUnsupportedRootContract_IsRejected(string json)
    {
        Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(json));
    }

    [Fact]
    public void NullAndMalformedJson_HaveDistinctFailures()
    {
        Assert.Throws<ArgumentNullException>(() => StyleCompiler.Compile((string)null!));

        var exception = Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile("""{"version":"""));
        Assert.Equal(StyleErrorCode.Syntax, exception.Code);
        Assert.Equal("$", exception.JsonPath);
    }

    [Fact]
    public void UnsupportedFilter_HasExactOperandPathAndCode()
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"filter\":[\"==\",[\"get\",\"x\"],[\"feature-state\",\"y\"]]"));
        var diagnostic = Assert.Single(style.Diagnostics);

        Assert.Empty(style.Layers);
        Assert.Equal(StyleErrorCode.Unsupported, diagnostic.Code);
        Assert.Equal("layers[0].filter[2]", diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void FillPattern_AcceptsOnlyNonemptyNames()
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"paint\":{\"fill-pattern\":\"wetland\"}"));
        Assert.Empty(style.Diagnostics);
        Assert.Equal("wetland", Assert.Single(style.Layers).FillPattern);
        var empty = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"paint\":{\"fill-pattern\":\"\"}"));
        Assert.Empty(empty.Layers);
        Assert.Equal(DiagnosticDisposition.SkipLayer, Assert.Single(empty.Diagnostics).Disposition);
    }

    [Fact]
    public void UnknownPaint_HasExactPropertyPathAndCode()
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"fill-pattern\":[\"get\",\"x\"]}"));

        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(StyleErrorCode.Unsupported, diagnostic.Code);
        Assert.Equal("layers[0].paint.fill-pattern", diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void Undefined_source_is_skipped_with_layer_diagnostic()
    {
        var json = StyleTestData.Minimal.Replace(
            @"""source"": ""source""",
            @"""source"": ""missing""",
            StringComparison.Ordinal);

        var style = StyleCompiler.Compile(json);

        Assert.Empty(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(StyleErrorCode.UndefinedSource, diagnostic.Code);
        Assert.Equal("layers[0].source", diagnostic.JsonPath);
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Message));
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void Diagnostics_preserve_document_order_deterministically()
    {
        var json = """
            {
              "version":8,
              "sources":{"s":{"type":"vector","url":"x"}},
              "layers":[
                {"id":"zero","type":"fill","source":"s","source-layer":"x"},
                {"id":"one","type":"fill","source":"missing-one","source-layer":"x"},
                {"id":"two","type":"fill","source":"s","source-layer":"x"},
                {"id":"three","type":"fill","source":"s","source-layer":"x"},
                {"id":"four","type":"fill","source":"missing-four","source-layer":"x"},
                {"id":"five","type":"fill","source":"s","source-layer":"x"},
                {"id":"six","type":"fill","source":"s","source-layer":"x"},
                {"id":"seven","type":"fill","source":"missing-seven","source-layer":"x"}
              ]
            }
            """;

        var first = StyleCompiler.Compile(json);
        var second = StyleCompiler.Compile(json);

        Assert.Equal(
            ["layers[1].source", "layers[4].source", "layers[7].source"],
            first.Diagnostics.Select(diagnostic => diagnostic.JsonPath));
        Assert.Equal(
            ["zero", "two", "three", "five", "six"],
            first.Layers.Select(layer => layer.Id));
        Assert.Equal(
            ["zero", "two", "three", "five", "six"],
            second.Layers.Select(layer => layer.Id));
        Assert.Equal(Project(first.Diagnostics), Project(second.Diagnostics));

        static (StyleErrorCode, string, string, RecoveryScope, DiagnosticDisposition)[] Project(
            IEnumerable<StyleDiagnostic> diagnostics) =>
            diagnostics
                .Select(diagnostic => (
                    diagnostic.Code,
                    diagnostic.JsonPath,
                    diagnostic.Message,
                    diagnostic.Scope,
                    diagnostic.Disposition))
                .ToArray();
    }

    [Fact]
    public void Valid_style_has_empty_diagnostics()
    {
        var diagnostics = StyleCompiler.Compile(StyleTestData.Minimal).Diagnostics;

        Assert.NotNull(diagnostics);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void Diagnostics_are_exposed_as_read_only_list()
    {
        var property = typeof(CompiledStyle).GetProperty(nameof(CompiledStyle.Diagnostics));
        var diagnostics = StyleCompiler.Compile(StyleTestData.Minimal).Diagnostics;

        Assert.NotNull(property);
        Assert.Equal(typeof(IReadOnlyList<StyleDiagnostic>), property.PropertyType);
        AssertReadOnly(diagnostics);
    }

    [Fact]
    public void Unconverted_failures_remain_fatal_in_s1a()
    {
        AssertFailure("{\"version\":", StyleErrorCode.Syntax);
        AssertFailure("""{"sources":{},"layers":[]}""", StyleErrorCode.MissingRequiredProperty);
        AssertFailure("""{"version":8,"layers":[]}""", StyleErrorCode.MissingRequiredProperty);
        AssertFailure("""{"version":8,"sources":{}}""", StyleErrorCode.MissingRequiredProperty);
        AssertLayerDiagnostic(
            """{"version":8,"sources":{"s":{"type":"vector","url":"x"}},"layers":[{"id":"a","type":"fill","source-layer":"x"}]}""",
            StyleErrorCode.MissingRequiredProperty,
            "layers[0].source");
        AssertLayerDiagnostic(
            """{"version":8,"sources":{"s":{"type":"vector","url":"x"}},"layers":[{"id":"a","type":"fill","source":"s"}]}""",
            StyleErrorCode.MissingRequiredProperty,
            "layers[0].source-layer");

        static void AssertFailure(string json, StyleErrorCode code) =>
            Assert.Equal(
                code,
                Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(json)).Code);

        static void AssertLayerDiagnostic(string json, StyleErrorCode code, string path)
        {
            var style = StyleCompiler.Compile(json);
            var diagnostic = Assert.Single(style.Diagnostics);
            Assert.Empty(style.Layers);
            Assert.Equal(code, diagnostic.Code);
            Assert.Equal(path, diagnostic.JsonPath);
            Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
            Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
        }
    }

    [Fact]
    public void Skipped_layer_id_remains_reserved()
    {
        var json = """
            {
              "version":8,
              "sources":{"s":{"type":"vector","url":"x"}},
              "layers":[
                {"id":"dup","type":"fill","source":"missing","source-layer":"x"},
                {"id":"dup","type":"fill","source":"s","source-layer":"x"}
              ]
            }
            """;

        var exception = Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(json));

        Assert.Equal(StyleErrorCode.DuplicateProperty, exception.Code);
        Assert.Equal("layers[1].id", exception.JsonPath);
    }

    [Theory]
    [InlineData("circle")]
    [InlineData("background")]
    public void UnsupportedLayerType_IsRejected(string type)
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields("", type));

        Assert.Empty(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(StyleErrorCode.Unsupported, diagnostic.Code);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void Duplicate_layer_id_is_fatal()
    {
        var duplicate = """
            {
              "version":8,
              "sources":{"s":{"type":"vector","url":"x"}},
              "layers":[
                {"id":"same","type":"fill","source":"s","source-layer":"a"},
                {"id":"same","type":"fill","source":"s","source-layer":"b"}
              ]
            }
            """;
        var exception = Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(duplicate));

        Assert.Equal(StyleErrorCode.DuplicateProperty, exception.Code);
        Assert.Equal("layers[1].id", exception.JsonPath);
    }

    [Theory]
    [InlineData("""{"version":8,"sources":{"s":{"type":"vector","url":"x"}},"layers":[{"id":"a","type":"fill","source":"s"}]}""", StyleErrorCode.MissingRequiredProperty, "layers[0].source-layer")]
    [InlineData("""{"version":8,"sources":{"s":{"type":"vector","url":"x"}},"layers":[{"id":"a","type":"fill","source":"s","source-layer":""}]}""", StyleErrorCode.InvalidValue, "layers[0].source-layer")]
    public void MissingOrBlankLayerSourceReferences_AreDiagnosed(
        string json,
        object expectedCodeValue,
        string expectedPath)
    {
        var expectedCode = (StyleErrorCode)expectedCodeValue;
        var style = StyleCompiler.Compile(json);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Empty(style.Layers);
        Assert.Equal(expectedCode, diagnostic.Code);
        Assert.Equal(expectedPath, diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void BlankLayerId_RemainsFatal()
    {
        var json = """{"version":8,"sources":{"s":{"type":"vector","url":"x"}},"layers":[{"id":"","type":"fill","source":"s","source-layer":"x"}]}""";

        var exception = Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(json));

        Assert.Equal(StyleErrorCode.InvalidValue, exception.Code);
        Assert.Equal("layers[0].id", exception.JsonPath);
    }

    [Theory]
    [InlineData(",\"paint\":{\"fill-pattern\":[\"get\",\"x\"]}", DiagnosticDisposition.SkipLayer, false)]
    [InlineData(",\"paint\":{\"made-up\":1}", DiagnosticDisposition.SkipLayer, false)]
    [InlineData(",\"layout\":{\"line-cap\":\"round\"}", DiagnosticDisposition.DefaultProperty, true)]
    public void UnsupportedPaintOrLayoutProperty_IsRejected(
        string fields,
        object expectedDispositionValue,
        bool expectedLayer)
    {
        var expectedDisposition = (DiagnosticDisposition)expectedDispositionValue;
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(fields));

        Assert.Equal(expectedLayer, style.Layers.Count == 1);
        Assert.Equal(expectedDisposition, Assert.Single(style.Diagnostics).Disposition);
    }

    [Fact]
    public void SupportedLineDashArray_IsAccepted()
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"line-dasharray\":[1,2]}",
                "line"));

        Assert.Single(style.Layers);
        Assert.Empty(style.Diagnostics);
    }

    [Theory]
    [InlineData("red")]
    [InlineData("#xyzxyz")]
    public void UnsupportedOrInvalidColors_AreRejected(string color)
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"fill-color\":\"" + color + "\"}"));

        Assert.Empty(style.Layers);
        Assert.Equal(DiagnosticDisposition.SkipLayer, Assert.Single(style.Diagnostics).Disposition);
    }

    [Theory]
    [InlineData("""["feature-state","selected"]""")]
    [InlineData("""["global-state","theme"]""")]
    public void DynamicPaintExpressions_AreRecognizedAndRejected(string expression)
    {
        var exception = Assert.Throws<StyleCompileException>(() =>
            StyleCompiler.Compile(
                StyleTestData.StyleWithLayerFields(
                    ",\"paint\":{\"fill-opacity\":" + expression + "}")));

        Assert.Equal(StyleErrorCode.Unsupported, exception.Code);
    }

    [Fact]
    public void UnknownRootProperties_DoNotChangeSourcesOrLayers()
    {
        var expected = StyleCompiler.Compile(StyleTestData.Minimal);
        var actual = StyleCompiler.Compile(StyleTestData.Minimal.Insert(1, """
            "id":"bright","owner":"example","created":1,"modified":2,
            "transition":{},"terrain":{},"fog":{},"sky":{},"projection":{"type":"globe"},
            """));

        Assert.Empty(actual.Diagnostics);
        var source = Assert.Single(actual.Sources);
        Assert.Equal(expected.Sources[0].Id, source.Id);
        Assert.Equal(expected.Sources[0].Reference.TileTemplates, source.Reference.TileTemplates);
        var layer = Assert.Single(actual.Layers);
        var baseline = expected.Layers[0];
        Assert.Equal((baseline.Id, baseline.Type, baseline.SourceId, baseline.SourceLayer),
            (layer.Id, layer.Type, layer.SourceId, layer.SourceLayer));
    }

    [Fact]
    public void InvalidSprite_IsStillDiagnosedAlongsideUnknownRootProperties()
    {
        var style = StyleCompiler.Compile("""{"version":8,"id":"bright","sprite":1,"sources":{},"layers":[]}""");

        Assert.Null(style.Sprite);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal((StyleErrorCode.InvalidValue, "sprite", DiagnosticDisposition.IgnoreRoot),
            (diagnostic.Code, diagnostic.JsonPath, diagnostic.Disposition));
    }

    [Fact]
    public void UnknownLayerProperty_StillSkipsTheLayer()
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"owner\":\"example\""));

        Assert.Empty(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal((StyleErrorCode.Unsupported, "layers[0].owner", DiagnosticDisposition.SkipLayer),
            (diagnostic.Code, diagnostic.JsonPath, diagnostic.Disposition));
    }

    [Fact]
    public void ExplicitRootMetadataAndLight_AreIgnored()
    {
        var json = """
            {
              "version":8,
              "name":"fixture",
              "metadata":{"owner":"tests"},
              "center":[0,0],
              "zoom":1,
              "bearing":0,
              "pitch":0,
              "light":{"anchor":"map"},
              "sources":{"s":{"type":"vector","url":"x"}},
              "layers":[]
            }
            """;

        Assert.Empty(StyleCompiler.Compile(json).Layers);
    }

    [Theory]
    [InlineData("""{"version":8,"version":8,"sources":{},"layers":[]}""")]
    [InlineData("""{"version":8,"sources":{"s":{"type":"vector","url":"x"},"s":{"type":"vector","url":"y"}},"layers":[]}""")]
    [InlineData("""{"version":8,"sources":{"s":{"type":"vector","url":"x"}},"layers":[{"id":"a","id":"b","type":"fill","source":"s","source-layer":"x"}]}""")]
    [InlineData("""{"version":8,"sources":{"s":{"type":"vector","url":"x"}},"layers":[{"id":"a","type":"fill","source":"s","source-layer":"x","paint":{"fill-color":"#000000","fill-color":"#ffffff"}}]}""")]
    public void DuplicateJsonProperties_UseLastValueWithDiagnostic(string json)
    {
        var style = StyleCompiler.Compile(json);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(StyleErrorCode.DuplicateProperty, diagnostic.Code);
        Assert.Equal(RecoveryScope.Property, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Disposition);
    }

    [Fact]
    public void StyleAssembly_DependsOnCoreButNotOtherMosaicaOrRenderingAssemblies()
    {
        var references = typeof(StyleCompiler).Assembly
            .GetReferencedAssemblies()
            .Select(reference => reference.Name!)
            .ToArray();
        var mosaicaReferences = references
            .Where(name => name.StartsWith("Mosaica.", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(["Mosaica.Core"], mosaicaReferences);
        Assert.DoesNotContain(references, name =>
            name.Contains("Skia", StringComparison.OrdinalIgnoreCase)
            || name.Contains(".UI", StringComparison.Ordinal)
            || name.Contains(".Http", StringComparison.Ordinal));

        var project = XDocument.Load(
            Path.Combine(FindRepositoryRoot(), "src", "Mosaica.Style", "Mosaica.Style.csproj"));
        Assert.Equal(
            [@"..\Mosaica.Core\Mosaica.Core.csproj"],
            ProjectReferences(project));
        Assert.Empty(project.Descendants("PackageReference"));
    }

    [Fact]
    public void StyleTests_DirectlyReferenceOnlyStyle()
    {
        var project = XDocument.Load(
            Path.Combine(
                FindRepositoryRoot(),
                "tests",
                "Mosaica.Style.Tests",
                "Mosaica.Style.Tests.csproj"));

        Assert.Equal(
            [@"..\..\src\Mosaica.Style\Mosaica.Style.csproj"],
            ProjectReferences(project));
    }

    private static void AssertReadOnly<T>(IReadOnlyList<T> values)
    {
        var list = Assert.IsAssignableFrom<IList>(values);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list.Add(default(T)));
    }

    private static string[] ProjectReferences(XDocument project) =>
        project
            .Descendants("ProjectReference")
            .Select(reference => (string)reference.Attribute("Include")!)
            .ToArray();

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException(
            $"Could not find Mosaica.slnx above test base directory '{AppContext.BaseDirectory}'.");
    }
}
