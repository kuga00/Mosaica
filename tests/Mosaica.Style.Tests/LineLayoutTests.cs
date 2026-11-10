namespace Mosaica.Style.Tests;

public sealed class LineLayoutTests
{
    [Theory]
    [InlineData("\"line-sort-key\":3")]
    [InlineData("\"line-sort-key\":[\"get\",\"order\"]")]
    [InlineData("\"line-round-limit\":0")]
    [InlineData("\"line-round-limit\":1.57,\"line-join\":\"round\"")]
    [InlineData("\"line-round-limit\":1.57,\"line-join\":\"miter\"", "\"line-dasharray\":[2,1]")]
    public void SupportedLineLayoutIsAccepted(string layout, string paint = "")
    {
        var style = Compile(layout, paint);
        Assert.Single(style.Layers);
        Assert.Empty(style.Diagnostics);
    }

    [Theory]
    [InlineData("\"line-sort-key\":[\"step\",[\"zoom\"],1,12,2]", "line-sort-key")]
    [InlineData("\"line-sort-key\":[\"interpolate\",[\"linear\"],[\"zoom\"],10,[\"get\",\"order\"],14,3]", "line-sort-key")]
    [InlineData("\"line-round-limit\":[\"get\",\"limit\"]", "line-round-limit")]
    [InlineData("\"line-round-limit\":-1", "line-round-limit")]
    [InlineData("\"line-round-limit\":1.57,\"line-join\":\"round\",\"line-cap\":\"round\"", "line-round-limit", "\"line-dasharray\":[2,1]")]
    public void UnsupportedLineLayoutSkipsWithPropertyDiagnostic(string layout, string property, string paint = "")
    {
        var style = Compile(layout, paint);
        Assert.Empty(style.Layers);
        Assert.Contains(style.Diagnostics, diagnostic => diagnostic.JsonPath == $"layers[0].layout.{property}"
            && diagnostic.Disposition == DiagnosticDisposition.SkipLayer);
    }

    private static CompiledStyle Compile(string layout, string paint) => StyleCompiler.Compile($$$"""
        {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
        {"id":"road","type":"line","source":"s","source-layer":"roads","layout":{ {{{layout}}} },"paint":{ {{{paint}}} } }]}
        """);
}
