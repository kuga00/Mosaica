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
    [InlineData("<script>alert(1)</script>", null, null, true)]
    [InlineData("<unknown>text</unknown>", "text")]
    [InlineData("<!-- comment -->credit", "credit")]
    [InlineData("<![CDATA[credit]]>", null)]
    [InlineData("<?target value?>credit", "credit")]
    [InlineData("<a href=\"/relative\">relative</a>", "relative")]
    [InlineData("<a href=\"http://example.test/\">http</a>", "http")]
    [InlineData("<a href=\"https://example.test/\" onclick=\"run()\">event</a>", "event", "https://example.test/")]
    [InlineData("<a href=\"https://example.test/\"><a href=\"https://nested.test/\">nested</a></a>", "nested", "https://nested.test/")]
    [InlineData("<a href=\"https://example.test/\">", null)]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData("<a href='https://example.test/'>open", "open", "https://example.test/")]
    [InlineData("<A target='_blank' HREF='h&#116;tps://example.test/?a=1&amp;b=2'><b>provider</b></A>", "provider", "https://example.test/?a=1&b=2")]
    [InlineData("<a href='&#106;avascript:alert(1)'>text</a><a> no href</a>", "text no href")]
    [InlineData("&lt;a href=&quot;https://example.test/&quot;&gt;x&lt;/a&gt;", "<a href=\"https://example.test/\">x</a>")]
    [InlineData("&copy &copy; &amp; &#169; &#xA9; &unknown; &copycat &copy= &amp;lt;", "© © & © © &unknown; &copycat &copy= &lt;")]
    [InlineData("A<script>hidden<a href='https://example.test/'>X</a></script><br><b>B</b><style>body{}</style>", "A B")]
    public void A7_ExtractsOnlyTextAndSafeLinks(string markup, string? display, string? uri = null, bool invalid = false)
    {
        var result = AttributionMarkupParser.Parse(markup, "raw");
        Assert.Equal(display is not null, result.IsValid);
        Assert.Equal(invalid, result.Error is not null);
        Assert.Equal(display is null && !invalid, result.IsMissing);
        if (display is null) { Assert.Null(result.Declaration); return; }
        var entry = Assert.Single(result.Declaration!.Entries);
        Assert.Equal(display, entry.DisplayText);
        if (uri is null) Assert.Empty(entry.Links);
        else Assert.Equal(uri, Assert.Single(entry.Links).Uri.OriginalString);
    }

    [Fact]
    public void A7_MarkupLimitsRejectOversizeTextLinksAndDepth()
    {
        Assert.NotNull(AttributionMarkupParser.Parse(
            "<!--" + new string('x', AttributionMarkupParser.MaxMarkupLength) + "-->ok", "raw").Error);
        Assert.NotNull(AttributionMarkupParser.Parse(
            new string('x', AttributionMarkupParser.MaxTextLength) + "&copy;", "raw").Error);
        var links = string.Concat(Enumerable.Range(0, AttributionMarkupParser.MaxLinks + 1)
            .Select(index => $"<a href=\"https://example.test/{index}\">x</a>"));
        Assert.NotNull(AttributionMarkupParser.Parse(links, "raw").Error);
        var deep = string.Concat(Enumerable.Repeat("<unknown>", AttributionMarkupParser.MaxDepth + 1))
                   + "x"
                   + string.Concat(Enumerable.Repeat("</unknown>", AttributionMarkupParser.MaxDepth + 1));
        Assert.NotNull(AttributionMarkupParser.Parse(deep, "raw").Error);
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
