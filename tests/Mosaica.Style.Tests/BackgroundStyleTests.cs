namespace Mosaica.Style.Tests;

public sealed class BackgroundStyleTests
{
    [Theory]
    [InlineData(null, null, null)]
    [InlineData(1.0, null, 10)]
    [InlineData(0.5, null, null)]
    [InlineData(0.5, 1.0, 20)]
    [InlineData(1.0, 0.5, null)]
    [InlineData(1.0, 0.5 / 255, 10)] // Alpha rounds to zero.
    [InlineData(254.5 / 255, null, null)] // Alpha rounds to 254.
    [InlineData(254.6 / 255, null, 10)] // Alpha rounds to 255.
    public void OpaqueBackgroundFillUsesTopmostVisiblePaint(double? bottomOpacity,
        double? topOpacity, int? expectedRed)
    {
        var backgrounds = new List<BackgroundPaint>();
        if (bottomOpacity is { } bottom)
            backgrounds.Add(new BackgroundPaint(new StyleColor(10, 2, 3, 255), bottom));
        if (topOpacity is { } top)
            backgrounds.Add(new BackgroundPaint(new StyleColor(20, 2, 3, 255), top));
        StyleColor? expected = expectedRed is { } red ? new StyleColor((byte)red, 2, 3, 255) : null;
        Assert.Equal(expected, BackgroundPaint.GetOpaqueFill(backgrounds));
    }

