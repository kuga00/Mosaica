using System.Globalization;
using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

/// <summary>
/// Tests URI template validation and expansion.
/// </summary>
public class TileUriTemplateTests
{
    private const string Valid = "https://example.com/{z}/{x}/{y}.pbf";

    [Fact]
    public void ValidTemplate_IsAccepted()
    {
        var template = new TileUriTemplate(Valid);

        Assert.Equal(Valid, template.ToString());
    }

    [Fact]
    public void Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new TileUriTemplate(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyTemplate_Throws(string template)
    {
        Assert.Throws<ArgumentException>(() => new TileUriTemplate(template));
    }

    [Theory]
    [InlineData("https://example.com/{x}/{y}.pbf")]          // Missing {z}.
    [InlineData("https://example.com/{z}/{y}.pbf")]          // Missing {x}.
    [InlineData("https://example.com/{z}/{x}.pbf")]          // Missing {y}.
    public void MissingPlaceholder_Throws(string template)
    {
        Assert.Throws<ArgumentException>(() => new TileUriTemplate(template));
    }

    [Theory]
    [InlineData("https://example.com/{z}/{z}/{x}/{y}.pbf")]
    [InlineData("https://example.com/{z}/{x}/{x}/{y}.pbf")]
    [InlineData("https://example.com/{z}/{x}/{y}/{y}.pbf")]
    public void DuplicatePlaceholder_Throws(string template)
    {
        // Require exactly one occurrence, not just at least one.
        Assert.Throws<ArgumentException>(() => new TileUriTemplate(template));
    }

    [Fact]
    public void UnknownPlaceholder_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://example.com/{sub}/{z}/{x}/{y}.pbf"));
    }

