using System.Globalization;

namespace Mosaica.Style.Tests;

public sealed class StyleCompilerS3aTests
{
    [Theory]
    [InlineData("{\"stops\":[[13,0.5],[20,6]],\"base\":1.2}", 12.0, 0.5)]
    [InlineData("{\"stops\":[[13,0.5],[20,6]],\"base\":1.2}", 13.0, 0.5)]
    [InlineData("{\"stops\":[[13,0.5],[20,6]],\"base\":1.2}", 16.5, 2.4011872390264735)]
    [InlineData("{\"stops\":[[13,0.5],[20,6]],\"base\":1.2}", 20.0, 6.0)]
    [InlineData("{\"stops\":[[13,0.5],[20,6]],\"base\":1.2}", 21.0, 6.0)]
    [InlineData("{\"stops\":[[10,0],[20,10]],\"base\":1}", 15.0, 5.0)]
    [InlineData("{\"stops\":[[10,0],[20,10]]}", 15.0, 5.0)]
    [InlineData("{\"stops\":[[13,3]]}", 20.0, 3.0)]
    [InlineData("{\"stops\":[[10,1],[15,5],[20,9]]}", 12.5, 3.0)]
    [InlineData("{\"stops\":[[10,1],[15,5],[20,9]]}", 15.0, 5.0)]
    [InlineData("{\"stops\":[[10,1],[15,5],[20,9]]}", 17.5, 7.0)]
    public void NumericStops_UseTheC3InterpolationTable(
        string expression,
        double zoom,
        double expected)
    {
        var layer = CompileLineLayer("line-width", expression);

        Assert.Null(layer.Line);
        Assert.Equal(ExpressionClass.Camera, layer.PaintClass);
        Assert.Equal(StyleDependencies.Zoom, layer.PaintDependencies);

        var result = layer.EvaluateLine(new StyleEvaluationContext(zoom, null));
        Assert.True(result.IsSuccess);
        Assert.InRange(Math.Abs(result.Value.Width - expected), 0, 1e-9);
    }

    [Theory]
    [InlineData("{\"stops\":[[10,\"#000000\"],[20,\"#ffffff\"]],\"base\":1}", 15.0, 128, 128, 128, 255)]
    [InlineData("{\"stops\":[[13,\"#000000\"],[20,\"#ffffff\"]],\"base\":1.2}", 16.5, 88, 88, 88, 255)]
    [InlineData("{\"stops\":[[10,\"#ff000000\"],[20,\"#0000ffff\"]],\"base\":1}", 15.0, 128, 0, 128, 128)]
    [InlineData("{\"stops\":[[10,\"#00000000\"],[20,\"#fdfdfdfd\"]]}", 15.0, 127, 127, 127, 127)]
    public void ColorStops_InterpolateEveryRgbaChannel(
        string expression,
        double zoom,
        int red,
        int green,
        int blue,
        int alpha)
    {
        var layer = CompileFillLayer("fill-color", expression);
        var result = layer.EvaluateFill(new StyleEvaluationContext(zoom, null));

        Assert.True(result.IsSuccess);
        Assert.Equal((byte)red, result.Value.Color.R);
        Assert.Equal((byte)green, result.Value.Color.G);
        Assert.Equal((byte)blue, result.Value.Color.B);
        Assert.Equal((byte)alpha, result.Value.Color.A);
    }

    [Fact]
    public void CameraPaintSlotsRemainNullableButConstantPaintKeepsItsLegacySurface()
    {
        var cameraLine = CompileLineLayer(
            "line-width",
            "{\"stops\":[[10,1],[20,2]]}");
        var constantLine = CompileLineLayer("line-width", "2");
        var cameraFill = CompileFillLayer(
            "fill-opacity",
            "{\"stops\":[[10,0.25],[20,0.75]]}");
        var constantFill = CompileFillLayer("fill-opacity", "0.5");

        Assert.Null(cameraLine.Line);
        Assert.NotNull(constantLine.Line);
        Assert.Null(cameraFill.Fill);
        Assert.NotNull(constantFill.Fill);
    }

