using System.IO;
using Mosaica.Core.Mvt;

namespace Mosaica.Style.Tests;

public sealed class FillExtrusionStyleCompilerTests
{
    [Fact]
    public void A1_CompilesIndependentTypeAndMetadataAndMatchesOnlyPolygons()
    {
        var style = StyleCompiler.Compile(Style(
            "\"id\":\"building-3d\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"building\",\"minzoom\":14,\"maxzoom\":20,\"layout\":{\"visibility\":\"visible\"},\"filter\":[\"all\",[\"!has\",\"hide_3d\"]]"));
        var layer = Assert.Single(style.Layers);

        Assert.Equal(StyleLayerType.FillExtrusion, layer.Type);
        Assert.Equal("building-3d", layer.Id);
        Assert.Equal("s", layer.SourceId);
        Assert.Equal("building", layer.SourceLayer);
        Assert.Equal(14, layer.MinZoom);
        Assert.Equal(20, layer.MaxZoom);
        Assert.True(layer.Matches(Feature(MvtGeometryKind.Polygon)));
        Assert.False(layer.Matches(Feature(MvtGeometryKind.Point)));
        Assert.False(layer.Matches(Feature(MvtGeometryKind.LineString)));
        Assert.False(layer.Matches(Feature(MvtGeometryKind.Polygon, ("hide_3d", MvtValue.FromBool(true)))));
    }

    [Fact]
    public void A2_NormalizesColorAlphaAndRetainsOpacity()
    {
        var style = StyleCompiler.Compile(Style(
            "\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{\"fill-extrusion-color\":\"rgba(10,20,30,0.25)\",\"fill-extrusion-opacity\":0.4}"));
        var layer = Assert.Single(style.Layers);
        var paint = Assert.IsType<FillExtrusionPaint>(layer.EvaluateFillExtrusion(new StyleEvaluationContext(14, null)).Value);
        Assert.Equal(new StyleColor(10, 20, 30, 255), paint.Color);
        Assert.Equal(0.4, paint.Opacity);

        foreach (var opacity in new[] { -0.01, 1.01, double.NaN, double.PositiveInfinity })
        {
            var text = double.IsNaN(opacity) || double.IsInfinity(opacity)
                ? "\"non-finite\""
                : opacity.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var invalid = StyleCompiler.Compile(Style($"\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{{\"fill-extrusion-opacity\":{text}}}"));
            Assert.Empty(invalid.Layers);
            Assert.Equal("layers[0].paint.fill-extrusion-opacity", Assert.Single(invalid.Diagnostics).JsonPath);
        }
    }

