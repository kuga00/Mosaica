using System.Reflection;

namespace Mosaica.Style.Tests;

public sealed class StyleCompilerS4Tests
{
    [Fact]
    public void LayoutCapJoinAndPaintDashAreAcceptedWithoutDiagnostics()
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"layout\":{\"line-cap\":\"round\",\"line-join\":\"bevel\"},"
                + "\"paint\":{\"line-width\":3,\"line-dasharray\":[2,1]}",
                "line"));

        Assert.Single(style.Layers);
        Assert.NotNull(Assert.Single(style.Layers).Line);
        Assert.Empty(style.Diagnostics);
    }

    [Fact]
    public void LayoutCapAndJoinAreStoredExactlyInTheConstantIr()
    {
        foreach (var (capText, expectedCap) in new[]
        {
            ("butt", "Butt"),
            ("round", "Round"),
            ("square", "Square"),
        })
        {
            var style = StyleCompiler.Compile(
                StyleTestData.StyleWithLayerFields(
                    ",\"layout\":{\"line-cap\":\"" + capText + "\"}",
                    "line"));

            var line = Assert.Single(style.Layers).Line!;
            Assert.Equal(expectedCap, GetInternalProperty(line, "Cap").ToString());
            Assert.Empty(style.Diagnostics);
        }

        foreach (var (joinText, expectedJoin) in new[]
        {
            ("miter", "Miter"),
            ("bevel", "Bevel"),
            ("round", "Round"),
        })
        {
            var style = StyleCompiler.Compile(
                StyleTestData.StyleWithLayerFields(
                    ",\"layout\":{\"line-join\":\"" + joinText + "\"}",
                    "line"));

            var line = Assert.Single(style.Layers).Line!;
            Assert.Equal(expectedJoin, GetInternalProperty(line, "Join").ToString());
            Assert.Empty(style.Diagnostics);
        }
    }

    [Fact]
    public void OddDashArrayIsDuplicatedExactlyInTheConstantIr()
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"line-width\":3,\"line-dasharray\":[1,2,3]}",
                "line"));

        var line = Assert.Single(style.Layers).Line!;
        var dashArray = Assert.IsAssignableFrom<IReadOnlyList<double>>(
            GetInternalProperty(line, "DashArray"));
        Assert.Equal([1d, 2d, 3d, 1d, 2d, 3d], dashArray);
        Assert.Empty(style.Diagnostics);
    }

    [Theory]
    [InlineData("line-cap", "42", StyleErrorCode.InvalidValue)]
    [InlineData("line-cap", "\"unknown\"", StyleErrorCode.InvalidValue)]
    [InlineData("line-cap", "[\"interpolate\",[\"linear\"], [\"zoom\"], 0, \"round\"]", StyleErrorCode.Unsupported)]
    [InlineData("line-join", "null", StyleErrorCode.InvalidValue)]
    [InlineData("line-join", "{\"stops\":[]}", StyleErrorCode.Unsupported)]
    public void InvalidLayoutCapJoinUsesDefaultPropertyRecovery(
        string property,
        string value,
        object codeValue)
    {
        var code = (StyleErrorCode)codeValue;
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"layout\":{" + JsonProperty(property, value) + "}",
                "line"));

        Assert.Single(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        Assert.Equal($"layers[0].layout.{property}", diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Property, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Disposition);
    }

    [Theory]
    [InlineData("[]", StyleErrorCode.InvalidValue)]
    [InlineData("[-1,2]", StyleErrorCode.InvalidValue)]
    [InlineData("[0,0]", StyleErrorCode.InvalidValue)]
    [InlineData("[1,\"bad\"]", StyleErrorCode.InvalidValue)]
    [InlineData("{\"stops\":[[0,[2,1]]]}" , StyleErrorCode.Unsupported)]
    public void InvalidDashArrayUsesDefaultPropertyRecovery(string value, object codeValue)
    {
        var code = (StyleErrorCode)codeValue;
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"paint\":{" + JsonProperty("line-dasharray", value) + "}",
                "line"));

        Assert.Single(style.Layers);
        var diagnostic = Assert.Single(style.Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        Assert.Equal("layers[0].paint.line-dasharray", diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Property, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Disposition);
    }

    [Fact]
    public void PaintCapAndJoinRemainUnsupportedAndDoNotEnterTheLinePaint()
    {
        var style = StyleCompiler.Compile(
            StyleTestData.StyleWithLayerFields(
                ",\"paint\":{\"line-cap\":\"round\",\"line-join\":\"bevel\"}",
                "line"));

        Assert.Single(style.Layers);
        Assert.Equal(
            ["layers[0].paint.line-cap", "layers[0].paint.line-join"],
            style.Diagnostics.Select(diagnostic => diagnostic.JsonPath));
        Assert.All(style.Diagnostics, diagnostic =>
        {
            Assert.Equal(StyleErrorCode.Unsupported, diagnostic.Code);
            Assert.Equal(RecoveryScope.Property, diagnostic.Scope);
            Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Disposition);
        });
    }

    private static string JsonProperty(string name, string value) =>
        $"\"{name}\":{value}";

    private static object GetInternalProperty(object value, string name)
    {
        var property = value.GetType().GetProperty(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return property?.GetValue(value)
            ?? throw new InvalidOperationException($"Missing internal property '{name}'.");
    }
}
