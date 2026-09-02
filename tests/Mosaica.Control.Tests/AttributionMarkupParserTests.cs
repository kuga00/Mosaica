namespace Mosaica.Control.Tests;

public sealed class AttributionMarkupParserTests
{
    [Fact]
    public void A7_SafeTextAndAbsoluteHttpsAnchorBecomeStructuredDeclaration()
    {
        var result = AttributionMarkupParser.Parse(
            "© <a href=\"https://example.test/credit\">Example</a> contributors",
            "raw-provider");

        Assert.True(result.IsValid);
        Assert.Null(result.Error);
        var entry = Assert.Single(result.Declaration!.Entries);
        Assert.Equal("raw-provider", entry.ProviderId);
        Assert.Equal("© Example contributors", entry.DisplayText);
        var link = Assert.Single(entry.Links);
        Assert.Equal(AttributionLinkKind.Provider, link.Kind);
        Assert.Equal("Example", link.Label);
        Assert.Equal("https://example.test/credit", link.Uri.OriginalString);
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<unknown>text</unknown>")]
    [InlineData("<!-- comment -->credit")]
    [InlineData("<![CDATA[credit]]>")]
    [InlineData("<?target value?>credit")]
    [InlineData("<a href=\"/relative\">relative</a>")]
    [InlineData("<a href=\"http://example.test/\">http</a>")]
    [InlineData("<a href=\"https://example.test/\" onclick=\"run()\">event</a>")]
    [InlineData("<a href=\"https://example.test/\"><a href=\"https://nested.test/\">nested</a></a>")]
    [InlineData("<a href=\"https://example.test/\">")]
    [InlineData("")]
    [InlineData(" ")]
    public void A7_UnsafeOrMalformedMarkupConvergesToInvalid(string markup)
    {
        var result = AttributionMarkupParser.Parse(markup, "raw");
        Assert.False(result.IsValid);
        Assert.Null(result.Declaration);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void A7_MarkupLimitsRejectOversizeTextLinksAndDepth()
    {
        Assert.False(AttributionMarkupParser.Parse(
            new string('x', AttributionMarkupParser.MaxMarkupLength + 1), "raw").IsValid);
        Assert.False(AttributionMarkupParser.Parse(
            new string('x', AttributionMarkupParser.MaxTextLength + 1), "raw").IsValid);
        var links = string.Concat(Enumerable.Range(0, AttributionMarkupParser.MaxLinks + 1)
            .Select(index => $"<a href=\"https://example.test/{index}\">x</a>"));
        Assert.False(AttributionMarkupParser.Parse(links, "raw").IsValid);
        var deep = string.Concat(Enumerable.Repeat("<unknown>", AttributionMarkupParser.MaxDepth + 1))
                   + "x"
                   + string.Concat(Enumerable.Repeat("</unknown>", AttributionMarkupParser.MaxDepth + 1));
        Assert.False(AttributionMarkupParser.Parse(deep, "raw").IsValid);
    }

    [Fact]
    public void A7_RawOsmWordsDoNotSelectTypedOpenStreetMapProfile()
    {
        var raw = AttributionMarkupParser.Parse(
            "© OpenStreetMap contributors https://www.openstreetmap.org/copyright ODbL",
            "raw");
        var typed = AttributionProfiles.OpenStreetMap(0);

        Assert.True(raw.IsValid);
        var rawEntry = Assert.Single(raw.Declaration!.Entries);
        Assert.Empty(rawEntry.Links);
        Assert.Equal("raw", rawEntry.ProviderId);
        Assert.NotEqual(typed.Declaration.Entries[0], rawEntry);
    }
}