    [Fact]
    public void A3_DescriptorsSnapshotIdentityAndEnforcePresenceAndOrdering()
    {
        var style = StyleCompiler.Compile(Style(
            "\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{\"fill-extrusion-base\":{\"type\":\"identity\",\"property\":\" render_min_height \"},\"fill-extrusion-height\":{\"type\":\"identity\",\"property\":\"render_height\"}}"));
        var model = Assert.Single(style.Layers).FillExtrusion!;
        Assert.True(model.Base.IsIdentity);
        Assert.Equal(" render_min_height ", model.Base.Property);
        Assert.True(model.Height.IsIdentity);
        Assert.Equal(StyleDependencies.FeatureProperties, model.Base.Dependencies);
        Assert.Equal(StyleDependencies.FeatureProperties, model.Height.Dependencies);
        Assert.Equal(StyleDependencies.FeatureProperties, Assert.Single(style.Layers).PaintDependencies);
        Assert.Equal(ExpressionClass.Data, Assert.Single(style.Layers).PaintClass);

        var baseOnlyLayer = Assert.Single(StyleCompiler.Compile(Style(
            "\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{\"fill-extrusion-base\":{\"type\":\"identity\",\"property\":\"base\"},\"fill-extrusion-height\":2}")).Layers);
        var baseOnly = baseOnlyLayer.FillExtrusion!;
        Assert.Equal(StyleDependencies.FeatureProperties, baseOnly.Base.Dependencies);
        Assert.Equal(StyleDependencies.None, baseOnly.Height.Dependencies);
        Assert.Equal(StyleDependencies.FeatureProperties, baseOnly.Color.Dependencies | baseOnly.Opacity.Dependencies | baseOnly.Base.Dependencies | baseOnly.Height.Dependencies);
        Assert.Equal(StyleDependencies.FeatureProperties, baseOnlyLayer.PaintDependencies);
        Assert.Equal(ExpressionClass.Data, baseOnlyLayer.PaintClass);

        var heightIdentityLayer = Assert.Single(StyleCompiler.Compile(Style(
            "\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{\"fill-extrusion-base\":0,\"fill-extrusion-height\":{\"type\":\"identity\",\"property\":\"height\"}}")).Layers);
        var heightIdentity = heightIdentityLayer.FillExtrusion!;
        Assert.Equal(StyleDependencies.None, heightIdentity.Base.Dependencies);
        Assert.Equal(StyleDependencies.FeatureProperties, heightIdentity.Height.Dependencies);
        Assert.Equal(StyleDependencies.FeatureProperties, heightIdentityLayer.PaintDependencies);
        Assert.Equal(ExpressionClass.Data, heightIdentityLayer.PaintClass);

        var missingHeight = StyleCompiler.Compile(Style("\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{\"fill-extrusion-base\":1}"));
        Assert.Empty(missingHeight.Layers);
        Assert.Equal("layers[0].paint.fill-extrusion-base", Assert.Single(missingHeight.Diagnostics).JsonPath);

        var reversed = StyleCompiler.Compile(Style("\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{\"fill-extrusion-base\":5,\"fill-extrusion-height\":2}"));
        Assert.Empty(reversed.Layers);
        Assert.Equal(StyleErrorCode.InvalidValue, Assert.Single(reversed.Diagnostics).Code);

        foreach (var invalid in new[]
        {
            "{\"fill-extrusion-base\":-1,\"fill-extrusion-height\":1}",
            "{\"fill-extrusion-base\":{\"type\":\"identity\"},\"fill-extrusion-height\":0}",
            "{\"fill-extrusion-base\":{\"type\":\"identity\",\"property\":\"x\",\"extra\":1},\"fill-extrusion-height\":0}",
            "{\"fill-extrusion-base\":{\"type\":\"other\",\"property\":\"x\"},\"fill-extrusion-height\":0}",
        })
        {
            var rejected = StyleCompiler.Compile(Style($"\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{invalid}"));
            Assert.Empty(rejected.Layers);
        }

        var heightOnly = StyleCompiler.Compile(Style("\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{\"fill-extrusion-height\":2}"));
        Assert.Single(heightOnly.Layers);
    }

    [Theory]
    [InlineData("fill-extrusion-color")]
    [InlineData("fill-extrusion-opacity")]
    [InlineData("fill-extrusion-base")]
    [InlineData("fill-extrusion-height")]
    public void A4_UnknownAndExpressionShapesSkipLayer(string property)
    {
        var value = property.EndsWith("color", StringComparison.Ordinal) ? "[\"get\",\"x\"]" : "[]";
        var style = StyleCompiler.Compile(Style($"\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{{\"{property}\":{value}}}"));
        Assert.Empty(style.Layers);
        Assert.Equal($"layers[0].paint.{property}", Assert.Single(style.Diagnostics).JsonPath);
    }

    [Fact]
    public void A4_DuplicatesAndDiagnosticOrderAreDocumentOrdered()
    {
        var duplicate = StyleCompiler.Compile(Style("\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{\"fill-extrusion-color\":\"#fff\",\"fill-extrusion-color\":\"#000\"}"));
        Assert.Single(duplicate.Layers);
        Assert.Equal(StyleErrorCode.DuplicateProperty, Assert.Single(duplicate.Diagnostics).Code);
        Assert.Equal(DiagnosticDisposition.DefaultProperty, duplicate.Diagnostics[0].Disposition);

        var ordered = StyleCompiler.Compile(Style("\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{\"unknown-first\":1,\"unknown-second\":2}"));
        Assert.Equal(["layers[0].paint.unknown-first", "layers[0].paint.unknown-second"], ordered.Diagnostics.Select(static diagnostic => diagnostic.JsonPath));
    }

