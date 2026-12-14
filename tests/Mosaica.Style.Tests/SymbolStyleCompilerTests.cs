using Mosaica.Core.Mvt;
using System.Text.Json;

namespace Mosaica.Style.Tests;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class SymbolOptInFactAttribute : FactAttribute
{
    public SymbolOptInFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE")))
        {
            Skip = "Set MOSAICA_STYLE_FIXTURE to run the symbol fixture gate.";
        }
    }
}

public sealed class SymbolStyleCompilerTests
{
    [Fact]
    public void SymbolLayer_CompilesAsInternalTypedModel_AndMatchesAllGeometryKinds()
    {
        var layer = CompileLayer("{\"text-field\":\"{name}\",\"text-font\":[\"A\",\"B\"],\"symbol-placement\":\"point\"}");

        Assert.Equal(StyleLayerType.Symbol, layer.Type);
        Assert.Null(layer.Fill);
        Assert.Null(layer.Line);
        Assert.NotNull(layer.Symbol);
        Assert.True(layer.Matches(StyleTestData.Feature(MvtGeometryKind.Point)));
        Assert.True(layer.Matches(StyleTestData.Feature(MvtGeometryKind.LineString)));
        Assert.True(layer.Matches(StyleTestData.Feature(MvtGeometryKind.Polygon)));
    }

    [Fact]
    public void SymbolLayer_FilterFalseRejectsFeatureWithoutGeometryGate()
    {
        var json = StyleTestData.StyleWithLayerFields(
            ",\"filter\":[\"==\",[\"get\",\"x\"],\"yes\"]", "symbol");
        var layer = Assert.Single(StyleCompiler.Compile(json).Layers);
        var feature = StyleTestData.Feature(MvtGeometryKind.Polygon, new Dictionary<string, MvtValue>
        {
            ["x"] = MvtValue.FromString("no"),
        });

        Assert.False(layer.Matches(feature));
    }

