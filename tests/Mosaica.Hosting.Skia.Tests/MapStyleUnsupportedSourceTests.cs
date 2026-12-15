using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class MapStyleUnsupportedSourceTests
{
    private const string Vector = """ "roads":{"type":"vector","tiles":["https://fixture.test/{z}/{x}/{y}"]} """;
    private const string VectorLayer = """ {"id":"road","type":"line","source":"roads","source-layer":"v"} """;

    [Fact]
    public void SkippedDeclarationsFollowDocumentOrderWithOneReasonPerLayer()
    {
        const string sources = Vector + ""","z.a":{"type":"raster"},"a":{"type":"image"}""";
        const string layers = VectorLayer + """
            ,{"id":"z","type":"raster","source":"z.a"}
            ,{"id":"y","type":"line","source":"z.a","source-layer":"v"}
            ,{"id":"x","type":"fill","source":"missing","source-layer":"v"}
            ,{"id":"w","type":"fill"}
            ,{"id":"v","type":"symbol","source":"roads","source-layer":"v",
              "layout":{"unknown":true,"text-size":-1}}
            ,{"id":"u","type":"symbol","source":"roads","source-layer":"v","layout":{"text-size":-1}}
            ,{"id":"a","type":"background"}
            """;
        var style = MapStyle.Parse(Json(sources, layers));

        Assert.Same(style.SkippedSources, style.SkippedSources);
        Assert.Same(style.SkippedLayers, style.SkippedLayers);
        Assert.Equal([
            ("z.a", "raster", MapStyleSkipReason.UnsupportedSourceType, "sources.z.a.type"),
            ("a", "image", MapStyleSkipReason.UnsupportedSourceType, "sources.a.type"),
        ], style.SkippedSources.Select(s => (s.SourceId, s.SourceType, s.Reason, s.JsonPath)));
        Assert.Equal([
            ("z", 1, "raster", MapStyleSkipReason.UnsupportedLayerType, "layers[1].type"),
            ("y", 2, "line", MapStyleSkipReason.SourceSkipped, "layers[2].source"),
            ("x", 3, "fill", MapStyleSkipReason.UndefinedSource, "layers[3].source"),
            ("w", 4, "fill", MapStyleSkipReason.InvalidValue, "layers[4].source"),
            ("v", 5, "symbol", MapStyleSkipReason.UnsupportedFeature, "layers[5].layout.unknown"),
            ("u", 6, "symbol", MapStyleSkipReason.InvalidValue, "layers[6].layout.text-size"),
            ("a", 7, "background", MapStyleSkipReason.UnsupportedFeature, "layers[7].type"),
        ], style.SkippedLayers.Select(l => (l.LayerId, l.LayerIndex, l.LayerType, l.Reason, l.JsonPath)));
        Assert.Equal([StyleErrorCode.Unsupported, StyleErrorCode.InvalidValue],
            style.Context.Style.Diagnostics.Where(d => d.SkippedLayerId == "v").Select(d => d.Code));
    }

    [Fact]
    public void IgnoredRootAndDefaultedPaintDoNotSkipDeclarations()
    {
        var style = MapStyle.Parse("""
            {"version":8,"zoom":12,"sources":{"roads":{"type":"vector","tiles":["https://fixture.test/{z}/{x}/{y}"]}},
             "layers":[{"id":"land","type":"fill","source":"roads","source-layer":"v","paint":{"fill-antialias":false}}]}
            """);
        Assert.Empty(style.SkippedSources);
        Assert.Empty(style.SkippedLayers);
    }

    [Theory]
    [InlineData("raster")]
    [InlineData("raster-dem")]
    [InlineData("geojson")]
    [InlineData("image")]
    [InlineData("video")]
    public void SupportedVectorRemainsWhenUnsupportedSourceKindIsSkipped(string kind)
    {
        const string layers = VectorLayer
            + """,{"id":"raster-layer","type":"raster","source":"not.drawn"},{"id":"line-from-skipped","type":"line","source":"not.drawn","source-layer":"v"}""";
        var mapStyle = MapStyle.Parse(Json(Vector + $$""","not.drawn":{"type":"{{kind}}","tileSize":256}""", layers));

        Assert.Equal("roads", Assert.Single(mapStyle.Sources).Source.Id);
        var style = mapStyle.Context.Style;
        Assert.Equal("road", Assert.Single(style.Layers).Id);
        var skipped = Assert.Single(style.UnsupportedSources);
        Assert.Equal("not.drawn", skipped.UnsupportedSourceId);
        Assert.Equal(StyleErrorCode.Unsupported, skipped.Code);
        Assert.Equal("sources.not.drawn.type", skipped.JsonPath);
    }

    [Theory]
    [InlineData(""" "bad":{"type":"vector","unknown":1} """, "sources.bad.unknown")]
    [InlineData(""" "bad":{"url":"x"} """, "sources.bad.type")]
    [InlineData(""" "bad":{"type":"invented"} """, "sources.bad.type")]
    [InlineData(""" "":{"type":"raster"} """, "sources.")]
    [InlineData(""" "bad":{"type":"raster","tileSize":128,"tileSize":256} """, "sources.bad.tileSize")]
    [InlineData(""" "bad":{"type":"vector","type":"raster"} """, "sources.bad.type")]
    [InlineData(""" "bad":{"type":10} """, "sources.bad.type")]
    [InlineData(""" "bad":10 """, "sources.bad")]
    public void MalformedSourceStillRejectsStyle(string source, string path)
    {
        var failure = Assert.Throws<MapStyleLoadException>(() => MapStyle.Parse(Json(Vector + "," + source, VectorLayer)));
        Assert.Equal(path, Assert.IsType<StyleCompileException>(failure.Cause).JsonPath);
    }

    [Fact]
    public void MalformedVectorWinsOverUnsupportedSourceKind()
    {
        var json = Json(Vector + ""","ignored":{"type":"raster","tileSize":256},"bad":{"type":"vector"}""", VectorLayer);
        var failure = Assert.Throws<MapStyleLoadException>(() => MapStyle.Parse(json));
        var cause = Assert.IsType<StyleCompileException>(failure.Cause);
        Assert.Equal(StyleErrorCode.InvalidValue, cause.Code);
        Assert.Equal("sources.bad", cause.JsonPath);
    }

    [Fact]
    public void NoRemainingVectorReportsFirstUnsupportedSource()
    {
        var failure = Assert.Throws<MapStyleLoadException>(() => MapStyle.Parse(
            Json(""" "ignored.first":{"type":"raster","tileSize":256},"second":{"type":"image"} """, "")));
        var cause = Assert.IsType<StyleCompileException>(failure.Cause);
        Assert.Equal(StyleErrorCode.Unsupported, cause.Code);
        Assert.Equal("sources.ignored.first.type", cause.JsonPath);
    }

    private static string Json(string sources, string layers) => $$"""{"version":8,"sources":{ {{sources}} },"layers":[{{layers}}]}""";
}