    [Fact]
    public void A4_CrossPropertyDiagnosticsRemainDocumentOrdered()
    {
        AssertPaintDiagnostics(
            "{\"fill-extrusion-base\":1,\"unknown\":2}",
            ("layers[0].paint.fill-extrusion-base", StyleErrorCode.InvalidValue),
            ("layers[0].paint.unknown", StyleErrorCode.Unsupported));
        AssertPaintDiagnostics(
            "{\"unknown\":2,\"fill-extrusion-base\":1}",
            ("layers[0].paint.unknown", StyleErrorCode.Unsupported),
            ("layers[0].paint.fill-extrusion-base", StyleErrorCode.InvalidValue));
        AssertPaintDiagnostics(
            "{\"fill-extrusion-base\":5,\"fill-extrusion-height\":2,\"unknown\":3}",
            ("layers[0].paint.fill-extrusion-base", StyleErrorCode.InvalidValue),
            ("layers[0].paint.unknown", StyleErrorCode.Unsupported));
        AssertPaintDiagnostics(
            "{\"unknown\":3,\"fill-extrusion-base\":5,\"fill-extrusion-height\":2}",
            ("layers[0].paint.unknown", StyleErrorCode.Unsupported),
            ("layers[0].paint.fill-extrusion-base", StyleErrorCode.InvalidValue));
    }

    [Fact]
    public void A3_NonfiniteBaseAndHeightAreRejectedWithLayerDiagnostics()
    {
        foreach (var property in new[] { "fill-extrusion-base", "fill-extrusion-height" })
        foreach (var value in new[] { "1e999", "-1e999" })
        {
            var style = StyleCompiler.Compile(Style(
                $"\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{{\"{property}\":{value}}}"));
            Assert.Empty(style.Layers);
            var diagnostic = Assert.Single(style.Diagnostics);
            Assert.Equal(StyleErrorCode.InvalidValue, diagnostic.Code);
            Assert.Equal($"layers[0].paint.{property}", diagnostic.JsonPath);
            Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
            Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
        }
    }

    [Fact]
    public void A5_DefaultsAreFlatAndNoOutline()
    {
        var layer = Assert.Single(StyleCompiler.Compile(Style("\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\"")).Layers);
        Assert.Equal(StyleDependencies.None, layer.PaintDependencies);
        Assert.Equal(ExpressionClass.Constant, layer.PaintClass);
        var result = layer.EvaluateFillExtrusion(new StyleEvaluationContext(14, null));
        Assert.True(result.IsSuccess);
        Assert.Equal(new StyleColor(0, 0, 0, 255), result.Value.Color);
        Assert.Equal(1, result.Value.Opacity);
    }

    [B1OptInFact]
    public void A7_FixtureBuilding3dCompilesAsExtrusion()
    {
        var path = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        Assert.True(File.Exists(path), $"Fixture does not exist: {path}");

        var style = StyleCompiler.Compile(File.ReadAllBytes(path));
        var layer = Assert.Single(style.Layers, static layer => layer.Id == "building-3d");
        Assert.Equal(StyleLayerType.FillExtrusion, layer.Type);
        Assert.DoesNotContain(style.Diagnostics, diagnostic =>
            diagnostic.JsonPath.Contains("building-3d", StringComparison.Ordinal)
            && diagnostic.Disposition == DiagnosticDisposition.SkipLayer);
    }

    private static string Style(string layer) => $"{{\"version\":8,\"sources\":{{\"s\":{{\"type\":\"vector\",\"url\":\"x\"}}}},\"layers\":[{{{layer}}}]}}";

    private static void AssertPaintDiagnostics(
        string paint,
        params (string Path, StyleErrorCode Code)[] expected)
    {
        var style = StyleCompiler.Compile(Style(
            $"\"id\":\"x\",\"type\":\"fill-extrusion\",\"source\":\"s\",\"source-layer\":\"b\",\"paint\":{paint}"));
        Assert.Empty(style.Layers);
        Assert.Equal(expected.Select(static item => item.Path), style.Diagnostics.Select(static diagnostic => diagnostic.JsonPath));
        Assert.Equal(expected.Select(static item => item.Code), style.Diagnostics.Select(static diagnostic => diagnostic.Code));
        Assert.All(style.Diagnostics, static diagnostic =>
        {
            Assert.Equal(RecoveryScope.Layer, diagnostic.Scope);
            Assert.Equal(DiagnosticDisposition.SkipLayer, diagnostic.Disposition);
        });
    }

    private static DecodedFeature Feature(MvtGeometryKind kind, params (string Key, MvtValue Value)[] properties)
    {
        MvtGeometry geometry = kind switch
        {
            MvtGeometryKind.Polygon => new MvtPolygonGeometry([]),
            MvtGeometryKind.LineString => new MvtLineGeometry([]),
            _ => new MvtPointGeometry([]),
        };
        return new DecodedFeature(null, geometry, properties.ToDictionary(static pair => pair.Key, static pair => pair.Value));
    }
}
