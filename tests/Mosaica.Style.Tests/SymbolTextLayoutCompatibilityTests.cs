namespace Mosaica.Style.Tests;

public sealed class SymbolTextLayoutCompatibilityTests
{
    [Theory]
    [InlineData(""" "symbol-placement":"line" """, true, false)]
    [InlineData(""" "symbol-placement":"line-center","text-rotation-alignment":"map","text-writing-mode":["horizontal"] """, true, false)]
    [InlineData(""" "symbol-placement":"line-center","text-variable-anchor":["center"],"text-radial-offset":0.5 """, true, false)]
    [InlineData(""" "symbol-placement":"line","text-keep-upright":false """, false, false)]
    [InlineData(""" "symbol-placement":"line","text-rotation-alignment":"viewport","icon-image":"marker" """, false, false)]
    [InlineData(""" "symbol-placement":"line","text-rotate":10 """, false, true)]
    [InlineData(""" "symbol-placement":"line","text-anchor":"left" """, false, true)]
    [InlineData(""" "symbol-placement":"line","text-anchor":["match",["get","kind"],"centered","center","left"] """, false, true)]
    [InlineData(""" "symbol-placement":"line","text-offset":[0,0.15] """, false, true)]
    [InlineData(""" "symbol-placement":"line","icon-image":"marker","text-offset":[0,0.15] """, false, true)]
    public void VerticalLineWritingModeAdmitsOnlyCenteredMapAlignedText(string layout, bool vertical, bool warns)
    {
        var style = Compile(layout + """, "text-field":"山" """);
        Assert.Equal(vertical, Assert.Single(style.Layers).Symbol!.VerticalLineText);
        if (warns)
        {
            var diagnostic = Assert.Single(style.Diagnostics);
            Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Disposition);
            Assert.Equal("Vertical line text is drawn horizontally.", diagnostic.Message);
        }
        else Assert.Empty(style.Diagnostics);
    }

    [Theory]
    [InlineData(""" [[0,"point"],[10,"line"]] """, "map", true, "")]
    [InlineData(""" [[0,"point"],[10,"line-center"]] """, "auto", true, "")]
    [InlineData(""" [[0,"point"],[10,"line"]] """, "viewport", false, "")]
    [InlineData(""" [[0,"point"],[10,"line"],[10,"point"]] """, "map", false, "")]
    [InlineData(""" [[0,"point"],[0,"line"],[0,"point"]] """, "map", false, "")]
    [InlineData(""" [[0,"line"],[0,"point"]] """, "map", true, "")]
    [InlineData(""" [[0,"point"],[10,"line"]] """, "map", true, """, "text-offset":[0,0.15]""")]
    public void VerticalLineStopsWarnOnceOnlyForAReachableLinePlacement(string stops, string alignment, bool warns, string extra)
    {
        var style = Compile($$$"""
            "symbol-placement":{"stops":{{{stops}}}},"text-rotation-alignment":"{{{alignment}}}","text-field":"山"{{{extra}}}
            """);
        Assert.False(Assert.Single(style.Layers).Symbol!.VerticalLineText);
        if (warns)
        {
            var diagnostic = Assert.Single(style.Diagnostics);
            Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Disposition);
            Assert.Equal("Vertical line text is drawn horizontally.", diagnostic.Message);
        }
        else Assert.Empty(style.Diagnostics);
    }

    [Theory]
    [InlineData("map")]
    [InlineData("viewport")]
    [InlineData("auto")]
    public void ConstantPitchAlignmentIsAcceptedWithoutDiagnostic(string alignment)
    {
        var style = Compile($"\"text-pitch-alignment\":\"{alignment}\"");
        Assert.Single(style.Layers);
        Assert.Empty(style.Diagnostics);
    }

    [Theory]
    [InlineData(""" "text-writing-mode":["horizontal"] """, false, false)]
    [InlineData(""" "text-writing-mode":["vertical"] """, true, false)]
    [InlineData(""" "text-writing-mode":["vertical","vertical"],"text-offset":[0,0],"text-rotate":0,"text-rotation-alignment":"viewport" """, true, false)]
    [InlineData(""" "text-writing-mode":["horizontal","vertical","vertical"] """, false, true)]
    [InlineData(""" "text-writing-mode":["vertical","horizontal"] """, false, true)]
    [InlineData(""" "text-writing-mode":["vertical"],"icon-image":"marker" """, false, true)]
    [InlineData(""" "text-writing-mode":["vertical"],"text-offset":[1,0] """, false, true)]
    [InlineData(""" "text-writing-mode":["vertical"],"text-rotate":1 """, false, true)]
    [InlineData(""" "text-writing-mode":["vertical"],"text-rotation-alignment":"map" """, false, true)]
    [InlineData(""" "text-writing-mode":["vertical"],"symbol-placement":"line" """, false, false)]
    [InlineData(""" "symbol-placement":"line-center","text-writing-mode":["horizontal","vertical"] """, false, false)]
    public void WritingModeAdmitsOnlyTheSupportedVerticalPointSubset(string layout, bool vertical, bool warns)
    {
        var style = Compile(layout);
        Assert.Equal(vertical, Assert.Single(style.Layers).Symbol!.VerticalPointText);
        if (warns)
        {
            var diagnostic = Assert.Single(style.Diagnostics);
            Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Disposition);
            Assert.Equal("layers[0].layout.text-writing-mode", diagnostic.JsonPath);
            Assert.Contains("Vertical text is drawn horizontally", diagnostic.Message);
        }
        else
        {
            Assert.Empty(style.Diagnostics);
        }
    }

    [Theory]
    [InlineData(""" "text-variable-anchor":["center"],"text-radial-offset":0.5,"symbol-placement":"line-center","text-rotation-alignment":"map" """)]
    [InlineData(""" "symbol-placement":"line","text-offset":[0,0],"text-variable-anchor":["center","left","right","top","bottom","top-left","top-right","bottom-left","bottom-right"],"text-radial-offset":-0.5 """)]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":["center"] """)]
    [InlineData(""" "symbol-placement":"line","text-radial-offset":0 """)]
    public void PositionNeutralLinePropertiesAreAccepted(string layout)
    {
        var style = Compile(layout);
        Assert.Single(style.Layers);
        Assert.Empty(style.Diagnostics);
    }

    [Theory]
    [InlineData(""" "text-pitch-alignment":"unknown" """, "text-pitch-alignment")]
    [InlineData(""" "text-pitch-alignment":["get","alignment"] """, "text-pitch-alignment")]
    [InlineData(""" "text-writing-mode":[] """, "text-writing-mode")]
    [InlineData(""" "text-writing-mode":"horizontal" """, "text-writing-mode")]
    [InlineData(""" "text-writing-mode":["diagonal"] """, "text-writing-mode")]
    [InlineData(""" "text-writing-mode":["literal",["horizontal"]] """, "text-writing-mode")]
    [InlineData(""" "symbol-placement":"line","text-anchor":"top","text-radial-offset":0.5 """, "text-radial-offset")]
    [InlineData(""" "symbol-placement":"line","text-rotation-alignment":"viewport","text-variable-anchor":["center"] """, "text-variable-anchor")]
    [InlineData(""" "symbol-placement":"point","text-variable-anchor":["center"],"text-rotate":1 """, "text-variable-anchor")]
    [InlineData(""" "symbol-placement":{"stops":[[0,"line"],[16,"line-center"]]},"text-variable-anchor":["center"] """, "text-variable-anchor")]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":[] """, "text-variable-anchor")]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":["unknown"] """, "text-variable-anchor")]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":["literal",["center"]] """, "text-variable-anchor")]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":["center"],"text-radial-offset":"0.5" """, "text-radial-offset")]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":["center"],"text-radial-offset":["get","offset"] """, "text-radial-offset")]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":["center"],"text-radial-offset":1e999 """, "text-radial-offset")]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":["center"],"text-offset":[1,0] """, "text-variable-anchor")]
    public void UnsupportedTextLayoutSkipsWithThePropertyPath(string layout, string property)
    {
        var style = Compile(layout);
        Assert.Empty(style.Layers);
        Assert.Contains(style.Diagnostics, diagnostic =>
            diagnostic.Disposition == DiagnosticDisposition.SkipLayer && diagnostic.JsonPath == $"layers[0].layout.{property}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeferredTextDiagnosticsKeepDocumentOrderAlongsideOtherErrors(bool deferredFirst)
    {
        const string deferred = """ "text-variable-anchor":["center"],"text-writing-mode":["vertical"] """;
        const string invalid = """ "text-pitch-alignment":"invalid" """;
        var layout = deferredFirst ? deferred + "," + invalid : invalid + "," + deferred;
        var style = StyleCompiler.Compile($$$"""
            {"version":8,"sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"text","type":"symbol","source":"src","source-layer":"roads",
             "filter":{},"layout":{ {{{layout}}} },"paint":{"unknown-paint":1}}]}
            """);
        Assert.Empty(style.Layers);
        var paths = style.Diagnostics.Select(diagnostic => diagnostic.JsonPath);
        Assert.Equal(deferredFirst
            ? ["layers[0].filter", "layers[0].layout.text-variable-anchor", "layers[0].layout.text-writing-mode",
                "layers[0].layout.text-pitch-alignment", "layers[0].paint.unknown-paint"]
            : new[] { "layers[0].filter", "layers[0].layout.text-pitch-alignment", "layers[0].layout.text-variable-anchor",
                "layers[0].layout.text-writing-mode", "layers[0].paint.unknown-paint" },
            paths);
    }

    [Theory]
    [InlineData(""" "symbol-placement":"invalid","text-variable-anchor":["center"],"text-writing-mode":["vertical"] """, "symbol-placement")]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":["center"],"text-radial-offset":"invalid" """, "text-radial-offset")]
    [InlineData(""" "symbol-placement":"line","text-variable-anchor":["center"],"text-rotation-alignment":"invalid" """, "text-rotation-alignment")]
    public void InvalidInputsDoNotCreateSecondaryTextDiagnostics(string layout, string property)
    {
        var style = Compile(layout);
        Assert.Empty(style.Layers);
        Assert.Equal($"layers[0].layout.{property}", Assert.Single(style.Diagnostics).JsonPath);
    }

    private static CompiledStyle Compile(string layout) => StyleCompiler.Compile($$$"""
        {"version":8,"sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
        {"id":"text","type":"symbol","source":"src","source-layer":"roads","layout":{ {{{layout}}} }}]}
        """);
}
