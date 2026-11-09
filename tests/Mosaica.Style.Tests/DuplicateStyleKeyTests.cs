using System.Text;
using System.Text.Json;

namespace Mosaica.Style.Tests;

public sealed class DuplicateStyleKeyTests
{
    [Theory]
    [InlineData("{\"a\":{\"b\":1,\"b\":2},\"x\":1,\"a.b\":1,\"a.b\":2,\"x\":2}", "a.b")]
    [InlineData("{\"a\":[{\"b\":1,\"b\":2}],\"x\":1,\"a[0].b\":1,\"a[0].b\":2,\"x\":2}", "a[0].b")]
    public void AmbiguousDisplayPathsKeepDistinctNodeOrder(string metadata, string flatKey)
    {
        var json = StyleTestData.StyleWithLayerFields(",\"metadata\":" + metadata, "line");
        var style = StyleCompiler.Compile(json);
        Assert.Single(style.Layers);
        Assert.Equal(new[]
        {
            "Duplicate property 'b'; the last value was used.",
            "Duplicate property 'x'; the last value was used.",
            $"Duplicate property '{flatKey}'; the last value was used.",
        }, style.Diagnostics.Select(d => d.Message));
        Assert.Equal(style.Diagnostics[0].JsonPath, style.Diagnostics[2].JsonPath);
        Assert.All(style.Diagnostics, d => Assert.Equal(DiagnosticDisposition.DefaultProperty, d.Disposition));
    }

    [Fact]
    public void InvalidDiscardedPaintDoesNotSkipLayerAndLastValueIsEvaluated()
    {
        var style = CompileLine("\"line-width\":\"invalid\",\"line-width\":3,\"line-width\":7");
        var layer = Assert.Single(style.Layers);
        Assert.Equal(7, layer.EvaluateLine(new(12, null)).Value.Width);
        var warning = Assert.Single(style.Diagnostics);
        Assert.Equal((StyleErrorCode.DuplicateProperty, "layers[0].paint.line-width", RecoveryScope.Property,
            DiagnosticDisposition.DefaultProperty), Descriptor(warning));
        Assert.Contains("last value was used", warning.Message);
    }