    // All three required placeholders are present alongside an unknown one.
    // Checking only for the required names with Contains would miss this.
    [Fact]
    public void UnknownPlaceholderAlongsideAllRequired_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://example.com/{z}/{x}/{y}.pbf?t={zoom}"));
    }

    [Fact]
    public void UnterminatedBrace_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://example.com/{z/{x}/{y}.pbf"));
    }

    [Fact]
    public void EmptyPlaceholder_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://example.com/{}/{z}/{x}/{y}.pbf"));
    }

    // A closing brace has no opening brace. Scanning only from '{' to '}' would miss it.
    [Fact]
    public void StrayClosingBrace_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://example.com/{z}/{x}/{y}}.pbf"));
    }

    [Fact]
    public void NestedBrace_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://example.com/{a{b}}/{z}/{x}/{y}.pbf"));
    }

    // Escaped braces are unsupported. This test detects changes to that rule.
    [Fact]
    public void EscapedBrace_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://example.com/{{literal}}/{z}/{x}/{y}.pbf"));
    }

    [Fact]
    public void RelativeUri_Throws()
    {
        Assert.Throws<ArgumentException>(() => new TileUriTemplate("/{z}/{x}/{y}.pbf"));
    }

    [Fact]
    public void MalformedAuthority_Throws()
    {
        Assert.Throws<ArgumentException>(() => new TileUriTemplate("http://:80/{z}/{x}/{y}"));
    }

    // A placeholder in the authority can parse for a sample value but fail for another
    // tile. For example, port {x} accepts x=0 but x=70000 is out of range.
    // Reject it at construction so every accepted template can expand for every tile.
    [Fact]
    public void PlaceholderInPort_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("http://example.com:{x}/{z}/{y}"));
    }

    // Demonstrate why this restriction is necessary.
    [Fact]
    public void PortPlaceholder_WouldHaveFailedForSomeTiles()
    {
        // The sample value produces a valid absolute URI.
        Assert.True(Uri.TryCreate("http://example.com:0/0/0", UriKind.Absolute, out _));

        // A real tile number can still make parsing fail.
        Assert.False(Uri.TryCreate("http://example.com:70000/17/0", UriKind.Absolute, out _));
    }

    [Fact]
    public void PlaceholderInHost_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://tile{x}.example.com/{z}/{y}"));
    }

    [Fact]
    public void PlaceholderInUserInfo_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://user{x}@example.com/{z}/{y}"));
    }

    // HTTP requests omit fragments. The syntax is valid, but without validation
    // every tile could silently produce the same request.
    [Fact]
    public void PlaceholderInFragment_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://example.com/tiles#{z}/{x}/{y}"));
    }

    [Fact]
    public void PlaceholderPartlyInFragment_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new TileUriTemplate("https://example.com/{z}/{x}#{y}"));
    }

    // Allow fragments without placeholders.
    [Fact]
    public void FragmentWithoutPlaceholder_IsAccepted()
    {
        var template = new TileUriTemplate("https://example.com/{z}/{x}/{y}#static");

        Assert.Equal(
            new Uri("https://example.com/1/0/1#static"),
            template.Expand(new TileId(1, 0, 1), TileScheme.Xyz));
    }

    // Allow explicit ports without placeholders.
    [Fact]
    public void ExplicitPortWithoutPlaceholder_IsAccepted()
    {
        var template = new TileUriTemplate("http://example.com:8080/{z}/{x}/{y}.pbf");

        Assert.Equal(
            new Uri("http://example.com:8080/2/1/0.pbf"),
            template.Expand(new TileId(2, 1, 0), TileScheme.Xyz));
    }

    // Allow placeholders in the query.
    [Fact]
    public void PlaceholdersInQuery_AreAccepted()
    {
        var template = new TileUriTemplate("https://example.com/tiles?z={z}&x={x}&y={y}");

        Assert.Equal(
            new Uri("https://example.com/tiles?z=2&x=1&y=0"),
            template.Expand(new TileId(2, 1, 0), TileScheme.Xyz));
    }

    // Check the authority even for a query-only template with no path.
    // Uri.AbsolutePath supplies an implicit slash. Searching the raw text for it
    // would match a slash in "http://" and miss the authority.
    [Theory]
    [InlineData("http://example.com:{x}?z={z}&y={y}")]           // port
    [InlineData("https://host{x}.example?z={z}&y={y}")]          // host
    [InlineData("https://user{x}@example.com?z={z}&y={y}")]      // userinfo
    public void QueryOnlyTemplateWithAuthorityPlaceholder_Throws(string template)
    {
        Assert.Throws<ArgumentException>(() => new TileUriTemplate(template));
    }

    // Demonstrate why the port case above matters.
    [Fact]
    public void QueryOnlyPortPlaceholder_WouldHaveFailedForSomeTiles()
    {
        Assert.True(Uri.TryCreate("http://example.com:0?z=0&y=0", UriKind.Absolute, out var probe));
        // For a query alone, AbsolutePath is "/" even though the raw path is empty.
        Assert.Equal("/", probe!.AbsolutePath);

        // A real tile number can then cause parsing to fail.
        Assert.False(Uri.TryCreate("http://example.com:70000?z=17&y=0", UriKind.Absolute, out _));
    }

    // A query without a path is valid if the authority is fixed.
    [Fact]
    public void QueryOnlyTemplate_IsAccepted()
    {
        var template = new TileUriTemplate("https://example.com?z={z}&x={x}&y={y}");

        Assert.Equal(
            new Uri("https://example.com?z=2&x=1&y=0"),
            template.Expand(new TileId(2, 1, 0), TileScheme.Xyz));
    }

    // Expand a query-only template at maximum z/x/y.
    [Fact]
    public void QueryOnlyTemplate_ExpandsAtMaxZoom()
    {
        var template = new TileUriTemplate("https://example.com?z={z}&x={x}&y={y}");
        var last = TileId.TileCount(TileId.MaxZoomLevel) - 1;

        var uri = template.Expand(new TileId(TileId.MaxZoomLevel, last, last), TileScheme.Xyz);

        Assert.True(uri.IsAbsoluteUri);
        Assert.Equal(
            new Uri($"https://example.com?z={TileId.MaxZoomLevel}&x={last}&y={last}"),
            uri);
    }

    // Accept valid templates whose raw and URI-escaped forms differ.
    // Using AbsolutePath to compute boundaries can fail here.
    [Fact]
    public void NonAsciiPath_IsAccepted()
    {
        var template = new TileUriTemplate("https://example.com/地図/{z}/{x}/{y}.pbf");

        var uri = template.Expand(new TileId(2, 1, 0), TileScheme.Xyz);

        Assert.True(uri.IsAbsoluteUri);
        // All three numbers remain in the path after escaping.
        Assert.EndsWith("/2/1/0.pbf", uri.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public void PathWithSpaceEscape_IsAccepted()
    {
        var template = new TileUriTemplate("https://example.com/my%20tiles/{z}/{x}/{y}.pbf");

        var uri = template.Expand(new TileId(2, 1, 0), TileScheme.Xyz);

        Assert.True(uri.IsAbsoluteUri);
        Assert.EndsWith("/2/1/0.pbf", uri.AbsolutePath, StringComparison.Ordinal);
    }

    // Reject missing schemes because the scanner requires one.
    [Fact]
    public void TemplateWithoutScheme_Throws()
    {
        Assert.Throws<ArgumentException>(() => new TileUriTemplate("example.com/{z}/{x}/{y}"));
    }

    // More digits at high zoom do not change the syntax of a path component.
    // That is why a representative value suffices for all tiles here.
    [Fact]
    public void ManyDigitsInPath_StillExpands()
    {
        var template = new TileUriTemplate(Valid);
        var last = TileId.TileCount(30) - 1;

        var uri = template.Expand(new TileId(30, last, last), TileScheme.Xyz);

        Assert.True(uri.IsAbsoluteUri);
    }

    // Templates are not restricted to HTTP and HTTPS.
    [Fact]
    public void NonHttpScheme_IsAccepted()
    {
        var template = new TileUriTemplate("file:///tiles/{z}/{x}/{y}.pbf");

        Assert.Equal(new Uri("file:///tiles/2/1/0.pbf"), template.Expand(new TileId(2, 1, 0), TileScheme.Xyz));
    }

    [Fact]
    public void XyzExpansion_UsesRowVerbatim()
    {
        var template = new TileUriTemplate(Valid);

        var uri = template.Expand(new TileId(2, 1, 0), TileScheme.Xyz);

        Assert.Equal(new Uri("https://example.com/2/1/0.pbf"), uri);
    }

    // TMS uses y = 2^z - 1 - Y. At z=2, Y=0 maps to 3.
    [Fact]
    public void TmsExpansion_FlipsRow()
    {
        var template = new TileUriTemplate(Valid);

        var uri = template.Expand(new TileId(2, 1, 0), TileScheme.Tms);

        Assert.Equal(new Uri("https://example.com/2/1/3.pbf"), uri);
    }

    // At z=0, 2^0-1-0 = 0. Using 2^z instead would give 1.
    [Fact]
    public void TmsAtZoomZero_KeepsRowZero()
    {
        var template = new TileUriTemplate(Valid);

        var uri = template.Expand(new TileId(0, 0, 0), TileScheme.Tms);

        Assert.Equal(new Uri("https://example.com/0/0/0.pbf"), uri);
    }

    // The flipped value depends on Y; it is not constant.
    [Fact]
    public void TmsIsSymmetric()
    {
        var template = new TileUriTemplate(Valid);

        Assert.Equal(
            new Uri("https://example.com/1/0/1.pbf"),
            template.Expand(new TileId(1, 0, 0), TileScheme.Tms));

        Assert.Equal(
            new Uri("https://example.com/1/0/0.pbf"),
            template.Expand(new TileId(1, 0, 1), TileScheme.Tms));
    }

    [Fact]
    public void HighZoom_KeepsAllDigits()
    {
        var template = new TileUriTemplate(Valid);
        var last = TileId.TileCount(30) - 1;

        var uri = template.Expand(new TileId(30, last, last), TileScheme.Xyz);

        Assert.Equal(new Uri($"https://example.com/30/{last}/{last}.pbf"), uri);
    }

    [Fact]
    public void Expansion_HasNoPaddingOrSign()
    {
        var template = new TileUriTemplate(Valid);

        var uri = template.Expand(new TileId(5, 3, 7), TileScheme.Xyz);

        Assert.Equal(new Uri("https://example.com/5/3/7.pbf"), uri);
    }

    // Number formatting must be culture-independent.
    [Fact]
    public void Expansion_IsCultureInvariant()
    {
        var template = new TileUriTemplate(Valid);
        var original = CultureInfo.CurrentCulture;

        try
        {
            // Choose a culture with a different numeral system.
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");

            var uri = template.Expand(new TileId(5, 3, 7), TileScheme.Xyz);

            Assert.Equal(new Uri("https://example.com/5/3/7.pbf"), uri);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void UndefinedScheme_Throws()
    {
        var template = new TileUriTemplate(Valid);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => template.Expand(new TileId(0, 0, 0), (TileScheme)99));
    }

    // The return type guarantees a Uri rather than a string.
    [Fact]
    public void Expand_ReturnsUri()
    {
        var template = new TileUriTemplate(Valid);

        Assert.IsType<Uri>(template.Expand(new TileId(0, 0, 0), TileScheme.Xyz));
    }

    // Adjacent placeholders also expand correctly.
    [Fact]
    public void AdjacentPlaceholders_Expand()
    {
        var template = new TileUriTemplate("https://example.com/{z}{x}{y}");

        // At z=4, X/Y range from 0 to 15. With no separators this gives "4" + "5" + "6".
        Assert.Equal(
            new Uri("https://example.com/456"),
            template.Expand(new TileId(4, 5, 6), TileScheme.Xyz));
    }

    // A realistic example with multiple path components and a query.
    [Fact]
    public void TemplateWithQuery_Expands()
    {
        var template = new TileUriTemplate("https://example.com/v1/{z}/{x}/{y}.pbf?key=abc");

        Assert.Equal(
            new Uri("https://example.com/v1/4/5/6.pbf?key=abc"),
            template.Expand(new TileId(4, 5, 6), TileScheme.Xyz));
    }
}
