using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class MapStyleUnsupportedSourceTests
{
    private const string Vector = """ "roads":{"type":"vector","tiles":["https://fixture.test/{z}/{x}/{y}"]} """;
    private const string VectorLayer = """ {"id":"road","type":"line","source":"roads","source-layer":"v"} """;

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