    [Fact]
    public void InvalidLastPaintKeepsItsOriginalRecoveryAfterDuplicateWarning()
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            ",\"paint\":{\"text-opacity\":0.5,\"text-opacity\":\"invalid\"}", "symbol"));
        Assert.Empty(style.Layers);
        Assert.Equal(2, style.Diagnostics.Count);
        Assert.Equal(StyleErrorCode.DuplicateProperty, style.Diagnostics[0].Code);
        Assert.Equal("layers[0].paint.text-opacity", style.Diagnostics[1].JsonPath);
        Assert.Equal(DiagnosticDisposition.SkipLayer, style.Diagnostics[1].Disposition);
        Assert.NotEqual(StyleErrorCode.DuplicateProperty, style.Diagnostics[1].Code);
    }

    [Fact]
    public void InvalidLastValueAlsoPreservesExistingFatalBehavior()
    {
        var baseline = Assert.Throws<StyleCompileException>(() => CompileLine("\"line-width\":\"invalid\""));
        var duplicate = Assert.Throws<StyleCompileException>(() => CompileLine("\"line-width\":3,\"line-width\":\"invalid\""));
        Assert.Equal(baseline.Code, duplicate.Code);
        Assert.Equal(baseline.JsonPath, duplicate.JsonPath);
    }

    [Fact]
    public void RootSourcesLayerFilterAndLayoutAllUseLastValue()
    {
        var style = StyleCompiler.Compile("""
            {"version":7,"sources":{"s":{"type":"raster"},"s":{"type":"vector","tiles":["last"]}},
             "layers":[{"id":"first","id":"last","type":"line","source":"s","source-layer":"roads",
               "filter":["unsupported"],"layout":{"line-cap":"invalid","line-cap":"round"},
               "filter":["==",["get","kind"],"road"]}],"version":8}
            """);
        var layer = Assert.Single(style.Layers);
        Assert.Equal("last", layer.Id);
        Assert.Equal(LineCap.Round, layer.EvaluateLine(new(0, null)).Value.Cap);
        Assert.Equal("last", Assert.Single(Assert.Single(style.Sources).Reference.TileTemplates));
        Assert.True(layer.Matches(StyleTestData.Feature(Mosaica.Core.Mvt.MvtGeometryKind.LineString,
            new Dictionary<string, Mosaica.Core.Mvt.MvtValue> { ["kind"] = Mosaica.Core.Mvt.MvtValue.FromString("road") })));
        Assert.Equal(new[] { "version", "sources.s", "layers[0].id", "layers[0].filter", "layers[0].layout.line-cap" },
            style.Diagnostics.Select(d => d.JsonPath));
        Assert.All(style.Diagnostics, d => Assert.Equal(DiagnosticDisposition.DefaultProperty, d.Disposition));
    }

    [Fact]
    public void LiteralObjectUsesLastValueAfterDocumentsAreDisposed()
    {
        var style = CompileLine("\"line-width\":[\"get\",\"width\",[\"literal\",{\"width\":1,\"width\":9}]]");
        GC.Collect();
        Assert.Equal(9, Assert.Single(style.Layers).EvaluateLine(new(12, null)).Value.Width);
        Assert.Equal("layers[0].paint.line-width[2][1].width", Assert.Single(style.Diagnostics).JsonPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateAndValueDiagnosticsFollowFirstKeyPosition(bool reverse)
    {
        var paint = reverse
            ? "\"text-color\":\"#fff\",\"unknown-b\":1,\"text-opacity\":1,\"unknown-a\":1,\"text-color\":false,\"text-opacity\":\"bad\""
            : "\"text-opacity\":1,\"unknown-a\":1,\"text-color\":\"#fff\",\"unknown-b\":1,\"text-opacity\":\"bad\",\"text-color\":false";
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"paint\":{" + paint + "}", "symbol"));
        var first = reverse ? "text-color" : "text-opacity";
        var second = reverse ? "text-opacity" : "text-color";
        var unknownFirst = reverse ? "unknown-b" : "unknown-a";
        var unknownSecond = reverse ? "unknown-a" : "unknown-b";
        (StyleErrorCode, string, RecoveryScope, DiagnosticDisposition) Warning(string key) =>
            (StyleErrorCode.DuplicateProperty, "layers[0].paint." + key, RecoveryScope.Property, DiagnosticDisposition.DefaultProperty);
        (StyleErrorCode, string, RecoveryScope, DiagnosticDisposition) Invalid(string key) =>
            (StyleErrorCode.InvalidValue, "layers[0].paint." + key, RecoveryScope.Layer, DiagnosticDisposition.SkipLayer);
        (StyleErrorCode, string, RecoveryScope, DiagnosticDisposition) Unknown(string key) =>
            (StyleErrorCode.Unsupported, "layers[0].paint." + key, RecoveryScope.Layer, DiagnosticDisposition.SkipLayer);
        Assert.Equal(new[] { Warning(first), Invalid(first), Unknown(unknownFirst), Warning(second), Invalid(second), Unknown(unknownSecond) },
            style.Diagnostics.Select(Descriptor));
    }

    [Fact]
    public void DistinctCaseAndNumericKeyOrderArePreserved()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{},"layers":[],"metadata":{"2":1,"1":2,"A":1,"a":2,"2":3,"1":4,"A":5}}
            """);
        Assert.Equal(new[] { "metadata.2", "metadata.1", "metadata.A" }, style.Diagnostics.Select(d => d.JsonPath));
    }

    [Fact]
    public void LayerArrayDuplicatesRemainFatal()
    {
        var error = Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile("""
            {"version":8,"sources":{},"layers":[{"id":"same","type":"background"},{"id":"same","type":"background"}]}
            """));
        Assert.Equal(StyleErrorCode.DuplicateProperty, error.Code);
        Assert.Equal("layers[1].id", error.JsonPath);
    }

    [Fact]
    public void DuplicateFreeInputMatchesItsNormalizedSerializationAndBothEntryPoints()
    {
        const string json = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"a","type":"line","source":"s","source-layer":"roads","paint":{"line-width":3,"unknown":1}}]}
            """;
        var original = StyleCompiler.Compile(json);
        using var document = JsonDocument.Parse(json);
        using var normalized = new StyleJsonNormalization(document.RootElement);
        Assert.True(JsonElement.DeepEquals(document.RootElement, normalized.Root));
        var normalizedStyle = StyleCompiler.Compile(normalized.Root.GetRawText());
        var loaded = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base")).Style;
        Assert.Equal(original.Diagnostics.Select(Descriptor), normalizedStyle.Diagnostics.Select(Descriptor));
        Assert.Equal(original.Diagnostics.Select(Descriptor), loaded.Diagnostics.Select(Descriptor));
        Assert.Equal(original.Layers.Count, normalizedStyle.Layers.Count);
        Assert.Equal(original.Sources.Count, loaded.Sources.Count);
    }

    [B1OptInFact]
    public void DuplicateFreeFixtureKeepsAllJsonValuesAndDiagnostics()
    {
        var json = File.ReadAllText(Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE")!);
        using var document = JsonDocument.Parse(json);
        using var normalized = new StyleJsonNormalization(document.RootElement);
        Assert.True(JsonElement.DeepEquals(document.RootElement, normalized.Root));
        var original = StyleCompiler.Compile(json);
        var roundTrip = StyleCompiler.Compile(normalized.Root.GetRawText());
        Assert.Equal(original.Diagnostics.Select(Descriptor), roundTrip.Diagnostics.Select(Descriptor));
        Assert.Equal(original.Layers.Select(l => l.Id), roundTrip.Layers.Select(l => l.Id));
    }

    [Fact]
    public void DiscardedDeepValueStillHitsOriginalJsonDepthLimit()
    {
        var deep = new string('[', 70) + "0" + new string(']', 70);
        var error = Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(
            "{\"version\":8,\"metadata\":" + deep + ",\"metadata\":{},\"sources\":{},\"layers\":[]}"));
        Assert.Equal(StyleErrorCode.Syntax, error.Code);
    }

    private static CompiledStyle CompileLine(string paint) => StyleCompiler.Compile(
        StyleTestData.StyleWithLayerFields(",\"paint\":{" + paint + "}", "line"));

    private static (StyleErrorCode, string, RecoveryScope, DiagnosticDisposition) Descriptor(StyleDiagnostic d) =>
        (d.Code, d.JsonPath, d.Scope, d.Disposition);
}
