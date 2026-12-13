using System.Text.Json;

namespace Mosaica.Style.Tests;

public sealed class StyleCompilerS1bTests
{
    [Fact]
    public void Descriptors_ArePreservedAndInvalidValuesAreDiagnosed()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"glyphs":"map://fonts/{fontstack}/{range}.pbf","sprite":"map://sprite","sources":{"s":{"type":"vector","url":"x","attribution":"© X"}},"layers":[]}
            """);

        Assert.Equal("map://fonts/{fontstack}/{range}.pbf", style.Glyphs);
        Assert.Equal("map://sprite", style.Sprite);
        Assert.Equal("© X", style.Sources[0].Attribution);
        Assert.Empty(style.Diagnostics);

        var invalid = StyleCompiler.Compile("""
            {"version":8,"glyphs":42,"sprite":"  ","sources":{"s":{"type":"vector","url":"x","attribution":42}},"layers":[]}
            """);

        Assert.Null(invalid.Glyphs);
        Assert.Null(invalid.Sprite);
        Assert.Single(invalid.Sources);
        Assert.Null(invalid.Sources[0].Attribution);
        Assert.Equal(
            ["glyphs", "sprite", "sources.s.attribution"],
            invalid.Diagnostics.Select(diagnostic => diagnostic.JsonPath));
        Assert.Equal(
            [DiagnosticDisposition.IgnoreRoot, DiagnosticDisposition.IgnoreRoot, DiagnosticDisposition.DefaultProperty],
            invalid.Diagnostics.Select(diagnostic => diagnostic.Disposition));
    }

    [Fact]
    public void CameraAndLightRootProperties_AreReportedAsIgnored()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"center":[0,0],"zoom":1,"bearing":2,"pitch":3,"light":{"anchor":"map"},"sources":{},"layers":[]}
            """);

        Assert.Equal(["center", "zoom", "bearing", "pitch", "light"],
            style.Diagnostics.Select(diagnostic => diagnostic.JsonPath));
        Assert.All(style.Diagnostics, diagnostic =>
        {
            Assert.Equal(StyleErrorCode.Unsupported, diagnostic.Code);
            Assert.Equal(RecoveryScope.Root, diagnostic.Scope);
            Assert.Equal(DiagnosticDisposition.IgnoreRoot, diagnostic.Disposition);
        });
    }

    [Theory]
    [InlineData("\" \":{\"type\":\"vector\",\"url\":\"x\"}", StyleErrorCode.InvalidValue, "sources. ", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":42", StyleErrorCode.InvalidValue, "sources.s", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"url\":\"x\"}", StyleErrorCode.MissingRequiredProperty, "sources.s.type", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":42,\"url\":\"x\"}", StyleErrorCode.InvalidValue, "sources.s.type", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"raster\",\"url\":\"x\"}", StyleErrorCode.Unsupported, "sources.s.type", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\"}", StyleErrorCode.InvalidValue, "sources.s", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"url\":\" \"}", StyleErrorCode.InvalidValue, "sources.s.url", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[]}", StyleErrorCode.InvalidValue, "sources.s.tiles", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\" \"]}", StyleErrorCode.InvalidValue, "sources.s.tiles[0]", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"minzoom\":1e400}", StyleErrorCode.InvalidValue, "sources.s.minzoom", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"maxzoom\":1e400}", StyleErrorCode.InvalidValue, "sources.s.maxzoom", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"minzoom\":5,\"maxzoom\":4}", StyleErrorCode.InvalidValue, "sources.s", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"bounds\":[0,1,2]}", StyleErrorCode.InvalidValue, "sources.s.bounds", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"bounds\":[0,\"x\",2,3]}", StyleErrorCode.InvalidValue, "sources.s.bounds[1]", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"bounds\":[-181,-10,20,10]}", StyleErrorCode.InvalidValue, "sources.s.bounds", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"bounds\":[0,10,2,-10]}", StyleErrorCode.InvalidValue, "sources.s.bounds", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"scheme\":\"tms\"}", StyleErrorCode.Unsupported, "sources.s.scheme", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"encoding\":\"mlt\"}", StyleErrorCode.Unsupported, "sources.s.encoding", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"],\"unknown\":1}", StyleErrorCode.Unsupported, "sources.s.unknown", RecoveryScope.Source, DiagnosticDisposition.SkipSource, false)]
    [InlineData("\"s\":{\"type\":\"vector\",\"url\":\"x\",\"type\":\"vector\"}", StyleErrorCode.DuplicateProperty, "sources.s.type", RecoveryScope.Property, DiagnosticDisposition.DefaultProperty, true)]
    [InlineData("\"s\":{\"type\":\"vector\",\"url\":\"x\",\"attribution\":42}", StyleErrorCode.InvalidValue, "sources.s.attribution", RecoveryScope.Property, DiagnosticDisposition.DefaultProperty, true)]
    public void SourceContract_UsesExactFirstDiagnostic(
        string sourceEntry,
        object expectedCodeValue,
        string expectedPath,
        object expectedScopeValue,
        object expectedDispositionValue,
        bool sourceIsRetained)
    {
        var expectedCode = (StyleErrorCode)expectedCodeValue;
        var expectedScope = (RecoveryScope)expectedScopeValue;
        var expectedDisposition = (DiagnosticDisposition)expectedDispositionValue;
        var style = StyleCompiler.Compile(StyleWithSourceEntry(sourceEntry));

        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(expectedCode, diagnostic.Code);
        Assert.Equal(expectedPath, diagnostic.JsonPath);
        Assert.Equal(expectedScope, diagnostic.Scope);
        Assert.Equal(expectedDisposition, diagnostic.Disposition);
        Assert.Equal(sourceIsRetained, style.Sources.Count == 1);
    }

    [Fact]
    public void SourceValidation_IsFirstOnlyInContractOrder()
    {
        var unknownBeforeMissingType = StyleCompiler.Compile(
            StyleWithSourceEntry("\"s\":{\"url\":\"x\",\"unknown\":1}"));
        Assert.Equal(
            (StyleErrorCode.Unsupported, "sources.s.unknown"),
            (Assert.Single(unknownBeforeMissingType.Diagnostics).Code,
             unknownBeforeMissingType.Diagnostics[0].JsonPath));

        var unsupportedTypeBeforeMissingTransport = StyleCompiler.Compile(
            StyleWithSourceEntry("\"s\":{\"type\":\"raster\"}"));
        Assert.Equal(
            (StyleErrorCode.Unsupported, "sources.s.type"),
            (Assert.Single(unsupportedTypeBeforeMissingTransport.Diagnostics).Code,
             unsupportedTypeBeforeMissingTransport.Diagnostics[0].JsonPath));
    }

    [Fact]
    public void SkippedSources_CascadeTheirCodeAndReserveTheirIds()
    {
        var json = """
            {"version":8,"sources":{"bad":{"type":"raster","url":"x"},"empty":{"type":"vector"}},"layers":[
              {"id":"bad-layer","type":"fill","source":"bad","source-layer":"x"},
              {"id":"empty-layer","type":"fill","source":"empty","source-layer":"x"},
              {"id":"undefined-layer","type":"fill","source":"missing","source-layer":"x"}]}
            """;

        var style = StyleCompiler.Compile(json);

        Assert.Equal(
            [
                (StyleErrorCode.Unsupported, "sources.bad.type", RecoveryScope.Source, DiagnosticDisposition.SkipSource),
                (StyleErrorCode.InvalidValue, "sources.empty", RecoveryScope.Source, DiagnosticDisposition.SkipSource),
                (StyleErrorCode.Unsupported, "layers[0].source", RecoveryScope.Layer, DiagnosticDisposition.SkipLayer),
                (StyleErrorCode.InvalidValue, "layers[1].source", RecoveryScope.Layer, DiagnosticDisposition.SkipLayer),
                (StyleErrorCode.UndefinedSource, "layers[2].source", RecoveryScope.Layer, DiagnosticDisposition.SkipLayer)
            ],
            style.Diagnostics.Select(diagnostic =>
                (diagnostic.Code, diagnostic.JsonPath, diagnostic.Scope, diagnostic.Disposition)));

        var duplicate = """{"version":8,"sources":{"bad":{"type":"raster","url":"x"},"bad":{"type":"vector","url":"y"}},"layers":[]}""";
        var retained = StyleCompiler.Compile(duplicate);
        Assert.Single(retained.Sources);
        var duplicateDiagnostic = Assert.Single(retained.Diagnostics);
        Assert.Equal(StyleErrorCode.DuplicateProperty, duplicateDiagnostic.Code);
        Assert.Equal("sources.bad", duplicateDiagnostic.JsonPath);
        Assert.Equal(DiagnosticDisposition.DefaultProperty, duplicateDiagnostic.Disposition);
    }

    [Theory]
    [InlineData("{\"id\":\"a\",\"type\":\"fill\",\"source-layer\":\"x\",\"paint\":{\"fill-color\":42},\"filter\":[\"bad\"]}", StyleErrorCode.MissingRequiredProperty, "layers[0].source")]
    [InlineData("{\"id\":\"a\",\"type\":\"fill\",\"source\":\"s\",\"paint\":{\"fill-color\":42},\"filter\":[\"bad\"]}", StyleErrorCode.MissingRequiredProperty, "layers[0].source-layer")]
    [InlineData("{\"id\":\"a\",\"type\":\"fill\",\"source\":42,\"source-layer\":\"x\"}", StyleErrorCode.InvalidValue, "layers[0].source")]
    [InlineData("{\"id\":\"a\",\"type\":\"fill\",\"source\":\"s\",\"source-layer\":42}", StyleErrorCode.InvalidValue, "layers[0].source-layer")]
    public void MissingOrInvalidLayerSourceReferences_SkipOnlyThatLayer(
        string layer,
        object expectedCodeValue,
        string expectedPath)
    {
        var expectedCode = (StyleErrorCode)expectedCodeValue;
        var json = """
            {"version":8,"sources":{"s":{"type":"vector","url":"x"}},"layers":[LAYER,{"id":"ok","type":"fill","source":"s","source-layer":"x"}]}
            """.Replace("LAYER", layer, StringComparison.Ordinal);

        var style = StyleCompiler.Compile(json);

        Assert.Equal(["ok"], style.Layers.Select(compiledLayer => compiledLayer.Id));
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(expectedCode, diagnostic.Code);
        Assert.Equal(expectedPath, diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Theory]
    [InlineData("#fc8", 255, 204, 136, 255)]
    [InlineData("#fc8a", 255, 204, 136, 170)]
    [InlineData("#fc80", 255, 204, 136, 0)]
    [InlineData("#ff0080", 255, 0, 128, 255)]
    [InlineData("#ff008080", 255, 0, 128, 128)]
    [InlineData("rgb(236,238,204)", 236, 238, 204, 255)]
    [InlineData("rgba(243,235,195,1)", 243, 235, 195, 255)]
    [InlineData("hsl(0,0%,100%)", 255, 255, 255, 255)]
    [InlineData("hsla(98,61%,72%,0.7)", 172, 227, 140, 179)]
    [InlineData("RGBA(1,2,3,1)", 1, 2, 3, 255)]
    [InlineData("rgb( 1 , 2 , 3 )", 1, 2, 3, 255)]
    [InlineData("rgb(1.5,2,3)", 2, 2, 3, 255)]
    public void Colors_AreConvertedWithTheContractedGrammar(
        string value,
        int red,
        int green,
        int blue,
        int alpha)
    {
        var style = StyleCompiler.Compile(StyleWithFillColor(value));

        var color = style.Layers[0].Fill!.Color;
        Assert.Equal((byte)red, color.R);
        Assert.Equal((byte)green, color.G);
        Assert.Equal((byte)blue, color.B);
        Assert.Equal((byte)alpha, color.A);
        Assert.Empty(style.Diagnostics);
    }

    [Fact]
    public void HslHue_IsNormalized()
    {
        var negative = StyleCompiler.Compile(StyleWithFillColor("hsl(-10,100%,50%)")).Layers[0].Fill!.Color;
        var wrapped = StyleCompiler.Compile(StyleWithFillColor("hsl(350,100%,50%)")).Layers[0].Fill!.Color;
        var positive = StyleCompiler.Compile(StyleWithFillColor("hsl(370,100%,50%)")).Layers[0].Fill!.Color;
        var ten = StyleCompiler.Compile(StyleWithFillColor("hsl(10,100%,50%)")).Layers[0].Fill!.Color;

        Assert.Equal(wrapped, negative);
        Assert.Equal(ten, positive);
    }

    [Theory]
    [InlineData("red")]
    [InlineData("transparent")]
    [InlineData("rgb(100%,0%,0%)")]
    [InlineData("rgb(256,0,0)")]
    [InlineData("rgba(0,0,0,1.5)")]
    [InlineData("hsl(0,150%,50%)")]
    [InlineData("rgb(1,2)")]
    [InlineData("hsl(0,0%,100%")]
    [InlineData("rgb(１,２,３)")]
    [InlineData("#xyzxyz")]
    public void InvalidColors_SkipOnlyTheLayer(string value)
    {
        var style = StyleCompiler.Compile(StyleWithFillColor(value));

        Assert.Empty(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.True(diagnostic.Code is StyleErrorCode.InvalidValue or StyleErrorCode.Unsupported);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void StopsColor_IsResolvedAtEvaluationTime()
    {
        var style = StyleCompiler.Compile(
            StyleWithPaint("{\"fill-color\":{\"stops\":[[0,\"#000000\"],[1,\"#ffffff\"]]}}"));
        var layer = Assert.Single(style.Layers);

        Assert.Null(layer.Fill);
        var result = layer.EvaluateFill(new StyleEvaluationContext(0.5, null));
        Assert.True(result.IsSuccess);
        Assert.Equal((byte)128, result.Value.Color.R);
        Assert.Equal((byte)128, result.Value.Color.G);
        Assert.Equal((byte)128, result.Value.Color.B);
        Assert.Empty(style.Diagnostics);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"foo\":1}")]
    public void NonStopsColorObjects_SkipOnlyTheLayer(string value)
    {
        var style = StyleCompiler.Compile(StyleWithPaint("{\"fill-color\":" + value + "}"));

        Assert.Empty(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(StyleErrorCode.MissingRequiredProperty, diagnostic.Code);
        Assert.Equal("layers[0].paint.fill-color.stops", diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Theory]
    [InlineData(
        "{\"line-cap\":\"round\",\"line-blur\":1,\"fill-pattern\":\"x\"}",
        "layers[0].paint.line-cap|layers[0].paint.line-blur|layers[0].paint.fill-pattern")]
    [InlineData(
        "{\"line-cap\":\"round\",\"fill-pattern\":\"x\",\"line-blur\":1}",
        "layers[0].paint.line-cap|layers[0].paint.fill-pattern")]
    public void PaintSkip_PreservesPriorDiagnosticsInBothPropertyOrders(
        string paint,
        string expectedPaths)
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(",\"paint\":" + paint, "line"));

        Assert.Empty(style.Layers);
        Assert.Equal(
            expectedPaths.Split('|'),
            style.Diagnostics.Select(diagnostic => diagnostic.JsonPath));
    }

    [Theory]
    [InlineData("paint", "{\"fill-antialias\":false}", DiagnosticDisposition.DefaultProperty, true)]
    [InlineData("paint", "{\"line-blur\":1}", DiagnosticDisposition.DefaultProperty, true)]
    [InlineData("paint", "{\"fill-pattern\":[\"get\",\"x\"]}", DiagnosticDisposition.SkipLayer, false)]
    [InlineData("paint", "{\"made-up\":1}", DiagnosticDisposition.SkipLayer, false)]
    [InlineData("paint", "{\"fill-translate\":[1,2],\"fill-translate-anchor\":\"map\"}", DiagnosticDisposition.SkipLayer, false)]
    public void PaintAndLayoutProperties_UseIndividualRecovery(
        string section,
        string values,
        object expectedDispositionValue,
        bool layerSurvives)
    {
        var expectedDisposition = (DiagnosticDisposition)expectedDispositionValue;
        var type = section == "layout" || values.Contains("line-", StringComparison.Ordinal) ? "line" : "fill";
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields($",\"{section}\":{values}", type));

        Assert.Equal(layerSurvives, style.Layers.Count == 1);
        Assert.Equal(expectedDisposition, Assert.Single(style.Diagnostics).Disposition);
    }

    [Fact]
    public void S4LineLayoutAndDashPaintAreAccepted()
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"layout\":{\"line-cap\":\"round\",\"line-join\":\"bevel\"},"
                + "\"paint\":{\"line-dasharray\":[1,2]}",
                "line"));

        Assert.Single(style.Layers);
        Assert.Empty(style.Diagnostics);
    }

    [Fact]
    public void FillTranslateAnchor_WithoutTranslateIsSilent()
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"fill-translate-anchor\":\"map\"}"));

        Assert.Single(style.Layers);
        Assert.Empty(style.Diagnostics);
    }

    [Fact]
    public void Diagnostics_AreSourceFirstAndThenPropertyDocumentOrder()
    {
        var json = """
            {"version":8,"layers":[{"id":"l","type":"line","source":"s","source-layer":"x","layout":{"line-join":"round","line-cap":"round"},"paint":{"line-dasharray":[1,2],"line-blur":1}}],"sources":{"s":{"type":"vector","url":"x","attribution":42}}}
            """;

        var style = StyleCompiler.Compile(json);

        Assert.Equal(
            ["sources.s.attribution", "layers[0].paint.line-blur"],
            style.Diagnostics.Select(diagnostic => diagnostic.JsonPath));
    }

    [Fact]
    public void UnsupportedLayers_DoNotDiscardSupportedLayers()
    {
        var json = """
            {"version":8,"sources":{"s":{"type":"vector","url":"x"}},"layers":[{"id":"symbol","type":"symbol"},{"id":"a","type":"fill","source":"s","source-layer":"x"},{"id":"background","type":"background"},{"id":"b","type":"line","source":"s","source-layer":"x"},{"id":"extrusion","type":"fill-extrusion"}]}
            """;

        var style = StyleCompiler.Compile(json);

        Assert.Equal(["a", "b"], style.Layers.Select(layer => layer.Id));
        Assert.Equal(3, style.Diagnostics.Count);
    }

    private static string StyleWithFillColor(string value) =>
        StyleWithPaint("{\"fill-color\":" + JsonSerializer.Serialize(value) + "}");

    private static string StyleWithPaint(string paint) =>
        "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"url\":\"x\"}},"
        + "\"layers\":[{\"id\":\"l\",\"type\":\"fill\",\"source\":\"s\","
        + "\"source-layer\":\"x\",\"paint\":" + paint + "}]}";

    private static string StyleWithSourceEntry(string sourceEntry) =>
        "{\"version\":8,\"sources\":{" + sourceEntry + "},\"layers\":[]}";
}
