using Mosaica.Style;

namespace Mosaica.Style.Tests;

public sealed class S8dSymbolStyleTests
{
    [Fact]
    public void A1_DefaultsAndNonDefaultsFlowThroughTypedSymbolStyle()
    {
        var defaults = Compile("{}");
        var defaultStyle = defaults.EvaluateSymbol(new StyleEvaluationContext(3, null));
        Assert.Equal(SymbolPlacement.Point, defaultStyle.Placement);
        Assert.Equal(45, defaultStyle.TextMaxAngle);
        Assert.True(defaultStyle.TextKeepUpright);
        Assert.False(defaultStyle.IconKeepUpright);
        Assert.Equal(SymbolAnchor.Center, defaultStyle.IconAnchor);
        Assert.Equal(new[] { 0d, 0d }, defaultStyle.IconOffset);

        var layer = Compile("""
            {"symbol-placement":"line-center","text-max-angle":{"stops":[[0,20],[10,60]]},
             "text-keep-upright":false,"icon-keep-upright":true,"icon-anchor":"bottom-right",
             "icon-offset":[3,-4]}
            """);
        var low = layer.EvaluateSymbol(new StyleEvaluationContext(5, null));
        var high = layer.EvaluateSymbol(new StyleEvaluationContext(10, null));
        Assert.Equal(SymbolPlacement.LineCenter, low.Placement);
        Assert.Equal(40, low.TextMaxAngle, 8);
        Assert.Equal(60, high.TextMaxAngle, 8);
        Assert.False(low.TextKeepUpright);
        Assert.True(low.IconKeepUpright);
        Assert.Equal(SymbolAnchor.BottomRight, low.IconAnchor);
        Assert.Equal(new[] { 3d, -4d }, low.IconOffset);
        Assert.True(layer.Symbol!.Dependencies.HasFlag(StyleDependencies.Zoom));
    }

    [Theory]
    [InlineData("text-keep-upright")]
    [InlineData("icon-keep-upright")]
    [InlineData("icon-anchor")]
    [InlineData("icon-offset")]
    public void A1_ConstantOnlyPropertiesRejectExpressionsAtExactPath(string property)
    {
        var json = "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"https://x/{z}/{x}/{y}.pbf\"]}},\"layers\":[{\"id\":\"x\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"l\",\"layout\":{\""
            + property + "\":[\"get\",\"x\"]}}]}";
        var result = StyleCompiler.Compile(json);
        Assert.Empty(result.Layers);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == StyleErrorCode.Unsupported
            && diagnostic.JsonPath == $"layers[0].layout.{property}"
            && diagnostic.Disposition == DiagnosticDisposition.SkipLayer);
    }

    [Fact]
    public void A1_IconOffsetIsDefensivelySnapshotted()
    {
        var layer = Compile("{\"icon-offset\":[1,2]}");
        var first = layer.Symbol!.IconOffset.Evaluate(new StyleEvaluationContext(0, null)).Value;
        Assert.False(first is double[]);
        Assert.Equal(new[] { 1d, 2d }, first);
    }

    [Fact]
    public void A14_CameraPlacementStopExactChoosesExactlyOneGeometryPath()
    {
        var layer = Compile("{\"symbol-placement\":{\"stops\":[[0,\"line\"],[5,\"line-center\"]]}}");
        Assert.Equal(SymbolPlacement.Line, layer.EvaluateSymbol(new StyleEvaluationContext(4.999, null)).Placement);
        Assert.Equal(SymbolPlacement.LineCenter, layer.EvaluateSymbol(new StyleEvaluationContext(5, null)).Placement);
        Assert.Equal(SymbolPlacement.LineCenter, layer.EvaluateSymbol(new StyleEvaluationContext(6, null)).Placement);
    }

    private static CompiledLayer Compile(string layout)
    {
        var json = "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"https://x/{z}/{x}/{y}.pbf\"]}},\"layers\":[{\"id\":\"x\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"l\",\"layout\":"
            + layout + "}]}";
        var result = StyleCompiler.Compile(json);
        Assert.True(result.Layers.Count == 1, string.Join(";", result.Diagnostics.Select(d => $"{d.JsonPath}:{d.Code}")));
        return result.Layers[0];
    }
}