    [Theory]
    [InlineData("{\"line-width\":{}}", "layers[0].paint.line-width.stops", StyleErrorCode.MissingRequiredProperty)]
    [InlineData("{\"line-width\":{\"stops\":{}}}", "layers[0].paint.line-width.stops", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[]}}", "layers[0].paint.line-width.stops", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[1]}}", "layers[0].paint.line-width.stops[0]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[10]]}}", "layers[0].paint.line-width.stops[0]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[\"10\",1]]}}", "layers[0].paint.line-width.stops[0][0]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[1e400,1]]}}", "layers[0].paint.line-width.stops[0][0]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[20,1],[10,2]]}}", "layers[0].paint.line-width.stops[1][0]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[10,1],[10,2]]}}", "layers[0].paint.line-width.stops[1][0]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[10,1]],\"property\":1}}", "layers[0].paint.line-width.property", StyleErrorCode.Unsupported)]
    [InlineData("{\"line-width\":{\"stops\":[[10,1]],\"unknown\":1}}", "layers[0].paint.line-width.unknown", StyleErrorCode.Unsupported)]
    [InlineData("{\"line-width\":{\"stops\":[[10,1]],\"base\":\"1\"}}", "layers[0].paint.line-width.base", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[10,1]],\"base\":0}}", "layers[0].paint.line-width.base", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[10,1]],\"base\":1e400}}", "layers[0].paint.line-width.base", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[10,\"1\"]]}}", "layers[0].paint.line-width.stops[0][1]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[10,1e400]]}}", "layers[0].paint.line-width.stops[0][1]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"line-width\":{\"stops\":[[10,-1]]}}", "layers[0].paint.line-width.stops[0][1]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"fill-opacity\":{\"stops\":[[10,2]]}}", "layers[0].paint.fill-opacity.stops[0][1]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"fill-color\":{\"stops\":[[10,\"not-a-color\"]]}}", "layers[0].paint.fill-color.stops[0][1]", StyleErrorCode.InvalidValue)]
    public void InvalidStops_AreLayerDiagnosticsWithFirstFailurePath(
        string paint,
        string path,
        object codeValue)
    {
        var code = (StyleErrorCode)codeValue;
        var type = paint.StartsWith("{\"fill-", StringComparison.Ordinal)
            ? "fill"
            : "line";
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(",\"paint\":" + paint, type));

        Assert.Empty(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        Assert.Equal(path, diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
    }

    [Fact]
    public void InvalidStopsReportOnlyTheFirstFailureInPropertyOrder()
    {
        var unknownThenBase = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            ",\"paint\":{\"line-width\":{\"stops\":[[10,1]],\"property\":1,\"base\":0}}",
            "line"));
        var stopsThenUnknown = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            ",\"paint\":{\"line-width\":{\"stops\":{},\"property\":1}}",
            "line"));

        var first = Assert.Single(unknownThenBase.Diagnostics);
        Assert.Equal("layers[0].paint.line-width.property", first.JsonPath);
        Assert.Equal(StyleErrorCode.Unsupported, first.Code);

        var second = Assert.Single(stopsThenUnknown.Diagnostics);
        Assert.Equal("layers[0].paint.line-width.stops", second.JsonPath);
        Assert.Equal(StyleErrorCode.InvalidValue, second.Code);
    }

    [Fact]
    public void WrongEvaluatorLayerTypeThrowsInsteadOfReturningFailure()
    {
        var layer = Assert.Single(StyleCompiler.Compile(StyleTestData.Minimal).Layers);

        Assert.Throws<InvalidOperationException>(() =>
            layer.EvaluateLine(new StyleEvaluationContext(0, null)));
    }

    private static CompiledLayer CompileLineLayer(string property, string expression)
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            $",\"paint\":{{\"{property}\":{expression}}}",
            "line"));
        return Assert.Single(style.Layers);
    }

    private static CompiledLayer CompileFillLayer(string property, string expression)
    {
        var style = StyleCompiler.Compile(StyleTestData.StyleWithLayerFields(
            $",\"paint\":{{\"{property}\":{expression}}}",
            "fill"));
        return Assert.Single(style.Layers);
    }
}
