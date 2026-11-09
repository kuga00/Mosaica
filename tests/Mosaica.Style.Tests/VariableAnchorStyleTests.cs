namespace Mosaica.Style.Tests;

public sealed class VariableAnchorStyleTests
{
    [Theory]
    [InlineData("")]
    [InlineData("\"text-radial-offset\":0.5")]
    [InlineData("\"text-radial-offset\":-1")]
    [InlineData("\"text-writing-mode\":[\"horizontal\"],\"icon-text-fit\":\"none\"")]
    [InlineData("\"text-size\":[\"interpolate\",[\"linear\"],[\"zoom\"],12,12,13,24]")]
    [InlineData("\"text-size\":[\"get\",\"size\"]")]
    [InlineData("\"text-size\":[\"interpolate\",[\"linear\"],[\"zoom\"],12,[\"get\",\"size\"],13,[\"*\",2,[\"get\",\"size\"]]]")]
    public void AcceptsSupportedPointCombination(string extra)
    {
        var style = Compile(extra);
        var symbol = Assert.Single(style.Layers).Symbol!;
        Assert.Empty(style.Diagnostics);
        Assert.Equal(new[] { SymbolAnchor.Top, SymbolAnchor.Bottom, SymbolAnchor.Left, SymbolAnchor.Right }, symbol.TextVariableAnchors);
    }

    [Theory]
    [InlineData("\"text-writing-mode\":[\"vertical\"]")]
    [InlineData("\"text-variable-anchor-offset\":[\"top\",[0,1]]")]
    [InlineData("\"text-offset\":[1,0]")]
    [InlineData("\"icon-text-fit\":\"both\"")]
    [InlineData("\"text-allow-overlap\":true")]
    [InlineData("\"icon-allow-overlap\":true")]
    [InlineData("\"text-optional\":true")]
    [InlineData("\"icon-optional\":true")]
    [InlineData("\"text-ignore-placement\":true")]
    [InlineData("\"icon-ignore-placement\":true")]
    [InlineData("\"text-rotate\":1")]
    [InlineData("\"text-rotation-alignment\":\"map\"")]
    [InlineData("\"text-anchor\":\"center\"")]
    public void RejectsUnsupportedCombination(string extra)
    {
        var style = Compile(extra);
        Assert.Empty(style.Layers);
        Assert.Contains(style.Diagnostics, d => d.Disposition == DiagnosticDisposition.SkipLayer
            && d.JsonPath.StartsWith("layers[0].layout.", StringComparison.Ordinal));
    }

    [Fact]
    public void LegacySizeRejectsOnlyTheVariableCombination()
    {
        const string size = "\"text-size\":{\"stops\":[[12,12],[13,24]]}";
        var rejected = Compile(size);
        Assert.Empty(rejected.Layers);
        var diagnostic = Assert.Single(rejected.Diagnostics);
        Assert.Equal("layers[0].layout.text-variable-anchor", diagnostic.JsonPath);
        Assert.Contains("legacy stops text-size", diagnostic.Message);
        Assert.Contains("collision size", diagnostic.Message);
        var existing = StyleCompiler.Compile(Document(size));
        Assert.Single(existing.Layers);
        Assert.Empty(existing.Diagnostics);
    }

    [Theory]
    [InlineData("\"text-variable-anchor\":[\"get\",\"anchor\"]", "text-variable-anchor")]
    [InlineData("\"text-radial-offset\":0.5", "text-radial-offset")]
    public void RejectsExpressionAnchorsAndRadialWithoutAnchors(string layout, string property)
    {
        var style = StyleCompiler.Compile(Document(layout));
        Assert.Empty(style.Layers);
        Assert.Contains(style.Diagnostics, d => d.JsonPath == $"layers[0].layout.{property}");
    }

    private static CompiledStyle Compile(string extra) => StyleCompiler.Compile(Document(
        "\"text-variable-anchor\":[\"top\",\"bottom\",\"left\",\"right\"]" + (extra.Length > 0 ? "," + extra : "")));

    private static string Document(string layout) => $$$"""
        {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
        {"id":"label","type":"symbol","source":"s","source-layer":"points","layout":{ {{{layout}}} }}]}
        """;
}