    [B1OptInFact]
    public void RealFixtureBackgroundEndpointsMatchOriginalJson()
    {
        var json = File.ReadAllText(Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE")!);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var background = document.RootElement.GetProperty("layers")[0];
        Assert.Equal("background", background.GetProperty("type").GetString());
        var stops = background.GetProperty("paint").GetProperty("background-color").GetProperty("stops");
        // Independent fixed expectations from the source JSON, not compiler output.
        Assert.Equal("rgba(252, 247, 229, 1)", stops[1][1].GetString());
        Assert.Equal("rgba(246, 241, 229, 1)", stops[2][1].GetString());
        var compiled = StyleCompiler.Compile(json);
        Assert.Equal(new StyleColor(252, 247, 229, 255), Assert.Single(compiled.EvaluateBackgrounds(10)).Color);
        Assert.Equal(new StyleColor(246, 241, 229, 255), Assert.Single(compiled.EvaluateBackgrounds(14)).Color);
        Assert.Equal(1, Assert.Single(compiled.EvaluateBackgrounds(14)).Opacity);
    }

    private static string Document(string layers) => """
        {"version":8,"sources":{},"layers":[LAYERS]}
        """.Replace("LAYERS", layers);

    [Fact]
    public void BackgroundIsSourceFreeWithBlackOpaqueDefaults()
    {
        var style = StyleCompiler.Compile(Document("""{"id":"bg","type":"background"}"""));
        Assert.Empty(style.Sources);
        Assert.Empty(style.Layers);
        Assert.Empty(style.Diagnostics);
        var paint = Assert.Single(style.EvaluateBackgrounds(12));
        Assert.Equal(new StyleColor(0, 0, 0, 255), paint.Color);
        Assert.Equal(1, paint.Opacity);
    }

    [Theory]
    [InlineData(0, 0, 0.2)]
    [InlineData(5, 128, 0.5)]
    [InlineData(10, 255, 0.8)]
    [InlineData(20, 255, 0.8)]
    public void CameraColorAndOpacityAreEvaluatedAtDisplayZoom(double zoom, byte red, double opacity)
    {
        var style = StyleCompiler.Compile(Document("""
            {"id":"bg","type":"background","paint":{
            "background-color":{"stops":[[0,"#00000080"],[10,"#ffffff80"]]},
            "background-opacity":{"stops":[[0,0.2],[10,0.8]]}}}
            """));
        var paint = Assert.Single(style.EvaluateBackgrounds(zoom));
        Assert.Equal(red, paint.Color.R);
        Assert.Equal((byte)128, paint.Color.A);
        Assert.Equal(opacity, paint.Opacity, 10);
    }

    [Fact]
    public void VisibilityAndZoomRangeUseExclusiveMaximum()
    {
        var style = StyleCompiler.Compile(Document("""
            {"id":"hidden","type":"background","layout":{"visibility":"none"}},
            {"id":"range","type":"background","minzoom":5,"maxzoom":10}
            """));
        Assert.Empty(style.EvaluateBackgrounds(4));
        Assert.Single(style.EvaluateBackgrounds(5));
        Assert.Empty(style.EvaluateBackgrounds(10));
    }

    [Theory]
    [InlineData(16.75, true, true)]
    [InlineData(17, true, false)]
    [InlineData(23.75, true, false)]
    [InlineData(24, false, false)]
    [InlineData(24.25, false, false)]
    [InlineData(30, false, false)]
    public void OmittedLayerMaximumDoesNotHideAtCameraZoom24OrAbove(
        double zoom, bool below24, bool below17)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
              {"id":"bg-unlimited","type":"background"},
              {"id":"bg-24","type":"background","maxzoom":24},
              {"id":"bg-17","type":"background","maxzoom":17},
              {"id":"line-unlimited","type":"line","source":"s","source-layer":"roads"},
              {"id":"line-24","type":"line","source":"s","source-layer":"roads","maxzoom":24},
              {"id":"line-17","type":"line","source":"s","source-layer":"roads","maxzoom":17},
              {"id":"text-unlimited","type":"symbol","source":"s","source-layer":"places","layout":{"text-field":"Place"}},
              {"id":"text-24","type":"symbol","source":"s","source-layer":"places","maxzoom":24,"layout":{"text-field":"Place"}},
              {"id":"text-17","type":"symbol","source":"s","source-layer":"places","maxzoom":17,"layout":{"text-field":"Place"}}
            ]}
            """);
        Assert.Empty(style.Diagnostics);
        string[] suffixes = below17 ? ["unlimited", "24", "17"] : below24 ? ["unlimited", "24"] : ["unlimited"];
        Assert.Equal(suffixes.Select(s => $"bg-{s}"),
            style.Backgrounds.Where(b => b.IsVisibleAt(zoom)).Select(b => b.Id));
        Assert.Equal(suffixes.Select(s => $"line-{s}").Concat(suffixes.Select(s => $"text-{s}")),
            style.Layers.Where(l => l.IsVisibleAt(zoom)).Select(l => l.Id));
    }

    [Theory]
    [InlineData("\"background-pattern\":\"x\"", "background-pattern")]
    [InlineData("\"background-opacity\":2", "background-opacity")]
    [InlineData("\"background-color\":[\"get\",\"color\"]", "background-color")]
    public void InvalidBackgroundIsSkippedWithoutRemovingNextBackground(string paint, string property)
    {
        var style = StyleCompiler.Compile(Document(
            "{\"id\":\"bad\",\"type\":\"background\",\"paint\":{" + paint
            + "}},{\"id\":\"good\",\"type\":\"background\"}"));
        Assert.Equal("good", Assert.Single(style.Backgrounds).Id);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal($"layers[0].paint.{property}", diagnostic.JsonPath);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void SkippedOtherTypeStillEndsBackgroundPrefix()
    {
        var style = StyleCompiler.Compile(Document("""
            {"id":"first","type":"background"},
            {"id":"unsupported","type":"circle"},
            {"id":"late","type":"background"}
            """));
        Assert.Equal("first", Assert.Single(style.Backgrounds).Id);
        Assert.Contains(style.Diagnostics, diagnostic => diagnostic.JsonPath == "layers[2].type"
            && diagnostic.Disposition == DiagnosticDisposition.SkipLayer);
    }

    [Fact]
    public void BackgroundAndSourceLayerShareDuplicateIdValidation()
    {
        var error = Assert.Throws<StyleCompileException>(() => StyleCompiler.Compile(Document("""
            {"id":"same","type":"background"},{"id":"same","type":"line"}
            """)));
        Assert.Equal(StyleErrorCode.DuplicateProperty, error.Code);
        Assert.Equal("layers[1].id", error.JsonPath);
    }
}