    [Fact]
    public void SymbolDefaults_ExposeTheCompleteTypedShape()
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(string.Empty, "symbol"));
        var result = style.Layers[0].EvaluateSymbol(new StyleEvaluationContext(3, null));

        Assert.Equal(SymbolPlacement.Point, result.Placement);
        Assert.Equal(250, result.Spacing);
        Assert.False(result.AvoidEdges);
        Assert.Null(result.SortKey);
        Assert.Equal(SymbolZOrder.Auto, result.ZOrder);
        Assert.Equal(string.Empty, result.Text.Field.Value);
        Assert.Equal(["Open Sans Regular", "Arial Unicode MS Regular"], result.Text.Font);
        Assert.Equal(16, result.Text.Size);
        Assert.Equal(10, result.Text.MaxWidth);
        Assert.Equal(1.2, result.Text.LineHeight);
        Assert.Equal(0, result.Text.LetterSpacing);
        Assert.Equal(SymbolJustify.Center, result.Text.Justify);
        Assert.Equal(SymbolAnchor.Center, result.Text.Anchor);
        Assert.Equal([0.0, 0.0], result.Text.Offset);
        Assert.Equal(0, result.Text.Rotate);
        Assert.Equal(2, result.Text.Padding);
        Assert.Equal(SymbolRotationAlignment.Auto, result.Text.RotationAlignment);
        Assert.Equal(SymbolTransform.None, result.Text.Transform);
        Assert.False(result.Text.AllowOverlap);
        Assert.False(result.Text.IgnorePlacement);
        Assert.False(result.Text.Optional);
        Assert.Equal(string.Empty, result.Icon.Image.Value);
        Assert.Equal(1, result.Icon.Size);
        Assert.Equal(0, result.Icon.Rotate);
        Assert.Equal(2, result.Icon.Padding);
        Assert.Equal(SymbolRotationAlignment.Auto, result.Icon.RotationAlignment);
        Assert.False(result.Icon.AllowOverlap);
        Assert.False(result.Icon.IgnorePlacement);
        Assert.False(result.Icon.Optional);
        Assert.Equal(new StyleColor(0, 0, 0, 255), result.TextColor);
        Assert.Equal(1, result.TextOpacity);
        Assert.Equal(new StyleColor(0, 0, 0, 0), result.TextHaloColor);
        Assert.Equal(0, result.TextHaloWidth);
        Assert.Equal(0, result.TextHaloBlur);
        Assert.Equal(1, result.IconOpacity);
    }

    [Fact]
    public void SymbolAllLayoutProperties_RetainNonDefaultTypedValues()
    {
        var layout = """
            {
              "visibility":"none","symbol-placement":"line","symbol-spacing":1,"symbol-avoid-edges":true,
              "symbol-sort-key":-2,"symbol-z-order":"source",
              "text-field":"T-{name}","text-font":["A","B"],"text-size":3,"text-max-width":4,
              "text-line-height":5,"text-letter-spacing":-0.5,"text-justify":"right","text-anchor":"bottom-right",
              "text-offset":[1,-2],"text-rotate":-3,"text-padding":4,"text-rotation-alignment":"map",
              "text-transform":"lowercase","text-allow-overlap":true,"text-ignore-placement":true,"text-optional":true,
              "icon-image":"I-{icon}","icon-size":2,"icon-rotate":-4,"icon-padding":5,
              "icon-rotation-alignment":"viewport","icon-allow-overlap":true,"icon-ignore-placement":true,"icon-optional":true
            }
            """;
        var layer = CompileLayer(layout);
        var feature = StyleTestData.Feature(MvtGeometryKind.Point, new Dictionary<string, MvtValue>
        {
            ["name"] = MvtValue.FromString("N"), ["icon"] = MvtValue.FromString("X"),
        });
        var value = layer.EvaluateSymbol(new StyleEvaluationContext(3, feature));

        Assert.False(layer.Visible);
        Assert.Equal(SymbolPlacement.Line, value.Placement);
        Assert.Equal(1, value.Spacing);
        Assert.True(value.AvoidEdges);
        Assert.Equal(-2, value.SortKey);
        Assert.Equal(SymbolZOrder.Source, value.ZOrder);
        Assert.Equal("T-N", value.Text.Field.Value);
        Assert.Equal(["A", "B"], value.Text.Font);
        Assert.Equal(3, value.Text.Size);
        Assert.Equal(4, value.Text.MaxWidth);
        Assert.Equal(5, value.Text.LineHeight);
        Assert.Equal(-0.5, value.Text.LetterSpacing);
        Assert.Equal(SymbolJustify.Right, value.Text.Justify);
        Assert.Equal(SymbolAnchor.BottomRight, value.Text.Anchor);
        Assert.Equal([1.0, -2.0], value.Text.Offset);
        Assert.Equal(-3, value.Text.Rotate);
        Assert.Equal(4, value.Text.Padding);
        Assert.Equal(SymbolRotationAlignment.Map, value.Text.RotationAlignment);
        Assert.Equal(SymbolTransform.Lowercase, value.Text.Transform);
        Assert.True(value.Text.AllowOverlap);
        Assert.True(value.Text.IgnorePlacement);
        Assert.True(value.Text.Optional);
        Assert.Equal("I-X", value.Icon.Image.Value);
        Assert.Equal(2, value.Icon.Size);
        Assert.Equal(-4, value.Icon.Rotate);
        Assert.Equal(5, value.Icon.Padding);
        Assert.Equal(SymbolRotationAlignment.Viewport, value.Icon.RotationAlignment);
        Assert.True(value.Icon.AllowOverlap);
        Assert.True(value.Icon.IgnorePlacement);
        Assert.True(value.Icon.Optional);
    }

    [Theory]
    [InlineData("symbol-spacing", "{\"stops\":[[1,2]]}")]
    [InlineData("symbol-spacing", "[\"zoom\"]")]
    [InlineData("text-max-width", "{\"stops\":[[1,2]]}")]
    [InlineData("text-line-height", "{\"stops\":[[1,2]]}")]
    [InlineData("text-letter-spacing", "{\"stops\":[[1,2]]}")]
    [InlineData("text-rotate", "{\"stops\":[[1,2]]}")]
    [InlineData("text-padding", "{\"stops\":[[1,2]]}")]
    [InlineData("icon-rotate", "{\"stops\":[[1,2]]}")]
    [InlineData("icon-padding", "{\"stops\":[[1,2]]}")]
    [InlineData("symbol-sort-key", "{\"stops\":[[1,2]]}")]
    public void ConstantOnlyLayoutNumericSlots_RejectObjectOrExpression(string property, string value)
    {
        AssertSymbolSkip($"{{\"{property}\":{value}}}", null, $"layers[0].layout.{property}", StyleErrorCode.Unsupported);
    }

    [Theory]
    [InlineData("symbol-sort-key")]
    [InlineData("icon-image")]
    public void NonInterpolatedSymbolLayoutRejectsInterpolatedZoomCurve(string property)
    {
        AssertSymbolSkip(
            $$"""{"{{property}}":["interpolate",["linear"],["zoom"],12,1,14,3]}""",
            null, $"layers[0].layout.{property}", StyleErrorCode.InvalidValue);
    }

    [Theory]
    [InlineData("symbol-spacing", "0")]
    [InlineData("text-size", "-1")]
    [InlineData("icon-size", "-1")]
    [InlineData("text-max-width", "-1")]
    [InlineData("text-line-height", "-1")]
    [InlineData("text-padding", "-1")]
    [InlineData("icon-padding", "-1")]
    [InlineData("symbol-spacing", "1e999")]
    [InlineData("text-rotate", "1e999")]
    [InlineData("symbol-sort-key", "1e999")]
    public void SymbolNumericRangesAndFiniteContract_AreValidated(string property, string value)
    {
        AssertSymbolSkip($"{{\"{property}\":{value}}}", null, $"layers[0].layout.{property}", StyleErrorCode.InvalidValue);
    }

    [Theory]
    [InlineData("symbol-placement", "LINE")]
    [InlineData("symbol-z-order", "Source")]
    [InlineData("text-justify", "Center")]
    [InlineData("text-anchor", "Top")]
    [InlineData("text-rotation-alignment", "Map")]
    [InlineData("text-transform", "Uppercase")]
    [InlineData("icon-rotation-alignment", "Viewport")]
    public void SymbolEnums_AreOrdinalCaseSensitive(string property, string value)
    {
        AssertSymbolSkip($"{{\"{property}\":\"{value}\"}}", null, $"layers[0].layout.{property}", StyleErrorCode.InvalidValue);
    }

    [Theory]
    [InlineData("\"Arial\"")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("[1]")]
    [InlineData("[\"\"]")]
    [InlineData("[\"   \"]")]
    public void TextFont_RequiresNonEmptyArrayOfNonBlankStrings(string value)
    {
        AssertSymbolSkip($"{{\"text-font\":{value}}}", null, "layers[0].layout.text-font", StyleErrorCode.InvalidValue);
    }

    [Fact]
    public void SymbolCollections_AreDefensiveSnapshots()
    {
        var original = CompileLayer("{}").Symbol!;
        var font = new[] { "A", "B" };
        var offset = new[] { 1.0, 2.0 };
        var rebuilt = RebuildWithCollections(original, font, offset);
        font[0] = "mutated";
        offset[0] = 99;

        var value = rebuilt.Evaluate(new StyleEvaluationContext(0, null));
        Assert.Equal(["A", "B"], value.Text.Font);
        Assert.Equal([1.0, 2.0], value.Text.Offset);
    }

    [Fact]
    public void SymbolFeatureTokens_AreIndependentEvaluationResults()
    {
        var layer = CompileLayer("{\"text-field\":\"{name}\",\"icon-image\":\"{icon}\"}");
        var feature = StyleTestData.Feature(MvtGeometryKind.Point, new Dictionary<string, MvtValue>
        {
            ["name"] = MvtValue.FromString("Tokyo"),
        });

        var result = layer.EvaluateSymbol(new StyleEvaluationContext(10, feature));

        Assert.True(result.Text.Field.IsSuccess);
        Assert.Equal("Tokyo", result.Text.Field.Value);
        Assert.True(result.Icon.Image.IsSuccess);
        Assert.Equal(string.Empty, result.Icon.Image.Value);
    }

    [Fact]
    public void SymbolFeatureTokens_PreserveFailuresIndependentlyInBothDirections()
    {
        var layer = CompileLayer("{\"text-field\":\"{text}\",\"icon-image\":\"{icon}\"}");
        var textOnly = layer.EvaluateSymbol(new StyleEvaluationContext(0,
            StyleTestData.Feature(MvtGeometryKind.Point, new Dictionary<string, MvtValue> { ["text"] = MvtValue.FromString("T"), ["icon"] = default })));
        var iconOnly = layer.EvaluateSymbol(new StyleEvaluationContext(0,
            StyleTestData.Feature(MvtGeometryKind.Point, new Dictionary<string, MvtValue> { ["icon"] = MvtValue.FromString("I"), ["text"] = default })));

        Assert.True(textOnly.Text.Field.IsSuccess);
        Assert.False(textOnly.Icon.Image.IsSuccess);
        Assert.Equal(FailureKind.PropertyTypeMismatch, textOnly.Icon.Image.Failure);
        Assert.Equal("T", textOnly.Text.Field.Value);
        Assert.False(iconOnly.Text.Field.IsSuccess);
        Assert.Equal(FailureKind.PropertyTypeMismatch, iconOnly.Text.Field.Failure);
        Assert.True(iconOnly.Icon.Image.IsSuccess);
        Assert.Equal("I", iconOnly.Icon.Image.Value);
    }

    [Fact]
    public void SymbolDependencies_OrAllRetainedLayoutValues()
    {
        var layer = CompileLayer("{\"text-field\":\"{name}\",\"text-size\":{\"stops\":[[1,10],[2,12]]},\"icon-image\":{\"stops\":[[1,\"a\"],[1,\"b\"]]}}");

        Assert.Equal(StyleDependencies.FeatureProperties | StyleDependencies.Zoom, layer.SymbolDependencies);
        Assert.Equal(ExpressionClass.Composite, layer.SymbolClass);
        Assert.False(layer.Symbol!.TextField.IsConstant);
        Assert.False(layer.Symbol.TextSize.IsConstant);
        Assert.False(layer.Symbol.IconImage.IsConstant);

        var a = layer.EvaluateSymbol(new StyleEvaluationContext(1, null));
        var b = layer.EvaluateSymbol(new StyleEvaluationContext(2, null));
        Assert.Equal(10, a.TextSize);
        Assert.Equal(12, b.TextSize);
        Assert.Equal("b", a.IconImage.Value);
    }

    [Fact]
    public void SymbolAssetReferenceQuery_CoversEveryGeneratedShapeWithoutTrimmingOrCrossCoupling()
    {
        var empty = CompileLayer("{\"text-field\":\"\",\"icon-image\":\"\"}");
        Assert.False(empty.ReferencesTextAsset);
        Assert.False(empty.ReferencesIconAsset);

        var textConstant = CompileLayer("{\"text-field\":\"label\"}");
        Assert.True(textConstant.ReferencesTextAsset);
        Assert.False(textConstant.ReferencesIconAsset);

        var textWhitespace = CompileLayer("{\"text-field\":\" \"}");
        Assert.True(textWhitespace.ReferencesTextAsset);
        Assert.False(textWhitespace.ReferencesIconAsset);

        var textToken = CompileLayer("{\"text-field\":\"{name}\"}");
        Assert.True(textToken.ReferencesTextAsset);
        Assert.False(textToken.ReferencesIconAsset);

        var iconConstant = CompileLayer("{\"icon-image\":\"marker\"}");
        Assert.False(iconConstant.ReferencesTextAsset);
        Assert.True(iconConstant.ReferencesIconAsset);

        var iconWhitespace = CompileLayer("{\"icon-image\":\" \"}");
        Assert.False(iconWhitespace.ReferencesTextAsset);
        Assert.True(iconWhitespace.ReferencesIconAsset);

        var iconToken = CompileLayer("{\"icon-image\":\"{icon}\"}");
        Assert.False(iconToken.ReferencesTextAsset);
        Assert.True(iconToken.ReferencesIconAsset);

        var iconCamera = CompileLayer("{\"icon-image\":{\"stops\":[[1,\"low\"],[2,\"high\"]]}}");
        Assert.False(iconCamera.ReferencesTextAsset);
        Assert.True(iconCamera.ReferencesIconAsset);

        var line = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(string.Empty, "line")).Layers[0];
        Assert.False(line.ReferencesTextAsset);
        Assert.False(line.ReferencesIconAsset);
    }

    [Theory]
    [InlineData("{\"text-field\":\"{name}\"}", "FeatureProperties", "Data")]
    [InlineData("{\"icon-image\":\"{name}\"}", "FeatureProperties", "Data")]
    [InlineData("{\"icon-image\":{\"stops\":[[1,\"a\"],[2,\"b\"]]}}", "Zoom", "Camera")]
    [InlineData("{\"text-size\":{\"stops\":[[1,10],[2,11]]}}", "Zoom", "Camera")]
    [InlineData("{\"icon-size\":{\"stops\":[[1,1],[2,2]]}}", "Zoom", "Camera")]
    [InlineData("{\"symbol-placement\":{\"stops\":[[1,\"point\"],[2,\"line\"]]}}", "Zoom", "Camera")]
    public void EachDependencyBearingSlot_ClassifiesIndependently(string layout, string dependencies, string @class)
    {
        var layer = CompileLayer(layout);
        Assert.Equal(Enum.Parse<StyleDependencies>(dependencies), layer.SymbolDependencies);
        Assert.Equal(Enum.Parse<ExpressionClass>(@class), layer.SymbolClass);
    }

    [Fact]
    public void SymbolDiscretePlacement_DuplicateZoomIsLastWins()
    {
        var layer = CompileLayer("{\"symbol-placement\":{\"base\":1,\"stops\":[[7,\"point\"],[7,\"line\"],[8,\"line\"]]}}");
        var result = layer.EvaluateSymbol(new StyleEvaluationContext(7, null));
        Assert.Equal(SymbolPlacement.Line, result.Placement);
    }

    [Fact]
    public void SymbolDiscretePlacementAndIconImage_UseStepBoundariesIndependently()
    {
        var layer = CompileLayer("{\"symbol-placement\":{\"stops\":[[10,\"point\"],[20,\"line\"]]},\"icon-image\":{\"stops\":[[10,\"low\"],[20,\"high\"]]}}");

        AssertDiscrete(9, SymbolPlacement.Point, "low");
        AssertDiscrete(10, SymbolPlacement.Point, "low");
        AssertDiscrete(15, SymbolPlacement.Point, "low");
        AssertDiscrete(20, SymbolPlacement.Line, "high");
        AssertDiscrete(21, SymbolPlacement.Line, "high");

        void AssertDiscrete(double zoom, SymbolPlacement placement, string image)
        {
            var value = layer.EvaluateSymbol(new StyleEvaluationContext(zoom, null));
            Assert.Equal(placement, value.Placement);
            Assert.True(value.Icon.Image.IsSuccess);
            Assert.Equal(image, value.Icon.Image.Value);
        }
    }

    [Theory]
    [InlineData("symbol-placement", "{\"stops\":[[2,\"line\"],[1,\"point\"]]}", "layers[0].layout.symbol-placement.stops[1]")]
    [InlineData("symbol-placement", "{\"stops\":[]}", "layers[0].layout.symbol-placement.stops")]
    [InlineData("symbol-placement", "{\"stops\":[[1]]}", "layers[0].layout.symbol-placement.stops[0]")]
    [InlineData("symbol-placement", "{\"stops\":[[1e999,\"point\"]]}", "layers[0].layout.symbol-placement.stops[0]")]
    [InlineData("symbol-placement", "{\"stops\":[[1,2]]}", "layers[0].layout.symbol-placement.stops[0][1]")]
    [InlineData("symbol-placement", "{\"stops\":[[1,\"invalid\"]]}", "layers[0].layout.symbol-placement.stops[0][1]")]
    [InlineData("icon-image", "{\"stops\":[[2,\"high\"],[1,\"low\"]]}", "layers[0].layout.icon-image.stops[1]")]
    [InlineData("icon-image", "{\"stops\":[]}", "layers[0].layout.icon-image.stops")]
    [InlineData("icon-image", "{\"stops\":[[1]]}", "layers[0].layout.icon-image.stops[0]")]
    [InlineData("icon-image", "{\"stops\":[[-1e999,\"low\"]]}", "layers[0].layout.icon-image.stops[0]")]
    [InlineData("icon-image", "{\"stops\":[[1,2]]}", "layers[0].layout.icon-image.stops[0][1]")]
    [InlineData("icon-image", "{\"stops\":[[1,null]]}", "layers[0].layout.icon-image.stops[0][1]")]
    public void SymbolDiscreteParsers_RejectMalformedStopsAtExactPath(string property, string value, string path)
    {
        AssertSymbolSkip($"{{\"{property}\":{value}}}", null, path, StyleErrorCode.InvalidValue);
    }

    [Fact]
    public void SymbolUnknownProperties_SkipLayerInDocumentOrder()
    {
        var json = StyleTestData.StyleWithLayerFields(
            ",\"layout\":{\"unknown-a\":1,\"unknown-b\":2},\"paint\":{\"unknown-c\":1}", "symbol");
        var style = StyleCompiler.Compile(json);
        Assert.Empty(style.Layers);
        Assert.Equal(["layers[0].layout.unknown-a", "layers[0].layout.unknown-b", "layers[0].paint.unknown-c"],
            style.Diagnostics.Where(d => d.Disposition == DiagnosticDisposition.SkipLayer).Select(d => d.JsonPath));
    }

    [Fact]
    public void SymbolDiagnostics_FollowRootAndNestedDocumentOrderInBothDirections()
    {
        var first = CompileOrderedDiagnosticStyle("\"filter\":1,\"layout\":{\"z\":1,\"a\":1},\"paint\":{\"y\":1,\"b\":1}");
        var second = CompileOrderedDiagnosticStyle("\"paint\":{\"b\":1,\"y\":1},\"layout\":{\"a\":1,\"z\":1},\"filter\":1");

        Assert.Equal(["layers[0].filter", "layers[0].layout.z", "layers[0].layout.a", "layers[0].paint.y", "layers[0].paint.b"], first);
        Assert.Equal(["layers[0].paint.b", "layers[0].paint.y", "layers[0].layout.a", "layers[0].layout.z", "layers[0].filter"], second);
    }

    [Theory]
    [InlineData("layout", "text-size")]
    [InlineData("paint", "text-opacity")]
    public void SymbolNestedDuplicateProperty_IsDiagnosedAtExactPath(string group, string property)
    {
        var groups = group == "layout"
            ? $",\"layout\":{{\"{property}\":1,\"{property}\":2}}"
            : $",\"paint\":{{\"{property}\":1,\"{property}\":0.5}}";
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(groups, "symbol"));
        var diagnostic = Assert.Single(style.Diagnostics, d => d.Disposition == DiagnosticDisposition.DefaultProperty);
        Assert.Single(style.Layers);
        Assert.Equal(StyleErrorCode.DuplicateProperty, diagnostic.Code);
        Assert.Equal($"layers[0].{group}.{property}", diagnostic.JsonPath);
    }

    [Fact]
    public void SymbolPaint_IsConstantOnly()
    {
        var layer = CompileLayer("{\"text-field\":\"x\"}", "{\"text-opacity\":0.5,\"text-color\":\"#1234\",\"text-halo-width\":1}");
        Assert.Equal(StyleDependencies.None, layer.SymbolDependencies & (StyleDependencies.Zoom | StyleDependencies.FeatureProperties));
        var result = layer.EvaluateSymbol(new StyleEvaluationContext(5, null));
        Assert.Equal(0.5, result.TextOpacity);
        Assert.Equal((byte)0x11, result.TextColor.R);
        Assert.Equal((byte)0x44, result.TextColor.A);
    }

    [Fact]
    public void SymbolPaint_AllSixSlotsMapToTheirEvaluatedFields()
    {
        var layer = CompileLayer("{}", "{\"icon-opacity\":0.25,\"text-color\":\"#11223344\",\"text-opacity\":0.5,\"text-halo-color\":\"#55667788\",\"text-halo-width\":2,\"text-halo-blur\":3}");

        var result = layer.EvaluateSymbol(new StyleEvaluationContext(0, null));

        Assert.Equal(0.25, result.IconOpacity);
        Assert.Equal(new StyleColor(0x11, 0x22, 0x33, 0x44), result.TextColor);
        Assert.Equal(0.5, result.TextOpacity);
        Assert.Equal(new StyleColor(0x55, 0x66, 0x77, 0x88), result.TextHaloColor);
        Assert.Equal(2, result.TextHaloWidth);
        Assert.Equal(3, result.TextHaloBlur);
    }

    [Theory]
    [InlineData("icon-opacity", "0")]
    [InlineData("icon-opacity", "1")]
    [InlineData("text-opacity", "0")]
    [InlineData("text-opacity", "1")]
    [InlineData("text-halo-width", "0")]
    [InlineData("text-halo-blur", "0")]
    public void SymbolPaint_NumericBoundariesAreAccepted(string property, string value)
    {
        var layer = CompileLayer("{}", $"{{\"{property}\":{value}}}");
        Assert.NotNull(layer.Symbol);
    }

    [Theory]
    [InlineData("icon-opacity", "-0.01")]
    [InlineData("icon-opacity", "1.01")]
    [InlineData("text-opacity", "-0.01")]
    [InlineData("text-opacity", "1.01")]
    [InlineData("text-halo-width", "-0.01")]
    [InlineData("text-halo-blur", "-0.01")]
    public void SymbolPaint_OutOfRangeNumbersAreRejectedAtExactPath(string property, string value)
    {
        AssertSymbolSkip("{}", $"{{\"{property}\":{value}}}", $"layers[0].paint.{property}", StyleErrorCode.InvalidValue);
    }

    [Theory]
    [InlineData("icon-opacity", "\"NaN\"")]
    [InlineData("icon-opacity", "1e999")]
    [InlineData("icon-opacity", "-1e999")]
    [InlineData("text-opacity", "\"NaN\"")]
    [InlineData("text-opacity", "1e999")]
    [InlineData("text-opacity", "-1e999")]
    [InlineData("text-halo-width", "\"NaN\"")]
    [InlineData("text-halo-width", "1e999")]
    [InlineData("text-halo-width", "-1e999")]
    [InlineData("text-halo-blur", "\"NaN\"")]
    [InlineData("text-halo-blur", "1e999")]
    [InlineData("text-halo-blur", "-1e999")]
    public void SymbolPaint_NonFiniteShapedJsonIsRejectedAtExactPath(string property, string value)
    {
        AssertSymbolSkip("{}", $"{{\"{property}\":{value}}}", $"layers[0].paint.{property}", StyleErrorCode.InvalidValue);
    }

    [Theory]
    [InlineData("icon-opacity", "{\"stops\":[[1,0.5]]}")]
    [InlineData("text-color", "{\"stops\":[[1,\"#fff\"]]}")]
    [InlineData("text-opacity", "[\"zoom\"]")]
    [InlineData("text-halo-width", "{\"stops\":[[1,1]]}")]
    [InlineData("text-halo-blur", "[\"zoom\"]")]
    public void EverySymbolPaintSlot_RejectsCameraOrExpression(string property, string value)
    {
        AssertSymbolSkip("{}", $"{{\"{property}\":{value}}}", $"layers[0].paint.{property}", StyleErrorCode.Unsupported);
    }

    [Theory]
    [InlineData("fill-color", "{\"stops\":[[1,\"#000\"],[1,\"#fff\"]]}")]
    [InlineData("line-width", "{\"stops\":[[1,1],[1,2]]}")]
    public void NumericAndColorInterpolatedStops_StillRejectDuplicateZoom(string property, string value)
    {
        var type = property.StartsWith("fill", StringComparison.Ordinal) ? "fill" : "line";
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields($",\"paint\":{{\"{property}\":{value}}}", type));
        Assert.Empty(style.Layers);
        Assert.Contains(style.Diagnostics, d => d.Code == StyleErrorCode.InvalidValue);
    }

    [Fact]
    public void SymbolMetadata_RetainsSourceZoomVisibilityAndDocumentOrder()
    {
        var json = """
            {
              "version":8,
              "sources":{"s":{"type":"vector","tiles":["https://example/{z}/{x}/{y}.pbf"]}},
              "layers":[
                {"id":"before","type":"fill","source":"s","source-layer":"areas"},
                {"id":"labels","type":"symbol","source":"s","source-layer":"places","minzoom":2.5,"maxzoom":9.5,"layout":{"visibility":"none","text-field":"{name}"}},
                {"id":"after","type":"line","source":"s","source-layer":"roads"}
              ]
            }
            """;

        var style = StyleCompiler.Compile(json);
        var symbol = style.Layers[1];

        Assert.Equal(["before", "labels", "after"], style.Layers.Select(layer => layer.Id));
        Assert.Equal(StyleLayerType.Symbol, symbol.Type);
        Assert.Equal("s", symbol.SourceId);
        Assert.Equal("places", symbol.SourceLayer);
        Assert.Equal(2.5, symbol.MinZoom);
        Assert.Equal(9.5, symbol.MaxZoom);
        Assert.False(symbol.Visible);
    }

    [SymbolOptInFact]
    public void SymbolFixture_CompilesAllSymbolLayersWithoutSymbolSkip()
    {
        var path = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        Assert.False(string.IsNullOrWhiteSpace(path));

        var style = StyleCompiler.Compile(File.ReadAllBytes(path));
        var symbolCount = style.Layers.Count(layer => layer.Type == StyleLayerType.Symbol);
        Assert.Equal(45, symbolCount);
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var symbolIndexes = document.RootElement.GetProperty("layers").EnumerateArray()
            .Select((layer, index) => (layer, index))
            .Where(item => item.layer.TryGetProperty("type", out var type) && type.GetString() == "symbol")
            .Select(item => item.index)
            .ToHashSet();
        var symbols = document.RootElement.GetProperty("layers").EnumerateArray()
            .Where(layer => layer.TryGetProperty("type", out var type) && type.GetString() == "symbol")
            .ToArray();
        Assert.Equal(43, symbols.Count(layer => layer.TryGetProperty("layout", out var layout)
            && layout.TryGetProperty("text-field", out _)));
        Assert.Equal(21, symbols.Count(layer => layer.TryGetProperty("layout", out var layout)
            && layout.TryGetProperty("icon-image", out _)));
        Assert.Equal(3, symbols.Where(layer => layer.GetProperty("layout").TryGetProperty("text-field", out _))
            .Select(layer => layer.GetProperty("layout").GetProperty("text-field").GetString())
            .Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(style.Layers, layer => layer.Id == "water_name_line" && layer.Type == StyleLayerType.Symbol);
        Assert.Contains(style.Layers, layer => layer.Id == "poi_z16" && layer.Type == StyleLayerType.Symbol);
        Assert.Contains(style.Layers, layer => layer.Id == "highway-shield" && layer.Type == StyleLayerType.Symbol);
        var feature = StyleTestData.Feature(MvtGeometryKind.Point, new Dictionary<string, MvtValue>
        {
            ["name"] = MvtValue.FromString("English name"),
            ["name:ja"] = MvtValue.FromString("Japanese name"),
            ["ref"] = MvtValue.FromString("12"),
            ["ref_length"] = MvtValue.FromString("2"),
        });
        Assert.Equal("English name", style.Layers.Single(layer => layer.Id == "water_name_point")
            .EvaluateSymbol(new StyleEvaluationContext(10, feature)).Text.Field.Value);
        Assert.Equal("Japanese name", style.Layers.Single(layer => layer.Id == "water_name_point-ja")
            .EvaluateSymbol(new StyleEvaluationContext(10, feature)).Text.Field.Value);
        var highway = style.Layers.Single(layer => layer.Id == "highway-shield");
        var resolved = highway.EvaluateSymbol(new StyleEvaluationContext(10, feature));
        Assert.Equal("12", resolved.Text.Field.Value);
        Assert.Equal("road_2", resolved.Icon.Image.Value);
        Assert.Equal(SymbolPlacement.Point, resolved.Placement);
        Assert.Equal(SymbolPlacement.Line, highway.EvaluateSymbol(new StyleEvaluationContext(11, null)).Placement);
        foreach (var layer in style.Layers.Where(layer => layer.Type == StyleLayerType.Symbol))
        {
            foreach (var zoom in new[] { 0.5, 5.0, 10.5, 18.0 })
            {
                _ = layer.EvaluateSymbol(new StyleEvaluationContext(zoom, null));
            }
        }
        Assert.DoesNotContain(style.Diagnostics, d => d.Disposition == DiagnosticDisposition.SkipLayer
            && d.JsonPath.StartsWith("layers[", StringComparison.Ordinal)
            && symbolIndexes.Any(index => d.JsonPath.StartsWith($"layers[{index}]", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("""["format","x",{"font-scale":2}]""", "font-scale")]
    [InlineData("""["format","x",{"text-color":"red"}]""", "text-color")]
    [InlineData("""["format","x",{"vertical-align":"top"}]""", "vertical-align")]
    [InlineData("""["format",["image","icon"],{}]""", "image")]
    public void FormatUnsupportedSectionSkipsLayerWithReason(string field, string reason)
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            ",\"layout\":{\"text-field\":" + field + "}", "symbol"));
        Assert.Empty(style.Layers);
        Assert.Contains(style.Diagnostics, d => d.Disposition == DiagnosticDisposition.SkipLayer && d.Message.Contains(reason));
    }

    private static CompiledLayer CompileLayer(string layout, string? paint = null)
    {
        var paintJson = paint is null ? string.Empty : $",\"paint\":{paint}";
        var json = StyleTestData.StyleWithLayerFields($",\"layout\":{layout}{paintJson}", "symbol");
        var style = StyleCompiler.Compile(json);
        Assert.True(style.Layers.Count == 1, string.Join("; ", style.Diagnostics.Select(d => $"{d.JsonPath}:{d.Code}:{d.Message}")));
        return style.Layers[0];
    }

    private static void AssertSymbolSkip(string layout, string? paint, string path, StyleErrorCode code)
    {
        var paintJson = paint is null ? string.Empty : $",\"paint\":{paint}";
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields($",\"layout\":{layout}{paintJson}", "symbol"));
        Assert.Empty(style.Layers);
        Assert.Contains(style.Diagnostics, diagnostic => diagnostic.Code == code
            && diagnostic.JsonPath == path
            && diagnostic.Scope == RecoveryScope.Layer
            && diagnostic.Disposition == DiagnosticDisposition.SkipLayer);
    }

    private static string[] CompileOrderedDiagnosticStyle(string orderedFields)
    {
        var json = StyleTestData.StyleWithLayerFields("," + orderedFields, "symbol");
        return StyleCompiler.Compile(json).Diagnostics
            .Where(diagnostic => diagnostic.Disposition == DiagnosticDisposition.SkipLayer)
            .Select(diagnostic => diagnostic.JsonPath)
            .ToArray();
    }

    private static CompiledSymbolStyle RebuildWithCollections(
        CompiledSymbolStyle value,
        IReadOnlyList<string> font,
        IReadOnlyList<double> offset) =>
        new(
            value.Placement, value.Spacing, value.AvoidEdges, value.SortKey, value.ZOrder,
            value.TextField, StyleValue<IReadOnlyList<string>>.Constant(font), value.TextSize,
            value.TextMaxWidth, value.TextLineHeight, value.TextLetterSpacing, value.TextJustify,
            value.TextAnchor, StyleValue<IReadOnlyList<double>>.Constant(offset), value.TextRotate,
            value.TextMaxAngle, value.TextKeepUpright,
            value.TextPadding, value.TextRotationAlignment, value.TextTransform, value.TextAllowOverlap,
            value.TextIgnorePlacement, value.TextOptional, value.IconImage, value.IconSize, value.IconRotate,
            value.IconKeepUpright, value.IconAnchor, value.IconOffset,
            value.IconPadding, value.IconRotationAlignment, value.IconAllowOverlap, value.IconIgnorePlacement,
            value.IconOptional, value.TextColor, value.TextOpacity, value.TextHaloColor, value.TextHaloWidth,
            value.TextHaloBlur, value.IconOpacity);
}
